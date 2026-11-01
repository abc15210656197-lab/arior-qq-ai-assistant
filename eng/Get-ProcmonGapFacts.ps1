#requires -version 5.1
[CmdletBinding()]
param()
Set-StrictMode -Version Latest
$ErrorActionPreference='Stop'
$env:TEMP='D:\QQ-AI-Assistant\Temp\dev';$env:TMP=$env:TEMP
$csv='D:\QQ-AI-Assistant\Temp\procmon-inspection\bd47263d6fcd431db7044c52a113e5df\login-all.csv'
if((Get-FileHash -LiteralPath $csv).Hash -cne '93AC514085DC0BAC2299C2F1270CB5CAE591EA12604FF19AB19C0EC7598D0137'){throw 'Pinned metadata CSV changed.'}
$cleanup=Get-Content -LiteralPath 'D:\QQ-AI-Assistant\Temp\login-path-traces\cdc596a41593448d880083130e9ced10\owned-tree-cleanup.json' -Raw|ConvertFrom-Json
$source=@'
using System;
using System.IO;
using System.Collections.Generic;
using System.Globalization;
using System.Diagnostics;
using System.Text.RegularExpressions;
using Microsoft.VisualBasic.FileIO;
public sealed class QqGapIdentity {
 public int Pid; public long Start,End;
 public QqGapIdentity(int pid,long start,long end){Pid=pid;Start=start;End=end;}
}
public sealed class QqGapResult {
 public Dictionary<string,long> UnclassifiedOperations=new Dictionary<string,long>();
 public Dictionary<string,long> LifetimeByOperation=new Dictionary<string,long>();
 public Dictionary<string,long> LifetimeByPid=new Dictionary<string,long>();
 public Dictionary<string,long> ConhostControls=new Dictionary<string,long>();
 public Dictionary<string,long> CachedWriteDetails=new Dictionary<string,long>();
 public Dictionary<string,long> DSuccessfulWriteRoots=new Dictionary<string,long>();
 public long Rows,BeforeStart,AfterExit,MaximumBeforeTicks,MaximumAfterTicks;
}
public static class QqGapMetadata {
 static void Add(Dictionary<string,long> map,string key){long n;map.TryGetValue(key,out n);map[key]=n+1;}
 public static QqGapResult Run(string path,QqGapIdentity[] identities) {
  var result=new QqGapResult();var ids=new Dictionary<int,QqGapIdentity>();foreach(var id in identities)ids.Add(id.Pid,id);
  var timer=Stopwatch.StartNew();var opPattern=new Regex(@"^[A-Za-z][A-Za-z0-9 _./()-]{0,95}$");
  var zone=TimeZoneInfo.FindSystemTimeZoneById("Taipei Standard Time");
  using(var p=new TextFieldParser(path)){
   p.SetDelimiters(",");p.HasFieldsEnclosedInQuotes=true;
   string[] h=p.ReadFields();int o=Array.IndexOf(h,"Operation"),r=Array.IndexOf(h,"Result"),d=Array.IndexOf(h,"Detail"),f=Array.IndexOf(h,"Path"),i=Array.IndexOf(h,"PID"),t=Array.IndexOf(h,"Time of Day");
   while(!p.EndOfData){
    if(timer.Elapsed.TotalSeconds>60)throw new InvalidDataException("Metadata scan timeout.");
    var a=p.ReadFields();foreach(var field in a)if(field.Length>16384)throw new InvalidDataException("Metadata field limit.");
    result.Rows++;
    if(!opPattern.IsMatch(a[o]))Add(result.UnclassifiedOperations,a[o]);
    int pid=Int32.Parse(a[i],CultureInfo.InvariantCulture);QqGapIdentity id;
    if(ids.TryGetValue(pid,out id)){
     DateTime local=DateTime.SpecifyKind(new DateTime(2026,10,16).Add(TimeSpan.Parse(a[t],CultureInfo.InvariantCulture)),DateTimeKind.Unspecified);
     long eventTicks=TimeZoneInfo.ConvertTimeToUtc(local,zone).Ticks;
     long before=id.Start-eventTicks,after=eventTicks-id.End;
     if(before>0||after>0){Add(result.LifetimeByOperation,a[o]);Add(result.LifetimeByPid,pid.ToString(CultureInfo.InvariantCulture));}
     if(before>0){result.BeforeStart++;result.MaximumBeforeTicks=Math.Max(result.MaximumBeforeTicks,before);}
     if(after>0){result.AfterExit++;result.MaximumAfterTicks=Math.Max(result.MaximumAfterTicks,after);}
    }
    if(a[o]=="FileSystemControl"&&a[f].Equals(@"C:\Windows\System32\conhost.exe",StringComparison.OrdinalIgnoreCase))Add(result.ConhostControls,a[r]+" | "+a[d]);
    if(a[o]=="WriteFile"&&a[f].Equals(@"C:\$CachedWriteThrough",StringComparison.OrdinalIgnoreCase))Add(result.CachedWriteDetails,a[r]+" | "+a[d]);
    if(a[o]=="WriteFile"&&a[r]=="SUCCESS"&&a[f].StartsWith(@"D:\",StringComparison.OrdinalIgnoreCase)){
     string root="OtherD";
     if(a[f].StartsWith(@"D:\HuaweiMoveData\Users\brad\Documents\Tencent Files\",StringComparison.OrdinalIgnoreCase))root="ConfiguredNativeQQData";
     else if(a[f].StartsWith(@"D:\QQ-AI-Assistant\ThirdParty\NapCat\4.18.38\runtime\",StringComparison.OrdinalIgnoreCase))root="NapCatRuntime";
     else if(a[f].StartsWith(@"D:\Program Files\Tencent\QQNT\",StringComparison.OrdinalIgnoreCase))root="NativeQQProgram";
     Add(result.DSuccessfulWriteRoots,root);
    }
   }
  }
  return result;
 }
}
'@
Add-Type -AssemblyName Microsoft.VisualBasic
Add-Type -TypeDefinition $source -ReferencedAssemblies @('System.dll','System.Core.dll',[Microsoft.VisualBasic.FileIO.TextFieldParser].Assembly.Location)
$ids=[Collections.Generic.List[QqGapIdentity]]::new()
foreach($id in $cleanup.Identities){$ids.Add([QqGapIdentity]::new($id.ProcessId,$id.StartedTicks,$id.ExitedTicks))}
$report=Get-Content -LiteralPath 'D:\QQ-AI-Assistant\Temp\login-path-traces\cdc596a41593448d880083130e9ced10\collector-report.json' -Raw|ConvertFrom-Json
$control=$report.Control
$ids.Add([QqGapIdentity]::new($control.ControlProcessId,$control.ControlProcessStartedTicks,([DateTimeOffset]::Parse($control.ControlProcessExitedUtc)).UtcDateTime.Ticks))
[QqGapMetadata]::Run($csv,$ids.ToArray())|ConvertTo-Json -Depth 6
