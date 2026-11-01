#requires -version 5.1
[CmdletBinding(DefaultParameterSetName='Call')]
param(
    [Parameter(Mandatory=$true,ParameterSetName='Call')]
    [ValidateSet('qq_get_active_scope','qq_list_scope_groups','qq_get_coverage','qq_search_messages','qq_get_message_context','qq_list_attachments','qq_read_attachment_text','qq_get_sync_status')]
    [string]$Tool,
    [Parameter(ParameterSetName='Call')]
    [string]$ArgumentsJson='{}',
    [Parameter(Mandatory=$true,ParameterSetName='List')]
    [switch]$ListTools
)

# This is a transport client, not an authorization or archive owner. The live
# GUI and the same MCP service used by Codex enforce every group/time boundary.
Set-StrictMode -Version Latest
$ErrorActionPreference='Stop'
$ProgressPreference='SilentlyContinue'

$stdioSource=@'
using System;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading.Tasks;

namespace QqAiArchiveCli {
    public sealed class BoundedReader {
        private readonly TextReader reader;
        private readonly Stopwatch clock;
        private readonly int timeout;
        private readonly char[] chunk = new char[1024];
        private string pending = "";
        private int total;
        public BoundedReader(TextReader reader, Stopwatch clock, int timeout) {
            this.reader=reader; this.clock=clock; this.timeout=timeout;
        }
        public string ReadFrame() {
            while (true) {
                int end=pending.IndexOf('\n');
                if (end>=0) {
                    string frame=pending.Substring(0,end).TrimEnd('\r');
                    pending=pending.Substring(end+1);
                    if(frame.Length==0) throw new InvalidDataException();
                    return frame;
                }
                int remaining=timeout-(int)clock.ElapsedMilliseconds;
                if(remaining<=0) throw new TimeoutException();
                Task<int> read=reader.ReadAsync(chunk,0,chunk.Length);
                if(!read.Wait(remaining)) throw new TimeoutException();
                int count=read.Result;
                if(count==0) throw new EndOfStreamException();
                total+=count;
                // Protocol content and structuredContent duplicate each other.
                // The separately serialized public result is capped at 128 KiB.
                if(total>2*1024*1024 || pending.Length+count>1024*1024)
                    throw new InvalidDataException();
                pending+=new string(chunk,0,count);
            }
        }
    }
}
'@

function New-ArchiveSerializer {
    Add-Type -AssemblyName System.Web.Extensions
    $serializer=New-Object System.Web.Script.Serialization.JavaScriptSerializer
    $serializer.MaxJsonLength=2*1024*1024
    $serializer.RecursionLimit=32
    return $serializer
}

function ConvertFrom-ArchiveObject([string]$Json,$Serializer,[int]$MaximumBytes) {
    if([string]::IsNullOrWhiteSpace($Json) -or [Text.Encoding]::UTF8.GetByteCount($Json) -gt $MaximumBytes) {
        throw 'invalid_json_object'
    }
    try { $value=$Serializer.DeserializeObject($Json) } catch { throw 'invalid_json_object' }
    if($value -isnot [Collections.Generic.Dictionary[string,object]]) { throw 'invalid_json_object' }
    # Do not enumerate the dictionary into pipeline entries.
    return ,$value
}

function Assert-ArchiveArguments($Value,[string]$ToolName) {
    foreach($key in $Value.Keys) {
        # The caller must never select a cached or arbitrary generation.
        if([string]::Equals($key,'scope_generation',[StringComparison]::OrdinalIgnoreCase)) {
            throw 'caller_generation_forbidden'
        }
    }
    if($ToolName -ceq 'qq_get_active_scope' -and $Value.Count -ne 0) { throw 'invalid_arguments' }
}

function Get-ArchiveEnvelope([string]$Json,[string]$ExpectedId,$Serializer) {
    $value=ConvertFrom-ArchiveObject $Json $Serializer (2*1024*1024)
    if($value.Count -ne 3 -or -not $value.ContainsKey('jsonrpc') -or $value['jsonrpc'] -cne '2.0' -or
       -not $value.ContainsKey('id') -or $value['id'] -isnot [string] -or $value['id'] -cne $ExpectedId) {
        throw 'invalid_protocol_response'
    }
    if($value.ContainsKey('error')) { throw 'mcp_protocol_error' }
    if(-not $value.ContainsKey('result') -or $value['result'] -isnot [Collections.Generic.Dictionary[string,object]]) {
        throw 'invalid_protocol_response'
    }
    return ,$value['result']
}

function Get-ArchiveToolData($Result) {
    if(-not $Result.ContainsKey('isError') -or $Result['isError'] -isnot [bool] -or
       -not $Result.ContainsKey('structuredContent') -or
       $Result['structuredContent'] -isnot [Collections.Generic.Dictionary[string,object]]) {
        throw 'invalid_tool_response'
    }
    # Both successful source data and sanitized service errors are structured.
    # Never forward arbitrary stdout, stderr, or unrecognized response frames.
    return ,$Result['structuredContent']
}

function Get-ArchiveScopeGeneration($ScopeResult) {
    if($ScopeResult['isError']) { throw 'scope_service_unavailable' }
    $scope=Get-ArchiveToolData $ScopeResult
    if(-not $scope.ContainsKey('active') -or $scope['active'] -isnot [bool]) { throw 'invalid_scope_response' }
    if(-not $scope['active']) { throw 'no_active_scope' }
    $generation=[Guid]::Empty
    if(-not $scope.ContainsKey('scope_generation') -or $scope['scope_generation'] -isnot [string] -or
       -not [Guid]::TryParseExact($scope['scope_generation'],'D',[ref]$generation) -or $generation -eq [Guid]::Empty) {
        throw 'invalid_scope_response'
    }
    return $generation.ToString('D')
}

function ConvertTo-ArchiveOutput($Value,$Serializer) {
    $json=$Serializer.Serialize($Value)
    if([Text.Encoding]::UTF8.GetByteCount($json) -gt 128*1024) { throw 'response_too_large' }
    return $json
}

function Send-ArchiveRequest($Process,$Reader,$Serializer,[string]$Id,[string]$Method,$Parameters) {
    $request=$Serializer.Serialize(@{jsonrpc='2.0';id=$Id;method=$Method;params=$Parameters})
    if([Text.Encoding]::UTF8.GetByteCount($request) -gt 64*1024) { throw 'request_too_large' }
    Write-ArchiveFrame $Process $request
    return ,(Get-ArchiveEnvelope ($Reader.ReadFrame()) $Id $Serializer)
}

function Write-ArchiveFrame($Process,[string]$Frame) {
    # Do not use the host console codepage, PowerShell native-pipeline encoding,
    # or an implicit Process.StandardInput StreamWriter encoding.
    $bytes=[Text.UTF8Encoding]::new($false,$true).GetBytes($Frame+"`n")
    $Process.StandardInput.BaseStream.Write($bytes,0,$bytes.Length)
    $Process.StandardInput.BaseStream.Flush()
}

function Assert-ArchivePlainPath([string]$Path,[bool]$IsDirectory) {
    $item=Get-Item -LiteralPath $Path -Force
    if($item.PSIsContainer -ne $IsDirectory) { throw 'deployment_path_invalid' }
    for($candidate=$item;$null -ne $candidate;) {
        if($candidate.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw 'deployment_path_invalid' }
        if($candidate -is [IO.DirectoryInfo]) { $candidate=$candidate.Parent } else { $candidate=$candidate.Directory }
    }
}

$process=$null
$started=$false
$publicJson=$null
try {
    if($PSVersionTable.PSEdition -cne 'Desktop') { throw 'windows_powershell_required' }
    $names=@('qq_get_active_scope','qq_list_scope_groups','qq_get_coverage','qq_search_messages','qq_get_message_context','qq_list_attachments','qq_read_attachment_text','qq_get_sync_status')
    if(-not $ListTools -and $Tool -cnotin $names) { throw 'tool_not_allowed' }
    $serializer=New-ArchiveSerializer
    $arguments=ConvertFrom-ArchiveObject $ArgumentsJson $serializer (60*1024)
    Assert-ArchiveArguments $arguments $Tool
    $runtime='D:\QQ-AI-Assistant\Toolchain\dotnet\dotnet.exe'
    $deployment='D:\QQ-AI-Assistant\App\current'
    $entry='D:\QQ-AI-Assistant\App\current\QqAiAssistant.Mcp.dll'
    $temp='D:\QQ-AI-Assistant\Temp\mcp'
    Assert-ArchivePlainPath $runtime $false
    Assert-ArchivePlainPath $entry $false
    Assert-ArchivePlainPath $deployment $true
    Assert-ArchivePlainPath $temp $true
    if(-not ('QqAiArchiveCli.BoundedReader' -as [type])) {
        $compilerTemp=$env:TEMP
        $compilerTmp=$env:TMP
        try {
            $env:TEMP=$temp
            $env:TMP=$temp
            Add-Type -TypeDefinition $stdioSource
        } finally {
            $env:TEMP=$compilerTemp
            $env:TMP=$compilerTmp
        }
    }
    $start=New-Object Diagnostics.ProcessStartInfo
    $start.FileName=$runtime
    $start.Arguments='"D:\QQ-AI-Assistant\App\current\QqAiAssistant.Mcp.dll" --stdio --pipe qq_ai_archive_v1'
    $start.WorkingDirectory=$deployment
    $start.UseShellExecute=$false
    $start.CreateNoWindow=$true
    $start.RedirectStandardInput=$true
    $start.RedirectStandardOutput=$true
    $start.RedirectStandardError=$true
    $start.StandardOutputEncoding=New-Object Text.UTF8Encoding($false,$true)
    $start.StandardErrorEncoding=New-Object Text.UTF8Encoding($false,$true)
    $start.EnvironmentVariables['DOTNET_ROOT']='D:\QQ-AI-Assistant\Toolchain\dotnet'
    $start.EnvironmentVariables['DOTNET_CLI_HOME']='D:\QQ-AI-Assistant\Toolchain\home'
    $start.EnvironmentVariables['DOTNET_NOLOGO']='1'
    $start.EnvironmentVariables['DOTNET_CLI_TELEMETRY_OPTOUT']='1'
    $start.EnvironmentVariables['TEMP']=$temp
    $start.EnvironmentVariables['TMP']=$temp
    $process=New-Object Diagnostics.Process
    $process.StartInfo=$start
    $clock=[Diagnostics.Stopwatch]::StartNew()
    $started=$process.Start()
    if(-not $started) { throw 'read_service_unavailable' }
    # Drain directly to nowhere: no token/path/raw exception logging.
    $stderrDrain=$process.StandardError.BaseStream.CopyToAsync([IO.Stream]::Null)
    $reader=New-Object QqAiArchiveCli.BoundedReader($process.StandardOutput,$clock,20000)
    $initial=Send-ArchiveRequest $process $reader $serializer 'init' 'initialize' @{
        protocolVersion='2025-11-25';capabilities=@{};clientInfo=@{name='qq-academic-local-cli';version='1.0'}
    }
    if(-not $initial.ContainsKey('protocolVersion') -or $initial['protocolVersion'] -cne '2025-11-25') {
        throw 'invalid_protocol_response'
    }
    Write-ArchiveFrame $process '{"jsonrpc":"2.0","method":"notifications/initialized"}'
    if($ListTools) {
        $result=Send-ArchiveRequest $process $reader $serializer 'list' 'tools/list' @{}
        if(-not $result.ContainsKey('tools') -or @($result['tools']).Count -ne $names.Count) { throw 'invalid_tool_catalog' }
        $seen=New-Object 'Collections.Generic.HashSet[string]' ([StringComparer]::Ordinal)
        foreach($definition in $result['tools']) {
            if($definition -isnot [Collections.Generic.Dictionary[string,object]] -or
               -not $definition.ContainsKey('name') -or $definition['name'] -cnotin $names -or
               -not $seen.Add($definition['name']) -or -not $definition.ContainsKey('annotations') -or
               $definition['annotations'] -isnot [Collections.Generic.Dictionary[string,object]] -or
               -not $definition['annotations'].ContainsKey('readOnlyHint') -or
               $definition['annotations']['readOnlyHint'] -isnot [bool] -or -not $definition['annotations']['readOnlyHint']) {
                throw 'invalid_tool_catalog'
            }
        }
        $publicJson=ConvertTo-ArchiveOutput $result $serializer
    } else {
        $scopeResult=Send-ArchiveRequest $process $reader $serializer 'scope' 'tools/call' @{name='qq_get_active_scope';arguments=@{}}
        if($Tool -ceq 'qq_get_active_scope') {
            $publicJson=ConvertTo-ArchiveOutput (Get-ArchiveToolData $scopeResult) $serializer
        } else {
            $arguments.Add('scope_generation',(Get-ArchiveScopeGeneration $scopeResult))
            $result=Send-ArchiveRequest $process $reader $serializer 'read' 'tools/call' @{name=$Tool;arguments=$arguments}
            $publicJson=ConvertTo-ArchiveOutput (Get-ArchiveToolData $result) $serializer
        }
    }
} catch {
    # Only these locally defined, bounded diagnostics may leave the bridge.
    $safeCodes=@('invalid_json_object','caller_generation_forbidden','invalid_arguments','invalid_protocol_response','mcp_protocol_error','invalid_tool_response','scope_service_unavailable','no_active_scope','invalid_scope_response','response_too_large','request_too_large','deployment_path_invalid','windows_powershell_required','tool_not_allowed','read_service_unavailable','invalid_tool_catalog')
    $code=$_.Exception.Message
    if($code -cnotin $safeCodes) { $code='read_service_error_or_timeout' }
    $publicJson='{"error_code":"'+$code+'","source_text_returned":false}'
} finally {
    if($null -ne $process) {
        if($started) {
            try { $process.StandardInput.Close() } catch {}
            try {
                if(-not $process.WaitForExit(2000)) {
                    # Only the exact Process object started above, never names/PIDs discovered elsewhere.
                    $process.Kill()
                    $null=$process.WaitForExit(2000)
                }
            } catch {}
        }
        $process.Dispose()
    }
}
# A CLI emits exactly one UTF-8 JSON line, independent of the Windows console
# codepage. Use stdout capture rather than PowerShell's object pipeline.
$outputBytes=[Text.UTF8Encoding]::new($false,$true).GetBytes($publicJson+"`n")
$stdout=[Console]::OpenStandardOutput()
$stdout.Write($outputBytes,0,$outputBytes.Length)
$stdout.Flush()
