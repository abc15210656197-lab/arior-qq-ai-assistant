[CmdletBinding()]
param()

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
Import-Module (Join-Path $PSScriptRoot 'DDrivePolicy.psm1') -Force
Import-Module (Join-Path $PSScriptRoot 'NapCatLoginStagePatch.psm1') -Force
$spec = Get-NapCatLoginStagePatchSpec
$runtimeRoot = 'D:\QQ-AI-Assistant'
$dependencyRoot = Join-Path $runtimeRoot 'ThirdParty\NapCat\4.18.38'
$archivePath = Join-Path $dependencyRoot 'NapCat.Shell.zip'
$upstreamManifestPath = Join-Path $dependencyRoot 'artifact.json'
$derivedRoot = Join-Path $dependencyRoot 'login-stages-v2'
$bundleRoot = Join-Path $derivedRoot 'bundle'
$manifestPath = Join-Path $derivedRoot 'artifact.json'
$verification = & (Join-Path $PSScriptRoot 'Verify-DDrive.ps1') -MinimumFreeBytes 5GB -AsJson | ConvertFrom-Json

function Assert-StageTarget([string]$Path) {
    Assert-DDrivePathChain -Root $runtimeRoot -Candidate $Path
    if (Test-Path -LiteralPath $Path) { Assert-DDriveManagedChildAcl -Root $runtimeRoot -Path $Path }
}
function Assert-StageVolume {
    Assert-DDriveVolumeIdentityCurrent -ExpectedVolumeId $verification.VolumeUniqueId
}
function Assert-StageBatchVolume {
    param([ValidateRange(0,2147483647)][int]$Processed,[switch]$Final)
    if ($Final -or $Processed % 32 -eq 0) { Assert-StageVolume }
}
function Get-EntryMap([object[]]$Entries) {
    $map = [Collections.Generic.Dictionary[string,object]]::new([StringComparer]::OrdinalIgnoreCase)
    foreach ($entry in $Entries) {
        $relative = [string]$entry.Path
        if ([string]::IsNullOrWhiteSpace($relative) -or [IO.Path]::IsPathRooted($relative) -or $relative.Contains(':') -or
            @($relative.Split('\') | Where-Object { $_ -in @('', '.', '..') }).Count -or $map.ContainsKey($relative)) {
            throw 'Invalid derived inventory path.'
        }
        if ([long]$entry.Bytes -lt 0 -or [string]$entry.Sha256 -cnotmatch '^[A-Fa-f0-9]{64}$') { throw 'Invalid derived inventory shape.' }
        $map.Add($relative,$entry)
    }
    $map
}
function Assert-InventoryEqual([object[]]$Expected,[object[]]$Actual) {
    $left = Get-EntryMap $Expected
    $right = Get-EntryMap $Actual
    if ($left.Count -ne $spec.FileCount -or $right.Count -ne $left.Count) { throw 'Derived inventory count mismatch.' }
    foreach ($path in $left.Keys) {
        if (-not $right.ContainsKey($path) -or [long]$left[$path].Bytes -ne [long]$right[$path].Bytes -or
            [string]$left[$path].Sha256 -ine [string]$right[$path].Sha256) { throw 'Derived inventory content mismatch.' }
    }
}
function Assert-DerivedBundle([string]$Root,[object[]]$Expected) {
    Assert-StageBatchVolume 0
    Assert-StageTarget $Root
    Assert-DDriveTreeHasNoReparse -Root $runtimeRoot -Tree $Root
    $actual = [Collections.Generic.List[object]]::new()
    foreach ($file in @(Get-ChildItem -LiteralPath $Root -File -Recurse -Force)) {
        Assert-StageTarget $file.FullName
        $actual.Add([pscustomobject]@{Path=[IO.Path]::GetRelativePath($Root,$file.FullName);Bytes=$file.Length;
            Sha256=(Get-FileHash -LiteralPath $file.FullName -Algorithm SHA256).Hash})
        Assert-StageBatchVolume $actual.Count
    }
    Assert-InventoryEqual $Expected $actual.ToArray()
    Assert-StageBatchVolume $actual.Count -Final
}
function Assert-DerivedManifest([string]$Path,[object[]]$Original,[object[]]$Effective) {
    Assert-StageVolume
    Assert-StageTarget $Path
    if ((Get-Item -LiteralPath $Path).Length -gt 1MB) { throw 'Derived manifest is too large.' }
    $manifest = Get-Content -LiteralPath $Path -Raw | ConvertFrom-Json -Depth 10
    if ($manifest.Schema -cne 'qqai-napcat-derived/v1' -or $manifest.UpstreamVersion -cne $spec.UpstreamVersion -or
        $manifest.PatchVersion -cne $spec.PatchVersion -or $manifest.UpstreamArchiveSha256 -ine $spec.ArchiveSha256 -or
        $manifest.PatchedPath -cne 'napcat.mjs' -or [long]$manifest.PreimageBytes -ne $spec.SourceBytes -or
        $manifest.PreimageSha256 -ine $spec.SourceSha256 -or [long]$manifest.PostimageBytes -ne $spec.EffectiveBytes -or
        $manifest.PostimageSha256 -ine $spec.EffectiveSha256 -or $manifest.PreparedOnly -ne $true) { throw 'Derived manifest identity mismatch.' }
    Assert-InventoryEqual $Original @($manifest.UpstreamFiles)
    Assert-InventoryEqual $Effective @($manifest.EffectiveFiles)
    Assert-StageVolume
}

# Preparation never starts QQ, grants a query scope, or rewrites the upstream installation.
Assert-StageVolume
foreach ($path in @($dependencyRoot,$archivePath,$upstreamManifestPath,$derivedRoot,$bundleRoot,$manifestPath)) { Assert-StageTarget $path }
if ((Get-Item -LiteralPath $archivePath).Length -ne $spec.ArchiveBytes -or
    (Get-FileHash -LiteralPath $archivePath -Algorithm SHA256).Hash -ine $spec.ArchiveSha256) { throw 'The archive is not the pinned upstream release.' }
Assert-StageVolume
$zip = [IO.Compression.ZipFile]::OpenRead($archivePath)
try {
    $original = [Collections.Generic.List[object]]::new()
    $effective = [Collections.Generic.List[object]]::new()
    $names = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
    $expanded = 0L
    $patchedBytes = $null
    Assert-StageBatchVolume 0
    foreach ($entry in $zip.Entries) {
        $relative = $entry.FullName.Replace('/','\')
        if ([string]::IsNullOrWhiteSpace($relative) -or [IO.Path]::IsPathRooted($relative) -or $relative.Contains(':') -or
            @($relative.Split('\') | Where-Object { $_ -in @('.', '..') }).Count -or -not $names.Add($relative) -or
            ((($entry.ExternalAttributes -shr 16) -band 0xF000) -eq 0xA000)) { throw 'Unsafe pinned archive entry.' }
        if ($relative.EndsWith('\')) { continue }
        $expanded += $entry.Length
        if ($expanded -gt 512MB -or $original.Count -ge $spec.FileCount) { throw 'Pinned archive exceeds expected limits.' }
        $stream = $entry.Open()
        try { $hash = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($stream)) }
        finally { $stream.Dispose() }
        $original.Add([pscustomobject]@{Path=$relative;Bytes=$entry.Length;Sha256=$hash;Entry=$entry})
        if ($relative -ceq 'napcat.mjs') {
            $stream = $entry.Open()
            try { $memory = [IO.MemoryStream]::new(); try { $stream.CopyTo($memory); $patchedBytes = ConvertTo-NapCatLoginStageSource $memory.ToArray() } finally { $memory.Dispose() } }
            finally { $stream.Dispose() }
            $effective.Add([pscustomobject]@{Path=$relative;Bytes=$spec.EffectiveBytes;Sha256=$spec.EffectiveSha256})
        } else { $effective.Add([pscustomobject]@{Path=$relative;Bytes=$entry.Length;Sha256=$hash}) }
        Assert-StageBatchVolume $original.Count
    }
    Assert-StageBatchVolume $original.Count -Final
    if ($original.Count -ne $spec.FileCount -or $null -eq $patchedBytes) { throw 'Pinned archive file set mismatch.' }
    if ((Get-Item -LiteralPath $upstreamManifestPath).Length -gt 1MB) { throw 'Upstream manifest too large.' }
    $upstream = Get-Content -LiteralPath $upstreamManifestPath -Raw | ConvertFrom-Json -Depth 8
    if ($upstream.Version -cne $spec.UpstreamVersion -or $upstream.ArchiveSha256 -ine $spec.ArchiveSha256) { throw 'Upstream manifest identity mismatch.' }
    Assert-InventoryEqual $original.ToArray() @($upstream.Files)
    if (Test-Path -LiteralPath $derivedRoot) {
        if (-not (Test-Path -LiteralPath $bundleRoot -PathType Container) -or -not (Test-Path -LiteralPath $manifestPath -PathType Leaf) -or
            @(Get-ChildItem -LiteralPath $derivedRoot -Force).Count -ne 2) { throw 'Existing derived location has unexpected entries.' }
        Assert-DerivedBundle $bundleRoot $effective.ToArray()
        Assert-DerivedManifest $manifestPath $original.ToArray() $effective.ToArray()
    } else {
        $stageRoot = Join-Path $dependencyRoot ('.login-stages-v2-stage-' + [Guid]::NewGuid().ToString('N'))
        $stageBundle = Join-Path $stageRoot 'bundle'
        Assert-StageTarget $stageRoot
        [void][IO.Directory]::CreateDirectory($stageBundle)
        Assert-StageTarget $stageRoot
        Assert-StageTarget $stageBundle
        $copied = 0
        Assert-StageBatchVolume 0
        foreach ($entry in $original) {
            $target = Join-Path $stageBundle $entry.Path
            Assert-StageTarget $target
            $parent = Split-Path -Parent $target
            [void][IO.Directory]::CreateDirectory($parent)
            Assert-StageTarget $parent
            $output = [IO.File]::Open($target,[IO.FileMode]::CreateNew,[IO.FileAccess]::Write,[IO.FileShare]::None)
            try {
                if ($entry.Path -ceq 'napcat.mjs') { $output.Write($patchedBytes,0,$patchedBytes.Length); $output.Flush($true) }
                else { $entryInput = $entry.Entry.Open(); try { $entryInput.CopyTo($output); $output.Flush($true) } finally { $entryInput.Dispose() } }
            } finally { $output.Dispose() }
            Assert-StageTarget $target
            $expectedHash = if ($entry.Path -ceq 'napcat.mjs') { $spec.EffectiveSha256 } else { $entry.Sha256 }
            $expectedLength = if ($entry.Path -ceq 'napcat.mjs') { $spec.EffectiveBytes } else { $entry.Bytes }
            if ((Get-Item -LiteralPath $target).Length -ne $expectedLength -or
                (Get-FileHash -LiteralPath $target -Algorithm SHA256).Hash -ine $expectedHash) { throw 'Copied derived entry hash mismatch.' }
            $copied++
            Assert-StageBatchVolume $copied
        }
        Assert-StageBatchVolume $copied -Final
        Assert-DerivedBundle $stageBundle $effective.ToArray()
        $stageManifest = Join-Path $stageRoot 'artifact.json'
        Assert-StageTarget $stageManifest
        [ordered]@{
            Schema='qqai-napcat-derived/v1';UpstreamVersion=$spec.UpstreamVersion;PatchVersion=$spec.PatchVersion
            UpstreamArchiveSha256=$spec.ArchiveSha256;PatchedPath='napcat.mjs'
            PreimageBytes=$spec.SourceBytes;PreimageSha256=$spec.SourceSha256
            PostimageBytes=$spec.EffectiveBytes;PostimageSha256=$spec.EffectiveSha256
            UpstreamFiles=@($original | Select-Object Path,Bytes,Sha256);EffectiveFiles=$effective.ToArray();PreparedOnly=$true
        } | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath $stageManifest -Encoding utf8NoBOM
        Assert-DerivedManifest $stageManifest $original.ToArray() $effective.ToArray()
        Assert-StageTarget $stageRoot
        Assert-StageTarget $derivedRoot
        # Both exact absolute managed targets are checked immediately before moving.
        if ([IO.Path]::GetDirectoryName([IO.Path]::GetFullPath($stageRoot)) -cne $dependencyRoot -or
            [IO.Path]::GetFullPath($derivedRoot) -cne (Join-Path $dependencyRoot 'login-stages-v2')) { throw 'Derived promotion escaped its fixed directory.' }
        Assert-StageVolume
        [IO.Directory]::Move($stageRoot,$derivedRoot)
        Assert-StageVolume
        Assert-DerivedBundle $bundleRoot $effective.ToArray()
        Assert-DerivedManifest $manifestPath $original.ToArray() $effective.ToArray()
    }
    [pscustomobject]@{Prepared=$true;PatchVersion=$spec.PatchVersion;BundlePath=$bundleRoot;ManifestPath=$manifestPath;
        Files=$spec.FileCount;NapCatBytes=$spec.EffectiveBytes;NapCatSha256=$spec.EffectiveSha256;
        UpstreamModified=$false;QQStarted=$false;MessagesRead=$false;NewListeners=$false} | ConvertTo-Json -Compress
} finally { $zip.Dispose() }
