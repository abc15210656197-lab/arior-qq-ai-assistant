[CmdletBinding()]
param([switch]$NextLaunch)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
Import-Module (Join-Path $PSScriptRoot 'DDrivePolicy.psm1') -Force

$runtimeRoot = 'D:\QQ-AI-Assistant'
$appRoot = Join-Path $runtimeRoot 'App'
$buildRoot = Join-Path $runtimeRoot 'Build\bin\QqAiAssistant.App\Release\net10.0-windows10.0.19041.0'
$backupRoot = Join-Path $appRoot 'LiveBackups'
$dotnetExe = Join-Path $runtimeRoot 'Toolchain\dotnet\dotnet.exe'
$hostModelPath = Join-Path $runtimeRoot 'Toolchain\dotnet\sdk\10.0.400\Microsoft.NET.HostModel.dll'
$appHostTemplate = Join-Path $runtimeRoot 'Toolchain\dotnet\packs\Microsoft.NETCore.App.Host.win-x64\10.0.11\runtimes\win-x64\native\apphost.exe'
$markerName = '.qq-ai-live.json'
$shortcutName = '南大 QQ AI 学业助手.lnk'

function New-VersionedReleaseName {
    param([Parameter(Mandatory)][DateTimeOffset]$Timestamp, [Parameter(Mandatory)][Guid]$Id)
    if ($Id -eq [Guid]::Empty) { throw 'A nonempty release identity is required.' }
    'release-' + $Timestamp.UtcDateTime.ToString('yyyyMMdd-HHmmss', [Globalization.CultureInfo]::InvariantCulture) + '-' + $Id.ToString('N')
}

function Assert-VersionedReleaseDirectory {
    param([Parameter(Mandatory)][string]$Directory, [switch]$AllowCurrent)
    if ($AllowCurrent -and [string]::Equals($Directory, 'D:\QQ-AI-Assistant\App\current', [StringComparison]::OrdinalIgnoreCase)) { return }
    # Windows process discovery may return a case-folded spelling. Accept only that
    # spelling difference; never normalize traversal, separators, suffixes or devices.
    $releaseMatch = [regex]::Match($Directory,
        '\AD:\\QQ-AI-Assistant\\App\\release-([0-9]{8}-[0-9]{6})-([0-9a-f]{32})\z',
        [Text.RegularExpressions.RegexOptions]::IgnoreCase -bor [Text.RegularExpressions.RegexOptions]::CultureInvariant)
    if (-not $releaseMatch.Success -or -not [string]::Equals($Directory,
        ('D:\QQ-AI-Assistant\App\release-' + $releaseMatch.Groups[1].Value + '-' + $releaseMatch.Groups[2].Value),
        [StringComparison]::OrdinalIgnoreCase)) {
        throw 'The release is not an exact managed App child directory.'
    }
    $stamp = [DateTime]::MinValue
    if (-not [DateTime]::TryParseExact($releaseMatch.Groups[1].Value, 'yyyyMMdd-HHmmss',
        [Globalization.CultureInfo]::InvariantCulture, [Globalization.DateTimeStyles]::None, [ref]$stamp)) {
        throw 'The release directory timestamp is invalid.'
    }
}

function New-VersionedPayloadMap {
    param([Parameter(Mandatory)][AllowEmptyCollection()][object[]]$Entries)
    if ($Entries.Count -lt 1 -or $Entries.Count -gt 512) { throw 'Unexpected payload file count.' }
    $map = [Collections.Generic.Dictionary[string, object]]::new([StringComparer]::OrdinalIgnoreCase)
    foreach ($entry in $Entries) {
        foreach ($field in @('Path', 'Length', 'Sha256')) {
            if ($null -eq $entry -or $null -eq $entry.PSObject.Properties[$field]) { throw 'Payload metadata is incomplete.' }
        }
        $path = [string]$entry.Path
        if ([string]::IsNullOrWhiteSpace($path) -or [IO.Path]::IsPathRooted($path) -or
            $path.Contains('/') -or $path.Contains(':') -or $path.IndexOfAny([IO.Path]::GetInvalidPathChars()) -ge 0) {
            throw 'Payload has an invalid relative path.'
        }
        foreach ($part in $path.Split('\')) {
            if ([string]::IsNullOrWhiteSpace($part) -or $part -in @('.', '..') -or
                $part.EndsWith('.') -or $part.EndsWith(' ') -or $part -ieq 'Fixtures' -or
                $part.IndexOfAny([IO.Path]::GetInvalidFileNameChars()) -ge 0 -or
                $part -match '^(?i:CON|PRN|AUX|NUL|COM[1-9]|LPT[1-9])(?:\.|$)') {
                throw 'Payload has an unsafe relative path segment.'
            }
        }
        if ($null -eq $entry.Length -or [long]$entry.Length -lt 0 -or
            [string]$entry.Sha256 -notmatch '^[0-9a-fA-F]{64}$' -or -not $map.TryAdd($path, $entry)) {
            throw 'Payload has invalid metadata or a duplicate relative path.'
        }
    }
    return ,$map
}

function Assert-VersionedManifestIdentity {
    param([Parameter(Mandatory)][object]$Marker, [Parameter(Mandatory)][string]$Directory)
    Assert-VersionedReleaseDirectory -Directory $Directory -AllowCurrent
    foreach ($field in @('Schema', 'Configuration', 'LaunchArguments', 'FixturesIncluded', 'LivePath', 'BuildPath', 'VolumeUniqueId', 'Files')) {
        if ($null -eq $Marker.PSObject.Properties[$field]) { throw 'The project manifest is incomplete.' }
    }
    if ($Marker.Schema -cne 'qq-ai-live/v1' -or $Marker.Configuration -cne 'Release' -or
        $Marker.LaunchArguments -cne '--live' -or $Marker.FixturesIncluded -isnot [bool] -or
        $Marker.FixturesIncluded -ne $false -or
        -not [string]::Equals([string]$Marker.LivePath, $Directory, [StringComparison]::OrdinalIgnoreCase) -or
        -not [string]::Equals([string]$Marker.BuildPath, 'D:\QQ-AI-Assistant\Build\bin\QqAiAssistant.App\Release\net10.0-windows10.0.19041.0', [StringComparison]::OrdinalIgnoreCase) -or
        [string]::IsNullOrWhiteSpace([string]$Marker.VolumeUniqueId)) {
        throw 'The shortcut target does not have a recognized project Release manifest.'
    }
    $map = New-VersionedPayloadMap -Entries @($Marker.Files)
    foreach ($required in @('QqAiAssistant.App.exe', 'QqAiAssistant.App.dll', 'QqAiAssistant.App.deps.json',
        'QqAiAssistant.App.runtimeconfig.json', 'Assets\Brand\nju-app.ico')) {
        if (-not $map.ContainsKey($required)) { throw 'The owned project payload is incomplete.' }
    }
}

function Assert-VersionedNewBuildPayload {
    param([Parameter(Mandatory)][object[]]$Entries, [Parameter(Mandatory)][object]$EngineManifest)
    $map = New-VersionedPayloadMap $Entries
    foreach ($required in @('QqAiAssistant.App.exe', 'QqAiAssistant.App.dll', 'QqAiAssistant.App.deps.json',
        'QqAiAssistant.App.runtimeconfig.json', 'Assets\Brand\nju-app.ico',
        'ThirdParty\Harness\qqai-opencode.exe', 'ThirdParty\Harness\engine-manifest.json')) {
        if (-not $map.ContainsKey($required)) { throw "The Release build is incomplete: $required" }
    }
    foreach ($field in @('version', 'sha256', 'fileName', 'bytes')) {
        if ($null -eq $EngineManifest.PSObject.Properties[$field]) { throw 'The new engine manifest is incomplete.' }
    }
    $engine = $map['ThirdParty\Harness\qqai-opencode.exe']
    if ($EngineManifest.version -cne '1.19.4-qqai.3' -or $EngineManifest.fileName -cne 'qqai-opencode.exe' -or
        [string]$EngineManifest.sha256 -cne '025FC4738DF3A40AF62E344247E375F595B9F9814D51AC8850F3F5F99DA057FE' -or
        [long]$EngineManifest.bytes -ne 160555520 -or [long]$engine.Length -ne [long]$EngineManifest.bytes -or
        [string]$engine.Sha256 -ine [string]$EngineManifest.sha256) {
        throw 'The new Release engine does not match its reviewed, pinned manifest.'
    }
}

function Assert-VersionedActiveClientIdentity {
    param([Parameter(Mandatory)][object]$Client)
    foreach ($field in @('ProcessId', 'ExecutablePath', 'StartUtcTicks')) {
        if ($null -eq $Client.PSObject.Properties[$field]) { throw 'A running client identity could not be verified; no process was stopped.' }
    }
    if ([long]$Client.ProcessId -lt 1 -or [long]$Client.ProcessId -gt [int]::MaxValue -or
        [long]$Client.StartUtcTicks -lt 1 -or [long]$Client.StartUtcTicks -gt [DateTime]::MaxValue.Ticks) {
        throw 'A running client identity is invalid; no process was stopped.'
    }
    $directory = [IO.Path]::GetDirectoryName([string]$Client.ExecutablePath)
    # Next-launch mode permits only immutable, versioned releases. The legacy
    # current shortcut can still be recognized and rolled back independently.
    Assert-VersionedReleaseDirectory -Directory $directory
    if (-not [string]::Equals([string]$Client.ExecutablePath, "$directory\QqAiAssistant.App.exe", [StringComparison]::OrdinalIgnoreCase)) {
        throw 'A running client is outside an owned versioned release; no process was stopped.'
    }
    return $directory
}

function Assert-VersionedActiveClientPolicy {
    param([Parameter(Mandatory)][AllowEmptyCollection()][object[]]$Clients, [switch]$NextLaunch,
        [Parameter(Mandatory)][scriptblock]$VerifyRelease)
    if (-not $NextLaunch) {
        if ($Clients.Count) { throw 'Close all QQ AI Assistant windows normally before updating. No process was stopped.' }
        return
    }
    if ($Clients.Count -gt 256) { throw 'Unexpected running client count; no process was stopped.' }
    $identities = [Collections.Generic.HashSet[long]]::new()
    foreach ($client in $Clients) {
        $directory = Assert-VersionedActiveClientIdentity $client
        if (-not $identities.Add([long]$client.ProcessId)) { throw 'A duplicate running client identity was observed; no process was stopped.' }
        # Path/name alone never proves ownership: production validates the
        # bounded manifest, current volume, every file hash and managed ACLs.
        & $VerifyRelease $directory
    }
}

function Assert-VersionedShortcutState {
    param([Parameter(Mandatory)][object]$State, [Parameter(Mandatory)][string]$Directory)
    Assert-VersionedReleaseDirectory -Directory $Directory -AllowCurrent
    foreach ($field in @('TargetPath', 'Arguments', 'WorkingDirectory', 'IconLocation', 'WindowStyle')) {
        if ($null -eq $State.PSObject.Properties[$field]) { throw 'The shortcut state is incomplete.' }
    }
    if (-not [string]::Equals([string]$State.TargetPath, "$Directory\QqAiAssistant.App.exe", [StringComparison]::OrdinalIgnoreCase) -or $State.Arguments -cne '--live' -or
        -not [string]::Equals([string]$State.WorkingDirectory, $Directory, [StringComparison]::OrdinalIgnoreCase) -or
        -not [string]::Equals([string]$State.IconLocation, "$Directory\Assets\Brand\nju-app.ico,0", [StringComparison]::OrdinalIgnoreCase) -or
        $State.WindowStyle -ne 1) {
        throw 'The same-name shortcut has a different target or launch settings; it was preserved.'
    }
}

function Invoke-VersionedShortcutCommit {
    param(
        [Parameter(Mandatory)][scriptblock]$Preflight,
        [Parameter(Mandatory)][scriptblock]$WriteShortcut,
        [Parameter(Mandatory)][scriptblock]$VerifyInstalled,
        [Parameter(Mandatory)][scriptblock]$RestoreShortcut,
        [Parameter(Mandatory)][scriptblock]$VerifyRestored)
    $attempted = $false
    try {
        & $Preflight
        # Saving can mutate the file and then throw, so record the attempt first.
        $attempted = $true
        & $WriteShortcut
        & $VerifyInstalled
    }
    catch {
        $failure = $_.Exception.Message
        if (-not $attempted) { throw }
        $errors = [Collections.Generic.List[string]]::new()
        try { & $RestoreShortcut } catch { $errors.Add("shortcut restoration: $($_.Exception.Message)") }
        try { & $VerifyRestored } catch { $errors.Add("restoration readback: $($_.Exception.Message)") }
        if ($errors.Count) { throw "Versioned update failed: $failure. Recovery requires attention: $($errors -join '; ')" }
        throw "Versioned update failed; the previous shortcut state was verified restored: $failure"
    }
}

function Assert-VersionedManagedPath {
    param([Parameter(Mandatory)][string]$Path)
    Assert-DDrivePathChain -Root $runtimeRoot -Candidate $Path
    if (Test-Path -LiteralPath $Path) { Assert-DDriveManagedChildAcl -Root $runtimeRoot -Path $Path }
}

function Get-VersionedInventory {
    param([Parameter(Mandatory)][string]$Directory)
    Assert-VersionedManagedPath $Directory
    Assert-DDriveTreeHasNoReparse -Root $runtimeRoot -Tree $Directory
    foreach ($item in @(Get-ChildItem -LiteralPath $Directory -Recurse -Force | Sort-Object FullName)) {
        Assert-VersionedManagedPath $item.FullName
        if ($item.PSIsContainer) {
            if ($item.Name -ieq 'Fixtures') { throw 'Release output contains forbidden Fixtures data.' }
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

function Assert-VersionedInventory {
    param([Parameter(Mandatory)][string]$Directory, [Parameter(Mandatory)][object[]]$Expected)
    $expectedMap = New-VersionedPayloadMap $Expected
    $actualMap = New-VersionedPayloadMap @(Get-VersionedInventory $Directory)
    if ($expectedMap.Count -ne $actualMap.Count) { throw 'The verified Release payload file count changed.' }
    foreach ($path in $expectedMap.Keys) {
        if (-not $actualMap.ContainsKey($path) -or [long]$expectedMap[$path].Length -ne [long]$actualMap[$path].Length -or
            [string]$expectedMap[$path].Sha256 -ine [string]$actualMap[$path].Sha256) { throw "Payload hash readback failed: $path" }
    }
}

function Assert-VersionedClientStopped {
    $clients = @([Diagnostics.Process]::GetProcessesByName('QqAiAssistant.App'))
    try { if ($clients.Count) { throw 'Close all QQ AI Assistant windows normally before updating. No process was stopped.' } }
    finally { foreach ($client in $clients) { $client.Dispose() } }
}

function Get-VersionedClientSnapshots {
    $clients = @([Diagnostics.Process]::GetProcessesByName('QqAiAssistant.App'))
    try {
        foreach ($client in $clients) {
            try {
                [pscustomobject]@{
                    ProcessId = $client.Id
                    ExecutablePath = [string]$client.MainModule.FileName
                    StartUtcTicks = $client.StartTime.ToUniversalTime().Ticks
                }
            }
            catch { throw 'A running QQ AI Assistant process could not be identified; nothing was stopped or replaced.' }
        }
    }
    finally { foreach ($client in $clients) { $client.Dispose() } }
}

function Assert-VersionedClientState {
    param([switch]$NextLaunch)
    if (-not $NextLaunch) { Assert-VersionedClientStopped; return }
    $clients = @(Get-VersionedClientSnapshots)
    Assert-VersionedActiveClientPolicy -Clients $clients -NextLaunch -VerifyRelease {
        param($directory)
        Assert-VersionedOwnedDirectory -Directory $directory
    }
    return $clients
}

function Copy-VersionedFile {
    param([Parameter(Mandatory)][string]$Source, [Parameter(Mandatory)][string]$Destination)
    Assert-VersionedManagedPath $Source
    Assert-VersionedManagedPath $Destination
    $parent = Split-Path -Parent $Destination
    [void][IO.Directory]::CreateDirectory($parent)
    Assert-VersionedManagedPath $parent
    [IO.File]::Copy($Source, $Destination, $false)
    Assert-VersionedManagedPath $Destination
}

function Read-VersionedShortcutState {
    param([Parameter(Mandatory)][object]$Shell, [Parameter(Mandatory)][string]$Path)
    $shortcut = $Shell.CreateShortcut($Path)
    [pscustomobject]@{
        TargetPath = [string]$shortcut.TargetPath
        Arguments = [string]$shortcut.Arguments
        WorkingDirectory = [string]$shortcut.WorkingDirectory
        IconLocation = [string]$shortcut.IconLocation
        WindowStyle = [int]$shortcut.WindowStyle
    }
}

function Assert-VersionedOwnedTarget {
    param([Parameter(Mandatory)][object]$State)
    $directory = [IO.Path]::GetDirectoryName([string]$State.TargetPath)
    Assert-VersionedShortcutState -State $State -Directory $directory
    Assert-VersionedOwnedDirectory -Directory $directory
}

function Assert-VersionedOwnedDirectory {
    param([Parameter(Mandatory)][string]$Directory)
    Assert-VersionedReleaseDirectory -Directory $Directory -AllowCurrent
    $directory = $Directory
    Assert-VersionedManagedPath $directory
    $ownedMarker = Join-Path $directory $markerName
    Assert-VersionedManagedPath $ownedMarker
    if (-not (Test-Path -LiteralPath $ownedMarker -PathType Leaf) -or
        (Get-Item -LiteralPath $ownedMarker -Force).Length -gt 1MB) { throw 'A bounded project manifest is required before replacing a shortcut.' }
    $owned = Get-Content -LiteralPath $ownedMarker -Raw | ConvertFrom-Json
    Assert-VersionedManifestIdentity -Marker $owned -Directory $directory
    Assert-DDriveVolumeIdentityCurrent -ExpectedVolumeId ([string]$owned.VolumeUniqueId)
    Assert-VersionedInventory -Directory $directory -Expected @($owned.Files)
}

$verification = & (Join-Path $PSScriptRoot 'Verify-DDrive.ps1') -MinimumFreeBytes 5GB -AsJson | ConvertFrom-Json
foreach ($path in @($buildRoot, $appRoot, $backupRoot, $dotnetExe, $hostModelPath, $appHostTemplate)) { Assert-VersionedManagedPath $path }
$initialClients = @(Assert-VersionedClientState -NextLaunch:$NextLaunch)
foreach ($dependency in @($dotnetExe, $hostModelPath, $appHostTemplate)) {
    if (-not (Test-Path -LiteralPath $dependency -PathType Leaf)) { throw 'The pinned private D-drive runtime or SDK launcher component is missing.' }
}
if (Test-Path -LiteralPath (Join-Path $buildRoot $markerName)) { throw 'The Release build contains an unexpected installation manifest.' }
$sourceEntries = @(Get-VersionedInventory $buildRoot)
$sourceMap = New-VersionedPayloadMap $sourceEntries
$engineManifestPath = Join-Path $buildRoot 'ThirdParty\Harness\engine-manifest.json'
Assert-VersionedManagedPath $engineManifestPath
if (-not (Test-Path -LiteralPath $engineManifestPath -PathType Leaf) -or
    (Get-Item -LiteralPath $engineManifestPath -Force).Length -gt 64KB) { throw 'A bounded engine manifest is required in the new Release build.' }
$engineManifest = Get-Content -LiteralPath $engineManifestPath -Raw | ConvertFrom-Json
Assert-VersionedNewBuildPayload -Entries $sourceEntries -EngineManifest $engineManifest
$runtimeConfig = Get-Content -LiteralPath (Join-Path $buildRoot 'QqAiAssistant.App.runtimeconfig.json') -Raw | ConvertFrom-Json
if ($runtimeConfig.runtimeOptions.tfm -cne 'net10.0' -or
    @($runtimeConfig.runtimeOptions.frameworks | Where-Object name -eq 'Microsoft.WindowsDesktop.App').Count -ne 1) {
    throw 'The Release output does not declare the expected desktop runtime.'
}
$desktopPath = [Environment]::GetFolderPath([Environment+SpecialFolder]::DesktopDirectory)
if ([string]::IsNullOrWhiteSpace($desktopPath) -or -not (Test-Path -LiteralPath $desktopPath -PathType Container)) {
    throw 'The current user desktop directory is unavailable.'
}
$shortcutPath = Join-Path $desktopPath $shortcutName
$shell = New-Object -ComObject WScript.Shell
$hadShortcut = Test-Path -LiteralPath $shortcutPath
$oldShortcutHash = $null
$oldShortcutState = $null
if ($hadShortcut) {
    $shortcutItem = Get-Item -LiteralPath $shortcutPath -Force
    if ($shortcutItem.PSIsContainer -or ($shortcutItem.Attributes -band [IO.FileAttributes]::ReparsePoint)) { throw 'The desktop shortcut path is occupied by an unexpected item.' }
    $oldShortcutState = Read-VersionedShortcutState $shell $shortcutPath
    Assert-VersionedOwnedTarget $oldShortcutState
    $oldShortcutHash = (Get-FileHash -LiteralPath $shortcutPath -Algorithm SHA256).Hash
}
$buildBytes = 0L
foreach ($entry in $sourceEntries) { $buildBytes += [long]$entry.Length }
$requiredBytes = [long]5GB + $buildBytes + [long]256MB
if ([IO.DriveInfo]::new('D').AvailableFreeSpace -lt $requiredBytes) { throw 'D: does not have enough free space for the versioned payload and recovery.' }
$releaseName = New-VersionedReleaseName -Timestamp ([DateTimeOffset]::UtcNow) -Id ([Guid]::NewGuid())
$liveRoot = Join-Path $appRoot $releaseName
Assert-VersionedReleaseDirectory $liveRoot
$installBackup = Join-Path $backupRoot ("versioned-" + $releaseName.Substring(8))
$shortcutBackup = Join-Path $installBackup $shortcutName
foreach ($path in @($liveRoot, $installBackup, $shortcutBackup)) {
    Assert-VersionedManagedPath $path
    if (Test-Path -LiteralPath $path) { throw 'A new versioned install or recovery path is already occupied.' }
}
[void][IO.Directory]::CreateDirectory($liveRoot)
Assert-VersionedManagedPath $liveRoot
foreach ($entry in $sourceEntries) { Copy-VersionedFile (Join-Path $buildRoot $entry.Path) (Join-Path $liveRoot $entry.Path) }
Assert-VersionedInventory -Directory $liveRoot -Expected $sourceEntries

# Same App directory depth as current: resolve the pinned runtime privately,
# without changing PATH, current, Codex, the old MCP process, or any QQ process.
$launcherTemp = Join-Path $runtimeRoot 'Temp\live-launcher'
Assert-VersionedManagedPath $launcherTemp
[void][IO.Directory]::CreateDirectory($launcherTemp)
Assert-VersionedManagedPath $launcherTemp
$savedVersionedTemp = $env:TEMP
$savedVersionedTmp = $env:TMP
try {
    $env:TEMP = $launcherTemp
    $env:TMP = $launcherTemp
    $hostModelAssembly = [Reflection.Assembly]::LoadFrom($hostModelPath)
    $hostWriterType = $hostModelAssembly.GetType('Microsoft.NET.HostModel.AppHost.HostWriter', $true)
    $searchOptionsType = $hostModelAssembly.GetType('Microsoft.NET.HostModel.AppHost.HostWriter+DotNetSearchOptions', $true)
    $searchLocationType = $hostModelAssembly.GetType('Microsoft.NET.HostModel.AppHost.HostWriter+DotNetSearchOptions+SearchLocation', $true)
    $searchOptions = [Activator]::CreateInstance($searchOptionsType)
    $searchOptions.Location = [Enum]::Parse($searchLocationType, 'AppRelative')
    $searchOptions.AppRelativeDotNet = '../../Toolchain/dotnet'
    $createAppHost = $hostWriterType.GetMethod('CreateAppHost')
    if ($null -eq $createAppHost -or $createAppHost.GetParameters().Count -ne 8) { throw 'The pinned SDK apphost API signature changed.' }
    $liveExe = Join-Path $liveRoot 'QqAiAssistant.App.exe'
    [Microsoft.NET.HostModel.AppHost.HostWriter]::CreateAppHost(
        [string]$appHostTemplate, [string]$liveExe, 'QqAiAssistant.App.dll', $true,
        [string](Join-Path $liveRoot 'QqAiAssistant.App.dll'), $false, $false, $searchOptions)
    Assert-VersionedManagedPath $liveExe
    $launcherStream = [IO.File]::OpenRead($liveExe)
    $launcherReader = $null
    try {
        $launcherReader = [Reflection.PortableExecutable.PEReader]::new($launcherStream)
        if ($launcherReader.PEHeaders.PEHeader.Subsystem -ne [Reflection.PortableExecutable.Subsystem]::WindowsGui) { throw 'The private launcher is not a Windows GUI entry.' }
    }
    finally {
        if ($null -ne $launcherReader) { $launcherReader.Dispose() }
        $launcherStream.Dispose()
    }
}
finally {
    $env:TEMP = $savedVersionedTemp
    $env:TMP = $savedVersionedTmp
}
$installedEntries = @(Get-VersionedInventory $liveRoot)
$installedMap = New-VersionedPayloadMap $installedEntries
foreach ($path in $sourceMap.Keys) {
    if ($path -ieq 'QqAiAssistant.App.exe') { continue }
    if (-not $installedMap.ContainsKey($path) -or [long]$installedMap[$path].Length -ne [long]$sourceMap[$path].Length -or
        [string]$installedMap[$path].Sha256 -ine [string]$sourceMap[$path].Sha256) { throw "The reviewed managed payload changed: $path" }
}
if ($installedMap.Count -ne $sourceMap.Count) { throw 'The private launcher changed the payload file set unexpectedly.' }
$marker = [ordered]@{
    Schema = 'qq-ai-live/v1'; Configuration = 'Release'; LaunchArguments = '--live'; FixturesIncluded = $false
    LivePath = $liveRoot; BuildPath = $buildRoot; InstalledUtc = [DateTime]::UtcNow.ToString('O')
    VolumeUniqueId = [string]$verification.VolumeUniqueId
    Launcher = 'WinExe; AppRelative ../../Toolchain/dotnet; pinned SDK 10.0.400'
    Files = $installedEntries
}
$markerPath = Join-Path $liveRoot $markerName
[IO.File]::WriteAllText($markerPath, ($marker | ConvertTo-Json -Depth 8), [Text.UTF8Encoding]::new($false))
Assert-VersionedManagedPath $markerPath
$manifestSha256 = (Get-FileHash -LiteralPath $markerPath -Algorithm SHA256).Hash
$readMarker = Get-Content -LiteralPath $markerPath -Raw | ConvertFrom-Json
Assert-VersionedManifestIdentity $readMarker $liveRoot
Assert-VersionedInventory $liveRoot @($readMarker.Files)
[void][IO.Directory]::CreateDirectory($installBackup)
Assert-VersionedManagedPath $installBackup
if ($hadShortcut) {
    [IO.File]::Copy($shortcutPath, $shortcutBackup, $false)
    Assert-VersionedManagedPath $shortcutBackup
    if ((Get-FileHash -LiteralPath $shortcutBackup -Algorithm SHA256).Hash -cne $oldShortcutHash) { throw 'The shortcut changed while its recovery backup was being created.' }
}
$liveIcon = Join-Path $liveRoot 'Assets\Brand\nju-app.ico'
Invoke-VersionedShortcutCommit -Preflight {
    Assert-VersionedClientState -NextLaunch:$NextLaunch | Out-Null
    Assert-DDriveVolumeIdentityCurrent -ExpectedVolumeId ([string]$verification.VolumeUniqueId)
    Assert-VersionedInventory $buildRoot $sourceEntries
    Assert-VersionedInventory $liveRoot $installedEntries
    if ((Get-FileHash -LiteralPath $markerPath -Algorithm SHA256).Hash -cne $manifestSha256) { throw 'The new manifest changed before shortcut commit.' }
    if ($hadShortcut) {
        if (-not (Test-Path -LiteralPath $shortcutPath -PathType Leaf) -or
            (Get-FileHash -LiteralPath $shortcutPath -Algorithm SHA256).Hash -cne $oldShortcutHash) { throw 'The shortcut changed before commit; nothing was overwritten.' }
        Assert-VersionedOwnedTarget (Read-VersionedShortcutState $shell $shortcutPath)
    }
    elseif (Test-Path -LiteralPath $shortcutPath) { throw 'A desktop item appeared before commit; nothing was overwritten.' }
} -WriteShortcut {
    $shortcut = $shell.CreateShortcut($shortcutPath)
    $shortcut.TargetPath = $liveExe
    $shortcut.Arguments = '--live'
    $shortcut.WorkingDirectory = $liveRoot
    $shortcut.IconLocation = "$liveIcon,0"
    $shortcut.Description = '南大 QQ AI 学业助手：本地归档查询与已授权范围 AI。'
    $shortcut.WindowStyle = 1
    $shortcut.Save()
} -VerifyInstalled {
    Assert-VersionedClientState -NextLaunch:$NextLaunch | Out-Null
    Assert-VersionedShortcutState -State (Read-VersionedShortcutState $shell $shortcutPath) -Directory $liveRoot
    Assert-VersionedInventory $liveRoot $installedEntries
    if ((Get-FileHash -LiteralPath $markerPath -Algorithm SHA256).Hash -cne $manifestSha256) { throw 'The installed manifest readback changed.' }
    Assert-DDriveVolumeIdentityCurrent -ExpectedVolumeId ([string]$verification.VolumeUniqueId)
} -RestoreShortcut {
    if ($hadShortcut) {
        Assert-VersionedManagedPath $shortcutBackup
        if ((Get-FileHash -LiteralPath $shortcutBackup -Algorithm SHA256).Hash -cne $oldShortcutHash) { throw 'The old shortcut recovery copy changed.' }
        [IO.File]::Copy($shortcutBackup, $shortcutPath, $true)
    }
    elseif (Test-Path -LiteralPath $shortcutPath) {
        $failedShortcut = Join-Path $installBackup 'FailedShortcut.lnk'
        Assert-VersionedManagedPath $failedShortcut
        $failedItem = Get-Item -LiteralPath $shortcutPath -Force
        if ($failedItem.PSIsContainer -or ($failedItem.Attributes -band [IO.FileAttributes]::ReparsePoint)) { throw 'The new desktop path became an unexpected item during recovery.' }
        Move-Item -LiteralPath $shortcutPath -Destination $failedShortcut
    }
} -VerifyRestored {
    if ($hadShortcut) {
        if ((Get-FileHash -LiteralPath $shortcutPath -Algorithm SHA256).Hash -cne $oldShortcutHash) { throw 'Restored shortcut bytes differ from the original.' }
        $restored = Read-VersionedShortcutState $shell $shortcutPath
        Assert-VersionedShortcutState -State $restored -Directory ([IO.Path]::GetDirectoryName($oldShortcutState.TargetPath))
        Assert-VersionedOwnedTarget $restored
    }
    elseif (Test-Path -LiteralPath $shortcutPath) { throw 'The previously absent shortcut was not removed to recovery.' }
}

[pscustomobject]@{
    Updated = $true; LivePath = $liveRoot; ManifestPath = $markerPath; ManifestSha256 = $manifestSha256
    Configuration = 'Release'; LaunchArguments = '--live'; FixturesIncluded = $false
    InstalledUtc = $marker.InstalledUtc; InstalledFiles = $installedEntries.Count; BuildBytes = $buildBytes
    ShortcutPath = $shortcutPath; ShortcutChanged = $true; ShortcutBackupPath = $(if ($hadShortcut) { $shortcutBackup } else { $null })
    BackupPath = $installBackup; PreviousShortcutPreserved = $hadShortcut; NativeEntryPath = $liveExe; RuntimePath = $dotnetExe
    CurrentDirectoryMoved = $false; ExistingReleasesChanged = $false; ProcessesStopped = $false
    NextLaunchOnly = $NextLaunch.IsPresent; RunningClientsVerifiedBefore = $initialClients; CurrentProcessVersionChanged = $false
    ClientOpened = $false; QQStarted = $false; ArchiveRead = $false; McpArgumentsChanged = $false
    RequiredFreeBytes = $requiredBytes; FreeBytesAfter = [IO.DriveInfo]::new('D').AvailableFreeSpace
} | ConvertTo-Json -Depth 5
