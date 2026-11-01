#requires -version 5.1
[CmdletBinding()]
param()

# Export only a verified synthetic readiness smoke PML, from a fresh working
# copy. No capture, real QQ, recorder startup, global stop or path approval.
Set-StrictMode -Version Latest
$ErrorActionPreference='Stop'
$ProgressPreference='SilentlyContinue'
$sourceSession='D:\QQ-AI-Assistant\Temp\login-path-traces\62c2f86ae94a4827998d2db7cf192dbe'
$inputPml=Join-Path $sourceSession 'file-operations.pml'
$inputHash='20DF0BB6BF641F366B3E2AA3F8082AD3A2F763A8D49FA16CA4F1DBD77BBD44FA'
$parent='D:\QQ-AI-Assistant\Temp\procmon-synthetic'
$image='D:\QQ-AI-Assistant\Temp\procmon-candidate\0ad17e805128460794b389ff87c27eaa\bundle\Procmon64.exe'
$toolHash='28495E642B2A465474A4EDC58380EAF8B7EE580F3FBCB4141061DEADAFE9B885'
$controlId=15824
$userSid=[Security.Principal.WindowsIdentity]::GetCurrent().User
$session=$null
$owned=$null
$inputGuard=$null
$watchdog=$null
$invocation=$null
$watchdogComplete=$false
$watchState=[hashtable]::Synchronized(@{Forced=$false;Reason=$null;Finished=$false})
$clock=[Diagnostics.Stopwatch]::new()
$processId=$null
$processStart=$null
$exitCode=$null
$failure=$null
$originalUnchanged=$false
$workingHash=$null
$rows=@()
$operationFacts=@()
$pidFacts=@()
$markerRows=0
$allTargetRows=$false
$allFileSystem=$false
$categoryColumn=$null
$categoryFacts=@()
$procmonAfter=$null
$passed=$false
$startedUtc=[DateTimeOffset]::UtcNow.ToString('o')

function Assert-Ancestors([string]$Directory) {
    for($entry=[IO.DirectoryInfo]::new($Directory);$null -ne $entry;$entry=$entry.Parent) {
        if(-not $entry.Exists -or ($entry.Attributes -band [IO.FileAttributes]::ReparsePoint)) { throw 'Diagnostic ancestor invalid.' }
    }
}
function Assert-DirectFile([string]$Path,[string]$Directory) {
    if([IO.Path]::GetDirectoryName($Path) -cne $Directory) { throw 'Diagnostic file escaped its directory.' }
    $item=Get-Item -LiteralPath $Path -Force
    if($item.PSIsContainer -or ($item.Attributes -band [IO.FileAttributes]::ReparsePoint)) { throw 'Diagnostic file invalid.' }
    return $item
}
function Assert-NoCompetitors {
    if(@(Get-Process -Name Procmon,Procmon64,Procmon64a,QQ,NapCat,NapCatWinBootMain -ErrorAction SilentlyContinue).Count) {
        throw 'A Process Monitor or QQ/NapCat instance exists.'
    }
}
function Get-SessionBytes {
    [long]$bytes=0
    foreach($entry in @(Get-ChildItem -LiteralPath $session -Force)) {
        if($entry.PSIsContainer -or ($entry.Attributes -band [IO.FileAttributes]::ReparsePoint)) { throw 'Unexpected output layout.' }
        $bytes+=$entry.Length
    }
    return $bytes
}
function Set-OutputOwner([string]$Path) {
    $null=Assert-DirectFile $Path $session
    $acl=Get-Acl -LiteralPath $Path
    $access=$acl.GetSecurityDescriptorSddlForm([Security.AccessControl.AccessControlSections]::Access)
    if(-not $acl.GetOwner([Security.Principal.SecurityIdentifier]).Equals($userSid)) {
        $acl.SetOwner($userSid)
        Set-Acl -LiteralPath $Path -AclObject $acl
    }
    $after=Get-Acl -LiteralPath $Path
    if(-not $after.GetOwner([Security.Principal.SecurityIdentifier]).Equals($userSid) -or
        $after.GetSecurityDescriptorSddlForm([Security.AccessControl.AccessControlSections]::Access) -cne $access) { throw 'Output owner/DACL readback failed.' }
}

try {
    Assert-Ancestors $sourceSession
    Assert-Ancestors $parent
    Assert-Ancestors ([IO.Path]::GetDirectoryName($image))
    $volume=[IO.DriveInfo]::new('D:\')
    if(-not $volume.IsReady -or $volume.DriveFormat -cne 'NTFS' -or $volume.AvailableFreeSpace -lt 15GB) { throw 'D storage preflight failed.' }
    foreach($path in @('D:\QQ-AI-Assistant',$parent,$sourceSession)) {
        if(-not (Get-Acl -LiteralPath $path).GetOwner([Security.Principal.SecurityIdentifier]).Equals($userSid)) { throw 'Diagnostic root owner changed.' }
    }
    $null=Assert-DirectFile $inputPml $sourceSession
    $null=Assert-DirectFile $image ([IO.Path]::GetDirectoryName($image))
    if((Get-FileHash -LiteralPath $image -Algorithm SHA256).Hash -cne $toolHash) { throw 'Pinned Microsoft tool changed.' }
    $signature=Get-AuthenticodeSignature -LiteralPath $image
    if($signature.Status -ne 'Valid' -or $null -eq $signature.SignerCertificate -or $signature.SignerCertificate.Subject -notmatch 'O=Microsoft Corporation' -or
        (Get-Item -LiteralPath $image).VersionInfo.FileVersion -notmatch '^4\.12(?:\.|$)') { throw 'Microsoft 4.12 signature/version invalid.' }
    $reportInput=Get-Content -LiteralPath (Join-Path $sourceSession 'collector-report.json') -Raw | ConvertFrom-Json
    $controlInput=Get-Content -LiteralPath (Join-Path $sourceSession 'collector-control.json') -Raw | ConvertFrom-Json
    if($reportInput.Provider -cne 'Procmon' -or $reportInput.SessionId -cne '62c2f86ae94a4827998d2db7cf192dbe' -or
        $reportInput.Forced -ne $false -or $reportInput.Incomplete -ne $false -or $reportInput.ReadyConfirmed -ne $true -or
        $reportInput.ProcessExited -ne $true -or $reportInput.PathsVerified -ne $false -or $controlInput.ControlProcessId -ne $controlId -or
        $controlInput.ControlExitCode -ne 0 -or $controlInput.ExpectedReadFileEvents -ne 200) { throw 'Source smoke receipts do not match.' }
    Assert-NoCompetitors
    $inputGuard=[IO.File]::Open($inputPml,[IO.FileMode]::Open,[IO.FileAccess]::Read,[IO.FileShare]::Read)
    if((Get-FileHash -LiteralPath $inputPml -Algorithm SHA256).Hash -cne $inputHash) { throw 'Pinned smoke evidence changed.' }
    $session=Join-Path $parent ([Guid]::NewGuid().ToString('N'))
    $null=New-Item -ItemType Directory -Path $session
    Assert-Ancestors $session
    $newAcl=Get-Acl -LiteralPath $session
    if($newAcl.AreAccessRulesProtected -or -not $newAcl.GetOwner([Security.Principal.SecurityIdentifier]).Equals($userSid)) { throw 'Working directory inheritance/owner invalid.' }
    $working=Join-Path $session 'readiness-smoke-input.pml'
    $csv=Join-Path $session 'readiness-smoke-all.csv'
    Copy-Item -LiteralPath $inputPml -Destination $working
    Set-OutputOwner $working
    if((Get-FileHash -LiteralPath $working -Algorithm SHA256).Hash -cne $inputHash) { throw 'Working copy hash differs.' }
    $env:TEMP=$session; $env:TMP=$session
    Assert-NoCompetitors
    $info=[Diagnostics.ProcessStartInfo]::new($image,('/OpenLog "' + $working + '" /NoConnect /NoFilter /SaveAs "' + $csv + '" /Quiet'))
    $info.UseShellExecute=$false; $info.CreateNoWindow=$true; $info.WorkingDirectory=$session
    $clock.Start()
    $owned=[Diagnostics.Process]::Start($info)
    $null=$owned.Handle
    $processId=$owned.Id
    $processStart=$owned.StartTime.ToUniversalTime().ToString('o')
    if(-not $owned.HasExited -and $owned.Path -ine $image) { throw 'Export process identity changed.' }
    $watchdog=[PowerShell]::Create()
    $null=$watchdog.AddScript({
        param($target,$directory,$clock,$state)
        Set-StrictMode -Version Latest
        $ErrorActionPreference='Stop'
        $drive=[IO.DriveInfo]::new('D:\')
        try {
            while(-not $target.HasExited) {
                [long]$bytes=0
                foreach($entry in @(Get-ChildItem -LiteralPath $directory -Force)) {
                    if($entry.PSIsContainer -or ($entry.Attributes -band [IO.FileAttributes]::ReparsePoint)) { throw 'Invalid export output.' }
                    $bytes+=$entry.Length
                }
                if($clock.Elapsed.TotalSeconds -ge 25 -or $bytes -gt 128MB -or $drive.AvailableFreeSpace -lt 15GB) {
                    $state.Forced=$true; $state.Reason='export-limit-exact-handle-stop'; $target.Kill(); break
                }
                Start-Sleep -Milliseconds 100
            }
            if($null -eq $state.Reason) { $state.Reason='export-exited' }
        } catch {
            $state.Forced=$true; $state.Reason='export-guardian-failed'
            if(-not $target.HasExited) { try { $target.Kill() } catch {} }
        } finally { $state.Finished=$true }
    }).AddArgument($owned).AddArgument($session).AddArgument($clock).AddArgument($watchState)
    $invocation=$watchdog.BeginInvoke()
    while(-not $owned.HasExited) {
        if($clock.Elapsed.TotalSeconds -ge 27 -or (Get-SessionBytes) -gt 128MB -or $volume.AvailableFreeSpace -lt 15GB -or
            @(Get-Process -Name QQ,NapCat,NapCatWinBootMain -ErrorAction SilentlyContinue).Count) {
            $watchState.Forced=$true; $watchState.Reason='parent-export-limit-exact-handle-stop'; $owned.Kill(); break
        }
        Start-Sleep -Milliseconds 100
    }
    if(-not $owned.WaitForExit(2000)) { throw 'Export exact process did not exit.' }
    $exitCode=$owned.ExitCode
    if($exitCode -ne 0 -or $watchState.Forced -or $clock.Elapsed.TotalSeconds -gt 30) { throw 'Export was not a normal bounded exit.' }
    $csvItem=Assert-DirectFile $csv $session
    if($csvItem.Length -lt 1 -or $csvItem.Length -gt 32MB -or (Get-SessionBytes) -gt 128MB) { throw 'Export output size invalid.' }
    $rows=@(Import-Csv -LiteralPath $csv)
    if($rows.Count -lt 200 -or $rows.Count -gt 100000) { throw 'Unexpected synthetic row count.' }
    foreach($column in @('Process Name','PID','Operation','Path','Result')) {
        if($null -eq $rows[0].PSObject.Properties[$column]) { throw 'Expected CSV column missing.' }
    }
    $markerPath=Join-Path $sourceSession 'capture-marker.txt'
    $markerRows=@($rows | Where-Object { $_.PID -ceq [string]$controlId -and $_.'Process Name' -ceq 'QQ.exe' -and
        $_.Path -ieq $markerPath -and $_.Operation -ceq 'ReadFile' -and $_.Result -ceq 'SUCCESS' }).Count
    $allTargetRows=(@($rows | Where-Object { $_.PID -cne [string]$controlId -or $_.'Process Name' -cne 'QQ.exe' }).Count -eq 0)
    $pidFacts=@($rows | Group-Object PID | ForEach-Object { [pscustomobject]@{ProcessId=[int]$_.Name;Rows=$_.Count;Names=@($_.Group.'Process Name' | Sort-Object -Unique)} })
    $operationFacts=@($rows | Group-Object Operation | Sort-Object Name | ForEach-Object { [pscustomobject]@{Operation=$_.Name;Rows=$_.Count} })
    $fileSystemOperations=@('CreateFile','CloseFile','ReadFile','WriteFile','FlushBuffersFile','QueryOpen','QueryDirectory','QueryEAFile',
        'QueryBasicInformationFile','QueryStandardInformationFile','QueryNameInformationFile','QueryAllInformationFile','QueryAttributeTagFile',
        'QueryNetworkOpenInformationFile','QuerySecurityFile','QueryInternalInformationFile','QueryPositionInformationFile','QueryStreamInformationFile',
        'QueryNormalizedNameInformationFile','QueryIdInformation','QueryVolumeInformation','QueryInformationVolume','QueryDeviceInformationVolume',
        'QueryAttributeInformationVolume','QueryFullSizeInformationVolume','QuerySizeInformationVolume','QueryVolumeInformationFile',
        'SetBasicInformationFile','SetDispositionInformationFile','SetRenameInformationFile','SetEndOfFileInformationFile','SetAllocationInformationFile',
        'SetPositionInformationFile','SetSecurityFile','SetEAFile','FileSystemControl','DeviceIoControl','LockFile','UnlockFileSingle','CreateFileMapping')
    $allFileSystem=(@($operationFacts | Where-Object { $_.Operation -cnotin $fileSystemOperations }).Count -eq 0)
    foreach($candidate in @('Event Class','EventClass','Category')) {
        if($null -ne $rows[0].PSObject.Properties[$candidate]) { $categoryColumn=$candidate; break }
    }
    if($null -ne $categoryColumn) {
        $categoryFacts=@($rows | Group-Object -Property $categoryColumn | ForEach-Object { [pscustomobject]@{Category=$_.Name;Rows=$_.Count} })
        if(@($categoryFacts | Where-Object { $_.Category -cne 'File System' }).Count) { $allFileSystem=$false }
    }
    if($markerRows -ne 200 -or -not $allTargetRows -or -not $allFileSystem) { throw 'Raw retained event comparison failed.' }
    $passed=$true
} catch {
    $failure=$_.Exception.GetType().Name + ': ' + $_.Exception.Message
} finally {
    if($null -ne $owned -and -not $owned.HasExited) {
        $watchState.Forced=$true
        try { $owned.Kill(); $null=$owned.WaitForExit(2000) } catch { $failure=$_.Exception.Message }
    }
    if($null -ne $watchdog -and $null -ne $invocation) {
        $watchdogComplete=$invocation.AsyncWaitHandle.WaitOne(2000)
        if($watchdogComplete) { try { $null=$watchdog.EndInvoke($invocation) } catch { $failure=$_.Exception.Message; $passed=$false } }
        else { $watchState.Forced=$true; $failure='Export guardian did not join.'; $passed=$false }
    }
    try {
        $originalUnchanged=((Get-FileHash -LiteralPath $inputPml -Algorithm SHA256).Hash -ceq $inputHash)
        if($null -ne $session -and [IO.File]::Exists((Join-Path $session 'readiness-smoke-input.pml'))) {
            $workingHash=(Get-FileHash -LiteralPath (Join-Path $session 'readiness-smoke-input.pml') -Algorithm SHA256).Hash
        }
    } catch { $failure=$_.Exception.Message; $passed=$false }
    if($null -ne $inputGuard) { $inputGuard.Dispose() }
    $procmonAfter=@(Get-Process -Name Procmon,Procmon64,Procmon64a -ErrorAction SilentlyContinue).Count
    if(-not $originalUnchanged -or $procmonAfter -ne 0 -or $watchState.Forced) { $passed=$false }
    if($null -ne $owned) { $owned.Dispose() }
    if($null -ne $watchdog -and ($null -eq $invocation -or $watchdogComplete)) { $watchdog.Dispose() }
    if($null -ne $session) {
        $report=[ordered]@{Passed=$passed;SyntheticOnly=$true;SourceSession=$sourceSession;SessionDirectory=$session;
            StartedAtUtc=$startedUtc;FinishedAtUtc=[DateTimeOffset]::UtcNow.ToString('o');ToolSha256=$toolHash;InputSha256=$inputHash;
            OriginalUnchanged=$originalUnchanged;WorkingCopySha256After=$workingHash;WorkingCopyUnchanged=($workingHash -ceq $inputHash);
            ProcessId=$processId;ProcessStartedUtc=$processStart;ExitCode=$exitCode;Forced=[bool]$watchState.Forced;StopReason=$watchState.Reason;
            ExportElapsedSeconds=[Math]::Round($clock.Elapsed.TotalSeconds,3);Rows=$rows.Count;ControlProcessId=$controlId;MarkerReadSuccessRows=$markerRows;
            AllRowsBelongToControl=$allTargetRows;RetainedProcesses=$pidFacts;Operations=$operationFacts;AllOperationsFileSystem=$allFileSystem;
            CategoryColumn=$categoryColumn;Categories=$categoryFacts;CategoryVerificationBasis='explicit-file-system-operation-name-allowlist-and-category-column-if-present';
            OutputBytes=(Get-SessionBytes);ProcmonProcessesAfter=$procmonAfter;Failure=$failure;CaptureRequested=$false;RealLoginTested=$false;PathsVerified=$false;ChatContentsRead=$false}
        $reportPath=Join-Path $session 'readiness-smoke-inspection.json'
        $report | ConvertTo-Json -Depth 7 | Out-File -LiteralPath $reportPath -Encoding utf8 -NoClobber
        foreach($entry in @(Get-ChildItem -LiteralPath $session -File -Force)) { Set-OutputOwner $entry.FullName }
        $report | ConvertTo-Json -Depth 7
    } else { [pscustomobject]@{Passed=$false;SyntheticOnly=$true;ProcmonProcessesAfter=$procmonAfter;Failure=$failure}|ConvertTo-Json }
}
if(-not $passed) { exit 1 }
