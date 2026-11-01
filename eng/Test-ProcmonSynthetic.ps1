[CmdletBinding()]
param([Parameter(Mandatory)][string]$SessionDirectory, [switch]$UseVerifiedCandidate, [switch]$ObserveUiStop)

# A bounded diagnostic-only test. Never launches installed QQ/NapCat, reads
# chat data, changes the exported PMC, or writes a login/path approval marker.
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$runtimeRoot = 'D:\QQ-AI-Assistant'
$parent = 'D:\QQ-AI-Assistant\Temp\procmon-synthetic'
$session = [IO.Path]::GetFullPath($SessionDirectory).TrimEnd('\')
if ([IO.Path]::GetDirectoryName($session) -cne $parent -or
    [IO.Path]::GetFileName($session) -cnotmatch '^[a-f0-9]{32}$') { throw 'Invalid synthetic session.' }
for ($dir = [IO.DirectoryInfo]::new($session); $null -ne $dir; $dir = $dir.Parent) {
    if (-not $dir.Exists -or ($dir.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
        throw 'Synthetic directory must exist without reparse points.'
    }
}
$env:TEMP = $session
$env:TMP = $session
$identity = [Security.Principal.WindowsIdentity]::GetCurrent()
$userSid = $identity.User
$principal = [Security.Principal.WindowsPrincipal]::new($identity)
if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator) -or
    -not (Get-Acl -LiteralPath $runtimeRoot).GetOwner([Security.Principal.SecurityIdentifier]).Equals($userSid)) {
    throw 'The approved user must run this diagnostic elevated.'
}
$exe = 'D:\QQ-AI-Assistant\ThirdParty\ProcessMonitor\4.11\bundle\Procmon64.exe'
$pmc = Join-Path $session 'capture.pmc'
$cmd = Join-Path ([Environment]::SystemDirectory) 'cmd.exe'
$positiveExe = Join-Path $session 'QQ.exe'
$expectedProcmonHash = 'FC3AF5317C707E0555AD6E7590AD65CEB5C5085B053B41221944AC3CA3492D9C'
if ($UseVerifiedCandidate) {
    # One independently hashed official 4.12 candidate, not an arbitrary executable.
    $exe = 'D:\QQ-AI-Assistant\Temp\procmon-candidate\0ad17e805128460794b389ff87c27eaa\bundle\Procmon64.exe'
    $expectedProcmonHash = '28495E642B2A465474A4EDC58380EAF8B7EE580F3FBCB4141061DEADAFE9B885'
}
$expectedPmcHash = 'A8E488BB97D52E5DEC7C9E369AB9A1238CA31208D7D1FCB22044C458D6940E57'
$expectedCmdHash = '1A0F4E24602F8A8457BABE1C7E60997A9E7603E3F89287E0B82D636CD15F725E'
$drive = [IO.DriveInfo]::new('D:\')
$owned = $null
$guardian = $null
$guardianPrefix = $null
$runs = [Collections.Generic.List[object]]::new()
$status = 'not-started'
$failureType = $null
$failureMessage = $null
$startedUtc = [DateTimeOffset]::UtcNow.ToString('o')

function Assert-File([string]$Path, [string]$Hash) {
    $item = Get-Item -LiteralPath $Path -Force
    if ($item.PSIsContainer -or ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) -or
        (Get-FileHash -LiteralPath $Path -Algorithm SHA256).Hash -cne $Hash) { throw 'Pinned diagnostic file changed.' }
}
function Get-ProcmonInstances {
    @(Get-Process -Name Procmon,Procmon64,Procmon64a -ErrorAction SilentlyContinue)
}
function Assert-NoRealQq {
    if (@(Get-Process -Name QQ,NapCatWinBootMain -ErrorAction SilentlyContinue).Count) {
        throw 'QQ/NapCat appeared; synthetic test refused or contaminated.'
    }
}
function Get-SessionBytes {
    [long]$total = 0
    foreach ($file in @(Get-ChildItem -LiteralPath $session -File -Force)) {
        if ($file.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw 'Unexpected synthetic reparse file.' }
        $total += $file.Length
    }
    if (@(Get-ChildItem -LiteralPath $session -Directory -Force).Count) { throw 'Unexpected synthetic subdirectory.' }
    return $total
}
function Get-PmlFacts([string]$Prefix) {
    $files = @(Get-ChildItem -LiteralPath $session -File -Force |
        Where-Object { $_.Extension -ieq '.pml' -and $_.BaseName.StartsWith($Prefix, [StringComparison]::Ordinal) })
    [long]$total = 0
    foreach ($file in $files) { $total += $file.Length }
    [pscustomobject]@{Count=$files.Count; Bytes=$total; Files=@($files | ForEach-Object { $_.Name })}
}
function Start-Procmon([string]$Arguments) {
    if (@(Get-ProcmonInstances).Count) { throw 'A competing Process Monitor instance exists.' }
    $info = [Diagnostics.ProcessStartInfo]::new($exe, $Arguments)
    $info.UseShellExecute = $false
    $info.CreateNoWindow = $true
    $info.WorkingDirectory = $session
    $process = [Diagnostics.Process]::Start($info)
    $null = $process.Handle # Cache a handle: PID reuse must not redirect a later stop.
    $null = $process.StartTime
    return $process
}
function Stop-OwnedProcmon([Diagnostics.Process]$Process) {
    if ($Process.HasExited) { return }
    $instances = @(Get-ProcmonInstances)
    if ($instances.Count -eq 1 -and $instances[0].Id -eq $Process.Id -and
        $instances[0].StartTime.ToUniversalTime().Ticks -eq $Process.StartTime.ToUniversalTime().Ticks -and
        $instances[0].Path -ieq $exe) {
        $stopInfo = [Diagnostics.ProcessStartInfo]::new($exe, '/Terminate /Quiet')
        $stopInfo.UseShellExecute = $false
        $stopInfo.CreateNoWindow = $true
        $stopInfo.WorkingDirectory = $session
        $stopper = [Diagnostics.Process]::Start($stopInfo)
        try {
            if (-not $stopper.WaitForExit(3000)) {
                $stopper.Kill() # Only the exact helper handle started above.
                $stopper.WaitForExit(1000) | Out-Null
            }
        } finally { $stopper.Dispose() }
    }
    if (-not $Process.WaitForExit(3000)) {
        # Avoid global Terminate in the presence of any competing instance.
        # Killing this exact retained handle may leave an incomplete trace.
        $Process.Kill()
        if (-not $Process.WaitForExit(2000)) { throw 'Owned diagnostic did not stop.' }
        throw 'Emergency exact-process stop; trace cannot pass validation.'
    }
}
function Invoke-Marker([bool]$Positive, [switch]$AfterStopProbe) {
    Assert-NoRealQq
    $image = if ($Positive) { $positiveExe } else { $cmd }
    $marker = Join-Path $session $(if($AfterStopProbe){'late-marker.txt'}elseif ($Positive) { 'positive-marker.txt' } else { 'negative-marker.txt' })
    $info = [Diagnostics.ProcessStartInfo]::new($image)
    $info.UseShellExecute = $false
    $info.CreateNoWindow = $true
    $info.WorkingDirectory = $session
    $info.Arguments = '/d /q /c for /l %i in (1,1,200) do @type "' + $marker + '" >nul'
    $before = [DateTimeOffset]::UtcNow.ToString('o')
    $helper = [Diagnostics.Process]::Start($info)
    try {
        $null = $helper.Handle
        $helperStart = $helper.StartTime.ToUniversalTime().ToString('o')
        if (-not $helper.WaitForExit(2000)) { $helper.Kill(); throw 'Synthetic marker timed out.' }
        if ($helper.ExitCode -ne 0) { throw 'Synthetic marker failed.' }
        [pscustomobject]@{Positive=$Positive; ProcessId=$helper.Id; Image=$image; StartedUtc=$helperStart;
            RequestedUtc=$before; ExitCode=$helper.ExitCode; Marker=[IO.Path]::GetFileName($marker)}
    } finally { $helper.Dispose() }
}
function Set-SessionOwners {
    foreach ($file in @(Get-ChildItem -LiteralPath $session -File -Force)) {
        if ($file.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw 'Unexpected output link.' }
        $acl = Get-Acl -LiteralPath $file.FullName
        $access = $acl.GetSecurityDescriptorSddlForm([Security.AccessControl.AccessControlSections]::Access)
        $acl.SetOwner($userSid)
        Set-Acl -LiteralPath $file.FullName -AclObject $acl
        $after = Get-Acl -LiteralPath $file.FullName
        if (-not $after.GetOwner([Security.Principal.SecurityIdentifier]).Equals($userSid) -or
            $after.GetSecurityDescriptorSddlForm([Security.AccessControl.AccessControlSections]::Access) -cne $access) {
            throw 'Synthetic output owner readback failed.'
        }
    }
}
function Start-Guardian([Diagnostics.Process]$Process, [string]$Prefix, [bool]$ArmLowThreshold) {
    # A separate PowerShell worker remains live even if a marker/export blocks.
    Start-Job -ArgumentList @($Process.Id,$Process.StartTime.ToUniversalTime().Ticks,$exe,$session,$Prefix,$ArmLowThreshold) -ScriptBlock {
        param($TargetId,$StartTicks,$Image,$Directory,$Prefix,$CanArm)
        Set-StrictMode -Version Latest
        $ErrorActionPreference = 'Stop'
        $target = $null
        $stopper = $null
        $reason = 'guardian-failed'
        $triggered = $null
        $peak = 0L
        $polls = 0
        $threshold = 256MB
        $exitCode = $null
        $authenticated = $false
        $stopperExitCode = $null
        $stopperForced = $false
        try {
            $target = [Diagnostics.Process]::GetProcessById($TargetId)
            $null = $target.Handle
            if ($target.StartTime.ToUniversalTime().Ticks -ne $StartTicks -or $target.Path -ine $Image) {
                throw 'Guardian identity mismatch.'
            }
            $authenticated = $true
            [ordered]@{ProcessId=$TargetId; StartedTicks=$StartTicks; ReadyUtc=[DateTimeOffset]::UtcNow.ToString('o')} |
                ConvertTo-Json | Out-File -LiteralPath (Join-Path $Directory ($Prefix + '-guardian-ready.json')) -Encoding utf8 -NoClobber
            $volume = [IO.DriveInfo]::new('D:\')
            while (-not $target.HasExited) {
                $polls++
                $files = @(Get-ChildItem -LiteralPath $Directory -File -Force)
                [long]$bytes = 0
                foreach ($file in $files) { $bytes += $file.Length }
                $peak = [Math]::Max($peak,$bytes)
                if ($CanArm -and [IO.File]::Exists((Join-Path $Directory ($Prefix + '-arm-size.request')))) {
                    $threshold = 1
                }
                if ([IO.File]::Exists((Join-Path $Directory ($Prefix + '-stop.request')))) { $reason='parent-request' }
                elseif (@(Get-ChildItem -LiteralPath $Directory -Directory -Force).Count -or
                    @($files | Where-Object { $_.Attributes -band [IO.FileAttributes]::ReparsePoint }).Count) { $reason='invalid-output-layout' }
                elseif ($volume.AvailableFreeSpace -lt 15GB) { $reason='storage-pressure' }
                elseif ($bytes -gt $threshold) { $reason='session-size-threshold' }
                elseif (([DateTime]::UtcNow - $target.StartTime.ToUniversalTime()).TotalSeconds -gt 45) { $reason='duration-threshold' }
                else { Start-Sleep -Milliseconds 250; continue }
                $triggered = [DateTimeOffset]::UtcNow.ToString('o')
                $instances = @(Get-Process -Name Procmon,Procmon64,Procmon64a -ErrorAction SilentlyContinue)
                if ($instances.Count -eq 1 -and $instances[0].Id -eq $TargetId -and
                    $instances[0].StartTime.ToUniversalTime().Ticks -eq $StartTicks -and $instances[0].Path -ieq $Image) {
                    $stopInfo=[Diagnostics.ProcessStartInfo]::new($Image,'/Terminate /Quiet')
                    $stopInfo.UseShellExecute=$false; $stopInfo.CreateNoWindow=$true; $stopInfo.WorkingDirectory=$Directory
                    $stopper=[Diagnostics.Process]::Start($stopInfo)
                    $null=$stopper.Handle
                }
                # File capture/GUI closure can precede process exit by tens of
                # seconds. Continue enforcing storage limits while it drains.
                $drain=[Diagnostics.Stopwatch]::StartNew()
                $hardLimit=$false
                while (-not $target.HasExited -and $drain.Elapsed.TotalSeconds -lt 35) {
                    [long]$drainBytes=0
                    foreach($entry in @(Get-ChildItem -LiteralPath $Directory -Force)) {
                        if($entry.PSIsContainer -or ($entry.Attributes -band [IO.FileAttributes]::ReparsePoint)) { $hardLimit=$true; break }
                        $drainBytes+=$entry.Length
                    }
                    $peak=[Math]::Max($peak,$drainBytes)
                    if($hardLimit -or $drainBytes -gt 256MB -or $volume.AvailableFreeSpace -lt 15GB) { $hardLimit=$true; break }
                    Start-Sleep -Milliseconds 250
                }
                if (-not $target.HasExited) {
                    $target.Kill()
                    $target.WaitForExit(2000) | Out-Null
                    $reason='emergency-handle-stop-incomplete-trace'
                }
                if($null -ne $stopper) {
                    if(-not $stopper.WaitForExit(2000)) { $stopper.Kill(); $stopperForced=$true; $stopper.WaitForExit(1000) | Out-Null }
                    $stopperExitCode=$stopper.ExitCode
                }
                break
            }
            if ($null -eq $triggered) { $reason='process-exited' }
            $exitCode=$target.ExitCode
        } catch {
            $cause = $_.Exception
            while ($null -ne $cause.InnerException) { $cause=$cause.InnerException }
            if ($null -eq $target -and $cause -is [ArgumentException]) {
                $reason='process-unavailable-at-guardian-start'
            } else { $reason='guardian-failed' }
            if ($authenticated -and -not $target.HasExited) {
                $target.Kill()
                $target.WaitForExit(2000) | Out-Null
                $reason='guardian-failed-emergency-handle-stop'
            }
        }
        finally {
            if ($null -ne $stopper) { $stopper.Dispose() }
            if ($null -ne $target) { $target.Dispose() }
            [ordered]@{Reason=$reason; TriggeredUtc=$triggered; FinishedUtc=[DateTimeOffset]::UtcNow.ToString('o');
                Polls=$polls; PeakSessionBytes=$peak; ThresholdBytes=$threshold; ExitCode=$exitCode;
                StopperExitCode=$stopperExitCode; StopperForced=$stopperForced;
                SamplingThresholdNotHardCap=$true} | ConvertTo-Json |
                Out-File -LiteralPath (Join-Path $Directory ($Prefix + '-guardian.json')) -Encoding utf8 -NoClobber
        }
    }
}
function Complete-Guardian($Job, [string]$Prefix) {
    if ($null -eq (Wait-Job -Job $Job -Timeout 5) -or $Job.State -ne 'Completed') { throw 'Guardian did not complete.' }
    Receive-Job -Job $Job -ErrorAction Stop | Out-Null
    Remove-Job -Job $Job
    Get-Content -LiteralPath (Join-Path $session ($Prefix + '-guardian.json')) -Raw | ConvertFrom-Json
}

try {
    Assert-File $exe $expectedProcmonHash
    Assert-File $pmc $expectedPmcHash
    Assert-File $cmd $expectedCmdHash
    Assert-File $positiveExe $expectedCmdHash
    foreach ($signed in @($exe,$cmd,$positiveExe)) {
        $signature = Get-AuthenticodeSignature -LiteralPath $signed
        if ($signature.Status -ne 'Valid' -or $signature.SignerCertificate.Subject -notmatch 'O=Microsoft Corporation') {
            throw 'Microsoft diagnostic/helper signature invalid.'
        }
    }
    foreach ($marker in @('positive-marker.txt','negative-marker.txt','late-marker.txt')) {
        $markerPath = Join-Path $session $marker
        $item = Get-Item -LiteralPath $markerPath -Force
        if ($item.Length -gt 100 -or ($item.Attributes -band [IO.FileAttributes]::ReparsePoint)) { throw 'Invalid synthetic marker.' }
    }
    if (-not $drive.IsReady -or $drive.DriveFormat -cne 'NTFS' -or $drive.AvailableFreeSpace -lt 15GB) {
        throw 'Diagnostic storage preflight failed.'
    }
    if (Test-Path -LiteralPath (Join-Path $session 'synthetic-report.json')) { throw 'Session was already used.' }
    Assert-NoRealQq

    # Only the observed, capture-disabled setup window from this chat may close.
    $setup = @(Get-ProcmonInstances)
    if ($setup.Count -gt 1) { throw 'Setup instance count changed.' }
    if ($setup.Count -eq 1) {
      $null = $setup[0].Handle
      if ($setup[0].Id -ne 7808 -or
        $setup[0].StartTime.ToUniversalTime().Ticks -ne 639277061673549796 -or $setup[0].Path -ine $exe) {
        throw 'The owned setup instance changed; refusing to close any instance.'
      }
      $setupCim = Get-CimInstance Win32_Process -Filter 'ProcessId=7808'
      if ($setupCim.ExecutablePath -ine $exe -or $setupCim.CommandLine -notmatch '/NoConnect' -or
        $setupCim.CommandLine -notmatch [regex]::Escape('D:\QQ-AI-Assistant\Temp\procmon-setup\configuration\configuration-only.pml')) {
        throw 'Setup instance command line did not match.'
      }
      $owned = $setup[0]
      Stop-OwnedProcmon $owned
      $owned.Dispose(); $owned = $null
    }

    $modes=if($ObserveUiStop){@('ui-stop')}else{@('runtime','watchdog')}
    foreach ($mode in $modes) {
        Assert-NoRealQq
        Assert-File $pmc $expectedPmcHash
        if ((Get-SessionBytes) + 128MB -ge 256MB) { throw 'Insufficient allowance for initial PML preallocation.' }
        $pml = Join-Path $session ($mode + '.pml')
        if (Test-Path -LiteralPath $pml) { throw 'Output exists.' }
        $run = [ordered]@{Mode=$mode; StartedUtc=[DateTimeOffset]::UtcNow.ToString('o'); StopReason=$null;
            Helpers=@(); Polls=0; MaxSessionBytes=0L; ThresholdBytes=256MB; ThresholdIsHardCap=$false;
            RuntimeSeconds=$(if($mode -eq 'watchdog'){30}else{10}); CaptureWarmupSeconds=5;
            StopTriggeredUtc=$null; StoppedUtc=$null; ElapsedSeconds=$null; WindowObservations=@();
            FirstPmlCompactedUtc=$null; FirstPmlCompactedSeconds=$null; FileObservations=@();
            LateProbe=$null; LateRows=0; LateProbeAfterSeconds=$(if($mode -eq 'watchdog'){10}else{13});
            Pml=$null; Exported=$false; Operations=@(); ProcessNames=@(); PositiveRows=0; NegativeRows=0}
        $runs.Add($run)
        $timer = [Diagnostics.Stopwatch]::StartNew()
        $owned = Start-Procmon ('/LoadConfig "' + $pmc + '" /BackingFile "' + $pml + '" /Quiet /Runtime ' + $run.RuntimeSeconds)
        $guardianPrefix=$mode
        $guardian = Start-Guardian $owned $guardianPrefix ($mode -eq 'watchdog')
        $run.ProcessId = $owned.Id
        $run.ProcessStartedUtc = $owned.StartTime.ToUniversalTime().ToString('o')
        while (-not $owned.HasExited) {
            Assert-NoRealQq
            $owned.Refresh()
            $title=$owned.MainWindowTitle
            if ($run.WindowObservations.Count -lt 16 -and
                ($run.WindowObservations.Count -eq 0 -or $run.WindowObservations[-1].Title -cne $title)) {
                $run.WindowObservations += [pscustomobject]@{SeenUtc=[DateTimeOffset]::UtcNow.ToString('o');Title=$title}
            }
            $run.Polls++
            $bytes = Get-SessionBytes
            $run.MaxSessionBytes = [Math]::Max($run.MaxSessionBytes,$bytes)
            if ($guardian.State -eq 'Failed' -or $guardian.State -eq 'Stopped') { throw 'Guardian worker failed.' }
            $pmlNow=Get-PmlFacts $mode
            if($run.FileObservations.Count -lt 100 -and ($run.FileObservations.Count -eq 0 -or $run.FileObservations[-1].Bytes -ne $pmlNow.Bytes)) {
                $run.FileObservations += [pscustomobject]@{ObservedUtc=[DateTimeOffset]::UtcNow.ToString('o');Bytes=$pmlNow.Bytes}
            }
            if($null -eq $run.FirstPmlCompactedUtc -and $pmlNow.Bytes -gt 0 -and $pmlNow.Bytes -lt 128MB) {
                $run.FirstPmlCompactedUtc=[DateTimeOffset]::UtcNow.ToString('o')
                $run.FirstPmlCompactedSeconds=[Math]::Round($timer.Elapsed.TotalSeconds,3)
            }
            if ($timer.Elapsed.TotalSeconds -gt 85) { throw 'Guardian failed to finish within stop headroom.' }
            if ($timer.Elapsed.TotalSeconds -ge $run.CaptureWarmupSeconds -and $run.Helpers.Count -eq 0 -and
                [IO.File]::Exists((Join-Path $session ($mode + '-guardian-ready.json')))) {
                $run.Helpers = @((Invoke-Marker $true),(Invoke-Marker $false))
            }
            if ($mode -eq 'watchdog' -and $run.Helpers.Count -eq 2) {
                $armPath=Join-Path $session ($mode + '-arm-size.request')
                if (-not [IO.File]::Exists($armPath)) { [IO.File]::WriteAllText($armPath,'synthetic-only') }
            }
            if($null -eq $run.LateProbe -and $run.Helpers.Count -eq 2 -and $timer.Elapsed.TotalSeconds -ge $run.LateProbeAfterSeconds) {
                $run.LateProbe=Invoke-Marker $true -AfterStopProbe
            }
            Start-Sleep -Milliseconds 500
        }
        $run.StopReason = 'observed-process-exit'
        $run.StoppedUtc = [DateTimeOffset]::UtcNow.ToString('o')
        $run.ProcessExitedUtc = $owned.ExitTime.ToUniversalTime().ToString('o')
        $run.ElapsedSeconds = [Math]::Round($timer.Elapsed.TotalSeconds,3)
        $run.ExitCode = $owned.ExitCode
        $run.ExitCodeSemanticsUnconfirmed=($run.ExitCode -eq 1)
        $owned.Dispose(); $owned = $null
        if($null -eq $run.LateProbe) {
            $remaining=$run.LateProbeAfterSeconds-$timer.Elapsed.TotalSeconds
            if($remaining -gt 0){Start-Sleep -Milliseconds ([int]($remaining*1000))}
            $run.LateProbe=Invoke-Marker $true -AfterStopProbe
        }
        $run.Guardian = Complete-Guardian $guardian $mode
        $guardian = $null; $guardianPrefix=$null
        $run.StopTriggeredUtc = $run.Guardian.TriggeredUtc
        if ($mode -eq 'ui-stop' -and [IO.File]::Exists((Join-Path $session 'ui-stop-requested.flag'))) { $run.StopReason='ui-stop-requested-observed-exit' }
        if ($mode -eq 'watchdog') { $run.ThresholdBytes=$run.Guardian.ThresholdBytes }
        Assert-NoRealQq
        $run.Pml = Get-PmlFacts $mode
        if ($run.Pml.Count -ne 1 -or $run.Pml.Bytes -le 0) { throw 'Expected one bounded synthetic PML.' }
        $stableBytes = Get-SessionBytes
        Start-Sleep -Milliseconds 1000
        if ((Get-SessionBytes) -ne $stableBytes) { throw 'Synthetic output continued growing after stop.' }
        if ($run.Helpers.Count -ne 2 -or ($mode -eq 'runtime' -and
            ($run.StopReason -cne 'observed-process-exit' -or $run.ExitCode -notin @(0,1) -or $run.Guardian.Reason -cne 'process-exited' -or
                $null -eq $run.FirstPmlCompactedSeconds -or $run.FirstPmlCompactedSeconds -lt 9 -or $run.FirstPmlCompactedSeconds -gt 18 -or
                $run.ElapsedSeconds -gt 45)) -or
            ($mode -eq 'watchdog' -and ($run.Guardian.Reason -cne 'session-size-threshold' -or $run.ThresholdBytes -ne 1 -or $run.ExitCode -notin @(0,1))) -or
            ($mode -eq 'ui-stop' -and ($run.ExitCode -ne 0 -or $run.Guardian.Reason -cne 'process-exited' -or
                -not [IO.File]::Exists((Join-Path $session 'ui-stop-requested.flag'))))) {
            throw 'Synthetic stop behavior did not match.'
        }

        # Export the original synthetic PML with display filters cleared; no
        # SaveApplyFilter and no collection config. Not for real QQ traces.
        $csv = Join-Path $session ($mode + '-all.csv')
        $owned = Start-Procmon ('/OpenLog "' + $pml + '" /SaveAs "' + $csv + '" /NoFilter /NoConnect /Quiet /Minimized')
        $guardianPrefix=$mode + '-export'
        $guardian = Start-Guardian $owned $guardianPrefix $false
        $exportTimer = [Diagnostics.Stopwatch]::StartNew()
        while (-not $owned.HasExited) {
            Assert-NoRealQq
            if ($exportTimer.Elapsed.TotalSeconds -gt 28 -or (Get-SessionBytes) -gt 256MB -or
                $drive.AvailableFreeSpace -lt 15GB) { throw 'Synthetic export limit reached.' }
            Start-Sleep -Milliseconds 250
        }
        $exportExit = $owned.ExitCode
        $owned.Dispose(); $owned = $null
        $run.ExportGuardian = Complete-Guardian $guardian ($mode + '-export')
        $guardian = $null; $guardianPrefix=$null
        if ($exportExit -ne 0 -or $run.ExportGuardian.Reason -cnotin @('process-exited','process-unavailable-at-guardian-start')) {
            throw 'Synthetic export did not exit normally.'
        }
        if (-not [IO.File]::Exists($csv) -or (Get-Item -LiteralPath $csv).Length -gt 32MB) { throw 'Synthetic CSV unavailable/oversized.' }
        $rows = @(Import-Csv -LiteralPath $csv)
        if ($rows.Count -eq 0 -or $rows.Count -gt 100000) { throw 'Unexpected synthetic event count.' }
        $positivePid = $run.Helpers[0].ProcessId
        $run.ProcessNames = @($rows | ForEach-Object { $_.'Process Name' } | Sort-Object -Unique)
        $run.Operations = @($rows | ForEach-Object { $_.Operation } | Sort-Object -Unique)
        $run.PositiveRows = @($rows | Where-Object { $_.Path -ieq (Join-Path $session 'positive-marker.txt') -and
            $_.'Process Name' -ieq 'QQ.exe' -and $_.PID -eq $positivePid -and $_.Operation -ceq 'ReadFile' -and $_.Result -ceq 'SUCCESS' }).Count
        $run.NegativeRows = @($rows | Where-Object { $_.Path -ieq (Join-Path $session 'negative-marker.txt') }).Count
        $run.LateRows = @($rows | Where-Object { $_.Path -ieq (Join-Path $session 'late-marker.txt') }).Count
        if ($run.PositiveRows -ne 200 -or $run.NegativeRows -ne 0 -or $run.LateRows -ne 0 -or
            @($rows | Where-Object { $_.'Process Name' -ine 'QQ.exe' -or $_.PID -ne $positivePid }).Count) {
            throw 'Raw retained event comparison failed or trace contaminated.'
        }
        $run.Exported = $true
    }
    Assert-File $pmc $expectedPmcHash
    $status = if($ObserveUiStop){'ui-stop-only-complete-needs-operation-review'}else{'synthetic-comparison-complete-needs-operation-review'}
} catch {
    $status = 'failed'
    $failureType = $_.Exception.GetType().Name
    $failureMessage = $_.Exception.Message
} finally {
    if ($null -ne $guardian -and $guardian.State -eq 'Running') {
        [IO.File]::WriteAllText((Join-Path $session ($guardianPrefix + '-stop.request')),'synthetic-parent-error')
        Wait-Job -Job $guardian -Timeout 40 | Out-Null
        if ($guardian.State -eq 'Running') { Stop-Job -Job $guardian }
    }
    if ($null -ne $owned) {
        try {
            if($null -ne $guardian -and -not $owned.HasExited) {
                $owned.Kill(); $owned.WaitForExit(2000) | Out-Null
                $status='failed-emergency-handle-stop-incomplete-trace'
            } else { Stop-OwnedProcmon $owned }
        } catch { $status = 'failed-stop-needs-attention' }
        $owned.Dispose()
    }
    if ($null -ne $guardian) {
        Wait-Job -Job $guardian -Timeout 5 | Out-Null
        Receive-Job -Job $guardian -ErrorAction SilentlyContinue | Out-Null
        Remove-Job -Job $guardian -Force -ErrorAction SilentlyContinue
    }
    $report = [ordered]@{Synthetic=$true; Status=$status; StartedUtc=$startedUtc; FinishedUtc=[DateTimeOffset]::UtcNow.ToString('o');
        ProcmonSha256=$expectedProcmonHash; VerifiedCandidate=[bool]$UseVerifiedCandidate; UiStopObservationOnly=[bool]$ObserveUiStop;
        PmcSha256=$expectedPmcHash; HelperSha256=$expectedCmdHash; Runs=@($runs.ToArray());
        FailureType=$failureType; FailureMessage=$failureMessage; FreeBytesAfter=$drive.AvailableFreeSpace;
        TotalSessionBytes=(Get-SessionBytes); RealLoginTested=$false; RealPathsVerified=$false; ChatContentsRead=$false}
    $report | ConvertTo-Json -Depth 8 | Out-File -LiteralPath (Join-Path $session 'synthetic-report.json') -Encoding utf8 -NoClobber
    Set-SessionOwners
}
if ($status -cnotin @('synthetic-comparison-complete-needs-operation-review','ui-stop-only-complete-needs-operation-review')) { exit 1 }
