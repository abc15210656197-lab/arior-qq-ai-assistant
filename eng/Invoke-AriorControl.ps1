[CmdletBinding()]
param(
    [ValidateSet('arior_status','arior_list_group_memories','arior_get_group_memory','arior_retry_failed_recent_week','arior_pause_memory','arior_reset_review_rule_learning','arior_retry_group_backfill','arior_recheck_academic_item')]
    [string]$Tool = 'arior_status',
    [string]$GroupId,
    [string]$StartUtc,
    [string]$EndUtc,
    [switch]$ListTools,
    [string]$ItemId
)
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$takesGroup = $Tool -in @('arior_get_group_memory', 'arior_retry_group_backfill')
if ($takesGroup -and [string]::IsNullOrWhiteSpace($GroupId)) { throw 'GroupId is required.' }
if (-not $takesGroup -and -not [string]::IsNullOrEmpty($GroupId)) { throw 'This tool does not accept GroupId.' }
if ($Tool -eq 'arior_recheck_academic_item') {
    if ($ItemId -cnotmatch '\A[0-9a-f]{32}\z') { throw 'A saved academic ItemId (32 lowercase hex characters) is required.' }
} elseif ($PSBoundParameters.ContainsKey('ItemId')) { throw 'Only an academic recheck accepts ItemId.' }
if ($Tool -eq 'arior_retry_group_backfill') {
    if ([string]::IsNullOrWhiteSpace($StartUtc) -or [string]::IsNullOrWhiteSpace($EndUtc)) { throw 'Exact StartUtc and EndUtc are required.' }
} elseif ($StartUtc -or $EndUtc) { throw 'Only a backfill retry accepts StartUtc and EndUtc.' }
$launcher = Join-Path $PSScriptRoot 'Start-AriorControlMcp.ps1'
$start = New-Object Diagnostics.ProcessStartInfo
$start.FileName = Join-Path $env:SystemRoot 'System32\WindowsPowerShell\v1.0\powershell.exe'
$start.Arguments = '-NoLogo -NoProfile -NonInteractive -File "' + $launcher + '"'
$start.UseShellExecute = $false
$start.CreateNoWindow = $true
$start.RedirectStandardInput = $true
$start.RedirectStandardOutput = $true
$start.RedirectStandardError = $true
$start.StandardOutputEncoding = New-Object Text.UTF8Encoding($false)
$start.StandardErrorEncoding = New-Object Text.UTF8Encoding($false)
$process = New-Object Diagnostics.Process
$process.StartInfo = $start
$started = $false
function Read-Reply {
    $pending = $process.StandardOutput.ReadLineAsync()
    if (-not $pending.Wait(20000)) { throw 'Arior MCP response timed out.' }
    $line = $pending.Result
    if ($null -eq $line) { throw ('Arior MCP ended: ' + $process.StandardError.ReadToEnd()) }
    return ($line | ConvertFrom-Json)
}
try {
    if (-not $process.Start()) { throw 'Arior MCP could not start.' }
    $started = $true
    $process.StandardInput.WriteLine((@{jsonrpc='2.0';id=1;method='initialize';params=@{protocolVersion='2025-11-25';capabilities=@{};clientInfo=@{name='arior-control-verification';version='1'}}} | ConvertTo-Json -Compress -Depth 5))
    $initial = Read-Reply
    if ($initial.PSObject.Properties['error']) { $initial | ConvertTo-Json -Depth 10; exit 1 }
    $process.StandardInput.WriteLine('{"jsonrpc":"2.0","method":"notifications/initialized"}')
    if ($ListTools) { $request = @{jsonrpc='2.0';id=2;method='tools/list';params=@{}} }
    else {
        $arguments = @{}
        if ($takesGroup) { $arguments.group_id = $GroupId }
        if ($Tool -eq 'arior_recheck_academic_item') { $arguments.item_id = $ItemId }
        if ($Tool -eq 'arior_retry_group_backfill') { $arguments.start_utc = $StartUtc; $arguments.end_utc = $EndUtc }
        $request = @{jsonrpc='2.0';id=2;method='tools/call';params=@{name=$Tool;arguments=$arguments}}
    }
    $process.StandardInput.WriteLine(($request | ConvertTo-Json -Compress -Depth 6))
    $reply = Read-Reply
    $reply | ConvertTo-Json -Depth 30
    if ($reply.PSObject.Properties['error'] -or
        ($reply.PSObject.Properties['result'] -and $reply.result.PSObject.Properties['isError'] -and $reply.result.isError)) {
        exit 1
    }
}
finally {
    if ($started) {
        $process.StandardInput.Close()
        if (-not $process.WaitForExit(3000)) { $process.Kill() }
    }
    $process.Dispose()
}
