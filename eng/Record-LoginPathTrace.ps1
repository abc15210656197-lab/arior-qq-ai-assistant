[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$SessionDirectory,
    [ValidateRange(10, 180)][int]$MaximumSeconds = 180
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$traceParent = 'D:\QQ-AI-Assistant\Temp\login-path-traces'
$sessionPath = [IO.Path]::GetFullPath($SessionDirectory).TrimEnd('\')
if ([IO.Path]::GetDirectoryName($sessionPath) -cne $traceParent -or
    [IO.Path]::GetFileName($sessionPath) -cnotmatch '^[a-f0-9]{32}$') {
    throw 'Invalid fixed diagnostic session directory.'
}
for ($directory = [IO.DirectoryInfo]::new($sessionPath); $null -ne $directory; $directory = $directory.Parent) {
    if (-not $directory.Exists -or ($directory.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
        throw 'Diagnostic path must exist without reparse points.'
    }
}
$drive = [IO.DriveInfo]::new('D:\')
if (-not $drive.IsReady -or $drive.DriveFormat -cne 'NTFS' -or $drive.AvailableFreeSpace -lt 15GB) {
    throw 'Diagnostic storage preflight failed.'
}
$instanceName = 'QQAI_' + [IO.Path]::GetFileName($sessionPath)
$wprPath = Join-Path ([Environment]::SystemDirectory) 'wpr.exe'
if (-not [IO.File]::Exists($wprPath)) { throw 'The Windows diagnostic executable is unavailable.' }
$etlPath = Join-Path $sessionPath 'file-operations.etl'
$stopFlag = Join-Path $sessionPath 'stop.request'
$reportPath = Join-Path $sessionPath 'trace-report.json'
$stoppingPath = Join-Path $sessionPath 'trace-stopping.json'
$profilePath = Join-Path $sessionPath 'QQAiLoginPaths.wprp'
if (-not [IO.File]::Exists($profilePath) -or
    ([IO.File]::GetAttributes($profilePath) -band [IO.FileAttributes]::ReparsePoint)) {
    throw 'The fixed minimal diagnostic profile is missing.'
}
$started = $false
$stopped = $false
$reason = 'maximum-duration'
$startedAt = $null
$stopInitiatedAt = $null
$actualUserSid = [Security.Principal.WindowsIdentity]::GetCurrent().User

function Set-OwnDiagnosticFileOwner([string]$Path) {
    if ([IO.Path]::GetDirectoryName($Path) -cne $sessionPath -or -not [IO.File]::Exists($Path) -or
        ([IO.File]::GetAttributes($Path) -band [IO.FileAttributes]::ReparsePoint)) { throw 'Invalid diagnostic file owner target.' }
    $acl = Get-Acl -LiteralPath $Path
    $acl.SetOwner($actualUserSid)
    Set-Acl -LiteralPath $Path -AclObject $acl
}

function Write-NewMetadata([string]$Path, [object]$Value) {
    if ([IO.Path]::GetDirectoryName($Path) -cne $sessionPath -or
        [IO.Path]::GetFileName($Path) -cnotin @('trace-ready.json','trace-stopping.json','trace-report.json')) {
        throw 'Invalid diagnostic metadata target.'
    }
    if ([IO.File]::Exists($Path)) { throw 'Diagnostic metadata already exists.' }
    # Publish only complete, flushed, user-owned JSON. Exists must never mean
    # an empty/half-written readiness receipt is visible to the launcher.
    $pendingPath = Join-Path $sessionPath ('metadata-' + [Guid]::NewGuid().ToString('N') + '.tmp')
    $bytes = [Text.Encoding]::UTF8.GetBytes(($Value | ConvertTo-Json -Depth 3))
    $pendingCreated = $false
    try {
        $stream = [IO.File]::Open($pendingPath, [IO.FileMode]::CreateNew, [IO.FileAccess]::Write, [IO.FileShare]::None)
        $pendingCreated = $true
        try { $stream.Write($bytes, 0, $bytes.Length); $stream.Flush($true) } finally { $stream.Dispose() }
        Set-OwnDiagnosticFileOwner $pendingPath
        [IO.File]::Move($pendingPath, $Path) # Same-directory atomic publication; no overwrite.
        $pendingCreated = $false
    } finally {
        if ($pendingCreated -and [IO.File]::Exists($pendingPath)) { [IO.File]::Delete($pendingPath) }
    }
}

try {
    # FileIO records system file-operation metadata, not file/chat contents.
    # Analysis must filter to this run's QQ/NapCat process tree. Never publish the raw trace.
    & $wprPath -start ($profilePath + '!QQAiLoginPaths') -filemode -recordtempto $sessionPath -instancename $instanceName *> $null
    if ($LASTEXITCODE -ne 0) { throw 'Trace start failed.' }
    $started = $true
    $startedAt = ([DateTimeOffset]::UtcNow).ToString('o')
    $readyPath = Join-Path $sessionPath 'trace-ready.json'
    Write-NewMetadata $readyPath @{Started=$true;StartedAtUtc=$startedAt;Instance=$instanceName}
    $timer = [Diagnostics.Stopwatch]::StartNew()
    while ($timer.Elapsed.TotalSeconds -lt $MaximumSeconds) {
        foreach ($traceFile in @(Get-ChildItem -LiteralPath $sessionPath -File | Where-Object { $_.Name.StartsWith('WPR_initiated_' + $instanceName + '_', [StringComparison]::Ordinal) -and $_.Extension -ceq '.etl' })) {
            Set-OwnDiagnosticFileOwner $traceFile.FullName
        }
        if ([IO.File]::Exists($stopFlag)) { $reason = 'requested-stop'; break }
        if ($drive.AvailableFreeSpace -lt 15GB) { $reason = 'storage-pressure'; break }
        $traceSize = (Get-ChildItem -LiteralPath $sessionPath -File -Recurse -ErrorAction Stop |
            Measure-Object -Property Length -Sum).Sum
        # Leave headroom for WPR's stop/merge output, which can exceed active ETL size.
        if ($null -ne $traceSize -and $traceSize -gt 128MB) { $reason = 'trace-size-limit'; break }
        Start-Sleep -Milliseconds 250
    }
    # Capture-stop initiation and merge completion are different moments.
    # Publish the stopping state first so a late launcher cannot mistake merging for recording.
    $stopInitiatedAt = ([DateTimeOffset]::UtcNow).ToString('o')
    Write-NewMetadata $stoppingPath @{StopInitiatedAtUtc=$stopInitiatedAt;Reason=$reason;Instance=$instanceName}
    & $wprPath -stop $etlPath -skipPdbGen -instancename $instanceName *> $null
    if ($LASTEXITCODE -ne 0) { throw 'Trace stop failed.' }
    $stopped = $true
    Set-OwnDiagnosticFileOwner $etlPath
    foreach ($traceFile in @(Get-ChildItem -LiteralPath $sessionPath -File | Where-Object { $_.Name.StartsWith('WPR_initiated_' + $instanceName + '_', [StringComparison]::Ordinal) -and $_.Extension -ceq '.etl' })) {
        Set-OwnDiagnosticFileOwner $traceFile.FullName
    }
    Write-NewMetadata $reportPath @{Started=$true;Stopped=$true;Reason=$reason;StartedAtUtc=$startedAt;StopInitiatedAtUtc=$stopInitiatedAt;StoppedAtUtc=([DateTimeOffset]::UtcNow).ToString('o');TraceFile='file-operations.etl';ContentsCaptured=$false;FilteredToTargetProcesses=$false}
} catch {
    if (-not [IO.File]::Exists($reportPath)) {
        Write-NewMetadata $reportPath @{Started=$started;Stopped=$stopped;Reason='diagnostic-failed';ExceptionType=$_.Exception.GetType().Name;StartedAtUtc=$startedAt;StopInitiatedAtUtc=$stopInitiatedAt;StoppedAtUtc=([DateTimeOffset]::UtcNow).ToString('o');ContentsCaptured=$false}
    }
    exit 1
} finally {
    if ($started -and -not $stopped) {
        # Only this unique session may be cancelled; unrelated recordings are untouched.
        & $wprPath -cancel -instancename $instanceName *> $null
    }
}
