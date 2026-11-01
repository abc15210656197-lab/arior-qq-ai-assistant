#requires -version 5.1
[CmdletBinding()]
param()

# Analyze the existing, pinned CSV only. No export, QQ startup, DB access or
# approval marker. Traced C: paths are written only to the private D: report.
Set-StrictMode -Version Latest
$ErrorActionPreference='Stop'
$ProgressPreference='SilentlyContinue'
$source='D:\QQ-AI-Assistant\Temp\login-path-traces\cdc596a41593448d880083130e9ced10'
$inspection='D:\QQ-AI-Assistant\Temp\procmon-inspection\bd47263d6fcd431db7044c52a113e5df'
$csv=Join-Path $inspection 'login-all.csv'
$pml=Join-Path $source 'file-operations.pml'
$expectedPmlHash='42284A8B14307A865289C3A7984384422601BDD41C600F5C42238A46C468274D'
$expectedCsvHash='93AC514085DC0BAC2299C2F1270CB5CAE591EA12604FF19AB19C0EC7598D0137'
$parent='D:\QQ-AI-Assistant\Temp\procmon-analysis'
$userSid=[Security.Principal.WindowsIdentity]::GetCurrent().User
$guards=[Collections.Generic.List[IDisposable]]::new()
$session=$null
$phase='preflight'
$summary=$null
$analysis=$null
$failureType=$null
$clock=[Diagnostics.Stopwatch]::StartNew()

function Check([bool]$Value) { if(-not $Value) { throw 'Analysis validation failed.' } }
function Check-Ancestors([string]$Directory) {
    for($item=[IO.DirectoryInfo]::new($Directory);$null -ne $item;$item=$item.Parent) { Check ($item.Exists -and -not ($item.Attributes -band [IO.FileAttributes]::ReparsePoint)) }
}
function Open-Guard([string]$Path,[string]$Directory,[long]$MaxBytes) {
    Check ([IO.Path]::GetDirectoryName($Path) -ceq $Directory)
    $item=Get-Item -LiteralPath $Path -Force
    Check (-not $item.PSIsContainer -and -not ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) -and $item.Length -gt 0 -and $item.Length -le $MaxBytes)
    Check ((Get-Acl -LiteralPath $Path).GetOwner([Security.Principal.SecurityIdentifier]).Equals($userSid))
    $stream=[IO.File]::Open($Path,[IO.FileMode]::Open,[IO.FileAccess]::Read,[IO.FileShare]::Read)
    $guards.Add($stream)
    return $stream
}
function Read-Receipt([string]$Path,[string]$Directory) {
    $stream=Open-Guard $Path $Directory 128KB
    $reader=[IO.StreamReader]::new($stream,[Text.UTF8Encoding]::new($false,$true),$true,4096,$true)
    try { return ($reader.ReadToEnd()|ConvertFrom-Json) } finally { $reader.Dispose() }
}
function Write-PrivateJson([string]$Name,$Value) {
    Check ($Name -cin @('analysis-summary.json','c-potential-changes.json'))
    $pending=Join-Path $session ([Guid]::NewGuid().ToString('N')+'.tmp')
    $destination=Join-Path $session $Name
    $created=$false
    try {
        $rights=[Security.AccessControl.FileSystemRights]::Write -bor [Security.AccessControl.FileSystemRights]::ReadPermissions -bor [Security.AccessControl.FileSystemRights]::TakeOwnership
        $stream=[IO.FileStream]::new($pending,[IO.FileMode]::CreateNew,$rights,[IO.FileShare]::None,4096,[IO.FileOptions]::None)
        $created=$true
        try {
            $acl=$stream.GetAccessControl();$access=$acl.GetSecurityDescriptorSddlForm([Security.AccessControl.AccessControlSections]::Access)
            $acl.SetOwner($userSid);$stream.SetAccessControl($acl)
            $after=$stream.GetAccessControl()
            Check ($after.GetOwner([Security.Principal.SecurityIdentifier]).Equals($userSid) -and $after.GetSecurityDescriptorSddlForm([Security.AccessControl.AccessControlSections]::Access) -ceq $access)
            $bytes=[Text.Encoding]::UTF8.GetBytes(($Value|ConvertTo-Json -Depth 8))
            Check ($bytes.Length -le 128MB)
            $stream.Write($bytes,0,$bytes.Length);$stream.Flush($true)
        } finally { $stream.Dispose() }
        [IO.File]::Move($pending,$destination);$created=$false
        Check ((Get-Acl -LiteralPath $destination).GetOwner([Security.Principal.SecurityIdentifier]).Equals($userSid))
    } finally { if($created -and [IO.File]::Exists($pending)) { [IO.File]::Delete($pending) } }
}

$analyzerSource=@'
using System;
using System.IO;
using System.Text;
using System.Linq;
using System.Diagnostics;
using System.Globalization;
using System.Text.RegularExpressions;
using System.Collections.Generic;
using Microsoft.VisualBasic.FileIO;
namespace QqCsv {
 public sealed class Identity {
  public int ProcessId; public long StartTicks; public long ExitTicks; public string Kind;
  public Identity(int id,long start,long exit,string kind){ProcessId=id;StartTicks=start;ExitTicks=exit;Kind=kind;}
 }
 public sealed class Count { public long Attempts; public long Success; public long NotSuccess; public void Add(bool success){Attempts++;if(success)Success++;else NotSuccess++;} }
 public sealed class Change {
  public string Path; public string Operation; public string Result; public string Classification;
  public long Count;
 }
 public sealed class Result {
  public long Rows, UnknownPidRows, TimeParseFailures, TimeOutsideCaptureRows, IdentityTimeMismatchRows;
  public long UnknownOperationLabels, UnknownResultLabels, NonFileSystemRows, EmptyPathRows, UnknownVolumeRows, CreateFileDetailUnparsedRows;
  public long OwnedRootRows, OwnedDescendantRows, ControlRows, ControlMarkerReadSuccessRows;
  public long C, D, Other, Unknown;
  public Dictionary<string,long> Operations=new Dictionary<string,long>(StringComparer.Ordinal);
  public Dictionary<string,long> Results=new Dictionary<string,long>(StringComparer.Ordinal);
  public Dictionary<int,long> Pids=new Dictionary<int,long>();
  public Dictionary<string,Count> CByOperationResult=new Dictionary<string,Count>(StringComparer.Ordinal);
  public Dictionary<string,Count> CByClassification=new Dictionary<string,Count>(StringComparer.Ordinal);
  public Dictionary<string,Change> PrivateChanges=new Dictionary<string,Change>(StringComparer.OrdinalIgnoreCase);
  public double Seconds;
 }
 public sealed class LimitedReader:TextReader {
  readonly TextReader inner; readonly Stopwatch timer; int fieldBytes,recordBytes,columns=1;bool quoted,pending,high;
  public LimitedReader(TextReader value,Stopwatch watch){inner=value;timer=watch;}
  void Deadline(){if(timer.Elapsed.TotalSeconds>=110)throw new InvalidDataException("Analysis time limit.");}
  void Accept(char c){
   bool outside=!quoted;
   if(quoted&&pending){if(c=='"'){pending=false;outside=false;}else{quoted=false;pending=false;outside=true;}}
   else if(quoted&&c=='"')pending=true;
   else if(!quoted&&c=='"'){quoted=true;outside=false;}
   if(outside&&(c==','||c=='\r'||c=='\n')){fieldBytes=0;high=false;if(c==','){if(++columns>32)throw new InvalidDataException("CSV columns limit.");}else{columns=1;recordBytes=0;}return;}
   int bytes=c<=0x7f?1:c<=0x7ff?2:(Char.IsLowSurrogate(c)&&high?1:3);high=Char.IsHighSurrogate(c);
   fieldBytes+=bytes;recordBytes+=bytes;if(fieldBytes>16384||recordBytes>524288)throw new InvalidDataException("CSV field limit.");
  }
  public override int Peek(){Deadline();return inner.Peek();}
  public override int Read(){Deadline();int v=inner.Read();if(v>=0)Accept((char)v);return v;}
  public override int Read(char[] b,int i,int n){Deadline();int read=inner.Read(b,i,Math.Min(n,4096));for(int k=0;k<read;k++)Accept(b[i+k]);return read;}
  protected override void Dispose(bool d){if(d)inner.Dispose();base.Dispose(d);}
 }
 public static class Analyzer {
  static readonly Regex OpLabel=new Regex(@"^[A-Za-z][A-Za-z0-9 _./()-]{0,95}$",RegexOptions.Compiled|RegexOptions.CultureInvariant);
  static readonly Regex ResultLabel=new Regex(@"^(?:[A-Z][A-Z0-9 _./()-]{0,95}|0x[0-9A-Fa-f]{8})$",RegexOptions.Compiled|RegexOptions.CultureInvariant);
  static readonly Regex InfoFamily=new Regex(@"^(?:Query|Set)[A-Za-z0-9]+(?:File|Volume)$",RegexOptions.Compiled|RegexOptions.CultureInvariant);
  static readonly Regex Desired=new Regex(@"(?:^|, )Desired Access: (.*?)(?=, [A-Za-z][A-Za-z /_-]*:|$)",RegexOptions.Compiled|RegexOptions.CultureInvariant);
  static readonly Regex Disposition=new Regex(@"(?:^|, )Disposition: ([^,]+)",RegexOptions.Compiled|RegexOptions.CultureInvariant);
  static readonly Regex WriteAccess=new Regex(@"\b(?:Write|Append|Delete|Generic All|All Access|Maximum Allowed)\b",RegexOptions.Compiled|RegexOptions.IgnoreCase|RegexOptions.CultureInvariant);
  static readonly HashSet<string> FileOps=new HashSet<string>(new[]{"CreateFile","CloseFile","ReadFile","WriteFile","FlushBuffersFile","QueryOpen","QueryDirectory","QueryEAFile","CreateFileMapping","FileSystemControl","DeviceIoControl","LockFile","UnlockFileSingle","UnlockFileAll","NotifyChangeDirectory","SetIoPriorityHint","QueryIoPriorityHint"},StringComparer.Ordinal);
  static void Inc(Dictionary<string,long> d,string k){long n;d.TryGetValue(k,out n);d[k]=n+1;}
  static void AddCount(Dictionary<string,Count>d,string k,bool success){Count c;if(!d.TryGetValue(k,out c)){c=new Count();d.Add(k,c);}c.Add(success);}
  static string Volume(string p){
   if(String.IsNullOrWhiteSpace(p))return "Unknown";
   if(p.StartsWith(@"\\?\",StringComparison.Ordinal)||p.StartsWith(@"\??\",StringComparison.Ordinal))p=p.Substring(4);
   if(p.Length>=3&&p[1]==':'&&(p[2]=='\\'||p[2]=='/')){char c=Char.ToUpperInvariant(p[0]);if(c=='C')return "C";if(c=='D')return "D";if(c>='A'&&c<='Z')return "Other";}
   if(p.StartsWith(@"\\",StringComparison.Ordinal)||p.StartsWith(@"UNC\",StringComparison.OrdinalIgnoreCase))return "Other";
   return "Unknown";
  }
  static string Potential(string op,string detail,Result totals){
   if(op=="WriteFile")return "WriteFile";
   if(op.StartsWith("Set",StringComparison.Ordinal))return "SetInformation";
   if(op=="FlushBuffersFile")return "FlushBuffers";
   if(op=="FileSystemControl")return "FileSystemControl";
   if(op=="DeviceIoControl")return "DeviceIoControl";
   if(op!="CreateFile")return null;
   Match a=Desired.Match(detail),d=Disposition.Match(detail);
   if(!a.Success||!d.Success){totals.CreateFileDetailUnparsedRows++;return null;}
   bool write=WriteAccess.IsMatch(a.Groups[1].Value),nonopen=!String.Equals(d.Groups[1].Value.Trim(),"Open",StringComparison.OrdinalIgnoreCase);
   return write?(nonopen?"CreateFileWriteDeleteAndNonOpen":"CreateFileWriteDeleteAccess"):(nonopen?"CreateFileNonOpenDisposition":null);
  }
  static bool TimeOfDay(string value,out TimeSpan time){
   if(TimeSpan.TryParse(value,CultureInfo.InvariantCulture,out time)&&time>=TimeSpan.Zero&&time<TimeSpan.FromDays(1))return true;
   DateTime parsed;
   string[] formats={"H:mm:ss.FFFFFFF","HH:mm:ss.FFFFFFF","h:mm:ss.FFFFFFF tt","hh:mm:ss.FFFFFFF tt","H:mm:ss","h:mm:ss tt"};
   if(DateTime.TryParseExact(value,formats,CultureInfo.InvariantCulture,DateTimeStyles.AllowWhiteSpaces,out parsed)){time=parsed.TimeOfDay;return true;}
   return false;
  }
  public static Result Run(string csv,Identity[] ids,int control,string marker,DateTimeOffset captureStart,DateTimeOffset captureEnd,TimeZoneInfo zone){
   Stopwatch watch=Stopwatch.StartNew();Result r=new Result();Dictionary<int,Identity> map=ids.ToDictionary(x=>x.ProcessId);
   DateTime first=TimeZoneInfo.ConvertTime(captureStart,zone).Date,last=TimeZoneInfo.ConvertTime(captureEnd,zone).Date;
   if((last-first).TotalDays<0||(last-first).TotalDays>1)throw new InvalidDataException("Capture date range.");
   using(StreamReader sr=new StreamReader(csv,new UTF8Encoding(false,true),true,65536))
   using(LimitedReader limited=new LimitedReader(sr,watch))
   using(TextFieldParser p=new TextFieldParser(limited)){
    p.TextFieldType=FieldType.Delimited;p.SetDelimiters(",");p.HasFieldsEnclosedInQuotes=true;p.TrimWhiteSpace=false;
    string[] header=p.ReadFields();if(header==null||header.Length>32)throw new InvalidDataException("CSV header.");
    Dictionary<string,int> h=new Dictionary<string,int>(StringComparer.Ordinal);for(int i=0;i<header.Length;i++)h.Add(header[i],i);
    string[] required={"Time of Day","Process Name","PID","Operation","Path","Result","Detail"};foreach(string key in required)if(!h.ContainsKey(key))throw new InvalidDataException("CSV schema.");
    int ht=h["Time of Day"],hi=h["PID"],ho=h["Operation"],hp=h["Path"],hr=h["Result"],hd=h["Detail"];
    while(!p.EndOfData){
     if(watch.Elapsed.TotalSeconds>=110)throw new InvalidDataException("Analysis time limit.");
     string[] f=p.ReadFields();if(f==null||f.Length!=header.Length)throw new InvalidDataException("CSV record.");
     foreach(string field in f)if(field.Length>16384||Encoding.UTF8.GetByteCount(field)>16384)throw new InvalidDataException("CSV field limit.");
     r.Rows++;string rawOp=f[ho],rawResult=f[hr],path=f[hp];
     string op=OpLabel.IsMatch(rawOp)?rawOp:"UNCLASSIFIED_OPERATION_LABEL",result=ResultLabel.IsMatch(rawResult)?rawResult:"UNCLASSIFIED_RESULT_LABEL";
     if(op=="UNCLASSIFIED_OPERATION_LABEL")r.UnknownOperationLabels++;if(result=="UNCLASSIFIED_RESULT_LABEL")r.UnknownResultLabels++;
     Inc(r.Operations,op);Inc(r.Results,result);if(!FileOps.Contains(rawOp)&&!InfoFamily.IsMatch(rawOp))r.NonFileSystemRows++;
     int pid;Identity id=null;bool known=Int32.TryParse(f[hi],NumberStyles.None,CultureInfo.InvariantCulture,out pid)&&map.TryGetValue(pid,out id);
     if(known){long n;r.Pids.TryGetValue(pid,out n);r.Pids[pid]=n+1;if(id.Kind=="Control")r.ControlRows++;else if(id.Kind=="OwnedRoot")r.OwnedRootRows++;else r.OwnedDescendantRows++;}else r.UnknownPidRows++;
     TimeSpan tod;bool timeParsed=TimeOfDay(f[ht],out tod),captureMatch=false,lifeMatch=false;
     if(!timeParsed)r.TimeParseFailures++;
     else for(DateTime day=first;day<=last;day=day.AddDays(1)){
      DateTime local=DateTime.SpecifyKind(day.Add(tod),DateTimeKind.Unspecified);
      if(zone.IsInvalidTime(local)||zone.IsAmbiguousTime(local))continue;
      long ticks=TimeZoneInfo.ConvertTimeToUtc(local,zone).Ticks;
      if(ticks>=captureStart.UtcDateTime.Ticks&&ticks<=captureEnd.UtcDateTime.Ticks){captureMatch=true;if(known&&ticks>=id.StartTicks&&ticks<=id.ExitTicks)lifeMatch=true;}
     }
     if(timeParsed&&!captureMatch)r.TimeOutsideCaptureRows++;if(timeParsed&&captureMatch&&known&&!lifeMatch)r.IdentityTimeMismatchRows++;
     string v=Volume(path);if(v=="C")r.C++;else if(v=="D")r.D++;else if(v=="Other")r.Other++;else{r.Unknown++;r.UnknownVolumeRows++;}
     if(String.IsNullOrWhiteSpace(path))r.EmptyPathRows++;
     bool success=String.Equals(rawResult,"SUCCESS",StringComparison.Ordinal);
     if(pid==control&&rawOp=="ReadFile"&&success&&String.Equals(path,marker,StringComparison.OrdinalIgnoreCase))r.ControlMarkerReadSuccessRows++;
     if(v=="C"){
      string potential=Potential(rawOp,f[hd],r);
      if(potential!=null){
       AddCount(r.CByOperationResult,op+" | "+result,success);AddCount(r.CByClassification,potential,success);
       string key=path+'\0'+op+'\0'+result+'\0'+potential;Change change;
       if(!r.PrivateChanges.TryGetValue(key,out change)){change=new Change{Path=path,Operation=op,Result=result,Classification=potential};r.PrivateChanges.Add(key,change);}change.Count++;
      }
     }
    }
   }
   r.Seconds=watch.Elapsed.TotalSeconds;return r;
  }
 }
}
'@

try {
    Check ($PSVersionTable.PSEdition -ceq 'Desktop')
    Check-Ancestors $source;Check-Ancestors $inspection;Check-Ancestors ([IO.Path]::GetDirectoryName($parent))
    $drive=[IO.DriveInfo]::new('D:\');Check ($drive.IsReady -and $drive.DriveFormat -ceq 'NTFS' -and $drive.AvailableFreeSpace -ge 15GB)
    Check ((Get-Acl -LiteralPath 'D:\QQ-AI-Assistant').GetOwner([Security.Principal.SecurityIdentifier]).Equals($userSid))
    $export=Read-Receipt (Join-Path $inspection 'inspection-report.json') $inspection
    $collector=Read-Receipt (Join-Path $source 'collector-report.json') $source
    $cleanup=Read-Receipt (Join-Path $source 'owned-tree-cleanup.json') $source
    $launch=Read-Receipt (Join-Path $source 'launch-receipt.json') $source
    Check ($export.ExportSucceeded -eq $true -and $export.Forced -eq $false -and $export.OriginalUnchanged -eq $true -and $export.WorkingCopyUnchanged -eq $true -and $export.InputSha256 -ceq $expectedPmlHash)
    Check ($collector.Provider -ceq 'Procmon' -and $collector.SessionId -ceq 'cdc596a41593448d880083130e9ced10' -and $collector.ReadyConfirmed -eq $true -and
        $collector.Forced -eq $false -and $collector.Incomplete -eq $false -and $collector.ProcessExited -eq $true -and $collector.PathsVerified -eq $false)
    Check ($cleanup.CleanupVerified -eq $true -and $cleanup.OwnedStillRunning -eq 0 -and $cleanup.UnattributedQQRemaining -eq 0 -and @($cleanup.CleanupErrors).Count -eq 0)
    Check ($launch.TraceSession -ceq $source -and $launch.TraceBackend -ceq 'Procmon' -and $launch.RawOutputDiscarded -eq $true)
    $null=Open-Guard $csv $inspection 2GB
    $null=Open-Guard $pml $source 768MB
    $csvHash=(Get-FileHash -LiteralPath $csv -Algorithm SHA256).Hash
    $pmlHash=(Get-FileHash -LiteralPath $pml -Algorithm SHA256).Hash
    Check ($csvHash -ceq $expectedCsvHash -and $pmlHash -ceq $expectedPmlHash)
    if(-not [IO.Directory]::Exists($parent)){$null=New-Item -ItemType Directory -Path $parent}
    Check-Ancestors $parent
    $session=Join-Path $parent ([Guid]::NewGuid().ToString('N'));$null=New-Item -ItemType Directory -Path $session
    Check-Ancestors $session
    Check ((Get-Acl -LiteralPath $session).GetOwner([Security.Principal.SecurityIdentifier]).Equals($userSid) -and -not (Get-Acl -LiteralPath $session).AreAccessRulesProtected)
    $env:TEMP=$session;$env:TMP=$session
    $phase='compile-analyzer'
    Add-Type -AssemblyName Microsoft.VisualBasic
    $vbAssembly=[Microsoft.VisualBasic.FileIO.TextFieldParser].Assembly.Location
    Add-Type -TypeDefinition $analyzerSource -ReferencedAssemblies @('System.dll','System.Core.dll',$vbAssembly)
    $ids=[Collections.Generic.List[QqCsv.Identity]]::new()
    $seen=[Collections.Generic.HashSet[int]]::new()
    $rootCount=0
    $launchTicks=([DateTimeOffset]::Parse($launch.StartedAtUtc,[Globalization.CultureInfo]::InvariantCulture)).UtcDateTime.Ticks
    foreach($identity in @($cleanup.Identities)){
        Check ($identity.ProcessId -gt 0 -and $identity.StartedTicks -gt 0 -and $identity.ExitedTicks -ge $identity.StartedTicks -and $seen.Add([int]$identity.ProcessId))
        $kind='OwnedDescendant';if($identity.ProcessId -eq $launch.LauncherProcessId){Check ($identity.Depth -eq 0 -and $identity.StartedTicks -eq $launchTicks);$kind='OwnedRoot';$rootCount++}
        $ids.Add([QqCsv.Identity]::new([int]$identity.ProcessId,[long]$identity.StartedTicks,[long]$identity.ExitedTicks,$kind))
    }
    Check ($rootCount -eq 1 -and $ids.Count -eq $cleanup.OwnedTracked -and $ids.Count -le 128)
    $control=$collector.Control
    Check ($seen.Add([int]$control.ControlProcessId) -and $control.ControlExitCode -eq 0 -and $control.ExpectedReadFileEvents -eq 200)
    $controlExit=([DateTimeOffset]::Parse($control.ControlProcessExitedUtc,[Globalization.CultureInfo]::InvariantCulture)).UtcDateTime.Ticks
    $ids.Add([QqCsv.Identity]::new([int]$control.ControlProcessId,[long]$control.ControlProcessStartedTicks,$controlExit,'Control'))
    $phase='streaming-analysis'
    $analysis=[QqCsv.Analyzer]::Run($csv,$ids.ToArray(),[int]$control.ControlProcessId,(Join-Path $source 'capture-marker.txt'),
        [DateTimeOffset]::Parse($collector.ProcessStartedUtc,[Globalization.CultureInfo]::InvariantCulture),
        [DateTimeOffset]::Parse($collector.FinishedAtUtc,[Globalization.CultureInfo]::InvariantCulture),[TimeZoneInfo]::Local)
    $phase='hash-readback'
    $csvAfter=(Get-FileHash -LiteralPath $csv -Algorithm SHA256).Hash
    $pmlAfter=(Get-FileHash -LiteralPath $pml -Algorithm SHA256).Hash
    Check ($csvAfter -ceq $csvHash -and $pmlAfter -ceq $pmlHash -and $drive.AvailableFreeSpace -ge 15GB)
    $gapCounts=[ordered]@{UnknownPid=$analysis.UnknownPidRows;TimeParseFailures=$analysis.TimeParseFailures;TimeOutsideCapture=$analysis.TimeOutsideCaptureRows;
        IdentityTimeMismatch=$analysis.IdentityTimeMismatchRows;NonFileSystem=$analysis.NonFileSystemRows;EmptyPath=$analysis.EmptyPathRows;UnknownVolume=$analysis.UnknownVolumeRows;
        UnknownOperationLabel=$analysis.UnknownOperationLabels;UnknownResultLabel=$analysis.UnknownResultLabels;CreateFileDetailUnparsed=$analysis.CreateFileDetailUnparsedRows;
        ControlMarkerMismatch=$(if($analysis.ControlMarkerReadSuccessRows -eq 200){0}else{1});OwnedRowsMissing=$(if($analysis.OwnedRootRows+$analysis.OwnedDescendantRows -gt 0){0}else{1})}
    $hasGaps=(@($gapCounts.Values|Where-Object{$_ -gt 0}).Count -gt 0)
    $potentialAttempts=0L;$potentialSuccess=0L;$potentialNotSuccess=0L
    foreach($count in $analysis.CByClassification.Values){$potentialAttempts+=$count.Attempts;$potentialSuccess+=$count.Success;$potentialNotSuccess+=$count.NotSuccess}
    $privatePath=Join-Path $session 'c-potential-changes.json'
    $summaryPath=Join-Path $session 'analysis-summary.json'
    $private=[ordered]@{SchemaVersion=1;SourceSessionId=$collector.SessionId;CsvSha256=$csvHash;PotentialOnly=$true;PathApprovalGranted=$false;
        Explanation='CreateFile requires write/delete desired access or non-Open disposition; successful opens are potential access, not proof of changed bytes.';
        Entries=@($analysis.PrivateChanges.Values|Sort-Object Path,Operation,Result,Classification)}
    Write-PrivateJson 'c-potential-changes.json' $private
    $summary=[ordered]@{SchemaVersion=1;AnalysisComplete=$true;HasGaps=$hasGaps;GapCounts=$gapCounts;Rows=$analysis.Rows;
        AnalysisSeconds=[Math]::Round($analysis.Seconds,3);ElapsedSeconds=[Math]::Round($clock.Elapsed.TotalSeconds,3);CsvBytes=(Get-Item -LiteralPath $csv).Length;
        CsvSha256=$csvHash;CsvHashUnchanged=($csvAfter -ceq $csvHash);OriginalPmlSha256=$pmlHash;OriginalPmlHashUnchanged=($pmlAfter -ceq $pmlHash);
        ControlProcessId=[int]$control.ControlProcessId;ControlMarkerReadSuccessRows=$analysis.ControlMarkerReadSuccessRows;
        PidCounts=@($analysis.Pids.GetEnumerator()|Sort-Object Key|ForEach-Object{[pscustomobject]@{ProcessId=$_.Key;Rows=$_.Value}});
        PidKinds=@($ids|ForEach-Object{[pscustomobject]@{ProcessId=$_.ProcessId;Kind=$_.Kind}});
        EventTimesVerifiedAgainstCaptureAndProcessLifetimes=($analysis.UnknownPidRows+$analysis.TimeParseFailures+$analysis.TimeOutsideCaptureRows+$analysis.IdentityTimeMismatchRows -eq 0);
        TimeZone=[TimeZoneInfo]::Local.Id;LifetimeToleranceTicks=0;OperationCounts=$analysis.Operations;ResultCounts=$analysis.Results;
        VolumeCounts=[ordered]@{C=$analysis.C;D=$analysis.D;Other=$analysis.Other;Unknown=$analysis.Unknown};
        CPotentialChangeAttempts=$potentialAttempts;CPotentialChangeSuccesses=$potentialSuccess;CPotentialChangeNotSuccesses=$potentialNotSuccess;
        CPotentialUniquePathOperationResultClasses=$analysis.PrivateChanges.Count;CPotentialByOperationResult=$analysis.CByOperationResult;CPotentialByClassification=$analysis.CByClassification;
        SummaryReport=$summaryPath;PrivateCPotentialChangesReport=$privatePath;CsvFile=$csv;PathsVerified=$false;ApprovalMarkerCreated=$false;
        ProcmonStarted=$false;QqStarted=$false;QqDatabasesRead=$false;RawCsvRowsShared=$false;CsvFieldLimitBytes=16384}
    Write-PrivateJson 'analysis-summary.json' $summary
    $phase=$null
} catch {
    $failureType=$_.Exception.GetType().Name
    $summary=[ordered]@{AnalysisComplete=$false;FailurePhase=$phase;ExceptionType=$failureType;SessionDirectory=$session;PathsVerified=$false;ProcmonStarted=$false;QqStarted=$false;RawCsvRowsShared=$false}
} finally {
    foreach($guard in $guards){$guard.Dispose()}
}
$summary|ConvertTo-Json -Depth 8
if($null -ne $failureType){exit 1}
