[CmdletBinding()]
param()

# Opens one already-recorded synthetic log only. Never connects to capture,
# launches QQ, uses global /Terminate, or writes a real-path approval marker.
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$runtimeRoot = 'D:\QQ-AI-Assistant'
$parent = 'D:\QQ-AI-Assistant\Temp\procmon-synthetic'
$inputPml = Join-Path $parent 'dc2b86515a1e47b4bfc45e78945eeb22\runtime.pml'
$inputHash = '45CA77B1181BFC2A0B1424BC18BC66C459B9380BC60552CFF0528C8E3A4E6567'
$exe = 'D:\QQ-AI-Assistant\ThirdParty\ProcessMonitor\4.11\bundle\Procmon64.exe'
$exeHash = 'FC3AF5317C707E0555AD6E7590AD65CEB5C5085B053B41221944AC3CA3492D9C'
$userSid = [Security.Principal.WindowsIdentity]::GetCurrent().User
$session = $null
$owned = $null
$watchdog = $null
$pending = $null
$inputGuard = $null
$workingPml = $null
$originalUnchanged = $null
$workingHashAfter = $null
$status = 'not-started'
$failure = $null
$processId = $null
$processStartUtc = $null
$exitCode = $null
$stopReason = $null
$watchdogResult = @()
$windowObservations = [Collections.Generic.List[object]]::new()
$startedUtc = [DateTimeOffset]::UtcNow.ToString('o')

function Assert-Ancestors([string]$Directory) {
    for ($dir = [IO.DirectoryInfo]::new($Directory); $null -ne $dir; $dir = $dir.Parent) {
        if (-not $dir.Exists -or ($dir.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
            throw 'Diagnostic ancestor verification failed.'
        }
    }
}
function Assert-NoCompetitors {
    if (@(Get-Process -Name QQ,NapCatWinBootMain,Procmon,Procmon64,Procmon64a -ErrorAction SilentlyContinue).Count) {
        throw 'QQ/NapCat or another Process Monitor instance exists.'
    }
}
function Get-OutputBytes {
    [long]$total = 0
    foreach ($item in @(Get-ChildItem -LiteralPath $session -Force)) {
        if ($item.PSIsContainer -or ($item.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
            throw 'Unexpected diagnostic output entry.'
        }
        $total += $item.Length
    }
    return $total
}
function Set-OutputOwner([string]$Path) {
    $acl = Get-Acl -LiteralPath $Path
    $access = $acl.GetSecurityDescriptorSddlForm([Security.AccessControl.AccessControlSections]::Access)
    $acl.SetOwner($userSid)
    Set-Acl -LiteralPath $Path -AclObject $acl
    $after = Get-Acl -LiteralPath $Path
    if (-not $after.GetOwner([Security.Principal.SecurityIdentifier]).Equals($userSid) -or
        $after.GetSecurityDescriptorSddlForm([Security.AccessControl.AccessControlSections]::Access) -cne $access) {
        throw 'Diagnostic output owner/access verification failed.'
    }
}

try {
    Assert-Ancestors $parent
    Assert-Ancestors ([IO.Path]::GetDirectoryName($inputPml))
    Assert-Ancestors ([IO.Path]::GetDirectoryName($exe))
    if (-not (Get-Acl -LiteralPath $runtimeRoot).GetOwner([Security.Principal.SecurityIdentifier]).Equals($userSid)) {
        throw 'Only the runtime owner may run this diagnostic.'
    }
    foreach ($pin in @(@($exe,$exeHash),@($inputPml,$inputHash))) {
        $item = Get-Item -LiteralPath $pin[0] -Force
        if ($item.PSIsContainer -or ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) -or
            (Get-FileHash -LiteralPath $pin[0] -Algorithm SHA256).Hash -cne $pin[1]) {
            throw 'Pinned diagnostic input changed.'
        }
    }
    $signature = Get-AuthenticodeSignature -LiteralPath $exe
    if ($signature.Status -ne 'Valid' -or $signature.SignerCertificate.Subject -notmatch 'O=Microsoft Corporation') {
        throw 'Microsoft diagnostic signature invalid.'
    }
    $drive = [IO.DriveInfo]::new('D:\')
    if (-not $drive.IsReady -or $drive.DriveFormat -cne 'NTFS' -or $drive.AvailableFreeSpace -lt 15GB) {
        throw 'Diagnostic storage preflight failed.'
    }
    Assert-NoCompetitors
    $candidate = Join-Path $parent ([Guid]::NewGuid().ToString('N'))
    $null = New-Item -ItemType Directory -Path $candidate
    $session = $candidate
    Assert-Ancestors $session
    Set-OutputOwner $session
    $env:TEMP = $session
    $env:TMP = $session
    $csv = Join-Path $session 'runtime-all.csv'
    $inputGuard = [IO.File]::Open($inputPml, [IO.FileMode]::Open, [IO.FileAccess]::Read, [IO.FileShare]::Read)
    if ((Get-FileHash -LiteralPath $inputPml -Algorithm SHA256).Hash -cne $inputHash) {
        throw 'Synthetic input changed before opening.'
    }
    # Preserve the original evidence, but allow Procmon to open/index its own
    # verified working copy without our read-only guard restricting that copy.
    $workingPml = Join-Path $session 'runtime-input.pml'
    Copy-Item -LiteralPath $inputPml -Destination $workingPml
    if ((Get-FileHash -LiteralPath $workingPml -Algorithm SHA256).Hash -cne $inputHash) {
        throw 'Synthetic working copy hash did not agree.'
    }
    Assert-NoCompetitors
    $info = [Diagnostics.ProcessStartInfo]::new($exe,
        ('/OpenLog "' + $workingPml + '" /NoConnect /NoFilter /SaveAs "' + $csv + '" /Quiet'))
    $info.UseShellExecute = $false
    $info.WorkingDirectory = $session
    $owned = [Diagnostics.Process]::Start($info)
    $null = $owned.Handle
    $processId = $owned.Id
    $processStartUtc = $owned.StartTime.ToUniversalTime().ToString('o')
    Write-Output ('Synthetic export window PID ' + $processId + '; output: ' + $session)
    $watchdog = [PowerShell]::Create()
    $null = $watchdog.AddScript({
        param([Diagnostics.Process]$Process)
        try {
            if (-not $Process.WaitForExit(20000)) {
                $Process.Kill() # The same object retains the exact child handle.
                $null = $Process.WaitForExit(2000)
                'twenty-second-exact-handle-stop'
            } else { 'exited-before-watchdog' }
        } catch { 'watchdog-failed-needs-attention' }
    }).AddArgument($owned)
    $pending = $watchdog.BeginInvoke()
    $timer = [Diagnostics.Stopwatch]::StartNew()
    while (-not $owned.HasExited) {
        $owned.Refresh()
        $title = $owned.MainWindowTitle
        if ($title -and $windowObservations.Count -lt 8 -and
            ($windowObservations.Count -eq 0 -or $windowObservations[$windowObservations.Count - 1].Title -cne $title)) {
            $windowObservations.Add([pscustomobject]@{ SeenUtc=[DateTimeOffset]::UtcNow.ToString('o'); Title=$title })
        }
        if ($timer.Elapsed.TotalSeconds -ge 30 -or (Get-OutputBytes) -gt 128MB -or $drive.AvailableFreeSpace -lt 15GB) {
            $stopReason = 'parent-limit-exact-handle-stop'
            $owned.Kill()
            break
        }
        if (@(Get-Process -Name QQ,NapCatWinBootMain -ErrorAction SilentlyContinue).Count) {
            $stopReason = 'qq-appeared-exact-handle-stop'
            $owned.Kill()
            break
        }
        Start-Sleep -Milliseconds 200
    }
    if (-not $owned.WaitForExit(2000)) { throw 'Exact diagnostic child did not stop.' }
    $exitCode = $owned.ExitCode
    $status = if ($exitCode -eq 0 -and [IO.File]::Exists($csv)) {
        'export-exited-zero-file-present-needs-review'
    } else { 'export-not-complete-needs-review' }
} catch {
    $status = 'failed-needs-review'
    $failure = $_.Exception.GetType().Name + ': ' + $_.Exception.Message
} finally {
    if ($null -ne $owned -and -not $owned.HasExited) {
        try { $owned.Kill(); $null = $owned.WaitForExit(2000) }
        catch { $status = 'exact-stop-failed-needs-attention' }
    }
    if ($null -ne $watchdog) {
        if ($null -ne $pending -and $pending.AsyncWaitHandle.WaitOne(3000)) {
            $watchdogResult = @($watchdog.EndInvoke($pending))
        } else { $watchdog.Stop(); $status = 'watchdog-join-failed-needs-review' }
        $watchdog.Dispose()
    }
    if ($null -ne $owned) { $owned.Dispose() }
    try {
        $originalUnchanged = (Get-FileHash -LiteralPath $inputPml -Algorithm SHA256).Hash -ceq $inputHash
        if ($null -ne $workingPml -and [IO.File]::Exists($workingPml)) {
            $workingHashAfter = (Get-FileHash -LiteralPath $workingPml -Algorithm SHA256).Hash
        }
    } catch {
        $status = 'evidence-hash-readback-failed-needs-review'
        $failure = $_.Exception.GetType().Name + ': ' + $_.Exception.Message
    }
    if ($null -ne $inputGuard) { $inputGuard.Dispose() }
    if ($null -ne $session) {
        $report = [ordered]@{ Synthetic=$true; Status=$status; StartedUtc=$startedUtc;
            FinishedUtc=[DateTimeOffset]::UtcNow.ToString('o'); ProcessId=$processId; ProcessStartUtc=$processStartUtc;
            ExitCode=$exitCode; StopReason=$stopReason; WatchdogResult=$watchdogResult;
            WindowObservations=@($windowObservations.ToArray()); Failure=$failure; SessionDirectory=$session;
            InputSha256=$inputHash; OriginalUnchanged=$originalUnchanged; WorkingCopyHashAfter=$workingHashAfter;
            WorkingCopyUnchanged=($null -ne $workingHashAfter -and $workingHashAfter -ceq $inputHash);
            OutputBytes=(Get-OutputBytes); CaptureRequested=$false; RealLoginTested=$false; RealPathsVerified=$false }
        $reportPath = Join-Path $session 'inspection-report.json'
        $report | ConvertTo-Json -Depth 5 | Out-File -LiteralPath $reportPath -Encoding utf8 -NoClobber
        foreach ($file in @(Get-ChildItem -LiteralPath $session -File -Force)) { Set-OutputOwner $file.FullName }
        Write-Output ('Synthetic export diagnostic: ' + $status + '; report: ' + $reportPath)
    }
}
if ($status -cne 'export-exited-zero-file-present-needs-review') { exit 1 }
