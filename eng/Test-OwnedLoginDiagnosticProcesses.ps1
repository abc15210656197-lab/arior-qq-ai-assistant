[CmdletBinding()]
param()

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

# Load function ASTs only. Replace every OS boundary before defining any of
# them, and reject the transformed AST if a real process/CIM boundary remains.
# The production module itself is not imported or edited by this test.
$modulePath = Join-Path $PSScriptRoot 'OwnedLoginDiagnosticProcesses.psm1'
$tokens = $null
$parseErrors = $null
$moduleAst = [Management.Automation.Language.Parser]::ParseFile($modulePath,[ref]$tokens,[ref]$parseErrors)
if (@($parseErrors).Count) { throw 'Owned process module parse failed.' }
$functions = @($moduleAst.FindAll({param($node) $node -is [Management.Automation.Language.FunctionDefinitionAst]},$false))
$expectedNames = @('Add-OwnedLoginFailure','Assert-OwnedLoginCatalog','Get-OwnedLoginMetadata','Get-OwnedLoginCreationTicks',
    'Test-OwnedLoginCreationMatch','Test-OwnedLoginChildLifetime','New-OwnedLoginProcessCatalog',
    'Update-OwnedLoginProcessCatalog','Get-OwnedLoginRunningCount','Stop-OwnedLoginProcessCatalog')
if ($functions.Count -ne $expectedNames.Count -or @($functions | Where-Object Name -cnotin $expectedNames).Count) {
    throw 'Owned process module function boundary changed; review the synthetic harness.'
}
$replacements = [ordered]@{
    '[Parameter(Mandatory)][Diagnostics.Process]$RootProcess' = '[Parameter(Mandatory)]$RootProcess'
    '[Diagnostics.Process]::GetProcessById($childId)' = '(Get-SyntheticOwnedProcessById -ProcessId $childId)'
    '[Collections.Generic.List[Diagnostics.Process]]::new()' = '[Collections.Generic.List[object]]::new()'
    '[Diagnostics.Process]::GetProcessesByName($name)' = '(Get-SyntheticOwnedProcessesByName -Name $name)'
    '$drain = [Diagnostics.Stopwatch]::StartNew()' = '$drain = [pscustomobject]@{ElapsedMilliseconds=2000}'
    'Start-Sleep -Milliseconds 50' = 'Invoke-SyntheticOwnedSleep'
}
$functionText = ($functions | Where-Object Name -cne 'Get-OwnedLoginMetadata' | ForEach-Object {$_.Extent.Text}) -join "`n"
foreach ($needle in $replacements.Keys) {
    if ([regex]::Matches($functionText,[regex]::Escape($needle)).Count -ne 1) {
        throw 'A synthetic process boundary replacement no longer matches exactly once.'
    }
    $functionText = $functionText.Replace($needle,$replacements[$needle])
}
$transformedAst = [Management.Automation.Language.Parser]::ParseInput($functionText,[ref]$tokens,[ref]$parseErrors)
if (@($parseErrors).Count) { throw 'Transformed synthetic functions failed to parse.' }
$unsafe = @($transformedAst.FindAll({param($node)
    ($node -is [Management.Automation.Language.CommandAst] -and $node.GetCommandName() -in
        @('Get-CimInstance','Get-Process','Stop-Process','Start-Process','Invoke-Expression','Start-Sleep')) -or
    ($node -is [Management.Automation.Language.TypeExpressionAst] -and
        $node.TypeName.FullName -in @('Diagnostics.Process','System.Diagnostics.Process'))
},$true))
if ($unsafe.Count) { throw 'An unmocked OS boundary remains in the synthetic functions.' }
. ([scriptblock]::Create($functionText))

$script:cases = 0
$script:mockCalls = 0
$script:sleepCalls = 0
$script:clock = [DateTime]::SpecifyKind([DateTime]::Parse('2026-10-16T00:00:00'),[DateTimeKind]::Utc)
function Assert-Synthetic([bool]$Condition,[string]$Message) {
    if (-not $Condition) { throw $Message }
    $script:cases++
}

function New-SyntheticOwnedProcess {
    param([int]$ProcessId,[DateTime]$Started,[string]$Name='QQ',[bool]$Exited=$false)
    $fake = [pscustomobject]@{
        Id=$ProcessId; StartTime=$Started; ExitTimeValue=$Started.AddSeconds(30); Name=$Name; Exited=$Exited
        HandleReads=0; KillCalls=[Collections.Generic.List[bool]]::new(); DisposeCount=0
        KillFailure=$null; DisposeFailure=$null; ExitTimeFailure=$null; ExitTimeReads=0; ExitTimeReadAfterDispose=$false
    }
    $fake.PSObject.TypeNames.Insert(0,'SyntheticOwnedLoginProcess')
    Add-Member -InputObject $fake -MemberType ScriptProperty -Name Handle -Value {
        if ($this.DisposeCount -gt 0) { throw 'Synthetic disposed handle accessed.' }
        $this.HandleReads++
        return [IntPtr]::new($this.Id)
    }
    Add-Member -InputObject $fake -MemberType ScriptProperty -Name HasExited -Value {
        if ($this.DisposeCount -gt 0) { throw 'Synthetic disposed lifetime accessed.' }
        return $this.Exited
    }
    Add-Member -InputObject $fake -MemberType ScriptProperty -Name ExitTime -Value {
        $this.ExitTimeReads++
        if ($this.DisposeCount -gt 0) { $this.ExitTimeReadAfterDispose=$true; throw 'Synthetic exit time read after disposal.' }
        if ($null -ne $this.ExitTimeFailure) { throw $this.ExitTimeFailure }
        return $this.ExitTimeValue
    } -SecondValue { param($value) $this.ExitTimeValue=$value }
    Add-Member -InputObject $fake -MemberType ScriptMethod -Name Kill -Value {
        param([bool]$EntireProcessTree=$false)
        if ($this.DisposeCount -gt 0) { throw 'Synthetic disposed kill attempted.' }
        $this.KillCalls.Add($EntireProcessTree)
        if ($null -ne $this.KillFailure) { throw $this.KillFailure }
        $this.Exited=$true
        $this.ExitTime=$this.StartTime.AddSeconds(30)
    }
    Add-Member -InputObject $fake -MemberType ScriptMethod -Name Dispose -Value {
        $this.DisposeCount++
        if ($null -ne $this.DisposeFailure) { throw $this.DisposeFailure }
    }
    return $fake
}

function New-SyntheticOwnedRow {
    param($Process,[int]$ParentId,[DateTime]$Created)
    if (-not $PSBoundParameters.ContainsKey('Created')) { $Created=$Process.StartTime }
    [pscustomobject]@{ProcessId=$Process.Id;ParentProcessId=$ParentId;CreationDate=$Created}
}

function Set-SyntheticOwnedScene {
    param([object[]]$Processes,[object[]]$Snapshots=@())
    $script:syntheticProcesses=[Collections.Generic.Dictionary[int,object]]::new()
    foreach ($item in $Processes) { $script:syntheticProcesses.Add($item.Id,$item) }
    $script:syntheticSnapshots=[Collections.Generic.Queue[object]]::new()
    foreach ($item in $Snapshots) { $script:syntheticSnapshots.Enqueue($item) }
    $script:metadataCalls=[Collections.Generic.List[object]]::new()
    $script:lookupCalls=[Collections.Generic.List[int]]::new()
    $script:nameCalls=[Collections.Generic.List[string]]::new()
    $script:nameViews=[Collections.Generic.List[object]]::new()
}

function Get-OwnedLoginMetadata {
    param([int[]]$ProcessIds)
    $script:mockCalls++
    $script:metadataCalls.Add([pscustomobject]@{ProcessIds=@($ProcessIds)})
    if ($null -ne $ProcessIds -and $ProcessIds.Count -gt 0) {
        foreach ($id in $ProcessIds) {
            if (-not $script:syntheticProcesses.ContainsKey($id) -or $script:syntheticProcesses[$id].HandleReads -lt 1) {
                throw 'Second synthetic snapshot ran before retaining a candidate handle.'
            }
        }
    }
    if ($script:syntheticSnapshots.Count -gt 0) { return $script:syntheticSnapshots.Dequeue().Rows }
    return @()
}

function Get-SyntheticOwnedProcessById {
    param([int]$ProcessId)
    $script:mockCalls++
    $script:lookupCalls.Add($ProcessId)
    if (-not $script:syntheticProcesses.ContainsKey($ProcessId)) { throw 'Synthetic process vanished.' }
    $result=$script:syntheticProcesses[$ProcessId]
    if (-not $result.PSObject.TypeNames.Contains('SyntheticOwnedLoginProcess')) { throw 'A real process reached the synthetic harness.' }
    return $result
}

function Get-SyntheticOwnedProcessesByName {
    param([string]$Name)
    $script:mockCalls++
    $script:nameCalls.Add($Name)
    foreach ($item in $script:syntheticProcesses.Values) {
        if ($item.Name -ceq $Name -and -not $item.Exited) {
            # Name enumeration returns independent wrappers, as the OS API does.
            $view=New-SyntheticOwnedProcess $item.Id $item.StartTime $item.Name
            $script:nameViews.Add($view)
            $view
        }
    }
}

function Invoke-SyntheticOwnedSleep {
    $script:sleepCalls++
    throw 'Synthetic drain should terminate without waiting.'
}

function New-SyntheticOwnedSnapshot([object[]]$Rows) { [pscustomobject]@{Rows=$Rows} }
function Assert-SyntheticRootNotDisposed($Root) {
    Assert-Synthetic ($Root.DisposeCount -eq 0) 'Catalog disposed the caller-owned root.'
}

# A root that already exited still owns a directly attributed, later-observed QQ.
$root=New-SyntheticOwnedProcess 100 $script:clock 'NapCatWinBootMain' $true
$root.ExitTime=$script:clock.AddSeconds(10)
$child=New-SyntheticOwnedProcess 101 $script:clock.AddSeconds(2)
$row=New-SyntheticOwnedRow $child $root.Id
Set-SyntheticOwnedScene @($root,$child) @((New-SyntheticOwnedSnapshot @($row)),(New-SyntheticOwnedSnapshot @($row)))
$catalog=New-OwnedLoginProcessCatalog -RootProcess $root
Assert-Synthetic ($root.HandleReads -eq 1) 'Root handle was not retained at catalog creation.'
$update=Update-OwnedLoginProcessCatalog -Catalog $catalog
Assert-Synthetic ($update.OwnedTracked -eq 2 -and $update.DiscoveryComplete) 'Exited-root direct child was not confirmed.'
Assert-Synthetic ($child.HandleReads -eq 1 -and $child.DisposeCount -eq 0) 'Confirmed child handle was not retained.'
Assert-Synthetic ($script:metadataCalls.Count -eq 2 -and $script:metadataCalls[1].ProcessIds[0] -eq $child.Id) 'Second snapshot was not PID-filtered.'
$receipt=Stop-OwnedLoginProcessCatalog -Catalog $catalog
Assert-Synthetic ($receipt.CleanupVerified -and $receipt.OwnedStillRunning -eq 0) 'Exited-root cleanup was not verified.'
Assert-Synthetic ($root.KillCalls.Count -eq 0 -and $child.KillCalls.Count -eq 1 -and -not $child.KillCalls[0]) 'Exited-root child cleanup used an incorrect kill target.'
Assert-Synthetic ($child.DisposeCount -eq 1) 'Owned child handle was not disposed exactly once.'
Assert-Synthetic ($receipt.Identities.Count -eq 2 -and $receipt.Identities[1].ProcessId -eq $child.Id -and
    $receipt.Identities[1].ParentProcessId -eq $root.Id -and $receipt.Identities[1].Depth -eq 1) 'Cleanup lost the confirmed identity tree.'
Assert-Synthetic ($receipt.Identities[1].StartedTicks -eq $child.StartTime.Ticks -and
    $receipt.Identities[1].ExitedTicks -eq $child.ExitTimeValue.Ticks) 'Cleanup did not preserve exact child creation and exit times.'
Assert-Synthetic ($child.ExitTimeReads -ge 1 -and -not $child.ExitTimeReadAfterDispose) 'Child exit time was not read before disposal.'
foreach ($identity in $receipt.Identities) {
    Assert-Synthetic (($identity.PSObject.Properties.Name -join ',') -ceq 'ProcessId,ParentProcessId,StartedTicks,ExitedTicks,Depth') 'Cleanup identity contains non-metadata fields.'
}
Assert-SyntheticRootNotDisposed $root
$callsBefore=$script:mockCalls
$same=Stop-OwnedLoginProcessCatalog -Catalog $catalog
Assert-Synthetic ([object]::ReferenceEquals($receipt,$same) -and $script:mockCalls -eq $callsBefore) 'Stop was not idempotent.'
Assert-Synthetic ($child.DisposeCount -eq 1 -and $child.KillCalls.Count -eq 1) 'Repeated Stop touched a released child.'

# A child may first be discovered by the final cleanup after the root exits.
$root=New-SyntheticOwnedProcess 200 $script:clock 'NapCatWinBootMain'
$child=New-SyntheticOwnedProcess 201 $script:clock.AddSeconds(1)
$row=New-SyntheticOwnedRow $child $root.Id
Set-SyntheticOwnedScene @($root,$child) @((New-SyntheticOwnedSnapshot @($row)),(New-SyntheticOwnedSnapshot @($row)))
$catalog=New-OwnedLoginProcessCatalog -RootProcess $root
$root.Exited=$true; $root.ExitTime=$script:clock.AddSeconds(3)
$receipt=Stop-OwnedLoginProcessCatalog -Catalog $catalog
Assert-Synthetic ($receipt.CleanupVerified -and $receipt.OwnedTracked -eq 2) 'Final discovery failed after root exit.'
Assert-Synthetic ($child.KillCalls.Count -eq 1 -and $child.DisposeCount -eq 1) 'Late-discovered child was not cleaned up.'
Assert-SyntheticRootNotDisposed $root

# A reused PID has a different creation time; it never becomes a kill target.
$root=New-SyntheticOwnedProcess 300 $script:clock 'NapCatWinBootMain' $true
$child=New-SyntheticOwnedProcess 301 $script:clock.AddSeconds(7)
$staleRow=New-SyntheticOwnedRow $child $root.Id -Created $script:clock.AddSeconds(5)
Set-SyntheticOwnedScene @($root,$child) @((New-SyntheticOwnedSnapshot @($staleRow)))
$catalog=New-OwnedLoginProcessCatalog -RootProcess $root
$update=Update-OwnedLoginProcessCatalog -Catalog $catalog
Assert-Synthetic ($update.OwnedTracked -eq 1 -and -not $update.DiscoveryComplete) 'Reused PID was accepted as owned.'
Assert-Synthetic ($child.DisposeCount -eq 1 -and $child.KillCalls.Count -eq 0) 'Rejected reused-PID wrapper was not released safely.'
$receipt=Stop-OwnedLoginProcessCatalog -Catalog $catalog
Assert-Synthetic (-not $receipt.CleanupVerified -and $receipt.UnattributedQQRemaining -eq 1) 'Reused-PID QQ was not reported for manual handling.'
Assert-Synthetic ($child.KillCalls.Count -eq 0) 'Name-based fallback killed an unowned QQ.'
Assert-SyntheticRootNotDisposed $root

# The second snapshot must preserve both creation time and retained parent edge.
foreach ($mismatch in @('parent','creation')) {
    $root=New-SyntheticOwnedProcess 400 $script:clock 'NapCatWinBootMain' $true
    $child=New-SyntheticOwnedProcess 401 $script:clock.AddSeconds(2)
    $first=New-SyntheticOwnedRow $child $root.Id
    $second=if($mismatch -eq 'parent'){New-SyntheticOwnedRow $child 999}else{New-SyntheticOwnedRow $child $root.Id -Created $script:clock.AddSeconds(3)}
    Set-SyntheticOwnedScene @($root,$child) @((New-SyntheticOwnedSnapshot @($first)),(New-SyntheticOwnedSnapshot @($second)))
    $catalog=New-OwnedLoginProcessCatalog -RootProcess $root
    $update=Update-OwnedLoginProcessCatalog -Catalog $catalog
    Assert-Synthetic ($update.OwnedTracked -eq 1 -and -not $update.DiscoveryComplete) 'Second-snapshot identity mismatch was accepted.'
    Assert-Synthetic ($child.HandleReads -eq 1 -and $child.DisposeCount -eq 1 -and $child.KillCalls.Count -eq 0) 'Unconfirmed child handle escaped rejection cleanup.'
    Assert-SyntheticRootNotDisposed $root
}

# A child created after its retained parent exited cannot be attributed to it.
$root=New-SyntheticOwnedProcess 500 $script:clock 'NapCatWinBootMain' $true
$root.ExitTime=$script:clock.AddSeconds(1)
$child=New-SyntheticOwnedProcess 501 $script:clock.AddSeconds(2)
$row=New-SyntheticOwnedRow $child $root.Id
Set-SyntheticOwnedScene @($root,$child) @((New-SyntheticOwnedSnapshot @($row)))
$catalog=New-OwnedLoginProcessCatalog -RootProcess $root
$update=Update-OwnedLoginProcessCatalog -Catalog $catalog
Assert-Synthetic ($update.OwnedTracked -eq 1 -and $child.DisposeCount -eq 1) 'Child outside parent lifetime was accepted.'
Assert-SyntheticRootNotDisposed $root

# An unknown QQ, such as an orphan behind a missed intermediary, is count-only.
$root=New-SyntheticOwnedProcess 600 $script:clock 'NapCatWinBootMain' $true
$unknown=New-SyntheticOwnedProcess 699 $script:clock.AddSeconds(2)
Set-SyntheticOwnedScene @($root,$unknown)
$catalog=New-OwnedLoginProcessCatalog -RootProcess $root
$receipt=Stop-OwnedLoginProcessCatalog -Catalog $catalog
Assert-Synthetic (-not $receipt.CleanupVerified -and $receipt.UnattributedQQRemaining -eq 1) 'Unknown QQ did not require manual attention.'
Assert-Synthetic ($unknown.KillCalls.Count -eq 0 -and $unknown.HandleReads -eq 0) 'Unknown QQ was opened or killed by name.'
Assert-Synthetic ($script:nameViews.Count -eq 1 -and $script:nameViews[0].KillCalls.Count -eq 0 -and $script:nameViews[0].DisposeCount -eq 1) 'Count-only wrapper was used as a kill target or leaked.'
Assert-SyntheticRootNotDisposed $root

# Root kill failure, child kill failure and child disposal failure are isolated.
$root=New-SyntheticOwnedProcess 700 $script:clock 'NapCatWinBootMain'
$childA=New-SyntheticOwnedProcess 701 $script:clock.AddSeconds(1)
$childB=New-SyntheticOwnedProcess 702 $script:clock.AddSeconds(2)
$root.KillFailure=[InvalidOperationException]::new('sensitive-synthetic-message')
$childA.KillFailure=[InvalidOperationException]::new('sensitive-synthetic-message')
$childA.DisposeFailure=[InvalidOperationException]::new('sensitive-synthetic-message')
$rows=@((New-SyntheticOwnedRow $childA $root.Id),(New-SyntheticOwnedRow $childB $root.Id))
Set-SyntheticOwnedScene @($root,$childA,$childB) @((New-SyntheticOwnedSnapshot $rows),(New-SyntheticOwnedSnapshot $rows))
$catalog=New-OwnedLoginProcessCatalog -RootProcess $root
$null=Update-OwnedLoginProcessCatalog -Catalog $catalog
$receipt=Stop-OwnedLoginProcessCatalog -Catalog $catalog
Assert-Synthetic (-not $receipt.CleanupVerified -and $receipt.OwnedStillRunning -eq 2) 'Kill failures were incorrectly reported as complete cleanup.'
Assert-Synthetic ($root.KillCalls.Count -eq 1 -and $root.KillCalls[0]) 'Root did not receive the retained-tree kill attempt.'
Assert-Synthetic ($childA.KillCalls.Count -eq 1 -and $childB.KillCalls.Count -eq 1 -and $childB.Exited) 'One kill failure skipped another owned child.'
Assert-Synthetic ($childA.DisposeCount -eq 1 -and $childB.DisposeCount -eq 1) 'One disposal failure skipped another owned handle.'
Assert-Synthetic ($receipt.CleanupErrors.Count -ge 3 -and ($receipt.CleanupErrors -join ' ') -notmatch 'sensitive-synthetic-message') 'Cleanup errors were lost or leaked exception text.'
Assert-SyntheticRootNotDisposed $root
$callsBefore=$script:mockCalls
$null=Stop-OwnedLoginProcessCatalog -Catalog $catalog
Assert-Synthetic ($script:mockCalls -eq $callsBefore -and $childA.DisposeCount -eq 1 -and $childB.DisposeCount -eq 1) 'Failed cleanup was not idempotent.'
Assert-Synthetic (@($receipt.Identities | Where-Object ExitedTicks -eq 0).Count -eq 2) 'Still-running identities acquired invented exit times.'

# An exit-time readback failure is safe metadata failure, never a disposal skip.
$root=New-SyntheticOwnedProcess 750 $script:clock 'NapCatWinBootMain' $true
$childA=New-SyntheticOwnedProcess 751 $script:clock.AddSeconds(1)
$childB=New-SyntheticOwnedProcess 752 $script:clock.AddSeconds(2)
$rows=@((New-SyntheticOwnedRow $childA $root.Id),(New-SyntheticOwnedRow $childB $root.Id))
Set-SyntheticOwnedScene @($root,$childA,$childB) @((New-SyntheticOwnedSnapshot $rows),(New-SyntheticOwnedSnapshot $rows))
$catalog=New-OwnedLoginProcessCatalog -RootProcess $root
$null=Update-OwnedLoginProcessCatalog -Catalog $catalog
$childA.ExitTimeFailure=[InvalidOperationException]::new('sensitive-synthetic-exit-message')
$receipt=Stop-OwnedLoginProcessCatalog -Catalog $catalog
Assert-Synthetic (-not $receipt.CleanupVerified -and @($receipt.CleanupErrors | Where-Object {$_ -like 'identity-exit-time:PID=751:*'}).Count -eq 1) 'Exit-time failure was not retained as a safe cleanup error.'
Assert-Synthetic ($childA.DisposeCount -eq 1 -and $childB.DisposeCount -eq 1 -and -not $childA.ExitTimeReadAfterDispose) 'Exit-time failure skipped disposal or read a released handle.'
$failedIdentity=@($receipt.Identities | Where-Object ProcessId -eq $childA.Id)
Assert-Synthetic ($failedIdentity.Count -eq 1 -and $failedIdentity[0].ExitedTicks -eq 0 -and
    ($receipt.CleanupErrors -join ' ') -notmatch 'sensitive-synthetic-exit-message') 'Exit-time failure leaked data or invented an exit time.'
Assert-SyntheticRootNotDisposed $root

# The hard identity cap is enforced before opening another process handle.
$root=New-SyntheticOwnedProcess 800 $script:clock 'NapCatWinBootMain'
$childA=New-SyntheticOwnedProcess 801 $script:clock.AddSeconds(1)
$childB=New-SyntheticOwnedProcess 802 $script:clock.AddSeconds(2)
$rows=@((New-SyntheticOwnedRow $childA $root.Id),(New-SyntheticOwnedRow $childB $root.Id))
Set-SyntheticOwnedScene @($root,$childA,$childB) @((New-SyntheticOwnedSnapshot $rows),(New-SyntheticOwnedSnapshot @($rows[0])))
$catalog=New-OwnedLoginProcessCatalog -RootProcess $root
Assert-Synthetic ($catalog.MaximumOwnedProcesses -eq 128) 'Production identity cap changed.'
$catalog.MaximumOwnedProcesses=2
$update=Update-OwnedLoginProcessCatalog -Catalog $catalog
Assert-Synthetic ($update.OwnedTracked -eq 2 -and -not $update.DiscoveryComplete -and $childB.HandleReads -eq 0) 'Identity limit opened or retained excess processes.'
Assert-SyntheticRootNotDisposed $root

Assert-Synthetic ($script:sleepCalls -eq 0) 'Synthetic tests performed a real wait.'
[ordered]@{Passed=$true;Cases=$script:cases;SyntheticOnly=$true;AstBoundariesMocked=$true;
    TargetProcessesRead=$false;ProcessesStarted=$false;ProcessesStopped=$false;FilesWritten=$false} | ConvertTo-Json -Compress
