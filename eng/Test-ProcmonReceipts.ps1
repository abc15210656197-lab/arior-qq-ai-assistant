[CmdletBinding()]
param()
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
Import-Module (Join-Path $PSScriptRoot 'ProcmonReceiptPolicy.psm1') -Force
$started = [DateTimeOffset]::Parse('2026-10-16T00:00:00.0000000Z')
$sessionId = '0123456789abcdef0123456789abcdef'
$template = [ordered]@{
    SchemaVersion=1; Provider='Procmon'; SessionId=$sessionId; CaptureConfirmed=$true
    StartedAtUtc=$started.ToString('o'); ReadyAtUtc=$started.AddSeconds(8).ToString('o')
    ProcessId=1234; ControlProcessId=5678; ProcessStartedUtc=$started.ToString('o')
    ProcessStartedTicks=$started.UtcDateTime.Ticks
    PmcSha256='A8E488BB97D52E5DEC7C9E369AB9A1238CA31208D7D1FCB22044C458D6940E57'
    ToolSha256='28495E642B2A465474A4EDC58380EAF8B7EE580F3FBCB4141061DEADAFE9B885'
    RecordingDeadlineUtc=$started.AddSeconds(175).ToString('o')
    RuntimeEndUtc=$started.AddSeconds(180).ToString('o')
}
function New-Receipt { $template | ConvertTo-Json | ConvertFrom-Json }
$script:cases = 0
function Expect-Rejection($Value, [DateTimeOffset]$At, [switch]$Ongoing) {
    $refused=$false
    try { Get-ValidatedProcmonReadyFacts -Ready $Value -SessionId $sessionId -Now $At -Ongoing:$Ongoing | Out-Null }
    catch { $refused=$true }
    if(-not $refused){throw 'A synthetic invalid receipt was accepted.'}
    $script:cases++
}
$facts = Get-ValidatedProcmonReadyFacts -Ready (New-Receipt) -SessionId $sessionId -Now $started.AddSeconds(10)
if($facts.ProcessId -ne 1234){throw 'Valid synthetic receipt changed identity.'}; $script:cases++
$r=New-Receipt; $r.StartedAtUtc=$started.AddMilliseconds(1500).ToString('o')
Get-ValidatedProcmonReadyFacts -Ready $r -SessionId $sessionId -Now $started.AddSeconds(10) | Out-Null
$script:cases++
# Old ready timestamps are not renewed; ongoing checks use the fixed deadline.
Get-ValidatedProcmonReadyFacts -Ready (New-Receipt) -SessionId $sessionId -Now $started.AddSeconds(100) -Ongoing | Out-Null
$script:cases++
Expect-Rejection (New-Receipt) $started.AddSeconds(100)
Expect-Rejection (New-Receipt) $started.AddSeconds(175) -Ongoing
Expect-Rejection (New-Receipt) $started.AddSeconds(7)
foreach($field in @('Provider','SessionId','PmcSha256','ToolSha256')) {
    $r=New-Receipt; $r.$field='synthetic-invalid'; Expect-Rejection $r $started.AddSeconds(10)
}
foreach($value in @($false,'true')) {
    $r=New-Receipt; $r.CaptureConfirmed=$value; Expect-Rejection $r $started.AddSeconds(10)
}
foreach($value in @(0,-1,'1234',1234.5)) {
    $r=New-Receipt; $r.ProcessId=$value; Expect-Rejection $r $started.AddSeconds(10)
}
$r=New-Receipt; $r.ProcessStartedTicks++; Expect-Rejection $r $started.AddSeconds(10)
$r=New-Receipt; $r.ProcessStartedUtc=$started.AddSeconds(3).ToString('o'); Expect-Rejection $r $started.AddSeconds(10)
$r=New-Receipt; $r.RecordingDeadlineUtc=$started.AddSeconds(999).ToString('o'); Expect-Rejection $r $started.AddSeconds(10)
$r=New-Receipt; $r.RuntimeEndUtc=$started.AddSeconds(999).ToString('o'); Expect-Rejection $r $started.AddSeconds(10)
$r=New-Receipt; $r.SchemaVersion=2; Expect-Rejection $r $started.AddSeconds(10)
$r=New-Receipt; $r.SchemaVersion='1'; Expect-Rejection $r $started.AddSeconds(10)
$r=New-Receipt; $r.ReadyAtUtc=$started.AddSeconds(160).ToString('o'); Expect-Rejection $r $started.AddSeconds(170)
@{Passed=$true;Cases=$script:cases;SyntheticOnly=$true;ProcessesStarted=$false;FilesWritten=$false} | ConvertTo-Json -Compress
