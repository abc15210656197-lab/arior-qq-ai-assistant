[CmdletBinding()]
param()

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
Import-Module (Join-Path $PSScriptRoot 'DDrivePolicy.psm1') -Force

$runtimeRoot = 'D:\QQ-AI-Assistant'
$buildRoot = Join-Path $runtimeRoot 'Build\bin\QqAiAssistant.App\Release\net10.0-windows10.0.19041.0'
$liveRoot = Join-Path $runtimeRoot 'App\current'
$backupRoot = Join-Path $runtimeRoot 'App\LiveBackups'
$dotnetExe = Join-Path $runtimeRoot 'Toolchain\dotnet\dotnet.exe'
$hostModelPath = Join-Path $runtimeRoot 'Toolchain\dotnet\sdk\10.0.400\Microsoft.NET.HostModel.dll'
$appHostTemplate = Join-Path $runtimeRoot 'Toolchain\dotnet\packs\Microsoft.NETCore.App.Host.win-x64\10.0.11\runtimes\win-x64\native\apphost.exe'
$repoRoot = Split-Path -Parent $PSScriptRoot
$markerName = '.qq-ai-live.json'
$shortcutName = '南大 QQ AI 学业助手.lnk'
$liveDll = Join-Path $liveRoot 'QqAiAssistant.App.dll'
$liveExe = Join-Path $liveRoot 'QqAiAssistant.App.exe'
$liveIcon = Join-Path $liveRoot 'Assets\Brand\nju-app.ico'
$shortcutArguments = '--live'
$desktopPath = [Environment]::GetFolderPath([Environment+SpecialFolder]::DesktopDirectory)

function Assert-ManagedPath {
    param([Parameter(Mandatory)][string]$Path)

    Assert-DDrivePathChain -Root $runtimeRoot -Candidate $Path
    if (Test-Path -LiteralPath $Path) {
        Assert-DDriveManagedChildAcl -Root $runtimeRoot -Path $Path
    }
}

function Get-FileManifest {
    param([Parameter(Mandatory)][string]$Directory)

    $rootMarkerPath = Join-Path $Directory $markerName
    @(Get-ChildItem -LiteralPath $Directory -Recurse -File -Force |
        Where-Object { $_.FullName -ine $rootMarkerPath } |
        Sort-Object FullName |
        ForEach-Object {
            [pscustomobject]@{
                Path = [IO.Path]::GetRelativePath($Directory, $_.FullName)
                Length = $_.Length
                Sha256 = (Get-FileHash -LiteralPath $_.FullName -Algorithm SHA256).Hash
            }
        })
}

function Assert-ManifestMatches {
    param(
        [Parameter(Mandatory)][string]$Directory,
        [Parameter(Mandatory)][object[]]$Expected
    )

    Assert-DDriveTreeHasNoReparse -Root $runtimeRoot -Tree $Directory
    $actual = @(Get-FileManifest -Directory $Directory)
    if ($actual.Count -ne $Expected.Count) {
        throw "Live file count differs from its verified manifest: $Directory"
    }

    $expectedByPath = [Collections.Generic.Dictionary[string, object]]::new([StringComparer]::OrdinalIgnoreCase)
    foreach ($entry in $Expected) {
        $entryPath = [string]$entry.Path
        if ([string]::IsNullOrWhiteSpace($entryPath) -or
            [IO.Path]::IsPathRooted($entryPath) -or
            $entryPath.Split('\') -contains '..' -or
            -not $expectedByPath.TryAdd($entryPath, $entry)) {
            throw 'Live manifest contains an invalid or duplicate relative path.'
        }
    }

    foreach ($file in $actual) {
        $expectedFile = $null
        if (-not $expectedByPath.TryGetValue($file.Path, [ref]$expectedFile) -or
            [long]$expectedFile.Length -ne $file.Length -or
            [string]$expectedFile.Sha256 -ine $file.Sha256) {
            throw "Live contains an unknown or modified file; nothing will be overwritten: $($file.Path)"
        }
    }
}

function Assert-ExistingLive {
    if (-not (Test-Path -LiteralPath $liveRoot)) {
        return
    }

    Assert-ManagedPath -Path $liveRoot
    if (-not (Get-Item -LiteralPath $liveRoot -Force).PSIsContainer) {
        throw 'The live path is occupied by a file.'
    }
    Assert-DDriveTreeHasNoReparse -Root $runtimeRoot -Tree $liveRoot
    if (@(Get-ChildItem -LiteralPath $liveRoot -Force).Count -eq 0) {
        return
    }

    $markerPath = Join-Path $liveRoot $markerName
    if (-not (Test-Path -LiteralPath $markerPath -PathType Leaf)) {
        throw 'An existing live has no installation manifest. Preserve it manually before installing.'
    }
    $marker = Get-Content -LiteralPath $markerPath -Raw | ConvertFrom-Json
    if ($marker.Schema -cne 'qq-ai-live/v1' -or
        $marker.LivePath -cne $liveRoot -or
        $marker.BuildPath -cne $buildRoot) {
        throw 'The existing live does not have a recognized installation manifest.'
    }
    Assert-ManifestMatches -Directory $liveRoot -Expected @($marker.Files)
}

function Assert-OwnedShortcut {
    param([Parameter(Mandatory)][object]$Shell)
    if (-not (Test-Path -LiteralPath $shortcutPath)) { return }
    $shortcutItem = Get-Item -LiteralPath $shortcutPath -Force
    if ($shortcutItem.PSIsContainer -or ($shortcutItem.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
        throw 'The desktop shortcut path is occupied by an unexpected item.'
    }
    # A matching target is insufficient without a verified project manifest.
    if (-not (Test-Path -LiteralPath (Join-Path $liveRoot $markerName) -PathType Leaf)) {
        throw 'An existing same-name shortcut cannot be proven project-owned; preserved.'
    }
    $existing = $Shell.CreateShortcut($shortcutPath)
    if ($existing.TargetPath -ine $liveExe -or $existing.Arguments -cne $shortcutArguments -or
        $existing.WorkingDirectory -ine $liveRoot -or $existing.IconLocation -ine "$liveIcon,0") {
        throw 'A different shortcut already uses this name; nothing will be overwritten.'
    }
}

$verification = & (Join-Path $PSScriptRoot 'Verify-DDrive.ps1') -MinimumFreeBytes 5GB -AsJson |
    ConvertFrom-Json
foreach ($path in @($buildRoot, $liveRoot, $backupRoot, $dotnetExe, $hostModelPath, $appHostTemplate)) {
    Assert-ManagedPath -Path $path
}
Assert-DDriveTreeHasNoReparse -Root $runtimeRoot -Tree $buildRoot

$requiredBuildFiles = @(
    'QqAiAssistant.App.dll',
    'QqAiAssistant.App.deps.json',
    'QqAiAssistant.App.runtimeconfig.json',
    'Assets\Brand\nju-app.ico')
foreach ($relativePath in $requiredBuildFiles) {
    $buildPath = Join-Path $buildRoot $relativePath
    if (-not (Test-Path -LiteralPath $buildPath -PathType Leaf)) {
        throw "The verified Release build is incomplete: $relativePath"
    }
}
if (-not (Test-Path -LiteralPath $dotnetExe -PathType Leaf)) {
    throw 'The D-drive runtime is missing.'
}
foreach ($launcherDependency in @($hostModelPath, $appHostTemplate)) {
    if (-not (Test-Path -LiteralPath $launcherDependency -PathType Leaf)) {
        throw "The pinned SDK launcher component is missing: $launcherDependency"
    }
}
if ([string]::IsNullOrWhiteSpace($desktopPath) -or
    -not (Test-Path -LiteralPath $desktopPath -PathType Container)) {
    throw 'The current user desktop directory is unavailable.'
}
$shortcutPath = Join-Path $desktopPath $shortcutName

# Release installs never copy real or fictional fixture data.
if (@(Get-ChildItem -LiteralPath $buildRoot -Directory -Recurse -Force |
        Where-Object Name -ieq 'Fixtures').Count -gt 0) {
    throw 'The Release output contains a Fixtures directory; installation refused.'
}
if (Test-Path -LiteralPath (Join-Path $buildRoot $markerName)) {
    throw 'The Release build contains an unexpected installation marker.'
}
$runtimeConfig = Get-Content -LiteralPath (Join-Path $buildRoot 'QqAiAssistant.App.runtimeconfig.json') -Raw |
    ConvertFrom-Json
if ($runtimeConfig.runtimeOptions.tfm -cne 'net10.0' -or
    @($runtimeConfig.runtimeOptions.frameworks | Where-Object name -eq 'Microsoft.WindowsDesktop.App').Count -ne 1) {
    throw 'The Release output does not identify the expected desktop runtime.'
}
Assert-ExistingLive
$shell = New-Object -ComObject WScript.Shell
Assert-OwnedShortcut -Shell $shell

# A live update retains the previous directory by rename; reserve enough
# for staging, the small manifest/shortcut, and a full prior-version copy
# should recovery require one. This is independent of fresh SDK installation.
$buildBytes = [long](Get-ChildItem -LiteralPath $buildRoot -Recurse -File -Force |
    Measure-Object -Property Length -Sum).Sum
$previousBytes = 0L
if (Test-Path -LiteralPath $liveRoot -PathType Container) {
    foreach ($file in @(Get-ChildItem -LiteralPath $liveRoot -Recurse -File -Force)) { $previousBytes += $file.Length }
}
$requiredLiveBytes = [Math]::Max([long]2GB, $buildBytes + $previousBytes + [long]256MB)
$availableLiveBytes = [IO.DriveInfo]::new('D').AvailableFreeSpace
if ($availableLiveBytes -lt $requiredLiveBytes) {
    throw "D: needs $requiredLiveBytes free bytes for live staging and recovery; only $availableLiveBytes are available."
}

$runningLive = @(Get-CimInstance -Query "SELECT ProcessId,ExecutablePath FROM Win32_Process WHERE Name='QqAiAssistant.App.exe'" -OperationTimeoutSec 2 |
    Where-Object { $_.ExecutablePath -and $_.ExecutablePath -ieq $liveExe })
if ($runningLive.Count -gt 0) {
    throw 'Close the running formal client before updating it.'
}

$installId = [DateTime]::UtcNow.ToString('yyyyMMdd-HHmmss') + '-' + [Guid]::NewGuid().ToString('N')
$stagingRoot = Join-Path $runtimeRoot "App\.live-staging-$installId"
$installBackup = Join-Path $backupRoot $installId
$previousLive = Join-Path $installBackup 'Live'
$shortcutBackup = Join-Path $installBackup $shortcutName
$failedLive = Join-Path $installBackup 'FailedLive'
foreach ($path in @($stagingRoot, $installBackup, $previousLive, $shortcutBackup, $failedLive)) {
    Assert-ManagedPath -Path $path
}
New-Item -ItemType Directory -Path $stagingRoot | Out-Null
Assert-ManagedPath -Path $stagingRoot
$sourceManifest = @(Get-FileManifest -Directory $buildRoot)
foreach ($entry in $sourceManifest) {
    $source = Join-Path $buildRoot $entry.Path
    $destination = Join-Path $stagingRoot $entry.Path
    Assert-ManagedPath -Path $destination
    $parent = Split-Path -Parent $destination
    New-Item -ItemType Directory -Path $parent -Force | Out-Null
    Assert-ManagedPath -Path $parent
    [IO.File]::Copy($source, $destination, $false)
}
Assert-ManifestMatches -Directory $stagingRoot -Expected $sourceManifest

# The ordinary build apphost searches globally. Recreate only its native entry
# with the pinned SDK so the GUI opens normally and resolves the private D:
# runtime. The reviewed managed DLL and its icon resources stay unchanged.
$launcherTemp = Join-Path $runtimeRoot 'Temp\live-launcher'
Assert-ManagedPath -Path $launcherTemp
New-Item -ItemType Directory -Path $launcherTemp -Force | Out-Null
Assert-ManagedPath -Path $launcherTemp
$savedLiveTemp = $env:TEMP
$savedLiveTmp = $env:TMP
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
    if ($null -eq $createAppHost -or $createAppHost.GetParameters().Count -ne 8) {
        throw 'The pinned SDK apphost API does not have the expected signature.'
    }
    $stagedExe = Join-Path $stagingRoot 'QqAiAssistant.App.exe'
    $stagedDll = Join-Path $stagingRoot 'QqAiAssistant.App.dll'
    Assert-ManagedPath -Path $stagedExe
    # PowerShell's direct method binder unwraps PSObject values. Reflection
    # Invoke(object[]) leaves pipeline-produced paths wrapped and rejects them.
    [Microsoft.NET.HostModel.AppHost.HostWriter]::CreateAppHost(
        [string]$appHostTemplate,
        [string]$stagedExe,
        'QqAiAssistant.App.dll',
        $true,
        [string]$stagedDll,
        $false,
        $false,
        $searchOptions)
    Assert-ManagedPath -Path $stagedExe

    $launcherStream = [IO.File]::OpenRead($stagedExe)
    $launcherReader = $null
    try {
        $launcherReader = [Reflection.PortableExecutable.PEReader]::new($launcherStream)
        if ($launcherReader.PEHeaders.PEHeader.Subsystem -ne
            [Reflection.PortableExecutable.Subsystem]::WindowsGui) {
            throw 'The generated live launcher is not a Windows GUI entry.'
        }
    }
    finally {
        if ($null -ne $launcherReader) {
            $launcherReader.Dispose()
        }
        $launcherStream.Dispose()
    }
}
finally {
    $env:TEMP = $savedLiveTemp
    $env:TMP = $savedLiveTmp
}

$installedManifest = @(Get-FileManifest -Directory $stagingRoot)
$marker = [ordered]@{
    Schema = 'qq-ai-live/v1'
    Configuration = 'Release'
    LaunchArguments = '--live'
    FixturesIncluded = $false
    LivePath = $liveRoot
    BuildPath = $buildRoot
    InstalledUtc = [DateTime]::UtcNow.ToString('O')
    VolumeUniqueId = [string]$verification.VolumeUniqueId
    Launcher = 'WinExe; AppRelative ../../Toolchain/dotnet; pinned SDK 10.0.400'
    Files = $installedManifest
}
[IO.File]::WriteAllText(
    (Join-Path $stagingRoot $markerName),
    ($marker | ConvertTo-Json -Depth 5),
    [Text.UTF8Encoding]::new($false))
Assert-DDriveManagedTreeAcl -Root $runtimeRoot
Assert-DDriveVolumeIdentityCurrent -ExpectedVolumeId $verification.VolumeUniqueId
Assert-ExistingLive
Assert-OwnedShortcut -Shell $shell

New-Item -ItemType Directory -Path $installBackup | Out-Null
Assert-ManagedPath -Path $installBackup
$hadLive = Test-Path -LiteralPath $liveRoot
$hadShortcut = Test-Path -LiteralPath $shortcutPath
if ($hadShortcut) {
    [IO.File]::Copy($shortcutPath, $shortcutBackup, $false)
}
$liveMoved = $false
$liveInstalled = $false
$shortcutTouched = $false
try {
    if ($hadLive) {
        Assert-ManagedPath -Path $liveRoot
        Assert-ManagedPath -Path $previousLive
        Move-Item -LiteralPath $liveRoot -Destination $previousLive
        $liveMoved = $true
    }
    Assert-ManagedPath -Path $stagingRoot
    Assert-ManagedPath -Path $liveRoot
    Move-Item -LiteralPath $stagingRoot -Destination $liveRoot
    $liveInstalled = $true
    Assert-ManifestMatches -Directory $liveRoot -Expected $installedManifest
    Assert-DDriveManagedTreeAcl -Root $runtimeRoot

    $shortcut = $shell.CreateShortcut($shortcutPath)
    $shortcut.TargetPath = $liveExe
    $shortcut.Arguments = $shortcutArguments
    $shortcut.WorkingDirectory = $liveRoot
    $shortcut.IconLocation = "$liveIcon,0"
    $shortcut.Description = '南大 QQ AI 学业助手：正式客户端；收录与 AI 查询范围需分别授权。'
    $shortcut.WindowStyle = 1
    $shortcutTouched = $true
    $shortcut.Save()
    $readback = $shell.CreateShortcut($shortcutPath)
    if ($readback.TargetPath -ine $liveExe -or
        $readback.Arguments -cne $shortcutArguments -or
        $readback.WorkingDirectory -ine $liveRoot -or
        $readback.IconLocation -ine "$liveIcon,0" -or
        $readback.WindowStyle -ne 1) {
        throw 'Desktop shortcut readback differs from its expected target.'
    }
    Assert-DDriveVolumeIdentityCurrent -ExpectedVolumeId $verification.VolumeUniqueId
}
catch {
    # All material files are retained under D: so the update can be recovered.
    if ($shortcutTouched) {
        if ($hadShortcut) {
            [IO.File]::Copy($shortcutBackup, $shortcutPath, $true)
        }
        elseif (Test-Path -LiteralPath $shortcutPath -PathType Leaf) {
            $failedShortcut = Join-Path $installBackup 'FailedShortcut.lnk'
            Assert-ManagedPath -Path $failedShortcut
            Move-Item -LiteralPath $shortcutPath -Destination $failedShortcut
        }
    }
    if ($liveInstalled -and (Test-Path -LiteralPath $liveRoot)) {
        Assert-ManagedPath -Path $liveRoot
        Assert-ManagedPath -Path $failedLive
        Move-Item -LiteralPath $liveRoot -Destination $failedLive
    }
    if ($liveMoved -and (Test-Path -LiteralPath $previousLive)) {
        Assert-ManagedPath -Path $previousLive
        Assert-ManagedPath -Path $liveRoot
        Move-Item -LiteralPath $previousLive -Destination $liveRoot
    }
    throw
}

[pscustomobject]@{
    LivePath = $liveRoot
    ManifestPath = Join-Path $liveRoot $markerName
    Configuration = 'Release'
    LaunchArguments = '--live'
    FixturesIncluded = $false
    ClientOpened = $false
    QQStarted = $false
    ArchiveRead = $false
    FreeBytesAfter = [IO.DriveInfo]::new('D').AvailableFreeSpace
    ShortcutPath = $shortcutPath
    RuntimePath = $dotnetExe
    NativeEntryPath = $liveExe
    InstalledFiles = $installedManifest.Count
    BuildBytes = $buildBytes
    PreviousLiveBytes = $previousBytes
    RequiredFreeBytes = $requiredLiveBytes
    BackupPath = $installBackup
    PreviousLivePreserved = $hadLive
    PreviousShortcutPreserved = $hadShortcut
}
