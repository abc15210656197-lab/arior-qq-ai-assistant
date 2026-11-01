[CmdletBinding()]
param()

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$modulePath = Join-Path $PSScriptRoot 'DDrivePolicy.psm1'
Import-Module $modulePath -Force
# Compilation uses the guarded D-drive compiler temporary directory. Every test
# below inspects an in-memory descriptor, never a real cache or its permissions.
& (Get-Module DDrivePolicy) { Initialize-DDriveManagedAclPolicy }
$policyType = 'QqAiAssistant.SecurityPolicy.ManagedChildAclInspector' -as [type]
Import-Module $modulePath -Force
& (Get-Module DDrivePolicy) { Initialize-DDriveManagedAclPolicy }
if ($policyType -ne ('QqAiAssistant.SecurityPolicy.ManagedChildAclInspector' -as [type])) {
    throw 'Repeated module import must reuse the same compiled shared policy.'
}

$syntheticUser = 'S-1-5-21-101-202-303-1001'
$capability = [QqAiAssistant.SecurityPolicy.ManagedChildAclInspector]::CacheCapabilitySid
$defaultProfile = [QqAiAssistant.SecurityPolicy.ManagedChildAclInspector]::SplashProfile + '\EBWebView\Default'
$inspector = [QqAiAssistant.SecurityPolicy.ManagedChildAclInspector]::new(
    [Security.Principal.SecurityIdentifier]::new($syntheticUser))
$script:descriptorCases = 0

function Assert-Descriptor {
    param([string]$Name, [string]$Path, [bool]$Directory, [string]$Extra,
        [bool]$Expected, [string]$Owner = $syntheticUser, [bool]$Protected = $false,
        [bool]$OmitUser = $false)
    $flags = if ($Directory) { 'OICIID' } else { 'ID' }
    $canonical = "(A;$flags;FA;;;SY)(A;$flags;FA;;;BA)"
    if (-not $OmitUser) { $canonical += "(A;$flags;FA;;;$syntheticUser)" }
    $daclFlags = if ($Protected) { 'P' } else { 'AI' }
    $security = if ($Directory) {
        [Security.AccessControl.DirectorySecurity]::new()
    } else { [Security.AccessControl.FileSecurity]::new() }
    $security.SetSecurityDescriptorSddlForm("O:$($Owner)D:$daclFlags$Extra$canonical")
    $decision = $inspector.Inspect($Path, $Directory, $security)
    if ($decision.IsAcceptable -ne $Expected) { throw "Synthetic ACL case failed: $Name" }
    $script:descriptorCases++
}

$pair = "(A;;0x1301bf;;;$capability)(A;OICIIO;0xe0010000;;;$capability)"
$inheritedPair = "(A;ID;0x1301bf;;;$capability)(A;OICIIOID;0xe0010000;;;$capability)"
$fileCapability = "(A;ID;0x1301bf;;;$capability)"
foreach ($leaf in @('Cache', 'Network', 'Shared Dictionary')) {
    Assert-Descriptor "$leaf boundary" "$defaultProfile\$leaf" $true $pair $true
    Assert-Descriptor "$leaf descendant directory" "$defaultProfile\$leaf\child" $true $inheritedPair $true
    Assert-Descriptor "$leaf descendant file" "$defaultProfile\$leaf\child\data" $false $fileCapability $true
    Assert-Descriptor "$leaf explicit descendant is rejected" "$defaultProfile\$leaf\child" $true $pair $false
    Assert-Descriptor "$leaf wrong owner" "$defaultProfile\$leaf" $true $pair $false -Owner 'S-1-5-21-101-202-303-1002'
    Assert-Descriptor "$leaf protected" "$defaultProfile\$leaf" $true $pair $false -Protected $true
    Assert-Descriptor "$leaf missing user" "$defaultProfile\$leaf" $true $pair $false -OmitUser $true
}
foreach ($path in @(
    'D:\QQ-AI-Assistant\Data\Database\Cache',
    'D:\QQ-AI-Assistant\Temp\WebView2SplashOther\EBWebView\Default\Cache',
    "$defaultProfile\CacheOther", "$defaultProfile\Code Cache", "$defaultProfile\Cache\..\Cookies",
    'C:\QQ-AI-Assistant\Temp\WebView2Splash\EBWebView\Default\Cache')) {
    Assert-Descriptor 'wrong path or false prefix' $path $true $pair $false
}
foreach ($mask in @('FA', '0x40000', '0x80000', '0x1701bf', '0x1301be')) {
    $broader = "(A;;$mask;;;$capability)(A;OICIIO;0xe0010000;;;$capability)"
    Assert-Descriptor 'different capability rights' "$defaultProfile\Cache" $true $broader $false
}
$deny = "(D;;0x1301bf;;;$capability)(A;OICIIO;0xe0010000;;;$capability)"
Assert-Descriptor 'capability deny' "$defaultProfile\Cache" $true $deny $false
$otherSid = 'S-1-15-3-1024-383163529-2283503678-3996510087-3897825583-3293653302-8786444-1403901404-1483412308'
Assert-Descriptor 'different capability sid' "$defaultProfile\Cache" $true ($pair.Replace($capability, $otherSid)) $false
foreach ($parent in @('Local Storage\leveldb', 'Session Storage')) {
    $execute = '(D;;0x20;;;S-1-1-0)'
    Assert-Descriptor 'direct storage execute deny' "$defaultProfile\$parent\000001.log" $false $execute $true
    Assert-Descriptor 'nested storage execute deny' "$defaultProfile\$parent\child\000001.log" $false $execute $false
    Assert-Descriptor 'storage directory execute deny' "$defaultProfile\$parent" $true $execute $false
    foreach ($mask in @('FA', '0x40000', '0x2', '0x1200a9')) {
        Assert-Descriptor 'broader everyone storage rights' "$defaultProfile\$parent\000001.log" $false "(A;;$mask;;;S-1-1-0)" $false
        Assert-Descriptor 'different everyone storage deny' "$defaultProfile\$parent\000001.log" $false "(D;;$mask;;;S-1-1-0)" $false
    }
    Assert-Descriptor 'storage execute grant rejected' "$defaultProfile\$parent\000001.log" $false '(A;;0x20;;;S-1-1-0)' $false
    Assert-Descriptor 'inherited storage execute deny' "$defaultProfile\$parent\000001.log" $false '(D;ID;0x20;;;S-1-1-0)' $false
}
Assert-Descriptor 'ordinary directory remains canonical' 'D:\QQ-AI-Assistant\Data\Database' $true '' $true
Assert-Descriptor 'ordinary data rejects everyone' 'D:\QQ-AI-Assistant\Data\Database\messages.db' $false '(A;;0x20;;;S-1-1-0)' $false

# The scanner and desktop traversal use this same compiled predicate and walker.
# These cases perform no filesystem read, browser operation, or ACL mutation.
$script:missingCases = 0
$profile = [QqAiAssistant.SecurityPolicy.ManagedChildAclInspector]::SplashProfile
function Assert-MissingPolicy {
    param([string]$Path, [Exception]$Failure, [bool]$Expected)
    $actual = [QqAiAssistant.SecurityPolicy.ManagedSplashCachePolicy]::IsTransientMissingDescendant($Path, $Failure)
    if ($actual -ne $Expected) { throw "Synthetic transient-missing case failed: $Path / $($Failure.GetType().Name)" }
    $script:missingCases++
}
foreach ($missingFailure in @([IO.FileNotFoundException]::new(), [IO.DirectoryNotFoundException]::new())) {
    Assert-MissingPolicy "$profile\EBWebView\Default\Cache\removed" $missingFailure $true
    Assert-MissingPolicy 'd:\qq-ai-assistant\temp\webview2splash\removed' $missingFailure $true
    foreach ($path in @($profile, "$profile\", 'D:\QQ-AI-Assistant\Temp', 'D:\QQ-AI-Assistant',
        'D:\QQ-AI-Assistant\Data\removed', 'D:\QQ-AI-Assistant\Temp\WebView2SplashOther\removed',
        'C:\QQ-AI-Assistant\Temp\WebView2Splash\removed',
        'Temp\WebView2Splash\removed', "$profile\..\other\removed")) {
        Assert-MissingPolicy $path $missingFailure $false
    }
}
foreach ($missingFailure in @(
    [IO.IOException]::new('A disappeared file is not sufficient.', [int]-2147024894),
    [IO.IOException]::new('A disappeared directory is not sufficient.', [int]-2147024893),
    [UnauthorizedAccessException]::new('ACL read denied.', [IO.FileNotFoundException]::new()),
    [IO.IOException]::new('Wrapped missing.', [IO.DirectoryNotFoundException]::new()))) {
    Assert-MissingPolicy "$profile\removed" $missingFailure $false
}
Write-Host "PASS: $descriptorCases shared descriptor cases, $missingCases precise missing-policy cases and repeated module import; no real ACL changed."
