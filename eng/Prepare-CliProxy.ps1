[CmdletBinding()]
param()
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
Import-Module (Join-Path $PSScriptRoot 'DDrivePolicy.psm1') -Force
$runtimeRoot = 'D:\QQ-AI-Assistant'
$volume = & (Join-Path $PSScriptRoot 'Verify-DDrive.ps1') -MinimumFreeBytes 2GB -AsJson | ConvertFrom-Json
$version = '8.0.33'
$dependency = Join-Path $runtimeRoot "ThirdParty\CLIProxyAPI\$version"
$bundle = Join-Path $dependency 'bundle'
$archive = Join-Path $dependency "CLIProxyAPI_${version}_windows_amd64.zip"
$url = "https://github.com/router-for-me/CLIProxyAPI/releases/download/v$version/CLIProxyAPI_${version}_windows_amd64.zip"
$expectedHash = '6A1E04025710F01C528B88C4AE26EA1A332AABC27C7387AE3527107B9096F8A5'
function Assert-ProxyTarget([string]$Path) {
    Assert-DDriveVolumeIdentityCurrent -ExpectedVolumeId $volume.VolumeUniqueId
    Assert-DDrivePathChain -Root $runtimeRoot -Candidate $Path
    if (Test-Path -LiteralPath $Path) { Assert-DDriveManagedChildAcl -Root $runtimeRoot -Path $Path }
}
foreach ($path in @($dependency, $bundle, (Join-Path $dependency 'runtime'), (Join-Path $dependency 'runtime\auth'))) {
    Assert-ProxyTarget $path
    [void][IO.Directory]::CreateDirectory($path)
    Assert-ProxyTarget $path
}
if (-not (Test-Path -LiteralPath $archive)) {
    $partial = $archive + '.' + [Guid]::NewGuid().ToString('N') + '.partial'
    Assert-ProxyTarget $partial
    & curl.exe --fail --silent --show-error --location --proto '=https' --proto-redir '=https' --tlsv1.2 --connect-timeout 20 --max-time 180 --retry 2 --output $partial $url
    if ($LASTEXITCODE -ne 0) { throw 'CLIProxyAPI download failed; bounded partial file retained on D.' }
    if ((Get-Item -LiteralPath $partial).Length -ne 23809239 -or (Get-FileHash -LiteralPath $partial -Algorithm SHA256).Hash -cne $expectedHash) { throw 'Pinned release verification failed.' }
    Assert-ProxyTarget $archive
    [IO.File]::Move($partial, $archive)
}
Assert-ProxyTarget $archive
if ((Get-Item -LiteralPath $archive).Length -ne 23809239 -or (Get-FileHash -LiteralPath $archive -Algorithm SHA256).Hash -cne $expectedHash) { throw 'Existing CLIProxyAPI archive differs from pinned official release.' }
$zip = [IO.Compression.ZipFile]::OpenRead($archive)
try {
    $files = [Collections.Generic.List[object]]::new()
    $names = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
    $expanded = 0L
    foreach ($entry in $zip.Entries) {
        $relative = $entry.FullName.Replace('/', '\')
        if ([string]::IsNullOrWhiteSpace($relative) -or [IO.Path]::IsPathRooted($relative) -or $relative.Contains(':') -or
            @($relative.Split('\') | Where-Object { $_ -in @('.', '..') }).Count -gt 0 -or -not $names.Add($relative) -or
            ((($entry.ExternalAttributes -shr 16) -band 0xF000) -eq 0xA000)) { throw 'Unsafe release archive entry.' }
        if ($relative.EndsWith('\')) { continue }
        $expanded += $entry.Length
        if ($expanded -gt 150MB -or $files.Count -ge 64) { throw 'Release exceeds extraction limits.' }
        $source = $entry.Open()
        try { $hash = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($source)) }
        finally { $source.Dispose() }
        $target = Join-Path $bundle $relative
        Assert-ProxyTarget $target
        if (-not (Test-Path -LiteralPath $target)) {
            [void][IO.Directory]::CreateDirectory((Split-Path -Parent $target))
            Assert-ProxyTarget $target
            $source = $entry.Open()
            $destination = [IO.File]::Open($target, [IO.FileMode]::CreateNew, [IO.FileAccess]::Write, [IO.FileShare]::None)
            try { $source.CopyTo($destination) } finally { $destination.Dispose(); $source.Dispose() }
        }
        Assert-ProxyTarget $target
        if ((Get-Item -LiteralPath $target).Length -ne $entry.Length -or (Get-FileHash -LiteralPath $target -Algorithm SHA256).Hash -cne $hash) { throw 'Extracted release differs from archive.' }
        $files.Add([pscustomobject]@{Path=$relative;Bytes=$entry.Length;Sha256=$hash})
    }
    if (@($files | Where-Object { $_.Path -ieq 'cli-proxy-api.exe' }).Count -ne 1) { throw 'Expected CLIProxyAPI binary missing.' }
    Assert-DDriveTreeHasNoReparse -Root $runtimeRoot -Tree $bundle
    if (@(Get-ChildItem -LiteralPath $bundle -Recurse -File -Force).Count -ne $files.Count) { throw 'Bundle contains unexpected files.' }
    $manifest = Join-Path $dependency 'artifact.json'
    Assert-ProxyTarget $manifest
    if (-not (Test-Path -LiteralPath $manifest)) {
        $metadata = [ordered]@{Schema='qq-ai-cliproxy-artifact/v1';Version=$version;SourceUrl=$url;ArchiveSha256=$expectedHash;Files=@($files)}
        [IO.File]::WriteAllText($manifest, ($metadata | ConvertTo-Json -Depth 5), [Text.UTF8Encoding]::new($false))
        Assert-ProxyTarget $manifest
    }
    [pscustomobject]@{Prepared=$true;Version=$version;BundlePath=$bundle;ArchiveSha256=$expectedHash;Files=$files.Count;Started=$false;CredentialsRead=$false} | ConvertTo-Json
}
finally { $zip.Dispose() }
