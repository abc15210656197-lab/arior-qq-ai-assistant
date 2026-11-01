[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$TraceSessionDirectory,
    [switch]$AllowLocalLoginStatus,
    [switch]$StartApprovedTrace,
    [ValidateSet('Wpr','Procmon')][string]$TraceBackend = 'Wpr'
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
Import-Module (Join-Path $PSScriptRoot 'DDrivePolicy.psm1') -Force
$verification = & (Join-Path $PSScriptRoot 'Verify-DDrive.ps1') -MinimumFreeBytes 5GB -AsJson | ConvertFrom-Json
$root = 'D:\QQ-AI-Assistant'
$dependency = Join-Path $root 'ThirdParty\NapCat\4.18.38'
$bundle = Join-Path $dependency 'bundle'
$work = Join-Path $dependency 'runtime'
$qqExecutable = 'D:\Program Files\Tencent\QQNT\QQ.exe'
$qqVersionConfig = 'D:\Program Files\Tencent\QQNT\versions\config.json'
$traceParent = Join-Path $root 'Temp\login-path-traces'
$traceSession = [IO.Path]::GetFullPath($TraceSessionDirectory).TrimEnd('\')
if ([IO.Path]::GetDirectoryName($traceSession) -cne $traceParent -or
    [IO.Path]::GetFileName($traceSession) -cnotmatch '^[a-f0-9]{32}$') { throw 'Invalid diagnostic session.' }
Assert-DDrivePathChain -Root $root -Candidate $traceSession
$readyPath = Join-Path $traceSession 'trace-ready.json'
$stopFlag = Join-Path $traceSession 'stop.request'
$stoppingPath = Join-Path $traceSession 'trace-stopping.json'
$reportPath = Join-Path $traceSession 'trace-report.json'
$loginStopFlag = Join-Path $traceSession 'login-stop.request'
if ($TraceBackend -eq 'Procmon') {
    $callerIdentity=[Security.Principal.WindowsIdentity]::GetCurrent()
    if(([Security.Principal.WindowsPrincipal]::new($callerIdentity)).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
        throw 'Start QQ from the normal Windows user; only the approved recorder may be elevated.'
    }
    Import-Module (Join-Path $PSScriptRoot 'ProcmonReceiptPolicy.psm1') -Force
    Import-Module (Join-Path $PSScriptRoot 'OwnedLoginDiagnosticProcesses.psm1') -Force
    $readyPath = Join-Path $traceSession 'collector-ready.json'
    $stopFlag = Join-Path $traceSession 'collector-stop.request'
    $stoppingPath = Join-Path $traceSession 'collector-stopping.json'
    $reportPath = Join-Path $traceSession 'collector-report.json'
}
$script:acceptedCollectorReadyHash = $null
foreach ($pending in @((Join-Path $bundle 'config\napcat-update.json'), (Join-Path $work 'config\napcat-update.json'),
        (Join-Path $bundle 'config\.env'), (Join-Path $work 'config\.env'))) {
    if (Test-Path -LiteralPath $pending) { throw 'Unexpected update or environment configuration; launch refused.' }
}
if (@(Get-NetTCPConnection -State Listen -ErrorAction SilentlyContinue | Where-Object { $_.LocalPort -in 3000,3001,6099 }).Count) {
    throw 'A required local port is already in use.'
}
$manifest = Get-Content -LiteralPath (Join-Path $dependency 'artifact.json') -Raw | ConvertFrom-Json
if ($manifest.Version -cne '4.18.38' -or $manifest.ArchiveSha256 -ine '735f2e633247df3ffd6e8ee8b84d7039c315b2655f5807e5f0029f93d2c30016') {
    throw 'Invalid pinned dependency manifest.'
}
Assert-DDriveTreeHasNoReparse -Root $root -Tree $bundle
foreach ($expected in $manifest.Files) {
    $path = Join-Path $bundle $expected.Path
    Assert-DDrivePathChain -Root $root -Candidate $path
    if ((Get-Item -LiteralPath $path).Length -ne $expected.Bytes -or
        (Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash -ine $expected.Sha256) { throw 'Pinned dependency file verification failed.' }
}
if (@(Get-ChildItem -LiteralPath $bundle -File -Recurse -Force).Count -ne $manifest.Files.Count) { throw 'Unexpected dependency files.' }
$version = Get-Content -LiteralPath $qqVersionConfig -Raw | ConvertFrom-Json
if ($version.curVersion -cne '9.9.36-53644' -or -not (Test-Path -LiteralPath $qqExecutable)) { throw 'QQ version changed; revalidation required.' }
$webUi = Get-Content -LiteralPath (Join-Path $work 'config\webui.json') -Raw | ConvertFrom-Json
if ($webUi.autoLoginAccount) { throw 'Manual login must not select an automatic account.' }
if ($AllowLocalLoginStatus) {
    if ($webUi.disableWebUI -or $webUi.host -cne '127.0.0.1' -or $webUi.port -ne 6099 -or
        $webUi.token -cnotmatch '^[a-fA-F0-9]{64}$') { throw 'Local status diagnostic configuration invalid.' }
} elseif (-not $webUi.disableWebUI) { throw 'The panel must be disabled outside the explicit status diagnostic.' }
$logging = Get-Content -LiteralPath (Join-Path $work 'config\napcat.json') -Raw | ConvertFrom-Json
if ($logging.fileLog -or $logging.consoleLog -or $logging.autoTimeSync) { throw 'Diagnostic logging/time configuration invalid.' }
$temp = Join-Path $work 'tmp'
Assert-DDrivePathChain -Root $root -Candidate $temp
New-Item -ItemType Directory -Path $temp -Force | Out-Null
$start = [Diagnostics.ProcessStartInfo]::new((Join-Path $bundle 'NapCatWinBootMain.exe'))
$start.UseShellExecute = $false
$start.CreateNoWindow = $true
# Native QQ may create relative runtime files in its inherited working folder.
# Keep that mutable state separate from the pinned, immutable program bundle.
$start.WorkingDirectory = $work
$start.RedirectStandardOutput = $true
$start.RedirectStandardError = $true
$start.ArgumentList.Add($qqExecutable)
$start.ArgumentList.Add((Join-Path $bundle 'NapCatWinBootHook.dll'))
foreach ($name in @($start.Environment.Keys)) {
    # Isolate only this child. Never change the active Codex/proxy environment.
    # Load hooks and V8 coverage paths must not bypass the pinned dependency or D-drive policy.
    if ($name -imatch '^(NAPCAT_|NODE_|ELECTRON_)') { [void]$start.Environment.Remove($name) }
}
$start.Environment['NAPCAT_PATCH_PACKAGE'] = Join-Path $bundle 'qqnt.json'
$start.Environment['NAPCAT_LOAD_PATH'] = Join-Path $bundle 'loadNapCat.js'
$start.Environment['NAPCAT_INJECT_PATH'] = Join-Path $bundle 'NapCatWinBootHook.dll'
$start.Environment['NAPCAT_LAUNCHER_PATH'] = Join-Path $bundle 'NapCatWinBootMain.exe'
$start.Environment['NAPCAT_MAIN_PATH'] = Join-Path $bundle 'napcat.mjs'
$start.Environment['NAPCAT_WORKDIR'] = $work
$start.Environment['NAPCAT_DISABLE_MULTI_PROCESS'] = '1'
$start.Environment['NAPCAT_DISABLE_PIPE'] = '1'
$start.Environment['NAPCAT_DISABLE_BYPASS'] = '1'
$start.Environment['NAPCAT_DISABLE_TIME_SYNC'] = '1'
$start.Environment['TEMP'] = $temp
$start.Environment['TMP'] = $temp
function Assert-NoCompetingQQ {
    if (@(Get-Process -Name QQ,NapCatWinBootMain -ErrorAction SilentlyContinue).Count) {
        throw 'Desktop QQ or another NapCat login is already running; launch refused.'
    }
}
function Assert-TraceReady([switch]$Ongoing) {
    Assert-DDrivePathChain -Root $root -Candidate $readyPath
    if (-not [IO.File]::Exists($readyPath) -or (Get-Item -LiteralPath $readyPath).Length -gt 4096 -or
        [IO.File]::Exists($stopFlag) -or [IO.File]::Exists($stoppingPath) -or [IO.File]::Exists($reportPath)) {
        throw 'The approved diagnostic trace is not actively recording.'
    }
    if ($TraceBackend -eq 'Procmon') {
        Assert-DDriveManagedChildAcl -Root $root -Path $readyPath
        $guard = [IO.File]::Open($readyPath,[IO.FileMode]::Open,[IO.FileAccess]::Read,[IO.FileShare]::Read)
        try {
            $reader=[IO.StreamReader]::new($guard,[Text.Encoding]::UTF8,$true,1024,$true)
            try {$traceReady=$reader.ReadToEnd() | ConvertFrom-Json} finally {$reader.Dispose()}
            $facts=Get-ValidatedProcmonReadyFacts -Ready $traceReady -SessionId ([IO.Path]::GetFileName($traceSession)) -Now ([DateTimeOffset]::UtcNow) -Ongoing:$Ongoing
            if(-not $Ongoing -and ($facts.RecordingDeadlineUtc-[DateTimeOffset]::UtcNow).TotalSeconds -lt 30) {
                throw 'Too little approved recording time remains for a login test.'
            }
            $hash=(Get-FileHash -LiteralPath $readyPath -Algorithm SHA256).Hash
            if($null -eq $script:acceptedCollectorReadyHash){$script:acceptedCollectorReadyHash=$hash}
            elseif($script:acceptedCollectorReadyHash -cne $hash){throw 'Collector readiness changed during login.'}
            $collector=Get-Process -Id $facts.ProcessId -ErrorAction Stop
            try {
                if($collector.HasExited -or $collector.StartTime.ToUniversalTime().Ticks -ne $facts.ProcessStartedTicks) {
                    throw 'The approved collector process changed or exited.'
                }
            } finally {$collector.Dispose()}
        } finally {$guard.Dispose()}
        if($null -ne $traceHelper -and $traceHelper.HasExited){throw 'The approved collector helper exited.'}
        return
    }
    $traceReady = Get-Content -LiteralPath $readyPath -Raw | ConvertFrom-Json
    $age = ([DateTimeOffset]::UtcNow - [DateTimeOffset]$traceReady.StartedAtUtc).TotalSeconds
    $maximumAge = if ($StartApprovedTrace) { 10 } else { 165 }
    if ($traceReady.Started -ne $true -or $traceReady.Instance -cne ('QQAI_' + [IO.Path]::GetFileName($traceSession)) -or
        $age -lt 0 -or $age -gt $maximumAge) { throw 'The diagnostic trace readiness receipt is invalid or stale.' }
}
Assert-NoCompetingQQ
$traceHelper = $null
$process = $null
$ownedCatalog = $null
try {
if ($StartApprovedTrace) {
    # All expensive tree, ACL and pinned-file checks above precede the recording.
    # Only the already approved short diagnostic is elevated; user handles UAC manually.
    $helperName=if($TraceBackend -eq 'Procmon'){'Record-ProcmonLoginPathTrace.ps1'}else{'Record-LoginPathTrace.ps1'}
    $helperPath = Join-Path $traceSession $helperName
    $allowedFiles = if($TraceBackend -eq 'Procmon'){@($helperName,'capture.pmc','QQ.exe','capture-marker.txt')}else{@($helperName,'QQAiLoginPaths.wprp')}
    foreach ($item in @(Get-ChildItem -LiteralPath $traceSession -Force)) {
        if ($item.PSIsContainer -or $item.Name -cnotin $allowedFiles) { throw 'Approved trace requires a fresh session.' }
    }
    $expectedSources = if($TraceBackend -eq 'Procmon'){@{
        'Record-ProcmonLoginPathTrace.ps1'=(Join-Path $PSScriptRoot $helperName)
        'capture.pmc'='D:\QQ-AI-Assistant\Temp\procmon-setup\configuration\ProcmonConfiguration.pmc'
        'QQ.exe'=(Join-Path ([Environment]::SystemDirectory) 'cmd.exe')
        'capture-marker.txt'=(Join-Path $PSScriptRoot 'fixtures\procmon-capture-marker.txt')
    }}else{@{'Record-LoginPathTrace.ps1'=(Join-Path $PSScriptRoot $helperName);'QQAiLoginPaths.wprp'=(Join-Path $PSScriptRoot 'QQAiLoginPaths.wprp')}}
    foreach ($name in $allowedFiles) {
        $copyPath = Join-Path $traceSession $name
        Assert-DDrivePathChain -Root $root -Candidate $copyPath
        if (-not [IO.File]::Exists($copyPath) -or
            (Get-FileHash -LiteralPath $copyPath -Algorithm SHA256).Hash -cne
            (Get-FileHash -LiteralPath $expectedSources[$name] -Algorithm SHA256).Hash) {
            throw 'Approved diagnostic helper/profile verification failed.'
        }
    }
    $systemPowerShell = Join-Path ([Environment]::SystemDirectory) 'WindowsPowerShell\v1.0\powershell.exe'
    @{PreflightPassed=$true;AwaitingApprovedDiagnostic=$true;TraceBackend=$TraceBackend} | ConvertTo-Json -Compress
    $helperArguments = '-NoLogo -NoProfile -NonInteractive -File "' + $helperPath + '" -SessionDirectory "' + $traceSession + '"'
    if($TraceBackend -eq 'Wpr'){$helperArguments='-NoLogo -NoProfile -NonInteractive -ExecutionPolicy Bypass -File "' + $helperPath + '" -SessionDirectory "' + $traceSession + '" -MaximumSeconds 180'}
    $traceHelper = Start-Process -FilePath $systemPowerShell -Verb RunAs -WindowStyle Hidden -PassThru -ArgumentList $helperArguments
    $readyTimer = [Diagnostics.Stopwatch]::StartNew()
    # Window-service recovery may take over a minute. The receipt's immutable
    # +175s recording deadline and >=30s launch reserve remain authoritative.
    $readyBudget=if($TraceBackend -eq 'Procmon'){145}else{30}
    while (-not [IO.File]::Exists($readyPath) -and $readyTimer.Elapsed.TotalSeconds -lt $readyBudget) {
        if ($traceHelper.HasExited -or [IO.File]::Exists($reportPath)) { throw 'The approved diagnostic could not start.' }
        Start-Sleep -Milliseconds 100
    }
}
Assert-TraceReady
Assert-NoCompetingQQ
$process = [Diagnostics.Process]::Start($start)
$null=$process.Handle
if($TraceBackend -eq 'Procmon'){$ownedCatalog=New-OwnedLoginProcessCatalog -RootProcess $process}
$launchTime=[DateTimeOffset]::new($process.StartTime.ToUniversalTime())
# Raw output may contain login secrets. Consume it directly to a null stream;
# never write it to disk, a transcript, tool output, or a diagnostic exception.
$discardOutput = $process.StandardOutput.BaseStream.CopyToAsync([IO.Stream]::Null)
$discardError = $process.StandardError.BaseStream.CopyToAsync([IO.Stream]::Null)
$receiptPath = Join-Path $traceSession 'launch-receipt.json'
@{LauncherProcessId=$process.Id;StartedAtUtc=$launchTime;NapCatVersion='4.18.38';QQVersion=$version.curVersion;ManualLogin=$true;RawOutputDiscarded=$true;TraceSession=$traceSession;QQExecutable=$qqExecutable;TraceBackend=$TraceBackend} |
    ConvertTo-Json | Set-Content -LiteralPath $receiptPath -Encoding utf8NoBOM
@{Started=$true;LauncherProcessId=$process.Id;QRCodePath=(Join-Path $work 'cache\qrcode.png');RawOutputDiscarded=$true;MaximumLoginTestMinutes=$(if($TraceBackend -eq 'Procmon'){3}else{15});TraceBackend=$TraceBackend} | ConvertTo-Json -Compress
$timer = [Diagnostics.Stopwatch]::StartNew()
$announcedQr = $false
$stopReason='login-test-time-limit'
$treeTimer=[Diagnostics.Stopwatch]::StartNew()
    while (-not $process.HasExited -and $timer.Elapsed.TotalMinutes -lt 15) {
        if($TraceBackend -eq 'Procmon') {
            if([IO.File]::Exists($loginStopFlag)){$stopReason='requested-login-test-stop';break}
            try {Assert-TraceReady -Ongoing}
            catch {$stopReason='diagnostic-recording-ended';break}
            if($treeTimer.Elapsed.TotalSeconds -ge 1){Update-OwnedLoginProcessCatalog -Catalog $ownedCatalog | Out-Null;$treeTimer.Restart()}
        }
        $qrPath = Join-Path $work 'cache\qrcode.png'
        if (-not $announcedQr -and (Test-Path -LiteralPath $qrPath) -and
            (Get-Item -LiteralPath $qrPath).LastWriteTimeUtc -ge $launchTime.UtcDateTime) {
            '{"QRCodeReady":true}'
            $announcedQr = $true
        }
        Start-Sleep -Milliseconds 500
    }
    if (-not $process.HasExited) {
        # Kill only the launcher and descendants created by this diagnostic.
        # Never terminate normal QQ processes discovered by a name-wide scan.
        $process.Kill($true)
        $process.WaitForExit(5000) | Out-Null
        @{Stopped=$true;Reason=$stopReason} | ConvertTo-Json -Compress
    } else {
        @{Stopped=$true;Reason='launcher-exited';ExitCode=$process.ExitCode} | ConvertTo-Json -Compress
    }
} finally {
    # Collector stopping is independent of QQ cleanup: an access/exit error in
    # one must never skip the other's finally. Never name-wide kill normal QQ.
    try {
        if($TraceBackend -eq 'Procmon' -and $null -ne $ownedCatalog) {
            $cleanup=Stop-OwnedLoginProcessCatalog -Catalog $ownedCatalog
            $cleanup | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath (Join-Path $traceSession 'owned-tree-cleanup.json') -Encoding utf8NoBOM
            if(-not $cleanup.CleanupVerified){throw 'Owned login cleanup needs manual attention; no path acceptance is allowed.'}
        } elseif($null -ne $process -and -not $process.HasExited) {
            $process.Kill($true)
            $process.WaitForExit(5000) | Out-Null
        }
    } finally {
        try {if($null -ne $process){$process.Dispose()}}
        finally {
            try {
                if($null -ne $traceHelper -or ($TraceBackend -eq 'Procmon' -and $null -ne $process)) {
                    if(-not [IO.File]::Exists($stopFlag)){[IO.File]::WriteAllText($stopFlag,'')}
                }
            } finally {if($null -ne $traceHelper){$traceHelper.Dispose()}}
        }
    }
}
