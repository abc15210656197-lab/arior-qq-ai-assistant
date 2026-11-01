[CmdletBinding()]
param()

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

# Parse the installer as data. Only these three pure functions and the detached
# manifest projection are evaluated; no installer top-level statement is run.
$installerPath = Join-Path $PSScriptRoot 'Install-LiveAppUpdate.ps1'
$tokens = $null
$parseErrors = $null
$installerAst = [Management.Automation.Language.Parser]::ParseFile($installerPath, [ref]$tokens, [ref]$parseErrors)
if (@($parseErrors).Count) { throw 'Live App updater failed to parse.' }
$expectedNames = @('New-OverlayPayloadMap', 'Get-OverlayChanges', 'Invoke-OverlayCommit')
$selectedFunctions = foreach ($name in $expectedNames) {
    $matches = @($installerAst.FindAll({ param($node)
        $node -is [Management.Automation.Language.FunctionDefinitionAst] -and $node.Name -ceq $name
    }, $false))
    if ($matches.Count -ne 1) { throw "Expected exactly one pure updater function: $name" }
    $matches[0]
}
$pureText = ($selectedFunctions | ForEach-Object { $_.Extent.Text }) -join "`n"
$pureAst = [Management.Automation.Language.Parser]::ParseInput($pureText, [ref]$tokens, [ref]$parseErrors)
if (@($parseErrors).Count) { throw 'Extracted pure updater functions failed to parse.' }
$unsafe = @($pureAst.FindAll({ param($node)
    ($node -is [Management.Automation.Language.CommandAst] -and $null -ne $node.GetCommandName() -and
        $node.GetCommandName() -cnotin @('New-OverlayPayloadMap')) -or
    ($node -is [Management.Automation.Language.TypeExpressionAst] -and
        $node.TypeName.FullName -match '(?i)(Process|Management|Registry|Native|IO\.(File|Directory|Drive)|Reflection|Assembly)')
}, $true))
if ($unsafe.Count) { throw 'An unexpected external boundary entered the pure updater functions.' }
. ([scriptblock]::Create($pureText))

$script:cases = 0
$script:assertions = 0
function Assert-OverlayTest {
    param([bool]$Condition, [string]$Message)
    if (-not $Condition) { throw $Message }
    $script:assertions++
}
function Assert-OverlayThrows {
    param([scriptblock]$Action, [string]$Message)
    $caught = $null
    try { & $Action | Out-Null } catch { $caught = $_.Exception.Message }
    Assert-OverlayTest ($null -ne $caught) $Message
    return $caught
}
function Assert-OverlaySequence {
    param([object[]]$Actual, [string[]]$Expected, [string]$Message)
    Assert-OverlayTest (($Actual -join '|') -ceq ($Expected -join '|')) $Message
}
function Invoke-OverlayCase {
    param([string]$Name, [scriptblock]$Action)
    try { & $Action } catch { throw "Synthetic case '$Name' failed: $($_.Exception.Message)" }
    $script:cases++
}
function New-SyntheticOverlayEntry {
    param([string]$Path, [long]$Length = 100, [string]$Hash = ('A' * 64))
    [pscustomobject]@{ Path = $Path; Length = $Length; Sha256 = $Hash }
}
function New-SyntheticOverlayPayload {
    @(
        New-SyntheticOverlayEntry 'QqAiAssistant.App.exe' 1000
        New-SyntheticOverlayEntry 'QqAiAssistant.App.dll' 2000
        New-SyntheticOverlayEntry 'QqAiAssistant.App.pdb' 3000
        New-SyntheticOverlayEntry 'QqAiAssistant.Search.dll' 4000
        New-SyntheticOverlayEntry 'runtimes\win-x64\native\synthetic.dll' 5000
    )
}

Invoke-OverlayCase 'safe relative payload and case-insensitive lookup' {
    $entries = @((New-SyntheticOverlayEntry 'QqAiAssistant.App.dll' 0 ('a' * 64)),
        (New-SyntheticOverlayEntry 'runtimes\win-x64\native\synthetic.dll'))
    $map = New-OverlayPayloadMap -Entries $entries
    Assert-OverlayTest ($map.Count -eq 2) 'Valid nested synthetic payload was not preserved.'
    Assert-OverlayTest ($map.ContainsKey('QQAIASSISTANT.APP.DLL')) 'Payload lookup lost Windows path casing semantics.'
    Assert-OverlayTest ([long]$map['QqAiAssistant.App.dll'].Length -eq 0) 'A legitimate zero-byte entry was rejected or changed.'
}

$invalidPaths = @('', ' ', '.', '..', '\rooted.dll', 'C:\rooted.dll', '\\server\share\file.dll',
    'folder/forward.dll', 'folder\..\escape.dll', 'folder\.\dot.dll', 'folder\\empty.dll',
    'folder\trailing.', 'folder\trailing ', 'folder\bad?.dll', 'folder\bad*.dll',
    'file.dll:stream', 'Fixtures\sample.ndjson', 'nested\fixtures\sample.ndjson', ('bad' + [char]0 + '.dll'))
foreach ($invalidPath in $invalidPaths) {
    Invoke-OverlayCase 'reject unsafe relative path' {
        $entry = New-SyntheticOverlayEntry $invalidPath
        $null = Assert-OverlayThrows { New-OverlayPayloadMap -Entries @($entry) } 'Unsafe relative path was accepted.'
    }
}

Invoke-OverlayCase 'reject duplicate paths regardless of case' {
    $entries = @((New-SyntheticOverlayEntry 'QqAiAssistant.App.dll'), (New-SyntheticOverlayEntry 'qqaiassistant.app.DLL'))
    $null = Assert-OverlayThrows { New-OverlayPayloadMap -Entries $entries } 'Case-insensitive duplicate path was accepted.'
}
Invoke-OverlayCase 'reject empty payload and unexpected file count' {
    $null = Assert-OverlayThrows { New-OverlayPayloadMap -Entries @() } 'An empty payload was accepted.'
    $entries = @(1..513 | ForEach-Object { New-SyntheticOverlayEntry ("file-{0}.dll" -f $_) })
    $null = Assert-OverlayThrows { New-OverlayPayloadMap -Entries $entries } 'A payload over the bounded entry count was accepted.'
}
Invoke-OverlayCase 'reject negative missing malformed and overflowing lengths' {
    foreach ($length in @(-1L, 'not-a-length', '9223372036854775808')) {
        $entry = [pscustomobject]@{ Path = 'safe.dll'; Length = $length; Sha256 = 'A' * 64 }
        $null = Assert-OverlayThrows { New-OverlayPayloadMap -Entries @($entry) } 'Invalid payload length was accepted.'
    }
    $entry = [pscustomobject]@{ Path = 'safe.dll'; Sha256 = 'A' * 64 }
    $null = Assert-OverlayThrows { New-OverlayPayloadMap -Entries @($entry) } 'Missing payload length was accepted.'
}
Invoke-OverlayCase 'reject malformed or missing hashes' {
    foreach ($hash in @('', ('A' * 63), ('A' * 65), ('G' * 64), ('A' * 63 + ' '))) {
        $entry = [pscustomobject]@{ Path = 'safe.dll'; Length = 100; Sha256 = $hash }
        $null = Assert-OverlayThrows { New-OverlayPayloadMap -Entries @($entry) } 'Malformed payload hash was accepted.'
    }
    $entry = [pscustomobject]@{ Path = 'safe.dll'; Length = 100 }
    $null = Assert-OverlayThrows { New-OverlayPayloadMap -Entries @($entry) } 'Missing payload hash was accepted.'
}
Invoke-OverlayCase 'zero diff and hex casing do not request replacements' {
    $current = New-SyntheticOverlayPayload
    $build = New-SyntheticOverlayPayload
    foreach ($entry in $build) { $entry.Sha256 = $entry.Sha256.ToLowerInvariant() }
    $changes = @(Get-OverlayChanges -CurrentEntries $current -BuildEntries $build)
    Assert-OverlayTest ($changes.Count -eq 0) 'Identical payload requested a live replacement.'
}
Invoke-OverlayCase 'only App DLL and PDB changes are returned' {
    $current = New-SyntheticOverlayPayload
    $build = New-SyntheticOverlayPayload
    $build[1].Sha256 = 'B' * 64
    $build[2].Length++
    $changes = @(Get-OverlayChanges -CurrentEntries $current -BuildEntries $build | Sort-Object)
    Assert-OverlaySequence $changes @('QqAiAssistant.App.dll', 'QqAiAssistant.App.pdb') 'App-only change set was not exact.'
}
Invoke-OverlayCase 'custom apphost hash is preserved rather than scheduled' {
    $current = New-SyntheticOverlayPayload
    $build = New-SyntheticOverlayPayload
    $build[0].Sha256 = 'B' * 64
    $changes = @(Get-OverlayChanges -CurrentEntries $current -BuildEntries $build)
    Assert-OverlayTest ($changes.Count -eq 0) 'The private-runtime apphost was scheduled for overwrite.'
}
Invoke-OverlayCase 'non-App hash and length differences are refused' {
    foreach ($field in @('Sha256', 'Length')) {
        $current = New-SyntheticOverlayPayload
        $build = New-SyntheticOverlayPayload
        if ($field -ceq 'Sha256') { $build[3].Sha256 = 'B' * 64 } else { $build[3].Length++ }
        $null = Assert-OverlayThrows { Get-OverlayChanges -CurrentEntries $current -BuildEntries $build } 'A non-App change was accepted.'
    }
}
Invoke-OverlayCase 'missing required App members are refused even when both sets match' {
    foreach ($required in @('QqAiAssistant.App.exe', 'QqAiAssistant.App.dll', 'QqAiAssistant.App.pdb')) {
        $current = @(New-SyntheticOverlayPayload | Where-Object Path -cne $required)
        $build = @(New-SyntheticOverlayPayload | Where-Object Path -cne $required)
        $null = Assert-OverlayThrows { Get-OverlayChanges -CurrentEntries $current -BuildEntries $build } 'A missing required live payload was accepted.'
    }
}
Invoke-OverlayCase 'added removed and renamed payload members are refused' {
    $current = New-SyntheticOverlayPayload
    $build = @(New-SyntheticOverlayPayload) + @(New-SyntheticOverlayEntry 'unexpected.dll')
    $null = Assert-OverlayThrows { Get-OverlayChanges -CurrentEntries $current -BuildEntries $build } 'An additional payload member was accepted.'
    $build = @(New-SyntheticOverlayPayload | Where-Object Path -cne 'QqAiAssistant.App.exe')
    $null = Assert-OverlayThrows { Get-OverlayChanges -CurrentEntries $current -BuildEntries $build } 'A build missing its apphost was accepted.'
    $build = New-SyntheticOverlayPayload
    $build[4].Path = 'runtimes\win-x64\native\renamed.dll'
    $null = Assert-OverlayThrows { Get-OverlayChanges -CurrentEntries $current -BuildEntries $build } 'A same-count renamed payload was accepted.'
}
Invoke-OverlayCase 'manifest inventory projection is detached from mutable manifest entries' {
    $projections = @($installerAst.FindAll({ param($node)
        $node -is [Management.Automation.Language.AssignmentStatementAst] -and
            $node.Left -is [Management.Automation.Language.VariableExpressionAst] -and
            $node.Left.VariablePath.UserPath -ceq 'oldEntries'
    }, $false))
    Assert-OverlayTest ($projections.Count -eq 1) 'Expected the exact detached old inventory projection.'
    $projection = $projections[0].Extent.Text
    Assert-OverlayTest ($projection -match '\[pscustomobject\]') 'The old inventory projection must create detached entry objects.'
    $marker = [pscustomobject]@{ Files = @(New-SyntheticOverlayEntry 'QqAiAssistant.App.dll' 123 ('A' * 64)) }
    . ([scriptblock]::Create($projection))
    $marker.Files[0].Length = 999
    $marker.Files[0].Sha256 = 'B' * 64
    Assert-OverlayTest ([long]$oldEntries[0].Length -eq 123) 'Mutating the manifest changed the rollback inventory length.'
    Assert-OverlayTest ([string]$oldEntries[0].Sha256 -ceq ('A' * 64)) 'Mutating the manifest changed the rollback inventory hash.'
    Assert-OverlayTest (-not [object]::ReferenceEquals($marker.Files[0], $oldEntries[0])) 'Rollback entries still alias mutable manifest entries.'
}

# Every callback below changes only this in-memory log or throws a synthetic
# exception. No callback reads/writes a file, queries a process, or runs an updater.
Invoke-OverlayCase 'successful transaction replaces then commits then verifies' {
    $events = [Collections.Generic.List[string]]::new()
    Invoke-OverlayCommit -Changes @('App.dll', 'App.pdb') -ReplaceFile { param($path) $events.Add("replace:$path") } -RestoreFile {
        param($path) $events.Add("restore:$path")
    } -CommitManifest { $events.Add('commit') } -RestoreManifest { $events.Add('restore-manifest') } -VerifyInstalled {
        $events.Add('verify-installed')
    } -VerifyRestored { $events.Add('verify-restored') }
    Assert-OverlaySequence $events @('replace:App.dll', 'replace:App.pdb', 'commit', 'verify-installed') 'Successful transaction order changed.'
}
Invoke-OverlayCase 'first replacement failure restores its attempted path but not untouched files or manifest' {
    $events = [Collections.Generic.List[string]]::new()
    $failure = Assert-OverlayThrows {
        Invoke-OverlayCommit -Changes @('App.dll', 'App.pdb') -ReplaceFile { param($path) $events.Add("replace:$path"); throw 'first-replace-failure' } -RestoreFile {
            param($path) $events.Add("restore:$path")
        } -CommitManifest { $events.Add('commit') } -RestoreManifest { $events.Add('restore-manifest') } -VerifyInstalled {
            $events.Add('verify-installed')
        } -VerifyRestored { $events.Add('verify-restored') }
    } 'A first replacement failure was swallowed.'
    Assert-OverlaySequence $events @('replace:App.dll', 'restore:App.dll', 'verify-restored') 'The attempted path was not restored or untouched paths were restored.'
    Assert-OverlayTest ($failure.Contains('first-replace-failure')) 'The original replacement error was lost.'
}
Invoke-OverlayCase 'later replacement failure reverses every attempted replacement' {
    $events = [Collections.Generic.List[string]]::new()
    $null = Assert-OverlayThrows {
        Invoke-OverlayCommit -Changes @('App.dll', 'App.pdb') -ReplaceFile {
            param($path) $events.Add("replace:$path"); if ($path -ceq 'App.pdb') { throw 'second-replace-failure' }
        } -RestoreFile { param($path) $events.Add("restore:$path") } -CommitManifest { $events.Add('commit') } -RestoreManifest {
            $events.Add('restore-manifest')
        } -VerifyInstalled { $events.Add('verify-installed') } -VerifyRestored { $events.Add('verify-restored') }
    } 'A later replacement failure was swallowed.'
    Assert-OverlaySequence $events @('replace:App.dll', 'replace:App.pdb', 'restore:App.pdb', 'restore:App.dll', 'verify-restored') 'Replacement failure restored the wrong set or order.'
}
Invoke-OverlayCase 'replacement that mutates then throws is restored as an attempted path' {
    $state = @{ 'App.dll' = 'old-dll'; 'App.pdb' = 'old-pdb' }
    $events = [Collections.Generic.List[string]]::new()
    $null = Assert-OverlayThrows {
        Invoke-OverlayCommit -Changes @('App.dll', 'App.pdb') -ReplaceFile {
            param($path)
            $state[$path] = 'new'
            $events.Add("replace:$path")
            if ($path -ceq 'App.pdb') { throw 'failure-after-replacement' }
        } -RestoreFile {
            param($path)
            $state[$path] = if ($path -ceq 'App.dll') { 'old-dll' } else { 'old-pdb' }
            $events.Add("restore:$path")
        } -CommitManifest { throw 'Manifest must not be reached.' } -RestoreManifest {
            throw 'Untouched manifest must not be restored.'
        } -VerifyInstalled { throw 'Installed readback must not be reached.' } -VerifyRestored {
            Assert-OverlayTest ($state['App.dll'] -ceq 'old-dll' -and $state['App.pdb'] -ceq 'old-pdb') 'A replacement that threw after mutation survived rollback.'
            $events.Add('verify-restored')
        }
    } 'Post-replacement failure was swallowed.'
    Assert-OverlaySequence $events @('replace:App.dll', 'replace:App.pdb', 'restore:App.pdb', 'restore:App.dll', 'verify-restored') 'Post-replacement failure did not reverse every attempted path.'
}
Invoke-OverlayCase 'manifest commit failure reverses every file and attempted manifest' {
    $events = [Collections.Generic.List[string]]::new()
    $failure = Assert-OverlayThrows {
        Invoke-OverlayCommit -Changes @('App.dll', 'App.pdb') -ReplaceFile { param($path) $events.Add("replace:$path") } -RestoreFile {
            param($path) $events.Add("restore:$path")
        } -CommitManifest { $events.Add('commit'); throw 'manifest-commit-failure' } -RestoreManifest {
            $events.Add('restore-manifest')
        } -VerifyInstalled { $events.Add('verify-installed') } -VerifyRestored { $events.Add('verify-restored') }
    } 'Manifest commit failure was swallowed.'
    Assert-OverlaySequence $events @('replace:App.dll', 'replace:App.pdb', 'commit', 'restore:App.pdb', 'restore:App.dll', 'restore-manifest', 'verify-restored') 'Manifest failure did not completely reverse the transaction.'
    Assert-OverlayTest ($failure.Contains('manifest-commit-failure')) 'The manifest commit failure was lost.'
}
Invoke-OverlayCase 'installed readback failure rolls back files manifest and verifies restored state' {
    $events = [Collections.Generic.List[string]]::new()
    $failure = Assert-OverlayThrows {
        Invoke-OverlayCommit -Changes @('App.dll', 'App.pdb') -ReplaceFile { param($path) $events.Add("replace:$path") } -RestoreFile {
            param($path) $events.Add("restore:$path")
        } -CommitManifest { $events.Add('commit') } -RestoreManifest { $events.Add('restore-manifest') } -VerifyInstalled {
            $events.Add('verify-installed'); throw 'installed-readback-failure'
        } -VerifyRestored { $events.Add('verify-restored') }
    } 'Installed verification failure was swallowed.'
    Assert-OverlaySequence $events @('replace:App.dll', 'replace:App.pdb', 'commit', 'verify-installed', 'restore:App.pdb', 'restore:App.dll', 'restore-manifest', 'verify-restored') 'Installed verification failure did not restore and verify the old payload.'
    Assert-OverlayTest ($failure.Contains('installed-readback-failure')) 'The installed verification error was lost.'
}
Invoke-OverlayCase 'rollback errors aggregate without skipping later restoration or readback' {
    $events = [Collections.Generic.List[string]]::new()
    $failure = Assert-OverlayThrows {
        Invoke-OverlayCommit -Changes @('App.dll', 'App.pdb') -ReplaceFile { param($path) $events.Add("replace:$path") } -RestoreFile {
            param($path) $events.Add("restore:$path"); throw "restore-failure-$path"
        } -CommitManifest { $events.Add('commit') } -RestoreManifest {
            $events.Add('restore-manifest'); throw 'manifest-restore-failure'
        } -VerifyInstalled { $events.Add('verify-installed'); throw 'original-readback-failure' } -VerifyRestored {
            $events.Add('verify-restored'); throw 'restored-readback-failure'
        }
    } 'Rollback failures were swallowed.'
    Assert-OverlaySequence $events @('replace:App.dll', 'replace:App.pdb', 'commit', 'verify-installed', 'restore:App.pdb', 'restore:App.dll', 'restore-manifest', 'verify-restored') 'A failed rollback step skipped a later recovery attempt.'
    foreach ($fragment in @('original-readback-failure', 'restore-failure-App.pdb', 'restore-failure-App.dll', 'manifest-restore-failure', 'restored-readback-failure')) {
        Assert-OverlayTest ($failure.Contains($fragment)) 'Recovery diagnostics omitted an original or rollback failure.'
    }
    Assert-OverlayTest ($failure.Contains('Recovery requires attention')) 'An incomplete rollback was reported as verified recovery.'
}

[pscustomobject]@{
    Passed = $true
    Cases = $script:cases
    Assertions = $script:assertions
    SyntheticOnly = $true
    InstallerExecuted = $false
    LivePayloadRead = $false
    ProcessOrCimOrKillCalled = $false
} | ConvertTo-Json -Compress
