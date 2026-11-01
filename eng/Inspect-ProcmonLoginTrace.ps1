#requires -version 5.1
[CmdletBinding()]
param([Parameter(Mandatory)][string]$SessionDirectory)

# Offline analysis only. Raw CSV and traced paths stay in the private D: work
# directory; stdout/report contain aggregate metadata, never traced field text.
# This does not approve paths or create an approval marker.
Set-StrictMode -Version Latest
$ErrorActionPreference='Stop'
$ProgressPreference='SilentlyContinue'
if($PSVersionTable.PSEdition -cne 'Desktop' -or $PSVersionTable.PSVersion.Major -ne 5) { throw 'Use Windows PowerShell 5.1.' }
$sourceParent='D:\QQ-AI-Assistant\Temp\login-path-traces'
$inspectionParent='D:\QQ-AI-Assistant\Temp\procmon-inspection'
if($SessionDirectory -cnotmatch '^D:\\QQ-AI-Assistant\\Temp\\login-path-traces\\[a-f0-9]{32}\\?$') { throw 'Invalid fixed diagnostic session.' }
$source=$SessionDirectory.TrimEnd('\')
$sourceId=[IO.Path]::GetFileName($source)
if([IO.Path]::GetDirectoryName($source) -cne $sourceParent -or $sourceId -cnotmatch '^[a-f0-9]{32}$') { throw 'Invalid fixed diagnostic session.' }
$image='D:\QQ-AI-Assistant\Temp\procmon-candidate\0ad17e805128460794b389ff87c27eaa\bundle\Procmon64.exe'
$toolHash='28495E642B2A465474A4EDC58380EAF8B7EE580F3FBCB4141061DEADAFE9B885'
$pmcHash='A8E488BB97D52E5DEC7C9E369AB9A1238CA31208D7D1FCB22044C458D6940E57'
$userSid=[Security.Principal.WindowsIdentity]::GetCurrent().User
$guards=[Collections.Generic.List[IDisposable]]::new()
$session=$null
$working=$null
$csv=$null
$reportPath=$null
$inputHash=$null
$workingHashBefore=$null
$workingHashAfter=$null
$originalUnchanged=$false
$owned=$null
$watchdog=$null
$invocation=$null
$watchdogComplete=$false
$watchState=[hashtable]::Synchronized(@{Forced=$false;Reason=$null;Finished=$false})
$clock=[Diagnostics.Stopwatch]::new()
$exportClock=[Diagnostics.Stopwatch]::new()
$exportPid=$null
$exportStarted=$null
$exportExit=$null
$exportSucceeded=$false
$analysisComplete=$false
$failureCode='preflight'
$exceptionType=$null
$procmonAfter=$null
$qqAfter=$null
$parser=$null
$rowCount=0L
$unknownPidRows=0L
$nonFileSystemRows=0L
$emptyPathRows=0L
$unknownVolumeRows=0L
$unclassifiedResultRows=0L
$controlMarkerRows=0L
$controlId=0
$operationCounts=[Collections.Generic.Dictionary[string,long]]::new([StringComparer]::Ordinal)
$resultCounts=[Collections.Generic.Dictionary[string,long]]::new([StringComparer]::Ordinal)
$identityKinds=[Collections.Generic.Dictionary[int,string]]::new()
$pidCounts=[Collections.Generic.Dictionary[int,long]]::new()
$attributionCounts=[ordered]@{OwnedRoot=0L;OwnedDescendant=0L;Control=0L;Unknown=0L}
$volumeCounts=[ordered]@{C=0L;D=0L;Other=0L;Unknown=0L}
$startedUtc=[DateTimeOffset]::UtcNow.ToString('o')

function Assert-Check([bool]$Condition) { if(-not $Condition) { throw 'Bounded diagnostic validation failed.' } }
function Assert-Ancestors([string]$Directory) {
    for($entry=[IO.DirectoryInfo]::new($Directory);$null -ne $entry;$entry=$entry.Parent) {
        Assert-Check ($entry.Exists -and -not ($entry.Attributes -band [IO.FileAttributes]::ReparsePoint))
    }
}
function Get-DirectFile([string]$Path,[string]$Directory) {
    Assert-Check ([IO.Path]::GetDirectoryName($Path) -ceq $Directory)
    $item=Get-Item -LiteralPath $Path -Force
    Assert-Check (-not $item.PSIsContainer -and -not ($item.Attributes -band [IO.FileAttributes]::ReparsePoint))
    return $item
}
function Assert-Owner([string]$Path) {
    Assert-Check ((Get-Acl -LiteralPath $Path).GetOwner([Security.Principal.SecurityIdentifier]).Equals($userSid))
}
function Read-Receipt([string]$Name) {
    Assert-Check ($Name -cin @('collector-report.json','owned-tree-cleanup.json','launch-receipt.json'))
    $path=Join-Path $source $Name
    $item=Get-DirectFile $path $source
    Assert-Owner $path
    Assert-Check ($item.Length -gt 0 -and $item.Length -le 128KB)
    $stream=[IO.File]::Open($path,[IO.FileMode]::Open,[IO.FileAccess]::Read,[IO.FileShare]::Read)
    $guards.Add($stream)
    Assert-Check ($stream.Length -gt 0 -and $stream.Length -le 128KB -and
        $stream.GetAccessControl().GetOwner([Security.Principal.SecurityIdentifier]).Equals($userSid))
    $reader=[IO.StreamReader]::new($stream,[Text.UTF8Encoding]::new($false,$true),$true,4096,$true)
    try { return ($reader.ReadToEnd() | ConvertFrom-Json) } finally { $reader.Dispose() }
}
function Test-Integer($Value) { return ($Value -is [int] -or $Value -is [long]) }
function Get-ReceiptTime($Value) {
    $parsed=[DateTimeOffset]::MinValue
    [string[]]$formats=@('o',"yyyy-MM-dd'T'HH:mm:ss.fffffff'Z'")
    Assert-Check ($Value -is [string] -and [DateTimeOffset]::TryParseExact($Value,$formats,[Globalization.CultureInfo]::InvariantCulture,
        [Globalization.DateTimeStyles]::AssumeUniversal,[ref]$parsed) -and $parsed.Offset -eq [TimeSpan]::Zero)
    return $parsed
}
function Get-ValidatedReceiptFacts($Collector,$Cleanup,$Launch) {
    Assert-Check ((Test-Integer $Collector.SchemaVersion) -and $Collector.SchemaVersion -eq 1 -and $Collector.Provider -ceq 'Procmon' -and
        $Collector.SessionId -ceq $sourceId -and $Collector.ReadyConfirmed -is [bool] -and $Collector.ReadyConfirmed -and
        $Collector.Forced -is [bool] -and -not $Collector.Forced -and $Collector.Incomplete -is [bool] -and -not $Collector.Incomplete -and
        $Collector.ProcessExited -is [bool] -and $Collector.ProcessExited -and $Collector.PathsVerified -is [bool] -and -not $Collector.PathsVerified -and
        $Collector.ToolSha256 -ceq $toolHash -and $Collector.PmcSha256 -ceq $pmcHash -and (Test-Integer $Collector.ProcessId) -and
        $Collector.ProcessId -gt 0 -and $Collector.ProcessStartedTicks -is [long] -and $Collector.ProcessStartedTicks -gt 0)
    Assert-Check ($Cleanup.CleanupVerified -is [bool] -and $Cleanup.CleanupVerified -and $Cleanup.OwnedStillRunning -eq 0 -and
        $Cleanup.UnattributedQQRemaining -eq 0 -and @($Cleanup.CleanupErrors).Count -eq 0)
    Assert-Check ($Launch.TraceBackend -ceq 'Procmon' -and $Launch.TraceSession -ceq $source -and
        $Launch.ManualLogin -is [bool] -and $Launch.ManualLogin -and $Launch.RawOutputDiscarded -is [bool] -and $Launch.RawOutputDiscarded -and
        (Test-Integer $Launch.LauncherProcessId) -and $Launch.LauncherProcessId -gt 0)
    $launchTime=Get-ReceiptTime $Launch.StartedAtUtc
    $collectorStart=Get-ReceiptTime $Collector.ProcessStartedUtc
    $collectorEnd=Get-ReceiptTime $Collector.FinishedAtUtc
    Assert-Check ($Collector.ProcessStartedTicks -eq $collectorStart.UtcDateTime.Ticks -and $collectorStart -le $launchTime -and
        $launchTime -le $collectorEnd -and $collectorEnd -gt $collectorStart)
    $identities=@($Cleanup.Identities)
    Assert-Check ($identities.Count -ge 1 -and $identities.Count -le 128 -and $Cleanup.OwnedTracked -eq $identities.Count)
    $kinds=[Collections.Generic.Dictionary[int,string]]::new()
    $rootCount=0
    foreach($identity in $identities) {
        Assert-Check ((Test-Integer $identity.ProcessId) -and $identity.ProcessId -gt 0 -and $identity.ProcessId -le [int]::MaxValue -and
            (Test-Integer $identity.ParentProcessId) -and $identity.ParentProcessId -ge 0 -and
            $identity.StartedTicks -is [long] -and $identity.StartedTicks -gt 0 -and $identity.ExitedTicks -is [long] -and
            $identity.ExitedTicks -ge $identity.StartedTicks -and (Test-Integer $identity.Depth) -and $identity.Depth -ge 0 -and $identity.Depth -le 128 -and
            -not $kinds.ContainsKey([int]$identity.ProcessId))
        $kind='OwnedDescendant'
        if($identity.ProcessId -eq $Launch.LauncherProcessId) {
            Assert-Check ($identity.Depth -eq 0 -and $identity.StartedTicks -eq $launchTime.UtcDateTime.Ticks)
            $kind='OwnedRoot'; $rootCount++
        } else { Assert-Check ($identity.Depth -gt 0) }
        $kinds.Add([int]$identity.ProcessId,$kind)
    }
    Assert-Check ($rootCount -eq 1)
    foreach($identity in $identities) {
        if($identity.Depth -gt 0) { Assert-Check ($kinds.ContainsKey([int]$identity.ParentProcessId)) }
    }
    $control=$Collector.Control
    Assert-Check ($control.SchemaVersion -eq 1 -and $control.Provider -ceq 'Procmon' -and $control.SessionId -ceq $sourceId -and
        $control.ProcessId -eq $Collector.ProcessId -and $control.ProcessStartedTicks -eq $Collector.ProcessStartedTicks -and
        $control.PmcSha256 -ceq $pmcHash -and (Test-Integer $control.ControlProcessId) -and $control.ControlProcessId -gt 0 -and
        $control.ControlProcessId -le [int]::MaxValue -and -not $kinds.ContainsKey([int]$control.ControlProcessId) -and
        $control.ControlExitCode -eq 0 -and $control.ExpectedReadFileEvents -eq 200)
    $controlStart=Get-ReceiptTime $control.ControlProcessStartedUtc
    $controlEnd=Get-ReceiptTime $control.ControlProcessExitedUtc
    Assert-Check ($control.ControlProcessStartedTicks -is [long] -and $control.ControlProcessStartedTicks -eq $controlStart.UtcDateTime.Ticks -and
        $controlStart -ge $collectorStart -and $controlEnd -ge $controlStart -and $controlEnd -le $launchTime)
    $kinds.Add([int]$control.ControlProcessId,'Control')
    return [pscustomobject]@{IdentityKinds=$kinds;ControlProcessId=[int]$control.ControlProcessId}
}
function Assert-CsvFields([string[]]$Fields,[int]$ExpectedCount) {
    Assert-Check ($null -ne $Fields -and $Fields.Length -eq $ExpectedCount -and $Fields.Length -le 32)
    foreach($field in $Fields) { Assert-Check ($null -ne $field -and $field.Length -le 16384 -and [Text.Encoding]::UTF8.GetByteCount($field) -le 16384) }
}
function Get-SafeCountLabel([string]$Value,[string[]]$Allowed,[string]$Fallback,[switch]$AllowHex) {
    if($Value -cin $Allowed) { return $Value }
    if($AllowHex -and $Value -cmatch '^0x[0-9A-Fa-f]{8}$') { return 'HEX_STATUS' }
    return $Fallback
}
function Assert-NoTargets {
    Assert-Check (@(Get-Process -Name Procmon,Procmon64,Procmon64a,QQ,NapCat,NapCatWinBootMain -ErrorAction SilentlyContinue).Count -eq 0)
}
function Get-OutputBytes {
    [long]$bytes=0
    foreach($entry in @(Get-ChildItem -LiteralPath $session -Force)) {
        Assert-Check (-not $entry.PSIsContainer -and -not ($entry.Attributes -band [IO.FileAttributes]::ReparsePoint))
        $bytes+=$entry.Length
    }
    return $bytes
}
function Set-OutputOwner([string]$Path) {
    $null=Get-DirectFile $Path $session
    $acl=Get-Acl -LiteralPath $Path
    $access=$acl.GetSecurityDescriptorSddlForm([Security.AccessControl.AccessControlSections]::Access)
    if(-not $acl.GetOwner([Security.Principal.SecurityIdentifier]).Equals($userSid)) {
        $acl.SetOwner($userSid); Set-Acl -LiteralPath $Path -AclObject $acl
    }
    $after=Get-Acl -LiteralPath $Path
    Assert-Check ($after.GetOwner([Security.Principal.SecurityIdentifier]).Equals($userSid) -and
        $after.GetSecurityDescriptorSddlForm([Security.AccessControl.AccessControlSections]::Access) -ceq $access)
}
function Add-Count($Dictionary,[string]$Key) {
    if($Dictionary.ContainsKey($Key)) { $Dictionary[$Key]++ } else { $Dictionary.Add($Key,1L) }
}
function Get-VolumeClass([string]$Path) {
    if([string]::IsNullOrWhiteSpace($Path)) { return 'Unknown' }
    $candidate=$Path
    if($candidate.StartsWith('\\?\',[StringComparison]::Ordinal) -or $candidate.StartsWith('\??\',[StringComparison]::Ordinal)) {
        $candidate=$candidate.Substring(4)
    }
    if($candidate -match '^[cC]:[\\/]') { return 'C' }
    if($candidate -match '^[dD]:[\\/]') { return 'D' }
    if($candidate -match '^[a-zA-Z]:[\\/]' -or $candidate.StartsWith('\\',[StringComparison]::Ordinal) -or
        $candidate.StartsWith('UNC\',[StringComparison]::OrdinalIgnoreCase)) { return 'Other' }
    return 'Unknown'
}
function Write-SafeReport([object]$Value) {
    $pending=Join-Path $session ('inspection-' + [Guid]::NewGuid().ToString('N') + '.tmp')
    $created=$false
    try {
        $rights=[Security.AccessControl.FileSystemRights]::Write -bor [Security.AccessControl.FileSystemRights]::ReadPermissions -bor
            [Security.AccessControl.FileSystemRights]::TakeOwnership
        $stream=[IO.FileStream]::new($pending,[IO.FileMode]::CreateNew,$rights,[IO.FileShare]::None,4096,[IO.FileOptions]::None)
        $created=$true
        try {
            $acl=$stream.GetAccessControl()
            $access=$acl.GetSecurityDescriptorSddlForm([Security.AccessControl.AccessControlSections]::Access)
            $acl.SetOwner($userSid); $stream.SetAccessControl($acl)
            $after=$stream.GetAccessControl()
            Assert-Check ($after.GetOwner([Security.Principal.SecurityIdentifier]).Equals($userSid) -and
                $after.GetSecurityDescriptorSddlForm([Security.AccessControl.AccessControlSections]::Access) -ceq $access)
            $bytes=[Text.Encoding]::UTF8.GetBytes(($Value | ConvertTo-Json -Depth 7))
            Assert-Check ((Get-OutputBytes)+$bytes.Length -le 2GB -and $volume.AvailableFreeSpace -ge (15GB+$bytes.Length))
            $stream.Write($bytes,0,$bytes.Length); $stream.Flush($true)
        } finally { $stream.Dispose() }
        Assert-Owner $pending
        [IO.File]::Move($pending,$reportPath)
        $created=$false
        Assert-Owner $reportPath
    } finally {
        if($created -and [IO.File]::Exists($pending)) { $null=Get-DirectFile $pending $session; [IO.File]::Delete($pending) }
    }
}

# Bound the bytes/columns of each CSV field while TextFieldParser reads it,
# before it can allocate a complete oversized or multiline record. The raw CSV
# limit is conservative: quote syntax also consumes this field allowance.
$boundedReaderSource=@'
using System;
using System.Diagnostics;
using System.IO;
public sealed class QqAiBoundedCsvReaderV1 : TextReader {
    private readonly TextReader inner;
    private readonly Stopwatch clock;
    private readonly int fieldLimit;
    private readonly int columnLimit;
    private int fieldBytes;
    private int recordBytes;
    private int columns = 1;
    private bool quoted;
    private bool quotePending;
    private bool previousHigh;
    public QqAiBoundedCsvReaderV1(TextReader reader, Stopwatch timer, int fieldBytesLimit, int columnsLimit) {
        inner=reader; clock=timer; fieldLimit=fieldBytesLimit; columnLimit=columnsLimit;
    }
    private void CheckTime() {
        if(clock.Elapsed.TotalSeconds >= 28) throw new InvalidDataException("CSV time limit exceeded.");
    }
    private void Accept(char value) {
        bool outside=!quoted;
        if(quoted && quotePending) {
            if(value=='"') { quotePending=false; outside=false; }
            else { quoted=false; quotePending=false; outside=true; }
        } else if(quoted && value=='"') { quotePending=true; }
        else if(!quoted && value=='"') { quoted=true; outside=false; }
        if(outside && (value==',' || value=='\r' || value=='\n')) {
            fieldBytes=0; previousHigh=false;
            if(value==',') {
                columns++;
                if(columns>columnLimit) throw new InvalidDataException("CSV column limit exceeded.");
            } else { columns=1; recordBytes=0; }
            return;
        }
        int bytes=value<=0x7f ? 1 : value<=0x7ff ? 2 : (Char.IsLowSurrogate(value) && previousHigh ? 1 : 3);
        previousHigh=Char.IsHighSurrogate(value);
        fieldBytes+=bytes; recordBytes+=bytes;
        if(fieldBytes>fieldLimit || recordBytes>fieldLimit*columnLimit) throw new InvalidDataException("CSV field limit exceeded.");
    }
    public override int Peek() { CheckTime(); return inner.Peek(); }
    public override int Read() {
        CheckTime(); int value=inner.Read(); if(value>=0) Accept((char)value); return value;
    }
    public override int Read(char[] buffer, int index, int count) {
        CheckTime(); int read=inner.Read(buffer,index,Math.Min(count,4096));
        for(int i=0;i<read;i++) Accept(buffer[index+i]);
        return read;
    }
    protected override void Dispose(bool disposing) { if(disposing) inner.Dispose(); base.Dispose(disposing); }
}
'@

try {
    Assert-Ancestors $source
    Assert-Ancestors ([IO.Path]::GetDirectoryName($image))
    Assert-Ancestors ([IO.Path]::GetDirectoryName($inspectionParent))
    foreach($root in @('D:\QQ-AI-Assistant',$source)) { Assert-Owner $root }
    $volume=[IO.DriveInfo]::new('D:\')
    Assert-Check ($volume.IsReady -and $volume.DriveFormat -ceq 'NTFS' -and $volume.AvailableFreeSpace -ge 15GB)
    $null=Get-DirectFile $image ([IO.Path]::GetDirectoryName($image))
    Assert-Check ((Get-FileHash -LiteralPath $image -Algorithm SHA256).Hash -ceq $toolHash)
    $signature=Get-AuthenticodeSignature -LiteralPath $image
    Assert-Check ($signature.Status -eq 'Valid' -and $null -ne $signature.SignerCertificate -and
        $signature.SignerCertificate.Subject -match '(^|,\s*)O=Microsoft Corporation(,|$)' -and
        (Get-Item -LiteralPath $image).VersionInfo.FileVersion -match '^4\.12(?:\.|$)')
    Assert-NoTargets
    $failureCode='source-receipts'
    $collector=Read-Receipt 'collector-report.json'
    $cleanup=Read-Receipt 'owned-tree-cleanup.json'
    $launch=Read-Receipt 'launch-receipt.json'
    $receiptFacts=Get-ValidatedReceiptFacts $collector $cleanup $launch
    $identityKinds=$receiptFacts.IdentityKinds; $controlId=$receiptFacts.ControlProcessId
    $failureCode='working-copy'
    if(-not [IO.Directory]::Exists($inspectionParent)) { $null=New-Item -ItemType Directory -Path $inspectionParent }
    Assert-Ancestors $inspectionParent
    Assert-Owner $inspectionParent
    $session=Join-Path $inspectionParent ([Guid]::NewGuid().ToString('N'))
    $null=New-Item -ItemType Directory -Path $session
    Assert-Ancestors $session; Assert-Owner $session
    Assert-Check (-not (Get-Acl -LiteralPath $session).AreAccessRulesProtected)
    $working=Join-Path $session 'login-input.pml'
    $csv=Join-Path $session 'login-all.csv'
    $reportPath=Join-Path $session 'inspection-report.json'
    $inputPml=Join-Path $source 'file-operations.pml'
    $item=Get-DirectFile $inputPml $source
    Assert-Owner $inputPml
    Assert-Check ($item.Length -gt 0 -and $item.Length -le 768MB -and $volume.AvailableFreeSpace -ge (15GB+$item.Length))
    $inputStream=[IO.File]::Open($inputPml,[IO.FileMode]::Open,[IO.FileAccess]::Read,[IO.FileShare]::Read)
    $guards.Add($inputStream)
    $inputHash=(Get-FileHash -LiteralPath $inputPml -Algorithm SHA256).Hash
    Copy-Item -LiteralPath $inputPml -Destination $working
    Set-OutputOwner $working
    $workingHashBefore=(Get-FileHash -LiteralPath $working -Algorithm SHA256).Hash
    Assert-Check ($workingHashBefore -ceq $inputHash -and $volume.AvailableFreeSpace -ge 15GB)
    Assert-NoTargets
    $failureCode='offline-export'
    $env:TEMP=$session; $env:TMP=$session
    $info=[Diagnostics.ProcessStartInfo]::new($image,('/OpenLog "' + $working + '" /NoConnect /NoFilter /SaveAs "' + $csv + '" /Quiet'))
    $info.UseShellExecute=$false; $info.CreateNoWindow=$true; $info.WorkingDirectory=$session
    $clock.Start(); $exportClock.Start()
    $owned=[Diagnostics.Process]::Start($info)
    $null=$owned.Handle
    $exportPid=$owned.Id; $exportStarted=$owned.StartTime.ToUniversalTime().ToString('o')
    Assert-Check ($owned.HasExited -or $owned.Path -ieq $image)
    $watchdog=[PowerShell]::Create()
    $null=$watchdog.AddScript({
        param($target,$directory,$timer,$state)
        Set-StrictMode -Version Latest
        $ErrorActionPreference='Stop'
        $drive=[IO.DriveInfo]::new('D:\')
        try {
            while(-not $target.HasExited) {
                [long]$bytes=0
                foreach($entry in @(Get-ChildItem -LiteralPath $directory -Force)) {
                    if($entry.PSIsContainer -or ($entry.Attributes -band [IO.FileAttributes]::ReparsePoint)) { throw 'Invalid output.' }
                    $bytes+=$entry.Length
                }
                if($timer.Elapsed.TotalSeconds -ge 25 -or $bytes -gt 2047MB -or $drive.AvailableFreeSpace -lt 15GB) {
                    $state.Forced=$true; $state.Reason='bounded-export-exact-handle-stop'; $target.Kill(); break
                }
                Start-Sleep -Milliseconds 100
            }
            if($null -eq $state.Reason) { $state.Reason='export-exited' }
        } catch {
            $state.Forced=$true; $state.Reason='export-guardian-failed'
            if(-not $target.HasExited) { try { $target.Kill() } catch {} }
        } finally { $state.Finished=$true }
    }).AddArgument($owned).AddArgument($session).AddArgument($exportClock).AddArgument($watchState)
    $invocation=$watchdog.BeginInvoke()
    while(-not $owned.HasExited) {
        $others=@(Get-Process -Name Procmon,Procmon64,Procmon64a -ErrorAction SilentlyContinue | Where-Object { $_.Id -ne $exportPid })
        if($exportClock.Elapsed.TotalSeconds -ge 26 -or (Get-OutputBytes) -gt 2047MB -or $volume.AvailableFreeSpace -lt 15GB -or $others.Count -gt 0 -or
            @(Get-Process -Name QQ,NapCat,NapCatWinBootMain -ErrorAction SilentlyContinue).Count -gt 0) {
            $watchState.Forced=$true; $watchState.Reason='parent-exact-handle-stop'; $owned.Kill(); break
        }
        Start-Sleep -Milliseconds 100
    }
    Assert-Check ($owned.WaitForExit(2000))
    $exportClock.Stop(); $exportExit=$owned.ExitCode
    Assert-Check ($exportExit -eq 0 -and -not $watchState.Forced -and $exportClock.Elapsed.TotalSeconds -le 30)
    $csvFile=Get-DirectFile $csv $session
    Assert-Check ($csvFile.Length -gt 0 -and $csvFile.Length -le 2047MB -and (Get-OutputBytes) -le 2047MB)
    $exportSucceeded=$true
    $failureCode='streaming-analysis'
    Add-Type -AssemblyName Microsoft.VisualBasic
    Add-Type -TypeDefinition $boundedReaderSource
    $csvReader=[IO.StreamReader]::new($csv,[Text.UTF8Encoding]::new($false,$true),$true,4096)
    $boundedReader=[QqAiBoundedCsvReaderV1]::new($csvReader,$clock,16384,32)
    $parser=[Microsoft.VisualBasic.FileIO.TextFieldParser]::new($boundedReader)
    $parser.TextFieldType=[Microsoft.VisualBasic.FileIO.FieldType]::Delimited
    $parser.SetDelimiters(','); $parser.HasFieldsEnclosedInQuotes=$true; $parser.TrimWhiteSpace=$false
    $header=$parser.ReadFields()
    Assert-Check ($null -ne $header -and $header.Length -le 32)
    $columns=[Collections.Generic.Dictionary[string,int]]::new([StringComparer]::Ordinal)
    for($index=0;$index -lt $header.Length;$index++) {
        Assert-Check ($header[$index].Length -le 128 -and -not $columns.ContainsKey($header[$index]))
        $columns.Add($header[$index],$index)
    }
    foreach($required in @('Process Name','PID','Operation','Path','Result')) { Assert-Check ($columns.ContainsKey($required)) }
    $fileSystemOperations=@('CreateFile','CloseFile','ReadFile','WriteFile','FlushBuffersFile','QueryOpen','QueryDirectory','QueryEAFile',
        'QueryBasicInformationFile','QueryStandardInformationFile','QueryNameInformationFile','QueryAllInformationFile','QueryAttributeTagFile',
        'QueryNetworkOpenInformationFile','QuerySecurityFile','QueryInternalInformationFile','QueryPositionInformationFile','QueryStreamInformationFile',
        'QueryNormalizedNameInformationFile','QueryIdInformation','QueryVolumeInformation','QueryInformationVolume','QueryDeviceInformationVolume',
        'QueryAttributeInformationVolume','QueryFullSizeInformationVolume','QuerySizeInformationVolume','QueryVolumeInformationFile',
        'SetBasicInformationFile','SetDispositionInformationFile','SetRenameInformationFile','SetEndOfFileInformationFile','SetAllocationInformationFile',
        'SetPositionInformationFile','SetSecurityFile','SetEAFile','FileSystemControl','DeviceIoControl','LockFile','UnlockFileSingle','CreateFileMapping')
    $knownResults=@('SUCCESS','NAME NOT FOUND','PATH NOT FOUND','REPARSE','BUFFER OVERFLOW','BUFFER TOO SMALL','NO MORE FILES','END OF FILE',
        'ACCESS DENIED','SHARING VIOLATION','INVALID PARAMETER','INVALID DEVICE REQUEST','NOT SUPPORTED','NOT IMPLEMENTED','FILE LOCKED WITH ONLY READERS',
        'FILE LOCKED WITH WRITERS','FAST IO DISALLOWED','NAME COLLISION','DELETE PENDING','NO SUCH FILE','NO SUCH DEVICE','DEVICE NOT READY',
        'CANCELLED','PENDING','OPLOCK NOT GRANTED','OPLOCK BREAK IN PROGRESS','BAD NETWORK PATH','NETWORK NAME DELETED','PIPE NOT CONNECTED',
        'PIPE BUSY','PIPE EMPTY','DISK FULL','MEDIA WRITE PROTECTED','INVALID HANDLE','PRIVILEGE NOT HELD','DIRECTORY NOT EMPTY','NOT A DIRECTORY',
        'FILE IS A DIRECTORY','NO MORE ENTRIES','IO TIMEOUT','IO DEVICE ERROR','NO EAS ON FILE','EAS NOT SUPPORTED')
    while(-not $parser.EndOfData) {
        Assert-Check ($clock.Elapsed.TotalSeconds -lt 28 -and $volume.AvailableFreeSpace -ge 15GB)
        $fields=$parser.ReadFields()
        Assert-CsvFields $fields $header.Length
        $rowCount++
        $eventPid=0
        $pidValid=[int]::TryParse($fields[$columns['PID']],[Globalization.NumberStyles]::None,[Globalization.CultureInfo]::InvariantCulture,[ref]$eventPid)
        $kind='Unknown'
        if($pidValid -and $identityKinds.ContainsKey($eventPid)) {
            $kind=$identityKinds[$eventPid]
            if($pidCounts.ContainsKey($eventPid)) { $pidCounts[$eventPid]++ } else { $pidCounts.Add($eventPid,1L) }
        } else { $unknownPidRows++ }
        $attributionCounts[$kind]++
        $operation=$fields[$columns['Operation']]
        $operationLabel=Get-SafeCountLabel $operation $fileSystemOperations 'UNCLASSIFIED_OPERATION'
        if($operationLabel -ceq 'UNCLASSIFIED_OPERATION') { $nonFileSystemRows++ }
        Add-Count $operationCounts $operationLabel
        $result=$fields[$columns['Result']]
        $resultLabel=Get-SafeCountLabel $result $knownResults 'UNCLASSIFIED_RESULT' -AllowHex
        if($resultLabel -ceq 'UNCLASSIFIED_RESULT') { $unclassifiedResultRows++ }
        Add-Count $resultCounts $resultLabel
        $eventPath=$fields[$columns['Path']]
        if([string]::IsNullOrWhiteSpace($eventPath)) { $emptyPathRows++ }
        $volumeClass=Get-VolumeClass $eventPath
        $volumeCounts[$volumeClass]++
        if($volumeClass -ceq 'Unknown') { $unknownVolumeRows++ }
        if($kind -ceq 'Control' -and $operation -ceq 'ReadFile' -and $result -ceq 'SUCCESS' -and
            $eventPath -ieq (Join-Path $source 'capture-marker.txt')) { $controlMarkerRows++ }
    }
    Assert-Check ($rowCount -gt 0)
    $analysisComplete=$true
    $failureCode=$null
} catch {
    # Exception messages/ErrorLine may contain a CSV row, account or traced path.
    # Never serialize them, including during validation or parser failures.
    $exceptionType=$_.Exception.GetType().Name
} finally {
  try {
    if($null -ne $parser) { $parser.Dispose() }
    if($null -ne $owned -and -not $owned.HasExited) {
        $watchState.Forced=$true; $watchState.Reason='final-exact-handle-stop'
        try { $owned.Kill(); $null=$owned.WaitForExit(2000) } catch { $exceptionType=$_.Exception.GetType().Name }
    }
    if($null -ne $watchdog -and $null -ne $invocation) {
        $watchdogComplete=$invocation.AsyncWaitHandle.WaitOne(1000)
        if($watchdogComplete) { try { $null=$watchdog.EndInvoke($invocation) } catch { $exceptionType=$_.Exception.GetType().Name; $analysisComplete=$false } }
        else { $watchState.Forced=$true; $failureCode='guardian-join'; $analysisComplete=$false }
    }
    try {
        if($null -ne $inputHash) { $originalUnchanged=((Get-FileHash -LiteralPath (Join-Path $source 'file-operations.pml') -Algorithm SHA256).Hash -ceq $inputHash) }
        if($null -ne $working -and [IO.File]::Exists($working)) { $workingHashAfter=(Get-FileHash -LiteralPath $working -Algorithm SHA256).Hash }
    } catch { $exceptionType=$_.Exception.GetType().Name; $failureCode='hash-readback'; $analysisComplete=$false }
    foreach($guard in $guards) { $guard.Dispose() }
    $procmonAfter=@(Get-Process -Name Procmon,Procmon64,Procmon64a -ErrorAction SilentlyContinue).Count
    $qqAfter=@(Get-Process -Name QQ,NapCat,NapCatWinBootMain -ErrorAction SilentlyContinue).Count
    if($null -ne $owned) { $owned.Dispose() }
    if($null -ne $watchdog -and ($null -eq $invocation -or $watchdogComplete)) { $watchdog.Dispose() }
    $gapCounts=[ordered]@{UnknownPid=$unknownPidRows;NonFileSystemOperation=$nonFileSystemRows;EmptyPath=$emptyPathRows;
        UnknownVolume=$unknownVolumeRows;UnclassifiedResult=$unclassifiedResultRows;
        OwnedTargetRowsMissing=$(if($attributionCounts.OwnedRoot+$attributionCounts.OwnedDescendant -gt 0){0}else{1});
        ControlMarkerMismatch=$(if($analysisComplete -and $controlMarkerRows -eq 200){0}else{1})}
    $hasGaps=(@($gapCounts.Values | Where-Object { $_ -gt 0 }).Count -gt 0)
    $workingUnchanged=($null -ne $workingHashAfter -and $workingHashBefore -ceq $inputHash -and $workingHashAfter -ceq $inputHash)
    $complete=$exportSucceeded -and $analysisComplete -and -not $watchState.Forced -and $originalUnchanged -and $workingUnchanged -and
        $procmonAfter -eq 0 -and $qqAfter -eq 0 -and -not $hasGaps
    $pidFacts=@($pidCounts.Keys | Sort-Object | ForEach-Object { [pscustomobject]@{ProcessId=$_;Kind=$identityKinds[$_];Rows=$pidCounts[$_]} })
    $safeReport=[ordered]@{SchemaVersion=1;Provider='Procmon';SourceSessionId=$sourceId;StartedAtUtc=$startedUtc;FinishedAtUtc=[DateTimeOffset]::UtcNow.ToString('o');
        InspectionComplete=[bool]$complete;ExportSucceeded=$exportSucceeded;ExportProcessId=$exportPid;ExportProcessStartedUtc=$exportStarted;
        ExportExitCode=$exportExit;Forced=[bool]$watchState.Forced;StopReason=$watchState.Reason;ExportElapsedSeconds=[Math]::Round($exportClock.Elapsed.TotalSeconds,3);
        AnalysisComplete=$analysisComplete;HasGaps=$hasGaps;GapCounts=$gapCounts;Rows=$rowCount;ControlProcessId=$controlId;ControlMarkerReadSuccessRows=$controlMarkerRows;
        PidAttributionCounts=$attributionCounts;RetainedPidCounts=$pidFacts;PidAttributionBasis='validated-cleanup-pid-set-and-control-pid';
        EventTimestampLifetimeMatchingPerformed=$false;
        OperationCounts=$operationCounts;ResultCounts=$resultCounts;VolumeCounts=$volumeCounts;CategoryVerificationBasis='explicit-file-system-operation-name-allowlist';
        ToolSha256=$toolHash;PmcSha256=$pmcHash;InputSha256=$inputHash;WorkingCopySha256Before=$workingHashBefore;WorkingCopySha256After=$workingHashAfter;
        OriginalUnchanged=$originalUnchanged;WorkingCopyUnchanged=$workingUnchanged;SourcePml=(Join-Path $source 'file-operations.pml');
        SessionDirectory=$session;WorkingPml=$working;CsvFile=$csv;ReportFile=$reportPath;OutputBytesBeforeReport=$(if($null -ne $session){Get-OutputBytes}else{0});
        ProcmonProcessesAfter=$procmonAfter;QqNapCatProcessesAfter=$qqAfter;FailureCode=$failureCode;ExceptionType=$exceptionType;
        CsvFieldLimitBytes=16384;MaximumInputPmlBytes=768MB;MaximumOutputBytes=2GB;MetadataReserveBytes=1MB;
        MinimumFreeBytes=15GB;PathsVerified=$false;PathAcceptanceAllowed=$false;ApprovalMarkerCreated=$false;
        CaptureRequested=$false;QqStartedByInspector=$false;ChatContentsRead=$false;RawRowsSharedWithAi=$false}
    if($null -ne $session) {
        try {
            foreach($entry in @(Get-ChildItem -LiteralPath $session -File -Force)) { Set-OutputOwner $entry.FullName }
            Write-SafeReport $safeReport
        } catch {
            $safeReport.InspectionComplete=$false; $safeReport.FailureCode='safe-report-publication'; $safeReport.ExceptionType=$_.Exception.GetType().Name
            $complete=$false
        }
    }
    # This object contains only aggregate metadata and diagnostic artifact paths.
    $safeReport | ConvertTo-Json -Depth 7
  } catch {
    # Also sanitize finalization failures; no raw PowerShell error record or
    # parser exception containing source field text may reach the caller.
    $complete=$false; $hasGaps=$true
    [pscustomobject]@{SchemaVersion=1;Provider='Procmon';InspectionComplete=$false;PathsVerified=$false;PathAcceptanceAllowed=$false;
        FailureCode='sanitized-finalization';ExceptionType=$_.Exception.GetType().Name;SessionDirectory=$session;ReportFile=$reportPath} | ConvertTo-Json -Depth 3
  }
}
if(-not $complete -or $hasGaps) { exit 1 }
