#requires -version 5.1
[CmdletBinding()]
param()

# Pure parser/transport fixtures. Never execute the bridge's process-start block,
# connect a named pipe, read an archive, or retrieve actual QQ source content.
Set-StrictMode -Version Latest
$ErrorActionPreference='Stop'
$testCount=0
function Assert-Test([bool]$Condition,[string]$Message) {
    if(-not $Condition) { throw $Message }
    $script:testCount++
}
function Assert-Rejected([scriptblock]$Action,[string]$Expected) {
    $message=$null
    try { & $Action | Out-Null } catch { $message=$_.Exception.Message }
    Assert-Test ($message -ceq $Expected) 'Fixture was not rejected with the expected safe code.'
}

$path=Join-Path $PSScriptRoot 'Invoke-ArchiveMcp.ps1'
$tokens=$null
$errors=$null
$ast=[Management.Automation.Language.Parser]::ParseFile($path,[ref]$tokens,[ref]$errors)
Assert-Test (@($errors).Count -eq 0) 'Bridge has a parser error.'
$functions=@('New-ArchiveSerializer','ConvertFrom-ArchiveObject','Assert-ArchiveArguments','Get-ArchiveEnvelope','Get-ArchiveToolData','Get-ArchiveScopeGeneration','ConvertTo-ArchiveOutput','Send-ArchiveRequest','Write-ArchiveFrame','Assert-ArchivePlainPath')
foreach($statement in $ast.EndBlock.Statements) {
    if($statement -is [Management.Automation.Language.FunctionDefinitionAst]) {
        Assert-Test ($statement.Name -cin $functions) 'Unexpected helper function.'
        . ([scriptblock]::Create($statement.Extent.Text))
    }
}
$sourceAssignment=@($ast.FindAll({param($node)
    $node -is [Management.Automation.Language.AssignmentStatementAst] -and
    $node.Left -is [Management.Automation.Language.VariableExpressionAst] -and
    $node.Left.VariablePath.UserPath -ceq 'stdioSource'
},$true))
Assert-Test ($sourceAssignment.Count -eq 1) 'Missing literal bounded-reader source.'
$literal=@($sourceAssignment[0].Right.FindAll({param($node)
    $node -is [Management.Automation.Language.StringConstantExpressionAst]
},$true))
Assert-Test ($literal.Count -eq 1) 'Reader source is not one literal.'
$savedTemp=$env:TEMP
$savedTmp=$env:TMP
try {
    $env:TEMP='D:\QQ-AI-Assistant\Temp\mcp'
    $env:TMP=$env:TEMP
    if(-not ('QqAiArchiveCli.BoundedReader' -as [type])) { Add-Type -TypeDefinition $literal[0].Value }
} finally {
    $env:TEMP=$savedTemp
    $env:TMP=$savedTmp
}
$serializer=New-ArchiveSerializer
# Windows PowerShell 5.1 uses .NET Framework: there is no
# ProcessStartInfo.StandardInputEncoding property. Input is encoded directly
# into BaseStream instead; assert the real runtime surface, not a fake member.
$start=New-Object Diagnostics.ProcessStartInfo
Assert-Test ($null -ne $start.GetType().GetProperty('StandardOutputEncoding')) 'Actual runtime cannot select strict UTF-8 stdout.'
Assert-Test ($null -eq $start.GetType().GetProperty('StandardInputEncoding')) 'Run compatibility fixtures with Windows PowerShell 5.1/.NET Framework.'
$start.StandardOutputEncoding=[Text.UTF8Encoding]::new($false,$true)
Assert-Test ($start.StandardOutputEncoding.CodePage -eq 65001) 'Actual stdout encoding assignment failed.'
Assert-Test (-not ($ast.Extent.Text -cmatch '\$start\.StandardInputEncoding\s*=')) 'Bridge assigns a missing .NET Framework property.'
$empty=ConvertFrom-ArchiveObject '{}' $serializer 61440
Assert-Test ($empty.Count -eq 0) 'Empty object did not survive.'
foreach($invalid in @('[]','null','1','"text"','{','')) {
    Assert-Rejected { ConvertFrom-ArchiveObject $invalid $serializer 61440 } 'invalid_json_object'
}
Assert-Rejected { ConvertFrom-ArchiveObject ('{"x":"'+('x'*100)+'"}') $serializer 32 } 'invalid_json_object'
foreach($key in @('scope_generation','SCOPE_GENERATION','Scope_Generation')) {
    $arguments=ConvertFrom-ArchiveObject ('{"'+$key+'":"fake"}') $serializer 61440
    Assert-Rejected { Assert-ArchiveArguments $arguments 'qq_search_messages' } 'caller_generation_forbidden'
}
$arguments=ConvertFrom-ArchiveObject '{"query":"synthetic only","maximum_results":1}' $serializer 61440
Assert-ArchiveArguments $arguments 'qq_search_messages'
Assert-Test ($arguments['query'] -ceq 'synthetic only') 'Normal synthetic search arguments changed.'
Assert-Rejected { Assert-ArchiveArguments $arguments 'qq_get_active_scope' } 'invalid_arguments'

$response='{"jsonrpc":"2.0","id":"fixture","result":{"active":false}}'
$result=Get-ArchiveEnvelope $response 'fixture' $serializer
Assert-Test (-not $result['active']) 'Valid response failed.'
Assert-Rejected { Get-ArchiveEnvelope $response 'different' $serializer } 'invalid_protocol_response'
Assert-Rejected { Get-ArchiveEnvelope '{"jsonrpc":"2.0","id":"fixture","error":{"message":"DO NOT OUTPUT THIS"}}' 'fixture' $serializer } 'mcp_protocol_error'
Assert-Rejected { Get-ArchiveEnvelope '{"jsonrpc":"2.0","id":"fixture","result":{},"unexpected":"DO NOT OUTPUT THIS"}' 'fixture' $serializer } 'invalid_protocol_response'

$noScope=ConvertFrom-ArchiveObject '{"isError":false,"structuredContent":{"active":false}}' $serializer 61440
Assert-Rejected { Get-ArchiveScopeGeneration $noScope } 'no_active_scope'
$badScope=ConvertFrom-ArchiveObject '{"isError":false,"structuredContent":{"active":true,"scope_generation":"arbitrary"}}' $serializer 61440
Assert-Rejected { Get-ArchiveScopeGeneration $badScope } 'invalid_scope_response'
$goodScope=ConvertFrom-ArchiveObject '{"isError":false,"structuredContent":{"active":true,"scope_generation":"88888888-1111-2222-3333-444444444444"}}' $serializer 61440
Assert-Test ((Get-ArchiveScopeGeneration $goodScope) -ceq '88888888-1111-2222-3333-444444444444') 'Generation did not match current synthetic scope.'
$toolError=ConvertFrom-ArchiveObject '{"isError":true,"structuredContent":{"error_code":"stale_scope"}}' $serializer 61440
Assert-Test ((Get-ArchiveToolData $toolError)['error_code'] -ceq 'stale_scope') 'Safe tool error was lost.'
Assert-Rejected { Get-ArchiveScopeGeneration $toolError } 'scope_service_unavailable'
Assert-Rejected { Get-ArchiveToolData $empty } 'invalid_tool_response'
Assert-Rejected { ConvertTo-ArchiveOutput @{synthetic=('x'*(128*1024))} $serializer } 'response_too_large'
Assert-Test ((ConvertTo-ArchiveOutput @{synthetic='only'} $serializer) -ceq '{"synthetic":"only"}') 'Structured output changed.'

$clock=[Diagnostics.Stopwatch]::StartNew()
$reader=New-Object QqAiArchiveCli.BoundedReader([IO.StringReader]::new("one`r`ntwo`n"),$clock,1000)
Assert-Test ($reader.ReadFrame() -ceq 'one') 'CRLF fixture failed.'
Assert-Test ($reader.ReadFrame() -ceq 'two') 'Second fixture frame was lost.'
$eofRejected=$false
try { $reader.ReadFrame() | Out-Null } catch { $eofRejected=$true }
Assert-Test $eofRejected 'EOF was not bounded.'
$clock=[Diagnostics.Stopwatch]::StartNew()
$reader=New-Object QqAiArchiveCli.BoundedReader([IO.StringReader]::new('x'*(1024*1024+1)),$clock,10000)
$sizeRejected=$false
try { $reader.ReadFrame() | Out-Null } catch { $sizeRejected=$true }
Assert-Test $sizeRejected 'Oversized synthetic frame was not bounded.'
$clock=[Diagnostics.Stopwatch]::StartNew()
$clock.Stop()
$reader=New-Object QqAiArchiveCli.BoundedReader([IO.StringReader]::new('unread'),$clock,0)
$timeoutRejected=$false
try { $reader.ReadFrame() | Out-Null } catch { $timeoutRejected=$true }
Assert-Test $timeoutRejected 'Expired deadline was not rejected.'

$clock=[Diagnostics.Stopwatch]::StartNew()
$reader=New-Object QqAiArchiveCli.BoundedReader([IO.StringReader]::new($response+"`n"),$clock,1000)
$writer=New-Object IO.MemoryStream
$fakeProcess=[pscustomobject]@{StandardInput=[pscustomobject]@{BaseStream=$writer}}
$result=Send-ArchiveRequest $fakeProcess $reader $serializer 'fixture' 'tools/call' @{name='qq_get_active_scope';arguments=@{}}
$sent=ConvertFrom-ArchiveObject ([Text.Encoding]::UTF8.GetString($writer.ToArray()).Trim()) $serializer 65536
Assert-Test ($sent['method'] -ceq 'tools/call' -and $sent['params']['name'] -ceq 'qq_get_active_scope') 'Synthetic exchange did not match requested tool.'
Assert-Rejected { Send-ArchiveRequest $fakeProcess $reader $serializer 'oversize' 'tools/call' @{name='qq_search_messages';arguments=@{query=('x'*65536)}} } 'request_too_large'

# Build Chinese fixture text from code points so the test itself also works in
# Windows PowerShell 5.1 when this UTF-8 source has no BOM.
$chinese=([string][char]0x8BFE)+'/'+([char]0x901A)+([char]0x77E5)+'/'+([char]0x5357)+([char]0x54EA)+([char]0x2460)
$writer.SetLength(0)
$clock=[Diagnostics.Stopwatch]::StartNew()
$reader=New-Object QqAiArchiveCli.BoundedReader([IO.StringReader]::new($response+"`n"),$clock,1000)
$result=Send-ArchiveRequest $fakeProcess $reader $serializer 'fixture' 'tools/call' @{name='qq_search_messages';arguments=@{query=$chinese}}
$bytes=$writer.ToArray()
Assert-Test (-not ($bytes.Length -ge 3 -and $bytes[0] -eq 239 -and $bytes[1] -eq 187 -and $bytes[2] -eq 191)) 'Input acquired a UTF-8 BOM.'
$sent=ConvertFrom-ArchiveObject ([Text.UTF8Encoding]::new($false,$true).GetString($bytes).Trim()) $serializer 65536
Assert-Test ($sent['params']['arguments']['query'] -ceq $chinese) 'Chinese query bytes did not round-trip as UTF-8.'
$prefix='x'*1023
$encoded=[Text.UTF8Encoding]::new($false,$true).GetBytes($prefix+$chinese+"`nnext`n")
$stream=New-Object IO.MemoryStream(,$encoded)
$textReader=New-Object IO.StreamReader($stream,[Text.UTF8Encoding]::new($false,$true),$false,128)
$clock=[Diagnostics.Stopwatch]::StartNew()
$reader=New-Object QqAiArchiveCli.BoundedReader($textReader,$clock,1000)
Assert-Test ($reader.ReadFrame() -ceq $prefix+$chinese) 'Chinese output split across byte and character buffers was corrupted.'
Assert-Test ($reader.ReadFrame() -ceq 'next') 'Frame after Chinese boundary was lost.'

[pscustomobject]@{SyntheticOnly=$true;Passed=$true;Assertions=$testCount;LiveProcessStarted=$false;ArchiveRead=$false;PipeConnected=$false}|ConvertTo-Json -Compress
