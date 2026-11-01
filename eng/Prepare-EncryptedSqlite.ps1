[CmdletBinding()]
param()

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
Import-Module (Join-Path $PSScriptRoot 'DDrivePolicy.psm1') -Force

# This prepares a pinned dependency only; it never loads or executes the DLL.
# Real message storage still uses the independent 15 GiB production preflight.
$runtimeRoot = 'D:\QQ-AI-Assistant'
$dependencyRoot = Join-Path $runtimeRoot 'ThirdParty\SQLite3MC\2.6.1'
$nativeRoot = Join-Path $dependencyRoot 'native'
$archiveName = 'sqlite3mc-2.6.1-sqlite-3.54.0-win64.zip'
$archiveUrl = "https://github.com/utelle/SQLite3MultipleCiphers/releases/download/v2.6.1/$archiveName"
$archiveSha256 = '0183b85d2abc9e3418abd92736cb71355b2bc933f6cda6b56f91653e6628cd74'
$archiveBytes = 6726589L
$licenseUrl = 'https://raw.githubusercontent.com/utelle/SQLite3MultipleCiphers/v2.6.1/LICENSE'
$licenseSha256 = '39205ec18e0f25f56c62d3bda9768e7509b63a74ba58beb7442903dfc81c247a'
$archivePath = Join-Path $dependencyRoot $archiveName
$licensePath = Join-Path $dependencyRoot 'LICENSE'
$manifestPath = Join-Path $dependencyRoot 'artifact.json'
$verification = & (Join-Path $PSScriptRoot 'Verify-DDrive.ps1') -MinimumFreeBytes 2GB -AsJson |
    ConvertFrom-Json

function Assert-DependencyPath {
    param([Parameter(Mandatory)][string]$Path)
    Assert-DDriveVolumeIdentityCurrent -ExpectedVolumeId $verification.VolumeUniqueId
    Assert-DDrivePathChain -Root $runtimeRoot -Candidate $Path
    if (Test-Path -LiteralPath $Path) {
        Assert-DDriveManagedChildAcl -Root $runtimeRoot -Path $Path
    }
}

function Get-VerifiedDependencyFile {
    param(
        [Parameter(Mandatory)][string]$Url,
        [Parameter(Mandatory)][string]$Destination,
        [Parameter(Mandatory)][string]$Sha256,
        [long]$ExpectedBytes = 0)

    Assert-DependencyPath -Path $Destination
    if (-not (Test-Path -LiteralPath $Destination)) {
        $partial = "$Destination.$([Guid]::NewGuid().ToString('N')).partial"
        Assert-DependencyPath -Path $partial
        $curl = Get-Command curl.exe -ErrorAction Stop
        & $curl.Source --fail --show-error --silent --location --proto '=https' --proto-redir '=https' `
            --tlsv1.2 --connect-timeout 20 --max-time 120 --retry 2 --output $partial $Url
        if ($LASTEXITCODE -ne 0) {
            throw "Dependency download failed; partial file is preserved on D: ($partial)."
        }
        Assert-DependencyPath -Path $partial
        if (($ExpectedBytes -gt 0 -and (Get-Item -LiteralPath $partial).Length -ne $ExpectedBytes) -or
            (Get-FileHash -LiteralPath $partial -Algorithm SHA256).Hash -ine $Sha256) {
            throw "Dependency integrity check failed; rejected file is preserved on D: ($partial)."
        }
        [IO.File]::Move($partial, $Destination)
    }
    Assert-DependencyPath -Path $Destination
    $item = Get-Item -LiteralPath $Destination
    if ($item.PSIsContainer -or
        ($ExpectedBytes -gt 0 -and $item.Length -ne $ExpectedBytes) -or
        (Get-FileHash -LiteralPath $Destination -Algorithm SHA256).Hash -ine $Sha256) {
        throw "Existing dependency file differs from the pinned release: $Destination"
    }
}

Assert-DependencyPath -Path $dependencyRoot
New-Item -ItemType Directory -Path $dependencyRoot -Force | Out-Null
Assert-DependencyPath -Path $dependencyRoot
Assert-DDriveTreeHasNoReparse -Root $runtimeRoot -Tree $dependencyRoot
Get-VerifiedDependencyFile -Url $archiveUrl -Destination $archivePath -Sha256 $archiveSha256 -ExpectedBytes $archiveBytes
Get-VerifiedDependencyFile -Url $licenseUrl -Destination $licensePath -Sha256 $licenseSha256

$zip = [IO.Compression.ZipFile]::OpenRead($archivePath)
try {
    $entries = [Collections.Generic.List[object]]::new()
    $names = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
    $expandedBytes = 0L
    foreach ($entry in $zip.Entries) {
        $relative = $entry.FullName.Replace('/', '\')
        if ([string]::IsNullOrWhiteSpace($relative) -or
            [IO.Path]::IsPathRooted($relative) -or $relative.Contains(':') -or
            @($relative.Split('\') | Where-Object { $_ -in @('..', '.') }).Count -gt 0 -or
            -not $names.Add($relative)) {
            throw "Dependency archive contains an invalid or duplicate path: $relative"
        }
        # Reject Unix symlinks even when the current extractor would create a file.
        if ((($entry.ExternalAttributes -shr 16) -band 0xF000) -eq 0xA000) {
            throw "Dependency archive contains a symbolic link: $relative"
        }
        if ($relative.EndsWith('\')) { continue }
        $expandedBytes += $entry.Length
        if ($expandedBytes -gt 128MB -or $entries.Count -ge 256) {
            throw 'Dependency archive exceeds its small native-library footprint.'
        }
        $stream = $entry.Open()
        try {
            $hash = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($stream)).ToLowerInvariant()
        }
        finally { $stream.Dispose() }
        $entries.Add([pscustomobject]@{ Path = $relative; Length = $entry.Length; Sha256 = $hash; Entry = $entry })
    }
    if ($entries.Count -eq 0 -or
        @($entries | Where-Object { $_.Path -match '(^|\\)sqlite3mc_x64\.dll$' }).Count -ne 1) {
        throw 'The pinned archive is missing its expected Windows x64 SQLite3MC DLL.'
    }

    $installedNow = $false
    if (Test-Path -LiteralPath $nativeRoot) {
        Assert-DependencyPath -Path $nativeRoot
        Assert-DDriveTreeHasNoReparse -Root $runtimeRoot -Tree $nativeRoot
        $actualFiles = @(Get-ChildItem -LiteralPath $nativeRoot -Recurse -File -Force)
        if ($actualFiles.Count -ne $entries.Count) {
            throw 'Existing native dependency has extra or missing files; it will be preserved.'
        }
        foreach ($expected in $entries) {
            $destination = Join-Path $nativeRoot $expected.Path
            Assert-DependencyPath -Path $destination
            if (-not (Test-Path -LiteralPath $destination -PathType Leaf) -or
                (Get-Item -LiteralPath $destination).Length -ne $expected.Length -or
                (Get-FileHash -LiteralPath $destination -Algorithm SHA256).Hash -ine $expected.Sha256) {
                throw "Existing native dependency differs from the verified archive: $($expected.Path)"
            }
        }
    }
    else {
        $stage = Join-Path $dependencyRoot ".native-stage-$([Guid]::NewGuid().ToString('N'))"
        Assert-DependencyPath -Path $stage
        New-Item -ItemType Directory -Path $stage | Out-Null
        foreach ($expected in $entries) {
            $destination = Join-Path $stage $expected.Path
            Assert-DependencyPath -Path $destination
            $parent = Split-Path -Parent $destination
            New-Item -ItemType Directory -Path $parent -Force | Out-Null
            Assert-DependencyPath -Path $parent
            $inputStream = $expected.Entry.Open()
            $outputStream = [IO.File]::Open($destination, [IO.FileMode]::CreateNew, [IO.FileAccess]::Write, [IO.FileShare]::None)
            try { $inputStream.CopyTo($outputStream) }
            finally { $outputStream.Dispose(); $inputStream.Dispose() }
            if ((Get-FileHash -LiteralPath $destination -Algorithm SHA256).Hash -ine $expected.Sha256) {
                throw "Native extraction hash mismatch; staged data is preserved on D: ($stage)."
            }
        }
        Assert-DDriveTreeHasNoReparse -Root $runtimeRoot -Tree $stage
        Assert-DDriveManagedTreeAcl -Root $runtimeRoot
        Assert-DependencyPath -Path $nativeRoot
        Move-Item -LiteralPath $stage -Destination $nativeRoot
        $installedNow = $true
    }

    $manifest = [ordered]@{
        Schema = 'qq-ai-native-dependency/v1'
        Library = 'SQLite3MultipleCiphers'
        Version = '2.6.1'
        SQLiteVersion = '3.54.0'
        Architecture = 'win-x64'
        SourceUrl = $archiveUrl
        ArchiveSha256 = $archiveSha256
        LicenseSha256 = $licenseSha256
        NativeCodeExecuted = $false
        Files = @($entries | Select-Object Path, Length, Sha256)
    }
    Assert-DependencyPath -Path $manifestPath
    if (-not (Test-Path -LiteralPath $manifestPath)) {
        [IO.File]::WriteAllText($manifestPath, ($manifest | ConvertTo-Json -Depth 6), [Text.UTF8Encoding]::new($false))
    }
    else {
        $existingManifest = Get-Content -LiteralPath $manifestPath -Raw | ConvertFrom-Json
        if ($existingManifest.Schema -cne $manifest.Schema -or
            $existingManifest.ArchiveSha256 -cne $archiveSha256 -or
            $existingManifest.SourceUrl -cne $archiveUrl) {
            throw 'Existing dependency provenance manifest differs; it will be preserved.'
        }
    }
    Assert-DDriveManagedTreeAcl -Root $runtimeRoot
    Assert-DependencyPath -Path $nativeRoot
    $dll = $entries | Where-Object { $_.Path -match '(^|\\)sqlite3mc_x64\.dll$' }
    [pscustomobject]@{
        Version = '2.6.1'
        NativeDll = Join-Path $nativeRoot $dll.Path
        NativeDllSha256 = $dll.Sha256
        Manifest = $manifestPath
        License = $licensePath
        InstalledNow = $installedNow
        NativeCodeExecuted = $false
        ExpandedBytes = $expandedBytes
    }
}
finally { $zip.Dispose() }
