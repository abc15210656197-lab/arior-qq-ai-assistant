Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

# Only identities descended from the supplied, retained launcher are owned.
# Discovery reads these three WMI fields; it never reads process arguments.
function Add-OwnedLoginFailure {
    param($Catalog, [string]$Stage, [int]$ProcessId = 0, [Exception]$Failure)
    $failures = @($Failure)
    if ($Failure -is [AggregateException]) { $failures = @($Failure.Flatten().InnerExceptions) }
    $failureIndex = 0
    foreach ($item in $failures) {
        $failureIndex++
        $kind = if ($null -eq $item) { 'Guard' } else { $item.GetType().Name }
        $code = if ($null -eq $item) { 0 } else { $item.HResult }
        # Exception messages can contain application data; retain only safe codes.
        $part = if ($failures.Count -gt 1) { ':Part=' + $failureIndex } else { '' }
        $value = '{0}:PID={1}:{2}:HRESULT={3}{4}' -f $Stage,$ProcessId,$kind,$code,$part
        if ($Catalog.ErrorKeys.Add($value)) { $Catalog.Errors.Add($value) }
    }
}

function Assert-OwnedLoginCatalog {
    param($Catalog)
    if ($null -eq $Catalog -or -not $Catalog.PSObject.TypeNames.Contains('QqAiAssistant.OwnedLoginProcessCatalog')) {
        throw 'An owned login process catalog is required.'
    }
}

function Get-OwnedLoginMetadata {
    param([int[]]$ProcessIds)
    $query = 'SELECT ProcessId,ParentProcessId,CreationDate FROM Win32_Process'
    if ($null -ne $ProcessIds -and $ProcessIds.Count -gt 0) {
        $query += ' WHERE ' + (($ProcessIds | ForEach-Object { 'ProcessId=' + [string][int]$_ }) -join ' OR ')
    }
    Get-CimInstance -Query $query -OperationTimeoutSec 1 -ErrorAction Stop
}

function Get-OwnedLoginCreationTicks {
    param($Metadata)
    if ($Metadata.CreationDate -is [DateTime]) {
        return [long]$Metadata.CreationDate.ToUniversalTime().Ticks
    }
    if ($Metadata.CreationDate -is [DateTimeOffset]) {
        return [long]$Metadata.CreationDate.UtcDateTime.Ticks
    }
    throw 'Process creation metadata is unavailable.'
}

function Test-OwnedLoginCreationMatch {
    param([long]$ActualTicks, [long]$MetadataTicks)
    # Win32_Process represents creation times to microseconds; handles retain
    # the exact Windows creation time, including its final 100 ns digit.
    return (($ActualTicks - ($ActualTicks % 10)) -eq ($MetadataTicks - ($MetadataTicks % 10)))
}

function Test-OwnedLoginChildLifetime {
    param($Parent, [long]$ChildStartedTicks)
    if ($ChildStartedTicks -lt $Parent.StartedTicks) { return $false }
    if ($Parent.Process.HasExited) {
        $Parent.ExitedTicks = [long]$Parent.Process.ExitTime.ToUniversalTime().Ticks
        if ($ChildStartedTicks -gt $Parent.ExitedTicks) { return $false }
    }
    return $true
}

function New-OwnedLoginProcessCatalog {
    [CmdletBinding()]
    param([Parameter(Mandatory)][Diagnostics.Process]$RootProcess)

    # Opening the handle before recording the PID prevents later PID reuse.
    # The caller owns this root object and must dispose it after cleanup.
    $null = $RootProcess.Handle
    $entry = [pscustomobject]@{
        Process = $RootProcess
        ProcessId = [int]$RootProcess.Id
        ParentProcessId = 0
        StartedTicks = [long]$RootProcess.StartTime.ToUniversalTime().Ticks
        ExitedTicks = 0L
        Depth = 0
        Accepted = $true
    }
    if ($RootProcess.HasExited) { $entry.ExitedTicks = [long]$RootProcess.ExitTime.ToUniversalTime().Ticks }
    $entries = [Collections.Generic.Dictionary[int,object]]::new()
    $entries.Add($entry.ProcessId,$entry)
    $catalog = [pscustomobject]@{
        RootProcessId = $entry.ProcessId
        Entries = $entries
        Errors = [Collections.Generic.List[string]]::new()
        ErrorKeys = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
        MaximumOwnedProcesses = 128
        DiscoveryBudgetMilliseconds = 2500
        Stopped = $false
        Receipt = $null
    }
    $catalog.PSObject.TypeNames.Insert(0,'QqAiAssistant.OwnedLoginProcessCatalog')
    return $catalog
}

function Update-OwnedLoginProcessCatalog {
    [CmdletBinding()]
    param([Parameter(Mandatory)]$Catalog)
    Assert-OwnedLoginCatalog $Catalog
    if ($Catalog.Stopped) { throw 'The owned login process catalog is already stopped.' }
    $watch = [Diagnostics.Stopwatch]::StartNew()
    $pending = [Collections.Generic.Dictionary[int,object]]::new()
    $ordered = [Collections.Generic.List[object]]::new()
    try {
        # One projected system snapshot finds edges, then one PID-filtered
        # snapshot confirms every candidate after its handle has been retained.
        $rows = @(Get-OwnedLoginMetadata)
        $children = [Collections.Generic.Dictionary[int,object]]::new()
        foreach ($row in $rows) {
            if ($watch.ElapsedMilliseconds -ge $Catalog.DiscoveryBudgetMilliseconds) {
                Add-OwnedLoginFailure $Catalog 'discovery-budget'
                break
            }
            $parentId = [int]$row.ParentProcessId
            if (-not $children.ContainsKey($parentId)) { $children.Add($parentId,[Collections.Generic.List[object]]::new()) }
            $children[$parentId].Add($row)
        }
        $queue = [Collections.Generic.Queue[int]]::new()
        foreach ($id in $Catalog.Entries.Keys) { $queue.Enqueue($id) }
        while ($queue.Count -gt 0) {
            if ($watch.ElapsedMilliseconds -ge $Catalog.DiscoveryBudgetMilliseconds) {
                Add-OwnedLoginFailure $Catalog 'discovery-budget'
                break
            }
            $parentId = $queue.Dequeue()
            if (-not $children.ContainsKey($parentId)) { continue }
            $parent = if ($Catalog.Entries.ContainsKey($parentId)) { $Catalog.Entries[$parentId] } else { $pending[$parentId] }
            foreach ($row in $children[$parentId]) {
                $childId = [int]$row.ProcessId
                if ($childId -le 0 -or $Catalog.Entries.ContainsKey($childId) -or $pending.ContainsKey($childId)) { continue }
                if ($Catalog.Entries.Count + $pending.Count -ge $Catalog.MaximumOwnedProcesses) {
                    Add-OwnedLoginFailure $Catalog 'discovery-process-limit' $childId
                    break
                }
                if ($watch.ElapsedMilliseconds -ge $Catalog.DiscoveryBudgetMilliseconds) {
                    Add-OwnedLoginFailure $Catalog 'discovery-budget'
                    break
                }
                $candidate = $null
                try {
                    $candidate = [Diagnostics.Process]::GetProcessById($childId)
                    $null = $candidate.Handle
                    $startedTicks = [long]$candidate.StartTime.ToUniversalTime().Ticks
                    if (-not (Test-OwnedLoginCreationMatch $startedTicks (Get-OwnedLoginCreationTicks $row)) -or
                        -not (Test-OwnedLoginChildLifetime $parent $startedTicks)) {
                        Add-OwnedLoginFailure $Catalog 'candidate-identity-mismatch' $childId
                        continue
                    }
                    $entry = [pscustomobject]@{
                        Process=$candidate; ProcessId=$childId; ParentProcessId=$parentId
                        StartedTicks=$startedTicks; ExitedTicks=0L; Depth=($parent.Depth + 1); Accepted=$false
                    }
                    $pending.Add($childId,$entry)
                    $ordered.Add($entry)
                    $queue.Enqueue($childId)
                    $candidate = $null
                } catch {
                    # A vanished intermediate cannot be replaced by a name match.
                    Add-OwnedLoginFailure $Catalog 'candidate-handle-or-lifetime' $childId $_.Exception
                } finally {
                    if ($null -ne $candidate) { $candidate.Dispose() }
                }
            }
        }
        if ($ordered.Count -gt 0) {
            # Reserve the complete one-second CIM timeout before beginning the
            # second query; discovery never starts a long per-PID health probe.
            if ($watch.ElapsedMilliseconds + 1000 -gt $Catalog.DiscoveryBudgetMilliseconds) {
                Add-OwnedLoginFailure $Catalog 'discovery-budget'
            } else {
                $confirmedRows = @(Get-OwnedLoginMetadata -ProcessIds @($pending.Keys))
                $byId = [Collections.Generic.Dictionary[int,object]]::new()
                foreach ($row in $confirmedRows) { $byId[[int]$row.ProcessId] = $row }
                foreach ($entry in $ordered) {
                    if ($watch.ElapsedMilliseconds -ge $Catalog.DiscoveryBudgetMilliseconds) {
                        Add-OwnedLoginFailure $Catalog 'discovery-budget'
                        break
                    }
                    if (-not $byId.ContainsKey($entry.ProcessId) -or -not $Catalog.Entries.ContainsKey($entry.ParentProcessId)) {
                        Add-OwnedLoginFailure $Catalog 'candidate-second-snapshot-unconfirmed' $entry.ProcessId
                        continue
                    }
                    $row = $byId[$entry.ProcessId]
                    try {
                        if ([int]$row.ParentProcessId -ne $entry.ParentProcessId -or
                            -not (Test-OwnedLoginCreationMatch $entry.StartedTicks (Get-OwnedLoginCreationTicks $row)) -or
                            -not (Test-OwnedLoginChildLifetime $Catalog.Entries[$entry.ParentProcessId] $entry.StartedTicks)) {
                            Add-OwnedLoginFailure $Catalog 'candidate-second-identity-mismatch' $entry.ProcessId
                            continue
                        }
                        $Catalog.Entries.Add($entry.ProcessId,$entry)
                        $entry.Accepted = $true
                    } catch { Add-OwnedLoginFailure $Catalog 'candidate-second-validation' $entry.ProcessId $_.Exception }
                }
            }
        }
    } catch {
        Add-OwnedLoginFailure $Catalog 'discovery-query-or-snapshot' 0 $_.Exception
    } finally {
        foreach ($entry in $ordered) {
            if (-not $entry.Accepted) {
                try { $entry.Process.Dispose() } catch { Add-OwnedLoginFailure $Catalog 'candidate-dispose' $entry.ProcessId $_.Exception }
            }
        }
    }
    [pscustomobject]@{OwnedTracked=$Catalog.Entries.Count;DiscoveryComplete=($Catalog.Errors.Count -eq 0);DiscoveryErrors=@($Catalog.Errors.ToArray())}
}

function Get-OwnedLoginRunningCount {
    param($Catalog)
    $count = 0
    foreach ($entry in $Catalog.Entries.Values) {
        try { if (-not $entry.Process.HasExited) { $count++ } }
        catch { $count++; Add-OwnedLoginFailure $Catalog 'cleanup-liveness' $entry.ProcessId $_.Exception }
    }
    return $count
}

function Stop-OwnedLoginProcessCatalog {
    [CmdletBinding()]
    param([Parameter(Mandatory)]$Catalog)
    Assert-OwnedLoginCatalog $Catalog
    if ($Catalog.Stopped) { return $Catalog.Receipt }
    $stillRunning = $Catalog.Entries.Count
    $unattributed = $null
    $identities = [Collections.Generic.List[object]]::new()
    try {
        try { $null = Update-OwnedLoginProcessCatalog -Catalog $Catalog }
        catch { Add-OwnedLoginFailure $Catalog 'cleanup-final-discovery' 0 $_.Exception }
        $root = $Catalog.Entries[$Catalog.RootProcessId]
        try { if (-not $root.Process.HasExited) { $root.Process.Kill($true) } }
        catch { Add-OwnedLoginFailure $Catalog 'kill-retained-root-tree' $root.ProcessId $_.Exception }
        # An exited root no longer has an enumerable tree. Every confirmed child
        # still has its own retained handle; kill only that exact identity.
        foreach ($entry in @($Catalog.Entries.Values | Sort-Object Depth -Descending)) {
            if ($entry.ProcessId -eq $Catalog.RootProcessId) { continue }
            try { if (-not $entry.Process.HasExited) { $entry.Process.Kill() } }
            catch { Add-OwnedLoginFailure $Catalog 'kill-retained-child' $entry.ProcessId $_.Exception }
        }
        # One total drain budget, rather than a blocking wait for each child.
        $drain = [Diagnostics.Stopwatch]::StartNew()
        do {
            $stillRunning = Get-OwnedLoginRunningCount $Catalog
            if ($stillRunning -eq 0 -or $drain.ElapsedMilliseconds -ge 2000) { break }
            Start-Sleep -Milliseconds 50
        } while ($true)
        $leftovers = [Collections.Generic.List[Diagnostics.Process]]::new()
        try {
            # Names are only a conservative leftover count, never kill targets.
            foreach ($name in @('QQ','NapCatWinBootMain','NapCat')) {
                foreach ($item in [Diagnostics.Process]::GetProcessesByName($name)) { $leftovers.Add($item) }
            }
            $unattributed = 0
            foreach ($item in $leftovers) {
                if (-not $Catalog.Entries.ContainsKey([int]$item.Id)) { $unattributed++ }
            }
        } catch { Add-OwnedLoginFailure $Catalog 'leftover-count' 0 $_.Exception }
        finally {
            foreach ($item in $leftovers) {
                try { $item.Dispose() } catch { Add-OwnedLoginFailure $Catalog 'leftover-handle-dispose' 0 $_.Exception }
            }
        }
    } catch {
        Add-OwnedLoginFailure $Catalog 'cleanup-unexpected' 0 $_.Exception
    } finally {
        foreach ($entry in $Catalog.Entries.Values) {
            # Preserve only identity metadata for later bounded trace matching,
            # while the exact handle still permits an exit-time readback.
            try {
                $entry.ExitedTicks = 0L
                if ($entry.Process.HasExited) {
                    $entry.ExitedTicks = [long]$entry.Process.ExitTime.ToUniversalTime().Ticks
                    if ($entry.ExitedTicks -lt $entry.StartedTicks) { throw 'Process exit metadata predates creation.' }
                }
            } catch {
                $entry.ExitedTicks = 0L
                Add-OwnedLoginFailure $Catalog 'identity-exit-time' $entry.ProcessId $_.Exception
            }
            $identities.Add([pscustomobject]@{
                ProcessId=[int]$entry.ProcessId; ParentProcessId=[int]$entry.ParentProcessId
                StartedTicks=[long]$entry.StartedTicks; ExitedTicks=[long]$entry.ExitedTicks; Depth=[int]$entry.Depth
            })
            if ($entry.ProcessId -eq $Catalog.RootProcessId) { continue }
            try { $entry.Process.Dispose() } catch { Add-OwnedLoginFailure $Catalog 'owned-child-dispose' $entry.ProcessId $_.Exception }
        }
        $Catalog.Stopped = $true
    }
    $Catalog.Receipt = [pscustomobject]@{
        CleanupVerified = ($stillRunning -eq 0 -and $null -ne $unattributed -and $unattributed -eq 0 -and $Catalog.Errors.Count -eq 0)
        OwnedTracked = $Catalog.Entries.Count
        OwnedStillRunning = $stillRunning
        CleanupErrors = @($Catalog.Errors.ToArray())
        UnattributedQQRemaining = $unattributed
        Identities = @($identities.ToArray() | Sort-Object Depth,ProcessId)
    }
    return $Catalog.Receipt
}

Export-ModuleMember -Function New-OwnedLoginProcessCatalog,Update-OwnedLoginProcessCatalog,Stop-OwnedLoginProcessCatalog
