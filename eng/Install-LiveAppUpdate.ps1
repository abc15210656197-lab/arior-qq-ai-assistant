[CmdletBinding()]
param()

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
Import-Module (Join-Path $PSScriptRoot 'DDrivePolicy.psm1') -Force

$runtimeRoot = 'D:\QQ-AI-Assistant'
$liveRoot = Join-Path $runtimeRoot 'App\current'
$buildRoot = Join-Path $runtimeRoot 'Build\bin\QqAiAssistant.App\Release\net10.0-windows10.0.19041.0'
$backupRoot = Join-Path $runtimeRoot 'App\LiveBackups'
$markerName = '.qq-ai-live.json'
$markerPath = Join-Path $liveRoot $markerName

function New-OverlayPayloadMap {
    param([Parameter(Mandatory)][AllowEmptyCollection()][object[]]$Entries)
    $map = [Collections.Generic.Dictionary[string, object]]::new([StringComparer]::OrdinalIgnoreCase)
    if ($Entries.Count -lt 1 -or $Entries.Count -gt 512) { throw 'Unexpected payload file count.' }
    foreach ($entry in $Entries) {
        foreach ($field in @('Path', 'Length', 'Sha256')) {
            if ($null -eq $entry -or $null -eq $entry.PSObject.Properties[$field]) { throw 'Payload metadata is incomplete.' }
        }
        $path = [string]$entry.Path
        if ([string]::IsNullOrWhiteSpace($path) -or [IO.Path]::IsPathRooted($path) -or
            $path.Contains('/') -or $path.Contains(':') -or $path.IndexOfAny([IO.Path]::GetInvalidPathChars()) -ge 0) {
            throw 'Payload contains an invalid relative path.'
        }
        foreach ($part in $path.Split('\')) {
            if ([string]::IsNullOrWhiteSpace($part) -or $part -in @('.', '..') -or
                $part.EndsWith('.') -or $part.EndsWith(' ') -or
                $part.IndexOfAny([IO.Path]::GetInvalidFileNameChars()) -ge 0 -or $part -ieq 'Fixtures') {
                throw 'Payload contains an unsafe path segment.'
            }
        }
        if ($null -eq $entry.Length -or [long]$entry.Length -lt 0 -or [string]$entry.Sha256 -notmatch '^[0-9a-fA-F]{64}$' -or
            -not $map.TryAdd($path, $entry)) { throw 'Payload contains invalid metadata or a duplicate path.' }
    }
    return ,$map
}

function Get-OverlayChanges {
    param([Parameter(Mandatory)][object[]]$CurrentEntries, [Parameter(Mandatory)][object[]]$BuildEntries)
    $current = New-OverlayPayloadMap -Entries $CurrentEntries
    $build = New-OverlayPayloadMap -Entries $BuildEntries
    if ($current.Count -ne $build.Count) { throw 'Release payload set differs; app-only update refused.' }
    foreach ($required in @('QqAiAssistant.App.exe', 'QqAiAssistant.App.dll', 'QqAiAssistant.App.pdb')) {
        if (-not $current.ContainsKey($required)) { throw "Required live payload is missing: $required" }
    }
    foreach ($path in $current.Keys) {
        if (-not $build.ContainsKey($path)) { throw "Release payload set differs: $path" }
        # The installed apphost is generated with the pinned private D runtime.
        if ($path -ieq 'QqAiAssistant.App.exe') { continue }
        if ([long]$current[$path].Length -ne [long]$build[$path].Length -or
            [string]$current[$path].Sha256 -ine [string]$build[$path].Sha256) {
            if ($path -notin @('QqAiAssistant.App.dll', 'QqAiAssistant.App.pdb')) {
                throw "Non-App payload differs; app-only update refused: $path"
            }
            $path
        }
    }
}

function Invoke-OverlayCommit {
    param(
        [Parameter(Mandatory)][string[]]$Changes,
        [Parameter(Mandatory)][scriptblock]$ReplaceFile,
        [Parameter(Mandatory)][scriptblock]$RestoreFile,
        [Parameter(Mandatory)][scriptblock]$CommitManifest,
        [Parameter(Mandatory)][scriptblock]$RestoreManifest,
        [Parameter(Mandatory)][scriptblock]$VerifyInstalled,
        [Parameter(Mandatory)][scriptblock]$VerifyRestored)
    $replaced = [Collections.Generic.List[string]]::new()
    $manifestAttempted = $false
    try {
        foreach ($path in $Changes) {
            # An atomic replacement may have succeeded even if its caller then throws.
            $replaced.Add($path)
            & $ReplaceFile $path
        }
        $manifestAttempted = $true
        & $CommitManifest
        & $VerifyInstalled
    }
    catch {
        $failure = $_.Exception.Message
        $rollbackErrors = [Collections.Generic.List[string]]::new()
        for ($index = $replaced.Count - 1; $index -ge 0; $index--) {
            try { & $RestoreFile $replaced[$index] }
            catch { $rollbackErrors.Add("$($replaced[$index]): $($_.Exception.Message)") }
        }
        if ($manifestAttempted) {
            try { & $RestoreManifest }
            catch { $rollbackErrors.Add("manifest: $($_.Exception.Message)") }
        }
        try { & $VerifyRestored }
        catch { $rollbackErrors.Add("rollback readback: $($_.Exception.Message)") }
        if ($rollbackErrors.Count -gt 0) {
            throw "App-only update failed: $failure. Recovery requires attention: $($rollbackErrors -join '; ')"
        }
        throw "App-only update failed; previous files and manifest verified restored: $failure"
    }
}

function Assert-OverlayPath {
    param([Parameter(Mandatory)][string]$Path)
    Assert-DDrivePathChain -Root $runtimeRoot -Candidate $Path
    if (Test-Path -LiteralPath $Path) { Assert-DDriveManagedChildAcl -Root $runtimeRoot -Path $Path }
}

function Get-OverlayInventory {
    param([Parameter(Mandatory)][string]$Directory)
    Assert-OverlayPath $Directory
    Assert-DDriveTreeHasNoReparse -Root $runtimeRoot -Tree $Directory
    foreach ($item in @(Get-ChildItem -LiteralPath $Directory -Recurse -Force)) {
        Assert-OverlayPath $item.FullName
        if ($item.PSIsContainer) {
            if ($item.Name -ieq 'Fixtures') { throw 'Fixtures directories are not allowed in a live payload.' }
            continue
        }
        if ($item.FullName -ieq (Join-Path $Directory $markerName)) { continue }
        [pscustomobject]@{
            Path = [IO.Path]::GetRelativePath($Directory, $item.FullName)
            Length = $item.Length
            Sha256 = (Get-FileHash -LiteralPath $item.FullName -Algorithm SHA256).Hash
        }
    }
}

function Assert-OverlayInventory {
    param([string]$Directory, [object[]]$Expected)
    $expectedMap = New-OverlayPayloadMap $Expected
    $actualMap = New-OverlayPayloadMap @(Get-OverlayInventory $Directory)
    if ($expectedMap.Count -ne $actualMap.Count) { throw "Payload count changed: $Directory" }
    foreach ($path in $expectedMap.Keys) {
        if (-not $actualMap.ContainsKey($path) -or
            [long]$expectedMap[$path].Length -ne [long]$actualMap[$path].Length -or
            [string]$expectedMap[$path].Sha256 -ine [string]$actualMap[$path].Sha256) {
            throw "Payload hash readback failed: $path"
        }
    }
}

function Assert-OverlayClientStopped {
    $clients = @([Diagnostics.Process]::GetProcessesByName('QqAiAssistant.App'))
    try { if ($clients.Count -gt 0) { throw 'Close the QQ AI Assistant client normally before updating. No process was stopped.' } }
    finally { foreach ($client in $clients) { $client.Dispose() } }
}

function Assert-OverlayWritable {
    param([string]$Path)
    Assert-OverlayPath $Path
    # A mapped/loaded image or an incompatible open handle must fail this writer probe.
    $probe = [IO.File]::Open($Path, [IO.FileMode]::Open, [IO.FileAccess]::ReadWrite, [IO.FileShare]::None)
    $probe.Dispose()
}

function Copy-OverlayFile {
    param([string]$Source, [string]$Destination)
    Assert-OverlayPath $Source
    Assert-OverlayPath $Destination
    $parent = Split-Path -Parent $Destination
    [void][IO.Directory]::CreateDirectory($parent)
    Assert-OverlayPath $parent
    [IO.File]::Copy($Source, $Destination, $false)
    Assert-OverlayPath $Destination
}

function Replace-OverlayFile {
    param([string]$Source, [string]$Destination, [string]$Backup)
    foreach ($path in @($Source, $Destination, $Backup)) { Assert-OverlayPath $path }
    if (Test-Path -LiteralPath $Backup) { throw 'The per-file recovery path is already occupied.' }
    Assert-OverlayClientStopped
    Assert-OverlayWritable $Destination
    [IO.File]::Replace($Source, $Destination, $Backup, $false)
}

foreach ($path in @($liveRoot, $buildRoot, $backupRoot, $markerPath)) { Assert-OverlayPath $path }
if ((Get-Item -LiteralPath $markerPath -Force).Length -gt 1MB) { throw 'Unexpected live manifest size.' }
$oldMarkerHash = (Get-FileHash -LiteralPath $markerPath -Algorithm SHA256).Hash
$marker = Get-Content -LiteralPath $markerPath -Raw | ConvertFrom-Json
if ($marker.Schema -cne 'qq-ai-live/v1' -or $marker.LivePath -cne $liveRoot -or $marker.BuildPath -cne $buildRoot -or
    $marker.Configuration -cne 'Release' -or $marker.LaunchArguments -cne '--live' -or $marker.FixturesIncluded -ne $false) {
    throw 'An existing project-owned Release live manifest is required.'
}
Assert-DDriveVolumeIdentityCurrent -ExpectedVolumeId ([string]$marker.VolumeUniqueId)
Assert-OverlayClientStopped
$oldEntries = @($marker.Files | ForEach-Object {
    [pscustomobject]@{ Path = [string]$_.Path; Length = [long]$_.Length; Sha256 = [string]$_.Sha256 }
})
Assert-OverlayInventory $liveRoot $oldEntries
if (Test-Path -LiteralPath (Join-Path $buildRoot $markerName)) { throw 'Release contains an unexpected installation manifest.' }
$buildEntries = @(Get-OverlayInventory $buildRoot)
$changes = @(Get-OverlayChanges -CurrentEntries $oldEntries -BuildEntries $buildEntries | Sort-Object)
if ($changes.Count -eq 0) {
    [pscustomobject]@{ Updated = $false; Reason = 'App payload is already current.'; LivePath = $liveRoot }
    return
}
$oldBytes = 0L
foreach ($entry in $oldEntries) { $oldBytes += [long]$entry.Length }
if ([IO.DriveInfo]::new('D').AvailableFreeSpace -lt [Math]::Max([long]256MB, $oldBytes * 2 + [long]16MB)) {
    throw 'D: does not have enough free space for a complete recoverable App update.'
}
foreach ($path in $changes) { Assert-OverlayWritable (Join-Path $liveRoot $path) }
Assert-OverlayWritable $markerPath

$transactionRoot = Join-Path $backupRoot ("app-overlay-{0}-{1}" -f [DateTime]::UtcNow.ToString('yyyyMMdd-HHmmss'), [Guid]::NewGuid().ToString('N'))
$previousRoot = Join-Path $transactionRoot 'previous'
$pendingRoot = Join-Path $transactionRoot 'pending'
foreach ($path in @($transactionRoot, $previousRoot, $pendingRoot)) {
    Assert-OverlayPath $path
    if (Test-Path -LiteralPath $path) { throw 'App update recovery directory already exists.' }
    [void][IO.Directory]::CreateDirectory($path)
    Assert-OverlayPath $path
}
# Copy, never rename current: a running read-only MCP may own its working directory.
foreach ($entry in $oldEntries) { Copy-OverlayFile (Join-Path $liveRoot $entry.Path) (Join-Path $previousRoot $entry.Path) }
$oldMarkerBackup = Join-Path $previousRoot $markerName
Copy-OverlayFile $markerPath $oldMarkerBackup
Assert-OverlayInventory $previousRoot $oldEntries
if ((Get-FileHash -LiteralPath $oldMarkerBackup -Algorithm SHA256).Hash -cne $oldMarkerHash) { throw 'Old manifest backup changed.' }
$buildMap = New-OverlayPayloadMap $buildEntries
foreach ($path in $changes) {
    Copy-OverlayFile (Join-Path $buildRoot $path) (Join-Path $pendingRoot $path)
    $staged = Get-Item -LiteralPath (Join-Path $pendingRoot $path)
    if ($staged.Length -ne [long]$buildMap[$path].Length -or
        (Get-FileHash -LiteralPath $staged.FullName -Algorithm SHA256).Hash -ine [string]$buildMap[$path].Sha256) {
        throw "Release changed while staging: $path"
    }
}
foreach ($entry in $marker.Files) {
    if ([string]$entry.Path -in $changes) {
        $entry.Length = [long]$buildMap[[string]$entry.Path].Length
        $entry.Sha256 = [string]$buildMap[[string]$entry.Path].Sha256
    }
}
$marker.InstalledUtc = [DateTime]::UtcNow.ToString('O')
$newMarkerPending = Join-Path $pendingRoot $markerName
[IO.File]::WriteAllText($newMarkerPending, ($marker | ConvertTo-Json -Depth 10), [Text.UTF8Encoding]::new($false))
Assert-OverlayPath $newMarkerPending
$newMarkerHash = (Get-FileHash -LiteralPath $newMarkerPending -Algorithm SHA256).Hash
# Revalidate the complete original immediately before any replacement.
Assert-OverlayInventory $liveRoot $oldEntries
if ((Get-FileHash -LiteralPath $markerPath -Algorithm SHA256).Hash -cne $oldMarkerHash) { throw 'Live manifest changed during preflight.' }
Assert-DDriveVolumeIdentityCurrent -ExpectedVolumeId ([string]$marker.VolumeUniqueId)
Invoke-OverlayCommit -Changes $changes -ReplaceFile {
    param($path)
    Replace-OverlayFile (Join-Path $pendingRoot $path) (Join-Path $liveRoot $path) (Join-Path $transactionRoot "$path.replaced")
} -RestoreFile {
    param($path)
    $oldMap = New-OverlayPayloadMap $oldEntries
    $currentPath = Join-Path $liveRoot $path
    Assert-OverlayPath $currentPath
    if ((Get-FileHash -LiteralPath $currentPath -Algorithm SHA256).Hash -ieq [string]$oldMap[$path].Sha256) { return }
    $rollbackPending = Join-Path $transactionRoot "$path.rollback"
    Copy-OverlayFile (Join-Path $previousRoot $path) $rollbackPending
    Replace-OverlayFile $rollbackPending $currentPath (Join-Path $transactionRoot "$path.failed-new")
} -CommitManifest {
    Replace-OverlayFile $newMarkerPending $markerPath (Join-Path $transactionRoot 'manifest.replaced.json')
} -RestoreManifest {
    $rollbackMarker = Join-Path $transactionRoot 'manifest.rollback.json'
    Copy-OverlayFile $oldMarkerBackup $rollbackMarker
    Replace-OverlayFile $rollbackMarker $markerPath (Join-Path $transactionRoot 'manifest.failed-new.json')
} -VerifyInstalled {
    Assert-OverlayInventory $liveRoot @($marker.Files)
    if ((Get-FileHash -LiteralPath $markerPath -Algorithm SHA256).Hash -cne $newMarkerHash) { throw 'New manifest readback failed.' }
    Assert-DDriveVolumeIdentityCurrent -ExpectedVolumeId ([string]$marker.VolumeUniqueId)
} -VerifyRestored {
    Assert-OverlayInventory $liveRoot $oldEntries
    if ((Get-FileHash -LiteralPath $markerPath -Algorithm SHA256).Hash -cne $oldMarkerHash) { throw 'Old manifest restoration failed.' }
}
[pscustomobject]@{
    Updated = $true
    ChangedFiles = $changes
    ManifestPath = $markerPath
    ManifestSha256 = $newMarkerHash
    BackupPath = $previousRoot
    InstalledUtc = $marker.InstalledUtc
    CurrentDirectoryMoved = $false
    ShortcutChanged = $false
    ClientOpened = $false
    QQStarted = $false
    ArchiveRead = $false
    ProcessesStopped = $false
} | ConvertTo-Json -Depth 4
