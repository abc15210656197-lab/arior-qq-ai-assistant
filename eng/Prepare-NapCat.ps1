[CmdletBinding()]
param()

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
Import-Module (Join-Path $PSScriptRoot 'DDrivePolicy.psm1') -Force
$runtimeRoot = 'D:\QQ-AI-Assistant'
$verification = & (Join-Path $PSScriptRoot 'Verify-DDrive.ps1') -MinimumFreeBytes 5GB -AsJson | ConvertFrom-Json
$dependencyRoot = Join-Path $runtimeRoot 'ThirdParty\NapCat\4.18.38'
$bundleRoot = Join-Path $dependencyRoot 'bundle'
$workRoot = Join-Path $dependencyRoot 'runtime'
$configRoot = Join-Path $workRoot 'config'
$stateRoot = Join-Path $runtimeRoot 'Data\State'
$archivePath = Join-Path $dependencyRoot 'NapCat.Shell.zip'
$archiveUrl = 'https://github.com/NapNeko/NapCatQQ/releases/download/v4.18.38/NapCat.Shell.zip'
$archiveHash = '735f2e633247df3ffd6e8ee8b84d7039c315b2655f5807e5f0029f93d2c30016'

function Assert-Target([string]$Path) {
    Assert-DDriveVolumeIdentityCurrent -ExpectedVolumeId $verification.VolumeUniqueId
    Assert-DDrivePathChain -Root $runtimeRoot -Candidate $Path
    if (Test-Path -LiteralPath $Path) { Assert-DDriveManagedChildAcl -Root $runtimeRoot -Path $Path }
}
foreach ($directory in @($dependencyRoot, $configRoot, $stateRoot)) {
    Assert-Target $directory
    New-Item -ItemType Directory -Path $directory -Force | Out-Null
    Assert-Target $directory
}
if (-not (Test-Path -LiteralPath $archivePath)) {
    $partial = $archivePath + '.' + [Guid]::NewGuid().ToString('N') + '.partial'
    Assert-Target $partial
    & curl.exe --fail --silent --show-error --location --proto '=https' --proto-redir '=https' --tlsv1.2 --connect-timeout 20 --max-time 120 --retry 2 --output $partial $archiveUrl
    if ($LASTEXITCODE -ne 0) { throw 'NapCat download failed; partial preserved on D.' }
    if ((Get-Item -LiteralPath $partial).Length -ne 35884742 -or (Get-FileHash -LiteralPath $partial -Algorithm SHA256).Hash -ine $archiveHash) { throw 'NapCat archive verification failed.' }
    Assert-Target $archivePath
    Move-Item -LiteralPath $partial -Destination $archivePath
}
Assert-Target $archivePath
if ((Get-Item -LiteralPath $archivePath).Length -ne 35884742 -or (Get-FileHash -LiteralPath $archivePath -Algorithm SHA256).Hash -ine $archiveHash) { throw 'Existing NapCat archive is not the pinned release.' }
$zip = [IO.Compression.ZipFile]::OpenRead($archivePath)
try {
    $entries = [Collections.Generic.List[object]]::new()
    $names = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
    $expanded = 0L
    foreach ($entry in $zip.Entries) {
        $relative = $entry.FullName.Replace('/', '\')
        if ([string]::IsNullOrWhiteSpace($relative) -or [IO.Path]::IsPathRooted($relative) -or $relative.Contains(':') -or
            @($relative.Split('\') | Where-Object { $_ -in @('.', '..') }).Count -gt 0 -or -not $names.Add($relative) -or
            ((($entry.ExternalAttributes -shr 16) -band 0xF000) -eq 0xA000)) { throw 'Unsafe archive entry.' }
        if ($relative.EndsWith('\')) { continue }
        $expanded += $entry.Length
        if ($expanded -gt 512MB -or $entries.Count -ge 8192) { throw 'NapCat archive exceeds expected limits.' }
        $inputStream = $entry.Open()
        try { $hash = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($inputStream)) }
        finally { $inputStream.Dispose() }
        $entries.Add([pscustomobject]@{Path=$relative;Bytes=$entry.Length;Sha256=$hash;Entry=$entry})
    }
    if (@($entries | Where-Object Path -eq 'napcat.mjs').Count -ne 1 -or @($entries | Where-Object Path -eq 'NapCatWinBootMain.exe').Count -ne 1) { throw 'Required Shell artifacts missing.' }
    if (-not (Test-Path -LiteralPath $bundleRoot)) {
        $stage = Join-Path $dependencyRoot ('.bundle-stage-' + [Guid]::NewGuid().ToString('N'))
        Assert-Target $stage
        New-Item -ItemType Directory -Path $stage | Out-Null
        foreach ($expected in $entries) {
            $destination = Join-Path $stage $expected.Path
            Assert-Target $destination
            New-Item -ItemType Directory -Path (Split-Path -Parent $destination) -Force | Out-Null
            Assert-Target $destination
            $inputStream = $expected.Entry.Open()
            $outputStream = [IO.File]::Open($destination,[IO.FileMode]::CreateNew,[IO.FileAccess]::Write,[IO.FileShare]::None)
            try { $inputStream.CopyTo($outputStream) } finally { $outputStream.Dispose(); $inputStream.Dispose() }
            if ((Get-FileHash -LiteralPath $destination -Algorithm SHA256).Hash -ine $expected.Sha256) { throw 'Shell extraction hash mismatch.' }
        }
        Assert-DDriveTreeHasNoReparse -Root $runtimeRoot -Tree $stage
        Assert-Target $bundleRoot
        Move-Item -LiteralPath $stage -Destination $bundleRoot
    }
    Assert-DDriveTreeHasNoReparse -Root $runtimeRoot -Tree $bundleRoot
    if (@(Get-ChildItem -LiteralPath $bundleRoot -File -Recurse -Force).Count -ne $entries.Count) { throw 'Existing Shell directory has unexpected files.' }
    foreach ($expected in $entries) {
        $destination = Join-Path $bundleRoot $expected.Path
        Assert-Target $destination
        if ((Get-Item -LiteralPath $destination).Length -ne $expected.Bytes -or (Get-FileHash -LiteralPath $destination -Algorithm SHA256).Hash -ine $expected.Sha256) { throw 'Existing Shell directory differs from pinned release.' }
    }
    $manifestPath = Join-Path $dependencyRoot 'artifact.json'
    Assert-Target $manifestPath
    if (-not (Test-Path -LiteralPath $manifestPath)) {
        @{Version='4.18.38';SourceUrl=$archiveUrl;ArchiveSha256=$archiveHash;Files=@($entries | Select-Object Path,Bytes,Sha256);PreparedOnly=$true} |
            ConvertTo-Json -Depth 6 | Set-Content -LiteralPath $manifestPath -Encoding utf8NoBOM
    }
}
finally { $zip.Dispose() }

# Preparing these files does not start QQ/NapCat or satisfy the independent login-path gate.
Add-Type -AssemblyName System.Security.Cryptography.ProtectedData
$tokenPath = Join-Path $stateRoot 'onebot-token.dpapi'
Assert-Target $tokenPath
$tokenBytes = $null
try {
    if (Test-Path -LiteralPath $tokenPath) {
        $tokenBytes = [Security.Cryptography.ProtectedData]::Unprotect([IO.File]::ReadAllBytes($tokenPath), $null, [Security.Cryptography.DataProtectionScope]::CurrentUser)
    } else {
        $random = [Security.Cryptography.RandomNumberGenerator]::GetBytes(32)
        try { $tokenBytes = [Text.Encoding]::ASCII.GetBytes([Convert]::ToHexString($random)) }
        finally { [Security.Cryptography.CryptographicOperations]::ZeroMemory($random) }
        $protected = [Security.Cryptography.ProtectedData]::Protect($tokenBytes, $null, [Security.Cryptography.DataProtectionScope]::CurrentUser)
        $stream = [IO.File]::Open($tokenPath,[IO.FileMode]::CreateNew,[IO.FileAccess]::Write,[IO.FileShare]::None)
        try { $stream.Write($protected); $stream.Flush($true) } finally { $stream.Dispose() }
    }
    $token = [Text.Encoding]::ASCII.GetString($tokenBytes)
    if ($token -cnotmatch '^[0-9A-F]{64}$') { throw 'Invalid gateway credential format.' }
    $oneBotPath = Join-Path $configRoot 'onebot11.json'
    Assert-Target $oneBotPath
    $oneBot = @{ network=@{
        httpServers=@(@{name='qq-ai-local-read';enable=$true;host='127.0.0.1';port=3000;enableCors=$false;enableWebsocket=$false;messagePostFormat='array';token=$token;debug=$false});
        websocketServers=@(@{name='qq-ai-local-events';enable=$true;host='127.0.0.1';port=3001;messagePostFormat='array';reportSelfMessage=$true;token=$token;enableForcePushEvent=$true;debug=$false;heartInterval=30000});
        httpSseServers=@();httpClients=@();websocketClients=@();plugins=@()
    };musicSignUrl='';enableLocalFile2Url=$false;parseMultMsg=$false;imageDownloadProxy=''}
    if (-not (Test-Path -LiteralPath $oneBotPath)) { $oneBot | ConvertTo-Json -Depth 6 | Set-Content -LiteralPath $oneBotPath -Encoding utf8NoBOM }
    $existing = Get-Content -LiteralPath $oneBotPath -Raw | ConvertFrom-Json
    if ($existing.network.httpServers.Count -ne 1 -or $existing.network.websocketServers.Count -ne 1 -or
        $existing.network.httpServers[0].host -cne '127.0.0.1' -or $existing.network.websocketServers[0].host -cne '127.0.0.1' -or
        $existing.network.httpServers[0].token -cne $token -or $existing.network.websocketServers[0].token -cne $token) { throw 'Existing network config differs; preserved without overwrite.' }
    $webUiPath = Join-Path $configRoot 'webui.json'
    Assert-Target $webUiPath
    if (-not (Test-Path -LiteralPath $webUiPath)) {
        @{host='127.0.0.1';port=6099;token=[Convert]::ToHexString([Security.Cryptography.RandomNumberGenerator]::GetBytes(32));loginRate=3;autoLoginAccount='';disableWebUI=$false;accessControlMode='whitelist';ipWhitelist=@('127.0.0.1','::1');enableXForwardedFor=$false} |
            ConvertTo-Json -Depth 4 | Set-Content -LiteralPath $webUiPath -Encoding utf8NoBOM
    }
    $webUi = Get-Content -LiteralPath $webUiPath -Raw | ConvertFrom-Json
    if ($webUi.host -cne '127.0.0.1' -or $webUi.port -ne 6099 -or $webUi.enableXForwardedFor) { throw 'WebUI is not safely bound; existing config preserved.' }
}
finally { if ($tokenBytes) { [Security.Cryptography.CryptographicOperations]::ZeroMemory($tokenBytes) }; $token=$null }
Assert-DDriveManagedTreeAcl -Root $runtimeRoot
[pscustomobject]@{Version='4.18.38';Bundle=$bundleRoot;WorkDirectory=$workRoot;ArchiveVerified=$true;LoopbackConfigPrepared=$true;CredentialProtected=$true;NapCatStarted=$false;RealAccountUsed=$false;MainLoginPathGateSatisfied=$false}
