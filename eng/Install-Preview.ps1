[CmdletBinding()]
param()

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
Import-Module (Join-Path $PSScriptRoot 'DDrivePolicy.psm1') -Force

$runtimeRoot = 'D:\QQ-AI-Assistant'
$buildRoot = Join-Path $runtimeRoot 'Build\bin\QqAiAssistant.App\Debug\net10.0-windows10.0.19041.0'
$previewRoot = Join-Path $runtimeRoot 'App\Preview'
$backupRoot = Join-Path $runtimeRoot 'App\PreviewBackups'
$dotnetExe = Join-Path $runtimeRoot 'Toolchain\dotnet\dotnet.exe'
$hostModelPath = Join-Path $runtimeRoot 'Toolchain\dotnet\sdk\10.0.400\Microsoft.NET.HostModel.dll'
$appHostTemplate = Join-Path $runtimeRoot 'Toolchain\dotnet\packs\Microsoft.NETCore.App.Host.win-x64\10.0.11\runtimes\win-x64\native\apphost.exe'
$repoRoot = Split-Path -Parent $PSScriptRoot
$markerName = '.qq-ai-preview.json'
$shortcutName = '南大 QQ AI 学业助手（演示版）.lnk'
$previewDll = Join-Path $previewRoot 'QqAiAssistant.App.dll'
$previewExe = Join-Path $previewRoot 'QqAiAssistant.App.exe'
$previewIcon = Join-Path $previewRoot 'Assets\Brand\nju-app.ico'
$shortcutArguments = ''
$legacyShortcutArguments = '"' + $previewDll + '"'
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
        throw "Preview file count differs from its verified manifest: $Directory"
    }

    $expectedByPath = [Collections.Generic.Dictionary[string, object]]::new([StringComparer]::OrdinalIgnoreCase)
    foreach ($entry in $Expected) {
        $entryPath = [string]$entry.Path
        if ([string]::IsNullOrWhiteSpace($entryPath) -or
            [IO.Path]::IsPathRooted($entryPath) -or
            $entryPath.Split('\') -contains '..' -or
            -not $expectedByPath.TryAdd($entryPath, $entry)) {
            throw 'Preview manifest contains an invalid or duplicate relative path.'
        }
    }

    foreach ($file in $actual) {
        $expectedFile = $null
        if (-not $expectedByPath.TryGetValue($file.Path, [ref]$expectedFile) -or
            [long]$expectedFile.Length -ne $file.Length -or
            [string]$expectedFile.Sha256 -ine $file.Sha256) {
            throw "Preview contains an unknown or modified file; nothing will be overwritten: $($file.Path)"
        }
    }
}

function Assert-ExistingPreview {
    if (-not (Test-Path -LiteralPath $previewRoot)) {
        return
    }

    Assert-ManagedPath -Path $previewRoot
    if (-not (Get-Item -LiteralPath $previewRoot -Force).PSIsContainer) {
        throw 'The preview path is occupied by a file.'
    }
    Assert-DDriveTreeHasNoReparse -Root $runtimeRoot -Tree $previewRoot
    if (@(Get-ChildItem -LiteralPath $previewRoot -Force).Count -eq 0) {
        return
    }

    $markerPath = Join-Path $previewRoot $markerName
    if (-not (Test-Path -LiteralPath $markerPath -PathType Leaf)) {
        throw 'An existing preview has no installation manifest. Preserve it manually before installing.'
    }
    $marker = Get-Content -LiteralPath $markerPath -Raw | ConvertFrom-Json
    if ($marker.Schema -cne 'qq-ai-preview/v1' -or
        $marker.PreviewPath -cne $previewRoot -or
        $marker.BuildPath -cne $buildRoot) {
        throw 'The existing preview does not have a recognized installation manifest.'
    }
    Assert-ManifestMatches -Directory $previewRoot -Expected @($marker.Files)
}

function Assert-OwnedShortcut {
    param([Parameter(Mandatory)][object]$Shell)

    if (-not (Test-Path -LiteralPath $shortcutPath)) {
        return
    }
    $shortcutItem = Get-Item -LiteralPath $shortcutPath -Force
    if ($shortcutItem.PSIsContainer -or
        ($shortcutItem.Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0) {
        throw 'The desktop shortcut path is occupied by an unexpected item.'
    }
    $existing = $Shell.CreateShortcut($shortcutPath)
    $isNativeEntry = $existing.TargetPath -ieq $previewExe -and
        $existing.Arguments -ceq $shortcutArguments
    $isLegacyEntry = $existing.TargetPath -ieq $dotnetExe -and
        $existing.Arguments -ceq $legacyShortcutArguments
    if ((-not $isNativeEntry -and -not $isLegacyEntry) -or
        $existing.WorkingDirectory -ine $previewRoot) {
        throw 'A different shortcut already uses this name; nothing will be overwritten.'
    }
}

$verification = & (Join-Path $PSScriptRoot 'Verify-DDrive.ps1') -MinimumFreeBytes 2GB -AsJson |
    ConvertFrom-Json
foreach ($path in @($buildRoot, $previewRoot, $backupRoot, $dotnetExe, $hostModelPath, $appHostTemplate)) {
    Assert-ManagedPath -Path $path
}
Assert-DDriveTreeHasNoReparse -Root $runtimeRoot -Tree $buildRoot

$requiredBuildFiles = @(
    'QqAiAssistant.App.dll',
    'QqAiAssistant.App.deps.json',
    'QqAiAssistant.App.runtimeconfig.json',
    'Assets\Brand\nju-app.ico',
    'Fixtures\academic-group.ndjson',
    'Fixtures\ui-extra-groups.ndjson')
foreach ($relativePath in $requiredBuildFiles) {
    $buildPath = Join-Path $buildRoot $relativePath
    if (-not (Test-Path -LiteralPath $buildPath -PathType Leaf)) {
        throw "The verified Debug build is incomplete: $relativePath"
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

# Only the two repository-owned, wholly fictional fixture files may be installed.
$fixtureFiles = @(Get-ChildItem -LiteralPath (Join-Path $buildRoot 'Fixtures') -Recurse -File -Force)
if ($fixtureFiles.Count -ne 2 -or
    @($fixtureFiles | Where-Object {
        [IO.Path]::GetRelativePath((Join-Path $buildRoot 'Fixtures'), $_.FullName) -notin
            @('academic-group.ndjson', 'ui-extra-groups.ndjson')
    }).Count -ne 0) {
    throw 'The Debug fixture directory contains files outside the two approved fictional samples.'
}
foreach ($fixtureName in @('academic-group.ndjson', 'ui-extra-groups.ndjson')) {
    $sourceFixture = Join-Path $repoRoot "tests\Fixtures\SanitizedMessages\$fixtureName"
    $buildFixture = Join-Path $buildRoot "Fixtures\$fixtureName"
    if ((Get-FileHash -LiteralPath $sourceFixture -Algorithm SHA256).Hash -cne
        (Get-FileHash -LiteralPath $buildFixture -Algorithm SHA256).Hash) {
        throw "Debug fixture differs from the reviewed source: $fixtureName"
    }
}
$runtimeConfig = Get-Content -LiteralPath (Join-Path $buildRoot 'QqAiAssistant.App.runtimeconfig.json') -Raw |
    ConvertFrom-Json
if ($runtimeConfig.runtimeOptions.tfm -cne 'net10.0' -or
    @($runtimeConfig.runtimeOptions.frameworks | Where-Object name -eq 'Microsoft.WindowsDesktop.App').Count -ne 1) {
    throw 'The Debug output does not identify the expected desktop runtime.'
}
Assert-ExistingPreview
$shell = New-Object -ComObject WScript.Shell
Assert-OwnedShortcut -Shell $shell

# A preview update retains the previous directory by rename; reserve enough
# for staging, the small guide/manifest/shortcut, and a full prior-version copy
# should recovery require one. This is independent of fresh SDK installation.
$buildBytes = [long](Get-ChildItem -LiteralPath $buildRoot -Recurse -File -Force |
    Measure-Object -Property Length -Sum).Sum
$previousBytes = if (Test-Path -LiteralPath $previewRoot -PathType Container) {
    [long](Get-ChildItem -LiteralPath $previewRoot -Recurse -File -Force |
        Measure-Object -Property Length -Sum).Sum
}
else {
    0L
}
$requiredPreviewBytes = [Math]::Max([long]2GB, $buildBytes + $previousBytes + [long]256MB)
$availablePreviewBytes = [IO.DriveInfo]::new('D').AvailableFreeSpace
if ($availablePreviewBytes -lt $requiredPreviewBytes) {
    throw "D: needs $requiredPreviewBytes free bytes for preview staging and recovery; only $availablePreviewBytes are available."
}

$runningPreview = @(Get-CimInstance -ClassName Win32_Process |
    Where-Object {
        ($_.ExecutablePath -and $_.ExecutablePath -ieq (Join-Path $previewRoot 'QqAiAssistant.App.exe')) -or
        ($_.Name -ieq 'dotnet.exe' -and $_.CommandLine -and $_.CommandLine.Contains($previewDll))
    })
if ($runningPreview.Count -gt 0) {
    throw 'Close the running preview window before updating it.'
}

$installId = [DateTime]::UtcNow.ToString('yyyyMMdd-HHmmss') + '-' + [Guid]::NewGuid().ToString('N')
$stagingRoot = Join-Path $runtimeRoot "App\.preview-staging-$installId"
$installBackup = Join-Path $backupRoot $installId
$previousPreview = Join-Path $installBackup 'Preview'
$shortcutBackup = Join-Path $installBackup $shortcutName
$failedPreview = Join-Path $installBackup 'FailedPreview'
foreach ($path in @($stagingRoot, $installBackup, $previousPreview, $shortcutBackup, $failedPreview)) {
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
$launcherTemp = Join-Path $runtimeRoot 'Temp\preview-launcher'
Assert-ManagedPath -Path $launcherTemp
New-Item -ItemType Directory -Path $launcherTemp -Force | Out-Null
Assert-ManagedPath -Path $launcherTemp
$savedPreviewTemp = $env:TEMP
$savedPreviewTmp = $env:TMP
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
            throw 'The generated preview launcher is not a Windows GUI entry.'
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
    $env:TEMP = $savedPreviewTemp
    $env:TMP = $savedPreviewTmp
}

$guideSource = Join-Path $repoRoot 'docs\user-guide.md'
$guideDestination = Join-Path $stagingRoot '使用说明.md'
[IO.File]::Copy($guideSource, $guideDestination, $false)
$installedManifest = @(Get-FileManifest -Directory $stagingRoot)
$marker = [ordered]@{
    Schema = 'qq-ai-preview/v1'
    PreviewPath = $previewRoot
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
Assert-ExistingPreview
Assert-OwnedShortcut -Shell $shell

New-Item -ItemType Directory -Path $installBackup | Out-Null
Assert-ManagedPath -Path $installBackup
$hadPreview = Test-Path -LiteralPath $previewRoot
$hadShortcut = Test-Path -LiteralPath $shortcutPath
if ($hadShortcut) {
    [IO.File]::Copy($shortcutPath, $shortcutBackup, $false)
}
$previewMoved = $false
$previewInstalled = $false
$shortcutTouched = $false
try {
    if ($hadPreview) {
        Assert-ManagedPath -Path $previewRoot
        Assert-ManagedPath -Path $previousPreview
        Move-Item -LiteralPath $previewRoot -Destination $previousPreview
        $previewMoved = $true
    }
    Assert-ManagedPath -Path $stagingRoot
    Assert-ManagedPath -Path $previewRoot
    Move-Item -LiteralPath $stagingRoot -Destination $previewRoot
    $previewInstalled = $true
    Assert-ManifestMatches -Directory $previewRoot -Expected $installedManifest
    Assert-DDriveManagedTreeAcl -Root $runtimeRoot

    $shortcut = $shell.CreateShortcut($shortcutPath)
    $shortcut.TargetPath = $previewExe
    $shortcut.Arguments = $shortcutArguments
    $shortcut.WorkingDirectory = $previewRoot
    $shortcut.IconLocation = "$previewIcon,0"
    $shortcut.Description = '南大紫个人学业工具：查看完全虚构的演示群消息。'
    $shortcut.WindowStyle = 1
    $shortcutTouched = $true
    $shortcut.Save()
    $readback = $shell.CreateShortcut($shortcutPath)
    if ($readback.TargetPath -ine $previewExe -or
        $readback.Arguments -cne $shortcutArguments -or
        $readback.WorkingDirectory -ine $previewRoot -or
        $readback.IconLocation -ine "$previewIcon,0" -or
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
    if ($previewInstalled -and (Test-Path -LiteralPath $previewRoot)) {
        Assert-ManagedPath -Path $previewRoot
        Assert-ManagedPath -Path $failedPreview
        Move-Item -LiteralPath $previewRoot -Destination $failedPreview
    }
    if ($previewMoved -and (Test-Path -LiteralPath $previousPreview)) {
        Assert-ManagedPath -Path $previousPreview
        Assert-ManagedPath -Path $previewRoot
        Move-Item -LiteralPath $previousPreview -Destination $previewRoot
    }
    throw
}

[pscustomobject]@{
    PreviewPath = $previewRoot
    ShortcutPath = $shortcutPath
    RuntimePath = $dotnetExe
    NativeEntryPath = $previewExe
    InstalledFiles = $installedManifest.Count
    BuildBytes = $buildBytes
    PreviousPreviewBytes = $previousBytes
    RequiredFreeBytes = $requiredPreviewBytes
    BackupPath = $installBackup
    PreviousPreviewPreserved = $hadPreview
    PreviousShortcutPreserved = $hadShortcut
}
