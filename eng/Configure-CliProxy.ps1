[CmdletBinding()]
param()
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
Import-Module (Join-Path $PSScriptRoot 'DDrivePolicy.psm1') -Force
$runtimeRoot = 'D:\QQ-AI-Assistant'
$dependency = Join-Path $runtimeRoot 'ThirdParty\CLIProxyAPI\8.0.33'
$work = Join-Path $dependency 'runtime'
$state = Join-Path $runtimeRoot 'Data\State'
$keyPath = Join-Path $state 'cliproxy-client-key.dpapi'
$metadataPath = Join-Path $state 'cliproxy-runtime.json'
$configPath = Join-Path $work 'config.yaml'
$authPath = Join-Path $work 'auth'
function Assert-LocalProxyPath([string]$Path) {
    Assert-DDrivePathChain -Root $runtimeRoot -Candidate $Path
    if (Test-Path -LiteralPath $Path) { Assert-DDriveManagedChildAcl -Root $runtimeRoot -Path $Path }
}
foreach ($path in @($work, $state, $authPath, (Join-Path $work 'tmp'))) {
    Assert-LocalProxyPath $path
    [void][IO.Directory]::CreateDirectory($path)
    Assert-LocalProxyPath $path
}
# Fail closed on partial or externally modified provisioning. Never silently
# rotate the shared local key while an existing client could still be using it.
$presence = @($keyPath, $metadataPath, $configPath | Where-Object { Test-Path -LiteralPath $_ })
if ($presence.Count -ne 0) {
    if ($presence.Count -ne 3) { throw 'Partial CLIProxyAPI provisioning exists; nothing overwritten.' }
    foreach ($path in $presence) { Assert-LocalProxyPath $path }
    $saved = Get-Content -LiteralPath $metadataPath -Raw | ConvertFrom-Json
    if ($saved.schema -cne 'qq-ai-cliproxy-runtime/v1' -or $saved.configPath -cne $configPath -or
        $saved.configSha256 -cne (Get-FileHash -LiteralPath $configPath -Algorithm SHA256).Hash) { throw 'Existing runtime configuration changed; preserved.' }
    [pscustomobject]@{Configured=$true;AlreadyPresent=$true;LocalOnly=$true;CredentialsPrinted=$false} | ConvertTo-Json
    return
}
if (@(Get-ChildItem -LiteralPath $authPath -Force).Count -ne 0) { throw 'Expected a new isolated authentication directory; existing contents preserved.' }
Add-Type -AssemblyName System.Security.Cryptography.ProtectedData
$random = [Security.Cryptography.RandomNumberGenerator]::GetBytes(32)
$keyBytes = $null
$protected = $null
try {
    $localKey = [Convert]::ToHexString($random)
    $keyBytes = [Text.Encoding]::UTF8.GetBytes($localKey)
    $protected = [Security.Cryptography.ProtectedData]::Protect($keyBytes, $null, [Security.Cryptography.DataProtectionScope]::CurrentUser)
    $yaml = @"
config-version: 8
models:
  catalog: ""
  codex-catalog: ""
  devin-catalog: ""
server:
  host: "127.0.0.1"
  port: 8317
  max-request-body-bytes: 8388608
  trusted-proxies: []
  commercial-mode: true
  discovery:
    enabled: false
management:
  allow-remote: false
  secret-key: ""
  disable-control-panel: true
  disable-auto-update-panel: true
access:
  api-keys:
    - "$localKey"
routing:
  strategy: "fill-first"
  session-affinity: false
  retry:
    request-retry: 0
    max-retry-credentials: 1
    max-retry-interval: 0
  cooldown:
    disable-cooling: false
    save-cooldown-status: false
requests:
  proxy-url: ""
  tls-handshake-timeout-seconds: 30
  passthrough-headers: false
  nonstream-keepalive-interval: 0
oauth:
  auth-dir: "$($authPath.Replace('\','/'))"
observability:
  logs:
    debug: false
    logging-to-file: false
    request-log: false
    logs-max-total-size-mb: 16
    error-logs-max-files: 1
  usage:
    usage-statistics-enabled: false
  pprof:
    enable: false
plugins:
  enabled: false
multimedia:
  disable-image-generation: true
"@
    foreach ($path in @($keyPath, $configPath, $metadataPath)) { Assert-LocalProxyPath $path }
    [IO.File]::WriteAllBytes($keyPath, $protected)
    [IO.File]::WriteAllText($configPath, $yaml, [Text.UTF8Encoding]::new($false))
    foreach ($path in @($keyPath, $configPath)) { Assert-LocalProxyPath $path }
    $metadata = [ordered]@{
        schema='qq-ai-cliproxy-runtime/v1';version='8.0.33'
        binaryPath=(Join-Path $dependency 'bundle\cli-proxy-api.exe')
        configPath=$configPath;configSha256=(Get-FileHash -LiteralPath $configPath -Algorithm SHA256).Hash
        authDirectory=$authPath;localApiUrl='http://127.0.0.1:8317/v1'
        localOnly=$true;managementDisabled=$true;requestBodyLoggingDisabled=$true
        credentialScope='windows-current-user';provider='codex-subscription-oauth'
        paidApiFallbackEnabled=$false;configuredAtUtc=[DateTimeOffset]::UtcNow.ToString('O')
    }
    [IO.File]::WriteAllText($metadataPath, ($metadata | ConvertTo-Json -Depth 3), [Text.UTF8Encoding]::new($false))
    Assert-LocalProxyPath $metadataPath
    # Validate the local shared secret without ever returning it.
    $roundtrip = [Security.Cryptography.ProtectedData]::Unprotect([IO.File]::ReadAllBytes($keyPath), $null, [Security.Cryptography.DataProtectionScope]::CurrentUser)
    try { if (-not [Security.Cryptography.CryptographicOperations]::FixedTimeEquals($roundtrip, $keyBytes)) { throw 'Local credential readback failed.' } }
    finally { [Security.Cryptography.CryptographicOperations]::ZeroMemory($roundtrip) }
    [pscustomobject]@{Configured=$true;Version='8.0.33';LocalOnly=$true;ManagementDisabled=$true;RequestBodyLoggingDisabled=$true;PaidApiFallbackEnabled=$false;ConfigSha256=$metadata.configSha256;CredentialsPrinted=$false;LoginStarted=$false} | ConvertTo-Json
}
finally {
    [Security.Cryptography.CryptographicOperations]::ZeroMemory($random)
    if ($keyBytes) { [Security.Cryptography.CryptographicOperations]::ZeroMemory($keyBytes) }
    if ($protected) { [Security.Cryptography.CryptographicOperations]::ZeroMemory($protected) }
    $localKey=$null; $yaml=$null
}
