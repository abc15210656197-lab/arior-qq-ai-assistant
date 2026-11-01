[CmdletBinding()]
param([Parameter(Mandatory)][string]$SessionDirectory)

# This recorder collects bounded file-operation metadata only. The launcher owns
# the later real QQ process tree; this script launches only the pinned cmd fixture.
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$sessionParent = 'D:\QQ-AI-Assistant\Temp\login-path-traces'
$runtimeRoot = 'D:\QQ-AI-Assistant'
$session = [IO.Path]::GetFullPath($SessionDirectory).TrimEnd('\')
$sessionId = [IO.Path]::GetFileName($session)
$image = 'D:\QQ-AI-Assistant\Temp\procmon-candidate\0ad17e805128460794b389ff87c27eaa\bundle\Procmon64.exe'
$toolHash = '28495E642B2A465474A4EDC58380EAF8B7EE580F3FBCB4141061DEADAFE9B885'
$pmcHash = 'A8E488BB97D52E5DEC7C9E369AB9A1238CA31208D7D1FCB22044C458D6940E57'
$fixtureHash = '1A0F4E24602F8A8457BABE1C7E60997A9E7603E3F89287E0B82D636CD15F725E'
$identity = [Security.Principal.WindowsIdentity]::GetCurrent()
$userSid = $identity.User
$principal = [Security.Principal.WindowsPrincipal]::new($identity)
if ([IO.Path]::GetDirectoryName($session) -cne $sessionParent -or $sessionId -cnotmatch '^[a-f0-9]{32}$') {
    throw 'Invalid fixed Procmon diagnostic session directory.'
}
if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    throw 'Only the diagnostic recorder must run elevated.'
}
foreach ($leaf in @($session,[IO.Path]::GetDirectoryName($image))) {
    for ($directory = [IO.DirectoryInfo]::new($leaf); $null -ne $directory; $directory = $directory.Parent) {
        if (-not $directory.Exists -or ($directory.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
            throw 'Diagnostic ancestors must exist without reparse points.'
        }
    }
}
foreach ($root in @($runtimeRoot,$session)) {
    if (-not (Get-Acl -LiteralPath $root).GetOwner([Security.Principal.SecurityIdentifier]).Equals($userSid)) {
        throw 'Diagnostic root/session owner must be the approved current user.'
    }
}
$volume = [IO.DriveInfo]::new('D:\')
if (-not $volume.IsReady -or $volume.DriveFormat -cne 'NTFS' -or $volume.AvailableFreeSpace -lt 15GB) {
    throw 'Diagnostic storage preflight failed.'
}
$pmc = Join-Path $session 'capture.pmc'
$fixture = Join-Path $session 'QQ.exe'
$marker = Join-Path $session 'capture-marker.txt'
$backing = Join-Path $session 'file-operations.pml'
$confirmPath = Join-Path $session 'capture-confirm.request'
$stopPath = Join-Path $session 'collector-stop.request'
$metadataNames = @('collector-started.json','collector-control.json','collector-ready.json','collector-stopping.json','collector-report.json')

# The same small helpers execute in the independent runspace. Metadata is owned
# before any bytes are written, flushed, then published with a no-overwrite move.
$helperSource = @'
function Assert-SessionFile([string]$Path) {
    if ([IO.Path]::GetDirectoryName($Path) -cne $session) { throw 'File escaped the fixed session.' }
    $item = Get-Item -LiteralPath $Path -Force
    if ($item.PSIsContainer -or ($item.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
        throw 'Session file must be a direct non-reparse file.'
    }
    return $item
}
function Assert-OwnedFile([string]$Path) {
    $null = Assert-SessionFile $Path
    if (-not (Get-Acl -LiteralPath $Path).GetOwner([Security.Principal.SecurityIdentifier]).Equals($userSid)) {
        throw 'Session file owner readback failed.'
    }
}
function Set-OwnedFile([string]$Path) {
    $null = Assert-SessionFile $Path
    $acl = Get-Acl -LiteralPath $Path
    $access = $acl.GetSecurityDescriptorSddlForm([Security.AccessControl.AccessControlSections]::Access)
    if (-not $acl.GetOwner([Security.Principal.SecurityIdentifier]).Equals($userSid)) {
        $acl.SetOwner($userSid)
        Set-Acl -LiteralPath $Path -AclObject $acl
    }
    $after = Get-Acl -LiteralPath $Path
    if (-not $after.GetOwner([Security.Principal.SecurityIdentifier]).Equals($userSid) -or
        $after.GetSecurityDescriptorSddlForm([Security.AccessControl.AccessControlSections]::Access) -cne $access) {
        throw 'Diagnostic output owner/DACL readback failed.'
    }
}
function Write-Metadata([string]$Name, [object]$Value, [scriptblock]$PublishGuard = $null) {
    if ($Name -cnotin $metadataNames) { throw 'Invalid Procmon metadata target.' }
    $destination = Join-Path $session $Name
    if ([IO.File]::Exists($destination) -or [IO.Directory]::Exists($destination)) { throw 'Metadata already exists.' }
    $pending = Join-Path $session ('metadata-' + [Guid]::NewGuid().ToString('N') + '.tmp')
    $created = $false
    try {
        # The owner must be set through this same exclusive handle before bytes
        # are published. GENERIC_WRITE alone does not include WRITE_OWNER.
        $rights = [Security.AccessControl.FileSystemRights]::Write -bor
            [Security.AccessControl.FileSystemRights]::ReadPermissions -bor
            [Security.AccessControl.FileSystemRights]::TakeOwnership
        $stream = [IO.FileStream]::new($pending,[IO.FileMode]::CreateNew,$rights,
            [IO.FileShare]::None,4096,[IO.FileOptions]::None)
        $created = $true
        try {
            $acl = $stream.GetAccessControl()
            $access = $acl.GetSecurityDescriptorSddlForm([Security.AccessControl.AccessControlSections]::Access)
            $acl.SetOwner($userSid)
            $stream.SetAccessControl($acl)
            $check = $stream.GetAccessControl()
            if (-not $check.GetOwner([Security.Principal.SecurityIdentifier]).Equals($userSid) -or
                $check.GetSecurityDescriptorSddlForm([Security.AccessControl.AccessControlSections]::Access) -cne $access) {
                throw 'Pending metadata owner/DACL readback failed.'
            }
            $bytes = [Text.Encoding]::UTF8.GetBytes(($Value | ConvertTo-Json -Depth 8))
            $stream.Write($bytes,0,$bytes.Length)
            $stream.Flush($true)
        } finally { $stream.Dispose() }
        Assert-OwnedFile $pending
        if ($null -ne $PublishGuard) {
            # ACL work, serialization and flushing happen outside this gate.
            # Only the final recording-state check and atomic move are gated.
            [Threading.Monitor]::Enter($publicationGate)
            try {
                & $PublishGuard
                [IO.File]::Move($pending,$destination)
                $created = $false
                if ($Name -ceq 'collector-ready.json') { $state.ReadyConfirmed=$true }
            } finally { [Threading.Monitor]::Exit($publicationGate) }
        } else {
            [IO.File]::Move($pending,$destination)
            $created = $false
        }
        Assert-OwnedFile $destination
    } finally {
        if ($created -and [IO.File]::Exists($pending)) {
            $null = Assert-SessionFile $pending
            [IO.File]::Delete($pending)
        }
    }
}
function Get-SessionSnapshot {
    [long]$total = 0
    [long]$pmlTotal = 0
    $pmlFiles = [Collections.Generic.List[object]]::new()
    foreach ($entry in @(Get-ChildItem -LiteralPath $session -Force)) {
        if ($entry.PSIsContainer -or ($entry.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
            throw 'Unexpected session directory or reparse entry.'
        }
        $total += $entry.Length
        if ($entry.Extension -ieq '.pml') {
            $pmlTotal += $entry.Length
            $pmlFiles.Add([pscustomobject]@{Name=$entry.Name;Bytes=[long]$entry.Length})
            # Never recurse or change an unknown directory's owner.
            Set-OwnedFile $entry.FullName
        }
    }
    [pscustomobject]@{Bytes=$total;PmlBytes=$pmlTotal;PmlFiles=@($pmlFiles.ToArray());FreeBytes=$volume.AvailableFreeSpace}
}
function Get-ProcmonInstances {
    @(Get-Process -Name Procmon,Procmon64,Procmon64a -ErrorAction SilentlyContinue)
}
function Test-ExactProcess([Diagnostics.Process]$Process,[int]$TargetId,[long]$StartTicks) {
    if ($Process.HasExited) { return $false }
    $null = $Process.Handle
    return ($Process.Id -eq $TargetId -and $Process.StartTime.ToUniversalTime().Ticks -eq $StartTicks -and $Process.Path -ieq $image)
}
'@
. ([ScriptBlock]::Create($helperSource))

function Assert-PinnedFile([string]$Path,[string]$Hash,[bool]$MicrosoftSigned) {
    $item = Get-Item -LiteralPath $Path -Force
    if ($item.PSIsContainer -or ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) -or
        (Get-FileHash -LiteralPath $Path -Algorithm SHA256).Hash -cne $Hash) { throw 'Pinned diagnostic file changed.' }
    if ($MicrosoftSigned) {
        $signature = Get-AuthenticodeSignature -LiteralPath $Path
        if ($signature.Status -ne 'Valid' -or $null -eq $signature.SignerCertificate -or
            $signature.SignerCertificate.Subject -notmatch '(^|,\s*)O=Microsoft Corporation(,|$)') {
            throw 'Pinned diagnostic/helper Microsoft signature invalid.'
        }
    }
}

$initialNames = @('Record-ProcmonLoginPathTrace.ps1','capture.pmc','QQ.exe','capture-marker.txt')
$initial = @(Get-ChildItem -LiteralPath $session -Force)
if ($initial.Count -ne 4 -or [IO.Path]::GetFullPath($PSCommandPath) -cne (Join-Path $session $initialNames[0])) {
    throw 'Session must contain exactly the four prepared diagnostic files.'
}
foreach ($entry in $initial) {
    if ($entry.Name -cnotin $initialNames) { throw 'Unexpected initial diagnostic file.' }
    Assert-OwnedFile $entry.FullName
}
Assert-PinnedFile $image $toolHash $true
if ((Get-Item -LiteralPath $image).VersionInfo.FileVersion -notmatch '^4\.12(?:\.|$)') { throw 'Pinned Procmon version changed.' }
Assert-PinnedFile $pmc $pmcHash $false
Assert-PinnedFile $fixture $fixtureHash $true
Assert-PinnedFile (Join-Path ([Environment]::SystemDirectory) 'cmd.exe') $fixtureHash $true
$markerItem = Assert-SessionFile $marker
if ($markerItem.Length -lt 1 -or $markerItem.Length -gt 100 -or -not ($markerItem.Attributes -band [IO.FileAttributes]::ReadOnly)) {
    throw 'Control marker must be the bounded read-only fixture.'
}
if (@(Get-ProcmonInstances).Count -or @(Get-Process -Name QQ,NapCatWinBootMain,NapCat -ErrorAction SilentlyContinue).Count) {
    throw 'QQ/NapCat/Procmon must be absent before this diagnostic starts.'
}
if ((Get-SessionSnapshot).Bytes + 128MB -ge 512MB) { throw 'Insufficient session allowance for initial PML allocation.' }
$env:TEMP = $session
$env:TMP = $session
$state = [hashtable]::Synchronized(@{GuardianReady=$false;Authenticated=$false;LaunchDone=$false;Target=$null;
    TargetId=0;StartTicks=0L;StartedUtc=$null;StartedAtUtc=$null;DeadlineUtc=$null;RuntimeEndUtc=$null;
    ParentStopReason=$null;Stopping=$false;StopOwner=$null;ReadyConfirmed=$false;PmlArmed=$false;PeakPml=0L;Finished=$false;Result=$null})
$owned = $null
$control = $null
$controlFacts = $null
$worker = $null
$runspace = $null
$invocation = $null
$failureType = $null
$failureMessage = $null
$emergencyForced = $false
$guardianCompleted = $false
$emergencySignal = [Threading.ManualResetEvent]::new($false)
$publicationGate = [object]::new()
$recordingClock = [Diagnostics.Stopwatch]::new()
$mainTimeline = [Collections.Generic.List[object]]::new()
$preparedUtc = [DateTimeOffset]::UtcNow.ToString('o')

$guardianScript = {
    param($state,$session,$sessionId,$image,$userSid,$toolHash,$pmcHash,$metadataNames,$helperSource,$emergencySignal,$recordingClock,$publicationGate)
    Set-StrictMode -Version Latest
    $ErrorActionPreference = 'Stop'
    $volume = [IO.DriveInfo]::new('D:\')
    . ([ScriptBlock]::Create($helperSource))
    $target = $null
    $stopper = $null
    $authenticated = $false
    $forced = $false
    $helperForced = $false
    $reason = 'guardian-failed'
    $failure = $null
    $stopAt = $null
    $exitCode = $null
    $stopperExitCode = $null
    $peakSession = 0L
    $peakPml = 0L
    $pmlArmed = $false
    $lastSnapshot = $null
    $timeline = [Collections.Generic.List[object]]::new()
    try {
        $state.GuardianReady = $true
        while (-not $state.LaunchDone) {
            $lastSnapshot = Get-SessionSnapshot
            if ($lastSnapshot.Bytes -gt 512MB -or $lastSnapshot.FreeBytes -lt 15GB) { throw 'Storage guard failed before collector start.' }
            if ($null -ne $state.ParentStopReason -or $emergencySignal.WaitOne(0)) { throw 'Parent aborted before collector start.' }
            Start-Sleep -Milliseconds 50
        }
        if ($null -eq $state.Target) { throw 'Collector did not start.' }
        $target = [Diagnostics.Process]::GetProcessById([int]$state.TargetId)
        $null = $target.Handle
        if (-not (Test-ExactProcess $target $state.TargetId $state.StartTicks)) { throw 'Guardian collector identity mismatch.' }
        $authenticated = $true
        $state.Authenticated = $true
        $timeline.Add([pscustomobject]@{Utc=[DateTimeOffset]::UtcNow.ToString('o');Event='guardian-authenticated'})
        while ($true) {
            $lastSnapshot = Get-SessionSnapshot
            $peakSession = [Math]::Max($peakSession,$lastSnapshot.Bytes)
            if ($lastSnapshot.PmlBytes -ge 128MB) { $pmlArmed = $true }
            $previousPeak = $peakPml
            $peakPml = [Math]::Max($peakPml,$lastSnapshot.PmlBytes)
            $state.PeakPml=$peakPml; $state.PmlArmed=$pmlArmed
            if ($target.HasExited) { $reason='collector-exited'; break }
            if ([IO.File]::Exists((Join-Path $session 'collector-stop.request'))) { $reason='requested-stop'; break }
            if ($null -ne $state.ParentStopReason) { $reason=[string]$state.ParentStopReason; break }
            if ($lastSnapshot.FreeBytes -lt 15GB) { $reason='storage-pressure'; break }
            if ($lastSnapshot.Bytes -gt 512MB) { $reason='session-size-limit'; break }
            if ($pmlArmed -and $lastSnapshot.PmlBytes -lt $previousPeak) { $reason='pml-compacted-capture-ended'; break }
            if ($recordingClock.Elapsed.TotalSeconds -ge 175 -or [DateTimeOffset]::UtcNow -ge [DateTimeOffset]$state.DeadlineUtc) {
                $reason='recording-deadline'; break
            }
            Start-Sleep -Milliseconds 200
        }
    } catch {
        $failure = $_.Exception.GetType().Name + ': ' + $_.Exception.Message
        $reason = 'guardian-failed'
    } finally {
        try {
            if ($null -ne $target -and $authenticated) {
                # This runspace is the sole normal stop owner. Ready publication
                # uses the same lock so no readiness can follow this transition.
                [Threading.Monitor]::Enter($publicationGate)
                try {
                    $state.Stopping = $true
                    $state.StopOwner = 'guardian'
                    $stopAt = [DateTimeOffset]::UtcNow.ToString('o')
                } finally { [Threading.Monitor]::Exit($publicationGate) }
                Write-Metadata 'collector-stopping.json' ([ordered]@{SchemaVersion=1;Provider='Procmon';SessionId=$sessionId;
                    ProcessId=$state.TargetId;ProcessStartedTicks=$state.StartTicks;StopInitiatedAtUtc=$stopAt;Reason=$reason;
                    ReadyConfirmed=[bool]$state.ReadyConfirmed})
                $timeline.Add([pscustomobject]@{Utc=$stopAt;Event='stopping';Reason=$reason})
                if (-not $target.HasExited) {
                    if ($emergencySignal.WaitOne(0)) { throw 'Parent emergency owns the retained-handle stop.' }
                    $instances = @(Get-ProcmonInstances)
                    if ($instances.Count -eq 1 -and (Test-ExactProcess $instances[0] $state.TargetId $state.StartTicks)) {
                        if ((Get-FileHash -LiteralPath $image -Algorithm SHA256).Hash -cne $toolHash) { throw 'Stop tool changed.' }
                        $stopInfo = [Diagnostics.ProcessStartInfo]::new($image,'/Terminate /Quiet')
                        $stopInfo.UseShellExecute=$false; $stopInfo.CreateNoWindow=$true; $stopInfo.WorkingDirectory=$session
                        if ($emergencySignal.WaitOne(0)) { throw 'Parent emergency owns the retained-handle stop.' }
                        $stopper = [Diagnostics.Process]::Start($stopInfo)
                        $null = $stopper.Handle
                    } else {
                        $forced=$true; $reason='competing-instance-emergency-handle-stop-incomplete'
                        $target.Kill()
                    }
                }
                # Capture closure/compaction can precede process exit by ~20s.
                # Reserve 3s for exact-handle exit waits inside the 35s drain.
                $drain = [Diagnostics.Stopwatch]::StartNew()
                while ((-not $target.HasExited -or ($null -ne $stopper -and -not $stopper.HasExited)) -and $drain.Elapsed.TotalSeconds -lt 32) {
                    $lastSnapshot = Get-SessionSnapshot
                    $peakSession = [Math]::Max($peakSession,$lastSnapshot.Bytes)
                    $peakPml = [Math]::Max($peakPml,$lastSnapshot.PmlBytes)
                    # The graceful-stop trigger and emergency ceiling differ:
                    # leave two PML allocation blocks to finish closing safely.
                    if ($lastSnapshot.Bytes -gt 768MB -or $lastSnapshot.FreeBytes -lt 15GB) {
                        $forced=$true; $reason='drain-storage-emergency-handle-stop-incomplete'; break
                    }
                    Start-Sleep -Milliseconds 200
                }
                if (-not $target.HasExited) {
                    $forced=$true
                    if ($reason -notlike '*incomplete') { $reason='drain-timeout-emergency-handle-stop-incomplete' }
                    $target.Kill()
                }
                $null = $target.WaitForExit(2000)
                if ($null -ne $stopper) {
                    if (-not $stopper.HasExited) { $stopper.Kill(); $helperForced=$true; $forced=$true }
                    $null = $stopper.WaitForExit(1000)
                    if ($stopper.HasExited) { $stopperExitCode=$stopper.ExitCode }
                }
                if ($target.HasExited) { $exitCode=$target.ExitCode }
            }
        } catch {
            $failure = $_.Exception.GetType().Name + ': ' + $_.Exception.Message
            $reason='guardian-stop-failed-incomplete'
            # A failed graceful stop falls back only to authenticated, retained handles.
            if (-not $emergencySignal.WaitOne(0) -and $authenticated -and $null -ne $target -and -not $target.HasExited) {
                try { $target.Kill(); $forced=$true; $null=$target.WaitForExit(2000) } catch { $forced=$true }
            }
            if ($null -ne $stopper -and -not $stopper.HasExited) {
                try { $stopper.Kill(); $helperForced=$true; $forced=$true; $null=$stopper.WaitForExit(1000) } catch { $forced=$true }
            }
            if ($null -ne $target -and $target.HasExited) { $exitCode=$target.ExitCode }
        } finally {
            try { $lastSnapshot=Get-SessionSnapshot } catch { if ($null -eq $failure) { $failure=$_.Exception.Message } }
            $finished = [DateTimeOffset]::UtcNow.ToString('o')
            $timeline.Add([pscustomobject]@{Utc=$finished;Event='guardian-finished';Reason=$reason})
            $state.Result=[pscustomobject]@{Reason=$reason;StopInitiatedAtUtc=$stopAt;FinishedAtUtc=$finished;Forced=$forced;
                HelperForced=$helperForced;ExitCode=$exitCode;StopperExitCode=$stopperExitCode;Failure=$failure;
                PeakSessionBytes=$peakSession;PeakPmlBytes=$peakPml;Snapshot=$lastSnapshot;Timeline=@($timeline.ToArray())}
            if ($null -ne $stopper) { $stopper.Dispose() }
            if ($null -ne $target) { $target.Dispose() }
            $state.Finished=$true
        }
    }
}

try {
    $runspace = [RunspaceFactory]::CreateRunspace()
    $runspace.Open()
    $worker = [PowerShell]::Create()
    $worker.Runspace=$runspace
    $null=$worker.AddScript($guardianScript.ToString()).AddArgument($state).AddArgument($session).AddArgument($sessionId).
        AddArgument($image).AddArgument($userSid).AddArgument($toolHash).AddArgument($pmcHash).AddArgument($metadataNames).AddArgument($helperSource).
        AddArgument($emergencySignal).AddArgument($recordingClock).AddArgument($publicationGate)
    $invocation=$worker.BeginInvoke()
    $setupTimer=[Diagnostics.Stopwatch]::StartNew()
    while (-not $state.GuardianReady) {
        if ($invocation.IsCompleted -or $setupTimer.Elapsed.TotalSeconds -gt 5) { throw 'Independent guardian unavailable.' }
        Start-Sleep -Milliseconds 50
    }
    # Recheck immediately before launch; later real QQ belongs to the launcher.
    if (@(Get-ProcmonInstances).Count -or @(Get-Process -Name QQ,NapCatWinBootMain,NapCat -ErrorAction SilentlyContinue).Count) {
        throw 'A QQ/NapCat/Procmon instance appeared before collector launch.'
    }
    $info=[Diagnostics.ProcessStartInfo]::new($image,('/LoadConfig "' + $pmc + '" /BackingFile "' + $backing + '" /Quiet /Runtime 180'))
    $info.UseShellExecute=$false; $info.CreateNoWindow=$true; $info.WorkingDirectory=$session
    $recordingClock.Start()
    $owned=[Diagnostics.Process]::Start($info)
    $warmupClock=[Diagnostics.Stopwatch]::StartNew()
    $null=$owned.Handle
    $startTicks=$owned.StartTime.ToUniversalTime().Ticks
    if (-not (Test-ExactProcess $owned $owned.Id $startTicks)) { throw 'Launched collector identity mismatch.' }
    $startedUtc=[DateTimeOffset]::new($owned.StartTime.ToUniversalTime())
    $state.Target=$owned; $state.TargetId=$owned.Id; $state.StartTicks=$startTicks
    $state.StartedUtc=$startedUtc.ToString('o'); $state.StartedAtUtc=$startedUtc.ToString('o')
    $state.DeadlineUtc=$startedUtc.AddSeconds(175).ToString('o'); $state.RuntimeEndUtc=$startedUtc.AddSeconds(180).ToString('o')
    $state.LaunchDone=$true
    Write-Metadata 'collector-started.json' ([ordered]@{SchemaVersion=1;Provider='Procmon';SessionId=$sessionId;
        StartedAtUtc=$state.StartedAtUtc;ProcessId=$owned.Id;ProcessStartedTicks=$startTicks;ProcessStartedUtc=$state.StartedUtc;
        PmcSha256=$pmcHash;ToolSha256=$toolHash;RecordingDeadlineUtc=$state.DeadlineUtc;RuntimeEndUtc=$state.RuntimeEndUtc})
    $mainTimeline.Add([pscustomobject]@{Utc=$state.StartedAtUtc;Event='collector-started'})
    while (-not $state.Authenticated -or $warmupClock.Elapsed.TotalSeconds -lt 5) {
        if ($state.Stopping -or $state.Finished -or $owned.HasExited -or $invocation.IsCompleted) { throw 'Collector ended during warmup.' }
        if ($warmupClock.Elapsed.TotalSeconds -gt 10) { throw 'Guardian authentication timed out.' }
        Start-Sleep -Milliseconds 100
    }
    Assert-PinnedFile $fixture $fixtureHash $true
    Assert-PinnedFile $pmc $pmcHash $false
    $controlInfo=[Diagnostics.ProcessStartInfo]::new($fixture,('/d /q /c for /l %i in (1,1,200) do @type "' + $marker + '" >nul'))
    $controlInfo.UseShellExecute=$false; $controlInfo.CreateNoWindow=$true; $controlInfo.WorkingDirectory=$session
    $control=[Diagnostics.Process]::Start($controlInfo)
    $null=$control.Handle
    $controlStart=$control.StartTime.ToUniversalTime()
    if ($control.Path -ine $fixture) { throw 'Control fixture identity mismatch.' }
    if (-not $control.WaitForExit(5000)) { $control.Kill(); $null=$control.WaitForExit(1000); throw 'Control fixture timed out.' }
    if ($control.ExitCode -ne 0) { throw 'Control fixture failed.' }
    if ($state.Stopping -or $state.Finished -or $owned.HasExited) { throw 'Collector ended during control fixture.' }
    $controlFacts=[ordered]@{SchemaVersion=1;Provider='Procmon';SessionId=$sessionId;ProcessId=$state.TargetId;
        ProcessStartedTicks=$state.StartTicks;PmcSha256=$pmcHash;ControlProcessId=$control.Id;
        ControlProcessStartedTicks=$controlStart.Ticks;ControlProcessStartedUtc=$controlStart.ToString('o');
        ControlProcessExitedUtc=$control.ExitTime.ToUniversalTime().ToString('o');ControlExitCode=$control.ExitCode;
        ExpectedReadFileEvents=200;MarkerFile='capture-marker.txt';FixtureSha256=$fixtureHash;CaptureConfirmed=$false}
    Write-Metadata 'collector-control.json' $controlFacts
    $mainTimeline.Add([pscustomobject]@{Utc=[DateTimeOffset]::UtcNow.ToString('o');Event='control-fixture-exited';ControlProcessId=$control.Id})

    while (-not $state.Finished) {
        if ($invocation.IsCompleted -and -not $state.Finished) { throw 'Independent guardian ended unexpectedly.' }
        if (-not $state.ReadyConfirmed -and -not $state.Stopping -and [IO.File]::Exists($confirmPath)) {
            $requestItem=Assert-SessionFile $confirmPath
            Assert-OwnedFile $confirmPath
            $requestAge=([DateTime]::UtcNow-$requestItem.LastWriteTimeUtc).TotalSeconds
            if ($requestItem.Length -lt 1 -or $requestItem.Length -gt 4096 -or $requestAge -lt -2 -or $requestAge -gt 30) {
                throw 'Capture confirmation size/age invalid.'
            }
            $requestStream=[IO.File]::Open($confirmPath,[IO.FileMode]::Open,[IO.FileAccess]::Read,[IO.FileShare]::Read)
            try {
                if ($requestStream.Length -lt 1 -or $requestStream.Length -gt 4096 -or
                    -not $requestStream.GetAccessControl().GetOwner([Security.Principal.SecurityIdentifier]).Equals($userSid)) {
                    throw 'Capture confirmation handle invalid.'
                }
                $reader=[IO.StreamReader]::new($requestStream,[Text.UTF8Encoding]::new($false,$true),$true,4096,$true)
                try { $request=$reader.ReadToEnd() | ConvertFrom-Json } finally { $reader.Dispose() }
                $required=@('Provider','SessionId','ProcessId','ProcessStartedTicks','PmcSha256','ControlProcessId','ObservedEventCount','ObservedUtc')
                foreach ($field in $required) { if ($null -eq $request.PSObject.Properties[$field]) { throw 'Capture confirmation field missing.' } }
                $observed=[DateTimeOffset]::MinValue
                if ($request.ObservedUtc -isnot [string] -or -not [DateTimeOffset]::TryParseExact($request.ObservedUtc,'o',
                    [Globalization.CultureInfo]::InvariantCulture,[Globalization.DateTimeStyles]::None,[ref]$observed)) {
                    throw 'Capture observation time invalid.'
                }
                $observedAge=([DateTimeOffset]::UtcNow-$observed.ToUniversalTime()).TotalSeconds
                foreach ($number in @($request.ProcessId,$request.ControlProcessId,$request.ProcessStartedTicks,$request.ObservedEventCount)) {
                    if ($number -isnot [int] -and $number -isnot [long]) { throw 'Capture confirmation integer invalid.' }
                }
                if ($request.Provider -isnot [string] -or $request.Provider -cne 'Procmon' -or
                    $request.SessionId -isnot [string] -or $request.SessionId -cne $sessionId -or
                    $request.ProcessId -ne $state.TargetId -or $request.ProcessStartedTicks -ne $state.StartTicks -or
                    $request.PmcSha256 -isnot [string] -or $request.PmcSha256 -cne $pmcHash -or $request.ControlProcessId -ne $control.Id -or
                    $request.ObservedEventCount -lt 200 -or $observed.Offset -ne [TimeSpan]::Zero -or
                    $observedAge -lt -2 -or $observedAge -gt 30 -or $observed.UtcDateTime -lt $control.ExitTime.ToUniversalTime()) {
                    throw 'Capture confirmation does not match this collector/control fixture.'
                }
                Assert-PinnedFile $pmc $pmcHash $false
                $snapshot=Get-SessionSnapshot
                $publishGuard={
                    if ($state.Stopping -or $state.Finished -or $owned.HasExited -or [IO.File]::Exists($stopPath) -or
                        $null -ne $state.ParentStopReason -or $recordingClock.Elapsed.TotalSeconds -ge 175 -or
                        [DateTimeOffset]::UtcNow -ge [DateTimeOffset]$state.DeadlineUtc -or
                        ($state.PmlArmed -and $snapshot.PmlBytes -lt $state.PeakPml) -or
                        $snapshot.Bytes -gt 512MB -or $snapshot.FreeBytes -lt 15GB) { throw 'Capture ended before confirmation publication.' }
                }
                $readyAt=[DateTimeOffset]::UtcNow.ToString('o')
                Write-Metadata 'collector-ready.json' ([ordered]@{SchemaVersion=1;Provider='Procmon';SessionId=$sessionId;
                    StartedAtUtc=$state.StartedAtUtc;ReadyAtUtc=$readyAt;ProcessId=$state.TargetId;ProcessStartedTicks=$state.StartTicks;
                    ProcessStartedUtc=$state.StartedUtc;PmcSha256=$pmcHash;ToolSha256=$toolHash;ControlProcessId=$control.Id;
                    CaptureConfirmed=$true;RecordingDeadlineUtc=$state.DeadlineUtc;RuntimeEndUtc=$state.RuntimeEndUtc}) $publishGuard
                $mainTimeline.Add([pscustomobject]@{Utc=$readyAt;Event='capture-confirmed';ObservedEventCount=[long]$request.ObservedEventCount})
            } finally { $requestStream.Dispose() }
        }
        Start-Sleep -Milliseconds 100
    }
} catch {
    $failureType=$_.Exception.GetType().Name
    $failureMessage=$_.Exception.Message
    $state.ParentStopReason='recorder-failed'
} finally {
    $state.LaunchDone=$true
    if ($null -ne $control) {
        if (-not $control.HasExited) { try { $control.Kill(); $null=$control.WaitForExit(1000) } catch {} }
        $control.Dispose()
    }
    if ($null -ne $worker -and $null -ne $invocation) {
        if (-not $state.Finished -and $null -eq $state.ParentStopReason) { $state.ParentStopReason='recorder-finalizing' }
        $finishTimer=[Diagnostics.Stopwatch]::StartNew()
        while (-not $invocation.IsCompleted -and $finishTimer.Elapsed.TotalSeconds -lt 45) { Start-Sleep -Milliseconds 100 }
        if (-not $invocation.IsCompleted) {
            # Never put a synchronous Stop/EndInvoke ahead of the exact-handle
            # fallback: native calls in a failed worker may not be interruptible.
            $emergencySignal.Set() | Out-Null
            try {
                $cancel=$worker.BeginStop($null,$null)
                $null=$cancel.AsyncWaitHandle.WaitOne(1000)
            } catch {
                if ($null -eq $failureType) { $failureType=$_.Exception.GetType().Name; $failureMessage=$_.Exception.Message }
            }
        }
        $guardianCompleted=$invocation.IsCompleted
        if ($guardianCompleted) {
            try { $null=$worker.EndInvoke($invocation) } catch {
                if ($null -eq $failureType) { $failureType=$_.Exception.GetType().Name; $failureMessage=$_.Exception.Message }
            }
        }
    }
    # The guardian owns normal /Terminate. After completion or bounded emergency
    # cancellation, the parent can only kill its exact retained collector handle.
    if ($null -ne $owned -and -not $owned.HasExited) {
        $emergencyForced=$true
        $state.Stopping=$true; $state.StopOwner='parent-emergency'
        try {
            if (-not [IO.File]::Exists((Join-Path $session 'collector-stopping.json'))) {
                Write-Metadata 'collector-stopping.json' ([ordered]@{SchemaVersion=1;Provider='Procmon';SessionId=$sessionId;
                    ProcessId=$state.TargetId;ProcessStartedTicks=$state.StartTicks;StopInitiatedAtUtc=[DateTimeOffset]::UtcNow.ToString('o');
                    Reason='guardian-unavailable-emergency-handle-stop-incomplete';ReadyConfirmed=[bool]$state.ReadyConfirmed})
            }
        } catch { if ($null -eq $failureMessage) { $failureMessage=$_.Exception.Message } }
        try { $owned.Kill(); $null=$owned.WaitForExit(2000) } catch { if ($null -eq $failureMessage) { $failureMessage=$_.Exception.Message } }
    }
    $result=$state.Result
    $finalSnapshot=$null
    try {
        $finalSnapshot=Get-SessionSnapshot
        foreach ($entry in @(Get-ChildItem -LiteralPath $session -File -Force)) {
            if ($entry.Name -cin $metadataNames -or $entry.Extension -ieq '.pml') { Set-OwnedFile $entry.FullName }
            else { Assert-OwnedFile $entry.FullName }
        }
    } catch { if ($null -eq $failureType) { $failureType=$_.Exception.GetType().Name; $failureMessage=$_.Exception.Message } }
    $rawExit=$null
    $processExited=$false
    if ($null -ne $owned -and $owned.HasExited) { $rawExit=$owned.ExitCode; $processExited=$true }
    $forced=$emergencyForced -or ($null -ne $result -and $result.Forced)
    $timeline=@($mainTimeline.ToArray())
    if ($null -ne $result) { $timeline += @($result.Timeline) }
    $report=[ordered]@{SchemaVersion=1;Provider='Procmon';SessionId=$sessionId;PreparedAtUtc=$preparedUtc;
        StartedAtUtc=$state.StartedAtUtc;ProcessId=$state.TargetId;ProcessStartedTicks=$state.StartTicks;ProcessStartedUtc=$state.StartedUtc;
        RecordingDeadlineUtc=$state.DeadlineUtc;RuntimeEndUtc=$state.RuntimeEndUtc;FinishedAtUtc=[DateTimeOffset]::UtcNow.ToString('o');
        StopReason=$(if($emergencyForced){'parent-emergency-handle-stop-incomplete'}elseif($null -ne $result){$result.Reason}else{'not-started'});
        StopInitiatedAtUtc=$(if($null -ne $result){$result.StopInitiatedAtUtc}else{$null});ProcessExited=$processExited;
        ExitCode=$rawExit;ExitCodeSemantics='uninterpreted';ExitCodeOneSemanticsUnconfirmed=($null -ne $rawExit -and $rawExit -eq 1);
        Forced=[bool]$forced;Incomplete=([bool]$forced -or -not $processExited -or $null -ne $failureType -or ($null -ne $result -and $null -ne $result.Failure));
        ReadyConfirmed=[bool]$state.ReadyConfirmed;ToolSha256=$toolHash;PmcSha256=$pmcHash;FixtureSha256=$fixtureHash;
        Control=$controlFacts;FinalFiles=$finalSnapshot;
        PmlBytes=$(if($null -ne $finalSnapshot){$finalSnapshot.PmlBytes}else{$null});
        PmlFiles=$(if($null -ne $finalSnapshot){$finalSnapshot.PmlFiles}else{@()});
        TotalSessionBytes=$(if($null -ne $finalSnapshot){$finalSnapshot.Bytes}else{$null});
        FreeBytesAfter=$(if($null -ne $finalSnapshot){$finalSnapshot.FreeBytes}else{$null});
        Guardian=$result;Timeline=@($timeline | Sort-Object Utc);
        FailureType=$failureType;FailureMessage=$failureMessage;PathsVerified=$false;ChatContentsRead=$false;SharedWithAi=$false;
        AnalysisRequiresUnforcedStop=$true;PathAnalysisStatus='not-performed';ThresholdBytes=512MB;DrainEmergencyThresholdBytes=768MB;MinimumFreeBytes=15GB;
        ThresholdIsSamplingGuard=$true;MaximumDrainSeconds=35}
    try { Write-Metadata 'collector-report.json' $report } finally {
        if ($null -ne $owned) { $owned.Dispose() }
        if ($null -ne $worker -and ($null -eq $invocation -or $guardianCompleted)) { $worker.Dispose() }
        if ($null -ne $runspace -and ($null -eq $invocation -or $guardianCompleted)) { $runspace.Dispose() }
        if ($null -eq $invocation -or $guardianCompleted) { $emergencySignal.Dispose() }
    }
}
if ($report.Incomplete -or -not $report.ReadyConfirmed) { exit 1 }
