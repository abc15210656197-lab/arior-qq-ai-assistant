[CmdletBinding()]
param()

# Preserve the three observed native runtime files; never inspect their bytes.
# All moves are fixed-target, same-volume and no-overwrite, with rollback.
Set-StrictMode -Version Latest
$ErrorActionPreference='Stop'
Import-Module (Join-Path $PSScriptRoot 'DDrivePolicy.psm1') -Force
$root='D:\QQ-AI-Assistant'
$dependency=Join-Path $root 'ThirdParty\NapCat\4.18.38'
$sourceDirectory=Join-Path $dependency 'bundle'
$targetDirectory=Join-Path $dependency 'runtime'
$observed=@(
    @{Name='guild1.db';Bytes=4096L;LastWriteUtc='2026-10-14T10:51:15.2485150Z'},
    @{Name='guild1.db-shm';Bytes=32768L;LastWriteUtc='2026-10-14T10:51:15.2518198Z'},
    @{Name='guild1.db-wal';Bytes=424392L;LastWriteUtc='2026-10-14T10:53:15.2621202Z'}
)
Assert-DDriveRootAcl -Path $root
foreach($directory in @($sourceDirectory,$targetDirectory)) {
    Assert-DDrivePathChain -Root $root -Candidate $directory
    Assert-DDriveManagedChildAcl -Root $root -Path $directory
}
if([IO.Path]::GetPathRoot($sourceDirectory) -cne 'D:\' -or
    [IO.Path]::GetPathRoot($targetDirectory) -cne 'D:\') {throw 'Migration must stay on D.'}
if(@(Get-Process -Name QQ,NapCatWinBootMain,NapCat -ErrorAction SilentlyContinue).Count) {
    throw 'QQ/NapCat must be absent before preserving runtime files.'
}
$handles=[Collections.Generic.List[IO.FileStream]]::new()
$facts=[Collections.Generic.List[object]]::new()
$moved=[Collections.Generic.List[object]]::new()
$rollbackComplete=$true
try {
    foreach($expected in $observed) {
        $source=Join-Path $sourceDirectory $expected.Name
        $target=Join-Path $targetDirectory $expected.Name
        Assert-DDrivePathChain -Root $root -Candidate $source
        Assert-DDriveManagedChildAcl -Root $root -Path $source
        Assert-DDrivePathChain -Root $root -Candidate $target
        if([IO.File]::Exists($target) -or [IO.Directory]::Exists($target)) {throw 'Runtime target already exists; nothing overwritten.'}
        $item=Get-Item -LiteralPath $source -Force
        if($item.PSIsContainer -or $item.Length -ne $expected.Bytes -or
            $item.LastWriteTimeUtc -ne [DateTime]::Parse($expected.LastWriteUtc).ToUniversalTime()) {
            throw 'Observed runtime file metadata changed; nothing moved.'
        }
        # No Read/ReadByte/CopyTo/hash operation is ever called. This handle
        # pins the file and denies data readers/writers while allowing rename.
        $handle=[IO.File]::Open($source,[IO.FileMode]::Open,[IO.FileAccess]::Read,[IO.FileShare]::Delete)
        $handles.Add($handle)
        if($handle.Length -ne $expected.Bytes) {throw 'Pinned runtime length changed.'}
        $acl=Get-Acl -LiteralPath $source
        $facts.Add([pscustomobject]@{Name=$expected.Name;Source=$source;Target=$target;
            Bytes=[long]$item.Length;LastWriteUtc=$item.LastWriteTimeUtc;
            Owner=$acl.GetOwner([Security.Principal.SecurityIdentifier]).Value;
            AccessSddl=$acl.GetSecurityDescriptorSddlForm([Security.AccessControl.AccessControlSections]::Access)})
    }
    if(@(Get-Process -Name QQ,NapCatWinBootMain,NapCat -ErrorAction SilentlyContinue).Count) {
        throw 'QQ/NapCat appeared before migration.'
    }
    foreach($fact in $facts) {
        [IO.File]::Move($fact.Source,$fact.Target)
        $moved.Add($fact)
        $after=Get-Item -LiteralPath $fact.Target -Force
        $afterAcl=Get-Acl -LiteralPath $fact.Target
        if([IO.File]::Exists($fact.Source) -or $after.Length -ne $fact.Bytes -or
            $after.LastWriteTimeUtc -ne $fact.LastWriteUtc -or
            $afterAcl.GetOwner([Security.Principal.SecurityIdentifier]).Value -cne $fact.Owner -or
            $afterAcl.GetSecurityDescriptorSddlForm([Security.AccessControl.AccessControlSections]::Access) -cne $fact.AccessSddl) {
            throw 'Preserved runtime metadata readback failed.'
        }
        Assert-DDriveManagedChildAcl -Root $root -Path $fact.Target
    }
    [pscustomobject]@{Preserved=$true;Files=$facts.Count;Bytes=($facts|Measure-Object Bytes -Sum).Sum;
        Destination=$targetDirectory;DatabaseBytesRead=$false;Deleted=$false;NoOverwrite=$true;
        Rollback='Stop own QQ, then reverse these exact three same-volume moves.'}|ConvertTo-Json -Compress
} catch {
    $originalFailure=$_
    for($index=$moved.Count-1;$index -ge 0;$index--) {
        $fact=$moved[$index]
        try {
            if([IO.File]::Exists($fact.Source) -or -not [IO.File]::Exists($fact.Target)) {throw 'Rollback identity unavailable.'}
            [IO.File]::Move($fact.Target,$fact.Source)
            if((Get-Item -LiteralPath $fact.Source).Length -ne $fact.Bytes) {throw 'Rollback readback failed.'}
        } catch {$rollbackComplete=$false}
    }
    if(-not $rollbackComplete){throw 'Runtime-file preservation failed and needs manual rollback; no QQ may start.'}
    throw $originalFailure
} finally {
    foreach($handle in $handles){$handle.Dispose()}
}
