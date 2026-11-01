[CmdletBinding()]
param([ValidateSet('qwen3.8-max', 'qwen3.8-flash')][string]$Model = 'qwen3.8-max',
    [ValidateSet('Workspace', 'Public', 'BeijingPublic')][string]$Endpoint = 'Workspace')

# One fixed, non-QQ request. No secret arguments, provider text, account IDs or archive reads.
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
Import-Module (Join-Path $PSScriptRoot 'DDrivePolicy.psm1') -Force
$qwenProbeRoot = 'D:\QQ-AI-Assistant'
$qwenProbeKeyPath = 'D:\QQ-AI-Assistant\Data\State\qwen-api-key.dpapi'
$qwenProbeEndpoint = 'https://ws-874v4m3775gz0rf2.cn-beijing.maas.aliyuncs.com/compatible-mode/v1/chat/completions'
if ($Endpoint -eq 'Public') { $qwenProbeEndpoint = 'https://maas.qianwenaiapi.com/compatible-mode/v1/chat/completions' }
if ($Endpoint -eq 'BeijingPublic') { $qwenProbeEndpoint = 'https://cn-beijing.maas.qianwenaiapi.com/compatible-mode/v1/chat/completions' }
$qwenProbeProtected = $null
$qwenProbePlain = $null
$qwenProbeKey = $null
$qwenProbeClient = $null
$qwenProbeMessage = $null
$qwenProbeResponse = $null
$qwenProbeStage = 'LocalCredential'
$qwenProbeResult = [ordered]@{ Schema='qq-ai-qwen-synthetic-connection/v1'; Success=$false; Stage=$qwenProbeStage; Endpoint=$Endpoint; HttpStatus=$null; ErrorCode=$null; ErrorCategory=$null; SafeDiagnostic=$null; FinishReason=$null; RequestedModel=$Model; ModelMatches=$false; ContainsQqData=$false; ArchiveRead=$false; SecretPrinted=$false; AutomaticRetry=$false; BillingSettingsChanged=$false }
try {
    Assert-DDrivePathChain -Root $qwenProbeRoot -Candidate $qwenProbeKeyPath
    Assert-DDriveRootAcl -Path $qwenProbeRoot
    Assert-DDriveManagedChildAcl -Root $qwenProbeRoot -Path $qwenProbeKeyPath
    $qwenProbeInput = [IO.File]::Open($qwenProbeKeyPath, [IO.FileMode]::Open, [IO.FileAccess]::Read, [IO.FileShare]::Read)
    try {
        if ($qwenProbeInput.Length -lt 32 -or $qwenProbeInput.Length -gt 4096) { throw 'Invalid protected credential.' }
        $qwenProbeProtected = [byte[]]::new([int]$qwenProbeInput.Length)
        $qwenProbeInput.ReadExactly($qwenProbeProtected)
    } finally { $qwenProbeInput.Dispose() }
    Add-Type -AssemblyName System.Security.Cryptography.ProtectedData
    $qwenProbePlain = [Security.Cryptography.ProtectedData]::Unprotect($qwenProbeProtected, $null, [Security.Cryptography.DataProtectionScope]::CurrentUser)
    if ($qwenProbePlain.Length -lt 16 -or $qwenProbePlain.Length -gt 512 -or @($qwenProbePlain | Where-Object { $_ -lt 33 -or $_ -gt 126 }).Count) { throw 'Invalid credential.' }
    $qwenProbeKey = [Text.Encoding]::ASCII.GetString($qwenProbePlain)
    $qwenProbeHandler = [Net.Http.SocketsHttpHandler]::new()
    $qwenProbeHandler.UseProxy = $false
    $qwenProbeHandler.AllowAutoRedirect = $false
    $qwenProbeHandler.ConnectTimeout = [TimeSpan]::FromSeconds(10)
    $qwenProbeClient = [Net.Http.HttpClient]::new($qwenProbeHandler, $true)
    $qwenProbeClient.Timeout = [TimeSpan]::FromSeconds(30)
    $qwenProbeMessage = [Net.Http.HttpRequestMessage]::new([Net.Http.HttpMethod]::Post, $qwenProbeEndpoint)
    $qwenProbeMessage.Headers.Authorization = [Net.Http.Headers.AuthenticationHeaderValue]::new('Bearer', $qwenProbeKey)
    $qwenProbePayload = @{ model=$Model; messages=@(@{role='system';content='This is a synthetic connection test. Reply only OK. No QQ messages are supplied.'}, @{role='user';content='Reply OK.'}); enable_thinking=$false; stream=$false; max_tokens=64 } | ConvertTo-Json -Depth 5 -Compress
    $qwenProbeMessage.Content = [Net.Http.StringContent]::new($qwenProbePayload, [Text.Encoding]::UTF8, 'application/json')
    $qwenProbeStage = 'ProviderRequest'
    $qwenProbeCancellation = [Threading.CancellationTokenSource]::new([TimeSpan]::FromSeconds(35))
    try {
        $qwenProbeResponse = $qwenProbeClient.SendAsync($qwenProbeMessage, [Net.Http.HttpCompletionOption]::ResponseHeadersRead, $qwenProbeCancellation.Token).GetAwaiter().GetResult()
        $qwenProbeResult.HttpStatus = [int]$qwenProbeResponse.StatusCode
        if ($qwenProbeResponse.IsSuccessStatusCode -or [int]$qwenProbeResponse.StatusCode -in @(400,401,403,404,429)) {
            $qwenProbeStage = 'BoundedResponse'
            if ($qwenProbeResponse.Content.Headers.ContentLength -gt 16384) { throw 'Response too large.' }
            $qwenProbeStream = $qwenProbeResponse.Content.ReadAsStreamAsync($qwenProbeCancellation.Token).GetAwaiter().GetResult()
            $qwenProbeBuffer = [byte[]]::new(16385)
            try {
                $qwenProbeLength = 0
                do {
                    $qwenProbeRead = $qwenProbeStream.ReadAsync($qwenProbeBuffer, $qwenProbeLength, $qwenProbeBuffer.Length - $qwenProbeLength, $qwenProbeCancellation.Token).GetAwaiter().GetResult()
                    $qwenProbeLength += $qwenProbeRead
                } while ($qwenProbeRead -gt 0 -and $qwenProbeLength -lt $qwenProbeBuffer.Length)
                if ($qwenProbeLength -lt 1 -or $qwenProbeLength -gt 16384) { throw 'Invalid response length.' }
                $qwenProbeDecoded = [Text.Encoding]::UTF8.GetString($qwenProbeBuffer, 0, $qwenProbeLength) | ConvertFrom-Json -Depth 16
                if (-not $qwenProbeResponse.IsSuccessStatusCode) {
                    $qwenProbeSafeCodes = @('AccessDenied.Unpurchased','AccessDenied','Unauthorized','InvalidApiKey','InvalidParameter','InvalidParameter.Model','ModelNotFound','InvalidModel','InvalidModelId','ModelAccessDenied','QuotaExceeded','Arrearage','InvalidParameter.Range','AccessDenied.Workspace','AccessDenied.Model','Model.AccessDenied')
                    $qwenProbeCode = if ($qwenProbeDecoded.PSObject.Properties['error']) { [string]$qwenProbeDecoded.error.code } elseif ($qwenProbeDecoded.PSObject.Properties['code']) { [string]$qwenProbeDecoded.code } else { '' }
                    $qwenProbeResult.ErrorCode = if ($qwenProbeCode -cin $qwenProbeSafeCodes -or
                        ($qwenProbeCode -cmatch '^[A-Za-z][A-Za-z_.-]{1,95}$' -and $qwenProbeCode -notmatch '^sk[-_.]' -and
                         -not $qwenProbeCode.Contains($qwenProbeKey, [StringComparison]::Ordinal))) { $qwenProbeCode } else { 'other' }
                    # Return a closed diagnostic category, never the provider's raw message.
                    $qwenProbeErrorMessage = if ($qwenProbeDecoded.PSObject.Properties['error'] -and $qwenProbeDecoded.error.PSObject.Properties['message']) { [string]$qwenProbeDecoded.error.message } elseif ($qwenProbeDecoded.PSObject.Properties['message']) { [string]$qwenProbeDecoded.message } else { '' }
                    $qwenProbeResult.ErrorCategory = switch -Regex ($qwenProbeErrorMessage) {
                        '(?i)Access denied by API-Key restrictions' { 'api_key_model_restricted'; break }
                        '(?i)does not support synchronous calls' { 'synchronous_not_supported'; break }
                        '(?i)does not support asynchronous calls' { 'asynchronous_not_supported'; break }
                        '(?i)access denied\.?$' { 'model_access_denied'; break }
                        '(?i)model.*(does not exist|not found)' { 'model_not_found'; break }
                        '(?i)product is not activated' { 'product_not_activated'; break }
                        '(?i)(api.key|api key).*(invalid|incorrect)' { 'invalid_key'; break }
                        default { 'unclassified' }
                    }
                    # At most a generic English sentence: reject identifiers, numbers,
                    # links, credential prefixes and anything matching the credential.
                    if ($qwenProbeErrorMessage -cmatch "\A[A-Za-z .,':!()?\-]{1,200}\z" -and
                        $qwenProbeErrorMessage -notmatch '(?i)\b(sk[-_]|bearer|ws[-_])' -and
                        -not $qwenProbeErrorMessage.Contains($qwenProbeKey, [StringComparison]::Ordinal)) {
                        $qwenProbeResult.SafeDiagnostic = $qwenProbeErrorMessage
                    }
                    $qwenProbeErrorMessage = $null
                    throw 'The provider rejected the synthetic request.'
                }
                $qwenProbeResult.ModelMatches = ($qwenProbeDecoded.model -ceq $Model)
                if ($qwenProbeDecoded.choices.Count -ne 1) { throw 'Invalid response shape.' }
                $qwenProbeChoice = $qwenProbeDecoded.choices[0]
                $qwenProbeResult.FinishReason = $(if ($qwenProbeChoice.finish_reason -in @('stop','length','content_filter')) { $qwenProbeChoice.finish_reason } else { 'other' })
                $qwenProbeResult.Success = $qwenProbeResult.ModelMatches -and $qwenProbeChoice.finish_reason -ceq 'stop' -and $qwenProbeChoice.message.role -ceq 'assistant' -and -not [string]::IsNullOrWhiteSpace($qwenProbeChoice.message.content)
            } finally { [Array]::Clear($qwenProbeBuffer); $qwenProbeStream.Dispose() }
        }
    } finally { $qwenProbeCancellation.Dispose() }
} catch {
    # Never return Message, StackTrace, InnerException, provider body, headers or credential data.
    $qwenProbeResult.Success = $false
} finally {
    $qwenProbeResult.Stage = $qwenProbeStage
    if ($null -ne $qwenProbeResponse) { $qwenProbeResponse.Dispose() }
    if ($null -ne $qwenProbeMessage) { $qwenProbeMessage.Dispose() }
    if ($null -ne $qwenProbeClient) { $qwenProbeClient.Dispose() }
    if ($null -ne $qwenProbePlain) { [Security.Cryptography.CryptographicOperations]::ZeroMemory($qwenProbePlain) }
    if ($null -ne $qwenProbeProtected) { [Array]::Clear($qwenProbeProtected) }
    $qwenProbeKey = $null
}
$qwenProbeResult | ConvertTo-Json
if (-not $qwenProbeResult.Success) { exit 1 }
