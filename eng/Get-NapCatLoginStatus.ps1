[CmdletBinding()]
param([Parameter(Mandatory)][string]$TraceSessionDirectory)

# Fast status projection for an already preflighted, actively monitored test.
# No full SDK-tree rescan, QR refresh, account selection, or chat retrieval.
Set-StrictMode -Version Latest
$ErrorActionPreference='Stop'
Import-Module (Join-Path $PSScriptRoot 'DDrivePolicy.psm1') -Force
Import-Module (Join-Path $PSScriptRoot 'ProcmonReceiptPolicy.psm1') -Force
$root='D:\QQ-AI-Assistant'
$session=[IO.Path]::GetFullPath($TraceSessionDirectory).TrimEnd('\')
if([IO.Path]::GetDirectoryName($session) -cne (Join-Path $root 'Temp\login-path-traces') -or
    [IO.Path]::GetFileName($session) -cnotmatch '^[a-f0-9]{32}$'){throw 'Invalid active diagnostic session.'}
Assert-DDriveRootAcl -Path $root
Assert-DDriveManagedChildAcl -Root $root -Path $session
$readyPath=Join-Path $session 'collector-ready.json'
Assert-DDriveManagedChildAcl -Root $root -Path $readyPath
$ready=Get-Content -LiteralPath $readyPath -Raw|ConvertFrom-Json
$null=Get-ValidatedProcmonReadyFacts -Ready $ready -SessionId ([IO.Path]::GetFileName($session)) -Now ([DateTimeOffset]::UtcNow) -Ongoing
foreach($ended in @('collector-stop.request','collector-stopping.json','collector-report.json')) {
    if([IO.File]::Exists((Join-Path $session $ended))){throw 'Diagnostic is stopping; no login state may be claimed.'}
}
$configPath=Join-Path $root 'ThirdParty\NapCat\4.18.38\runtime\config\webui.json'
Assert-DDriveManagedChildAcl -Root $root -Path $configPath
if((Get-Item -LiteralPath $configPath).Length -gt 8192){throw 'Local config too large.'}
$config=Get-Content -LiteralPath $configPath -Raw|ConvertFrom-Json
if($config.disableWebUI -or $config.host -cne '127.0.0.1' -or $config.port -ne 6099 -or
    $config.token -cnotmatch '^[a-fA-F0-9]{64}$'){throw 'Invalid local status configuration.'}
$handler=[Net.Http.HttpClientHandler]::new()
$handler.UseProxy=$false;$handler.AllowAutoRedirect=$false
$client=[Net.Http.HttpClient]::new($handler)
$client.Timeout=[TimeSpan]::FromSeconds(5)
function Read-LocalJson([string]$Route,[string]$Json,[string]$Credential) {
    $request=[Net.Http.HttpRequestMessage]::new([Net.Http.HttpMethod]::Post,('http://127.0.0.1:6099/'+$Route))
    $request.Content=[Net.Http.StringContent]::new($Json,[Text.Encoding]::UTF8,'application/json')
    if($Credential){$request.Headers.Authorization=[Net.Http.Headers.AuthenticationHeaderValue]::new('Bearer',$Credential)}
    try {
        $response=$client.SendAsync($request,[Net.Http.HttpCompletionOption]::ResponseHeadersRead).GetAwaiter().GetResult()
        try {
            if(-not $response.IsSuccessStatusCode -or $response.Content.Headers.ContentLength -gt 16384){throw 'Invalid local response.'}
            $stream=$response.Content.ReadAsStreamAsync().GetAwaiter().GetResult()
            $buffer=[byte[]]::new(16385)
            try {
                $length=0
                do {$read=$stream.Read($buffer,$length,$buffer.Length-$length);$length+=$read}while($read -gt 0 -and $length -lt $buffer.Length)
                if($length -lt 1 -or $length -gt 16384){throw 'Local response limit.'}
                return ([Text.Encoding]::UTF8.GetString($buffer,0,$length)|ConvertFrom-Json -Depth 16)
            } finally {[Array]::Clear($buffer);$stream.Dispose()}
        } finally {$response.Dispose()}
    } finally {$request.Dispose()}
}
$stage='authentication'
try {
    $hash=[Convert]::ToHexString([Security.Cryptography.SHA256]::HashData([Text.Encoding]::UTF8.GetBytes($config.token+'.napcat'))).ToLowerInvariant()
    $auth=Read-LocalJson 'api/auth/login' (@{hash=$hash}|ConvertTo-Json -Compress) ''
    if($auth.code -ne 0 -or $auth.data.Credential -isnot [string]){throw 'Local authentication unavailable.'}
    $stage='status'
    $state=Read-LocalJson 'api/QQLogin/CheckLoginStatus' '{}' $auth.data.Credential
    if($state.code -ne 0){throw 'Local status unavailable.'}
    $data=$state.data
    foreach($field in @('isLogin','coreReady','isOffline','qrLoginAccepted')){
        if($data.$field -isnot [bool]){throw 'Invalid status boolean.'}
    }
    if($data.loginPhase -cnotin @('waiting_qrcode','generating_qrcode','qrcode_scanned','initializing','ready','offline','reconnecting') -or
        $data.loginError -isnot [string] -or $data.isLogin -ne $data.coreReady -or ($data.isOffline -and $data.isLogin)){throw 'Invalid status shape.'}
    $projection=[ordered]@{ObservedAtUtc=[DateTimeOffset]::UtcNow.ToString('o');LoginPhase=[string]$data.loginPhase;
        IsLogin=$data.isLogin;CoreReady=$data.coreReady;IsOffline=$data.isOffline;HasError=($data.loginError.Length -gt 0);
        PathVerified=$false;MessagesRead=$false}
    if($data.isLogin -and $data.coreReady -and -not $data.isOffline){
        $target=Join-Path $session 'login-observation.json'
        if(-not [IO.File]::Exists($target)){$projection|ConvertTo-Json|Set-Content -LiteralPath $target -Encoding utf8NoBOM}
    }
    $projection|ConvertTo-Json -Compress
} catch {
    [pscustomobject]@{StatusCheckSucceeded=$false;Stage=$stage;FailureType=$_.Exception.GetType().Name;MessagesRead=$false}|ConvertTo-Json -Compress
} finally {
    $config=$null;$hash=$null;$auth=$null;$state=$null;$data=$null
    $client.Dispose();$handler.Dispose()
}
