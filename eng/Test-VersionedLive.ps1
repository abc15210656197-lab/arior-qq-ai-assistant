[CmdletBinding()]
param()

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

# Only named pure functions are extracted from parsed source. The installer is
# never invoked, dot-sourced, or imported, and synthetic callbacks touch memory only.
$installerPath = Join-Path $PSScriptRoot 'Install-VersionedLive.ps1'
$tokens = $null
$parseErrors = $null
$installerAst = [Management.Automation.Language.Parser]::ParseFile($installerPath, [ref]$tokens, [ref]$parseErrors)
if (@($parseErrors).Count) { throw 'The versioned installer failed to parse.' }
$pureNames = @('New-VersionedReleaseName', 'Assert-VersionedReleaseDirectory', 'New-VersionedPayloadMap',
    'Assert-VersionedManifestIdentity', 'Assert-VersionedNewBuildPayload', 'Assert-VersionedActiveClientIdentity',
    'Assert-VersionedActiveClientPolicy', 'Assert-VersionedShortcutState', 'Invoke-VersionedShortcutCommit')
$functions = foreach ($name in $pureNames) {
    $nodes = @($installerAst.FindAll({ param($node)
        $node -is [Management.Automation.Language.FunctionDefinitionAst] -and $node.Name -ceq $name
    }, $false))
    if ($nodes.Count -ne 1) { throw "Expected one pure versioned install function: $name" }
    $nodes[0]
}
$pureText = ($functions | ForEach-Object { $_.Extent.Text }) -join "`n"
$pureAst = [Management.Automation.Language.Parser]::ParseInput($pureText, [ref]$tokens, [ref]$parseErrors)
if (@($parseErrors).Count) { throw 'The extracted pure functions failed to parse.' }
$externalBoundary = @($pureAst.FindAll({ param($node)
    ($node -is [Management.Automation.Language.CommandAst] -and $null -ne $node.GetCommandName() -and
        $node.GetCommandName() -cnotin @('Assert-VersionedReleaseDirectory', 'New-VersionedPayloadMap', 'Assert-VersionedActiveClientIdentity')) -or
    ($node -is [Management.Automation.Language.TypeExpressionAst] -and
        $node.TypeName.FullName -match '(?i)(Process|Management|Registry|Native|IO\.(File|Directory|Drive)|Reflection|Assembly|Environment)')
}, $true))
if ($externalBoundary.Count) { throw 'An external boundary entered the synthetic-only pure functions.' }
. ([scriptblock]::Create($pureText))
$script:caseCount = 0
$script:assertCount = 0

function Assert-SyntheticVersioned {
    param([bool]$Condition, [string]$Message)
    if (-not $Condition) { throw $Message }
    $script:assertCount++
}
function Assert-SyntheticVersionedThrows {
    param([scriptblock]$Action, [string]$Message)
    $caught = $null
    try { & $Action | Out-Null } catch { $caught = $_.Exception.Message }
    Assert-SyntheticVersioned ($null -ne $caught) $Message
    return $caught
}
function Invoke-SyntheticVersionedCase {
    param([string]$Name, [scriptblock]$Action)
    try { & $Action } catch { throw "Synthetic case '$Name' failed: $($_.Exception.Message)" }
    $script:caseCount++
}
function New-SyntheticVersionedEntry {
    param([string]$Path, [object]$Length = 100, [string]$Hash = ('A' * 64))
    [pscustomobject]@{ Path = $Path; Length = $Length; Sha256 = $Hash }
}
function New-SyntheticVersionedManifest {
    param([string]$Directory = 'D:\QQ-AI-Assistant\App\current')
    [pscustomobject]@{
        Schema = 'qq-ai-live/v1'; Configuration = 'Release'; LaunchArguments = '--live'; FixturesIncluded = $false
        LivePath = $Directory
        BuildPath = 'D:\QQ-AI-Assistant\Build\bin\QqAiAssistant.App\Release\net10.0-windows10.0.19041.0'
        VolumeUniqueId = 'synthetic-volume-only'
        Files = @(
            New-SyntheticVersionedEntry 'QqAiAssistant.App.exe'
            New-SyntheticVersionedEntry 'QqAiAssistant.App.dll'
            New-SyntheticVersionedEntry 'QqAiAssistant.App.deps.json'
            New-SyntheticVersionedEntry 'QqAiAssistant.App.runtimeconfig.json'
            New-SyntheticVersionedEntry 'Assets\Brand\nju-app.ico'
        )
    }
}
function New-SyntheticVersionedShortcut {
    param([string]$Directory = 'D:\QQ-AI-Assistant\App\current')
    [pscustomobject]@{
        TargetPath = "$Directory\QqAiAssistant.App.exe"; Arguments = '--live'; WorkingDirectory = $Directory
        IconLocation = "$Directory\Assets\Brand\nju-app.ico,0"; WindowStyle = 1
    }
}
function New-SyntheticVersionedEngineManifest {
    [pscustomobject]@{ version = '1.19.4-qqai.3'; fileName = 'qqai-opencode.exe'; bytes = 160555520
        sha256 = '025FC4738DF3A40AF62E344247E375F595B9F9814D51AC8850F3F5F99DA057FE' }
}
function New-SyntheticVersionedNewBuild {
    @((New-SyntheticVersionedManifest).Files) + @(
        New-SyntheticVersionedEntry 'ThirdParty\Harness\qqai-opencode.exe' 160555520 '025FC4738DF3A40AF62E344247E375F595B9F9814D51AC8850F3F5F99DA057FE'
        New-SyntheticVersionedEntry 'ThirdParty\Harness\engine-manifest.json' 512
    )
}
function New-SyntheticVersionedClient {
    param([string]$Directory, [int]$ClientId = 12345)
    [pscustomobject]@{ ProcessId = $ClientId; ExecutablePath = "$Directory\QqAiAssistant.App.exe"; StartUtcTicks = 639287424000000000L }
}
$release = 'D:\QQ-AI-Assistant\App\release-20261018-010203-0123456789abcdef0123456789abcdef'

Invoke-SyntheticVersionedCase 'UTC naming is stable and generated under App not current' {
    $name = New-VersionedReleaseName -Timestamp ([DateTimeOffset]::Parse('2026-10-18T09:02:03+08:00')) -Id ([Guid]'01234567-89ab-cdef-0123-456789abcdef')
    Assert-SyntheticVersioned ($name -ceq 'release-20261018-010203-0123456789abcdef0123456789abcdef') 'Release naming did not use UTC and a full GUID.'
    Assert-VersionedReleaseDirectory $release
    $null = Assert-SyntheticVersionedThrows { New-VersionedReleaseName ([DateTimeOffset]::UtcNow) ([Guid]::Empty) } 'An empty release GUID was accepted.'
}
Invoke-SyntheticVersionedCase 'current requires explicit allow switch' {
    $null = Assert-SyntheticVersionedThrows { Assert-VersionedReleaseDirectory 'D:\QQ-AI-Assistant\App\current' } 'current was accepted as a new release directory.'
    Assert-VersionedReleaseDirectory 'D:\QQ-AI-Assistant\App\current' -AllowCurrent
}
Invoke-SyntheticVersionedCase 'Windows path casing from process discovery still proves the same exact release' {
    foreach ($observed in @($release.ToLowerInvariant(), $release.ToUpperInvariant(),
        $release.Replace('QQ-AI-Assistant\App', 'qq-AI-assistant\aPP'))) {
        Assert-VersionedReleaseDirectory $observed
        Assert-VersionedManifestIdentity (New-SyntheticVersionedManifest $release) $observed
        $client = New-SyntheticVersionedClient $observed
        $client.ExecutablePath = $client.ExecutablePath.ToLowerInvariant()
        $verified = [Collections.Generic.List[string]]::new()
        Assert-VersionedActiveClientPolicy -Clients @($client) -NextLaunch -VerifyRelease {
            param($directory)
            Assert-VersionedManifestIdentity (New-SyntheticVersionedManifest $release) $directory
            $verified.Add($directory)
        }
        Assert-SyntheticVersioned ($verified.Count -eq 1) 'A case-only running release was not verified exactly once.'
        Assert-VersionedShortcutState (New-SyntheticVersionedShortcut $release) $observed
    }
    $current = 'd:\qq-ai-assistant\app\CURRENT'
    Assert-VersionedReleaseDirectory $current -AllowCurrent
    Assert-VersionedManifestIdentity (New-SyntheticVersionedManifest) $current
    $marker = New-SyntheticVersionedManifest $release
    $marker.LivePath = $marker.LivePath.ToLowerInvariant()
    $marker.BuildPath = $marker.BuildPath.ToUpperInvariant()
    Assert-VersionedManifestIdentity $marker $release
}
foreach ($badDirectory in @('C:\QQ-AI-Assistant\App\release-20261018-010203-0123456789abcdef0123456789abcdef',
    'D:\QQ-AI-Assistant\App\release-20261018-010203-0123456789abcdef0123456789abcdef\child',
    'D:\QQ-AI-Assistant\App\..\App\release-20261018-010203-0123456789abcdef0123456789abcdef',
    'D:\QQ-AI-Assistant\App\release-20261318-010203-0123456789abcdef0123456789abcdef',
    'D:\QQ-AI-Assistant\App\release-20260230-010203-0123456789abcdef0123456789abcdef',
    'D:\QQ-AI-Assistant\App\release-20261018-250203-0123456789abcdef0123456789abcdef',
    'D:\QQ-AI-Assistant\App\release-20261018-010203-deadbeef',
    'D:\QQ-AI-Assistant\App\release-20261018-010203-0123456789abcdef0123456789abcdef ',
    'D:\QQ-AI-Assistant\App\preview',
    ($release + "`n"), ($release + "`r`n"), ($release + '.'), ($release + '\'), ($release + ':stream'),
    ($release + '-suffix'), ($release + '\..'), ($release + '\..\current'),
    'D:\qq-ai-assistant\app\current\..\current', 'D:\qq-ai-assistant\app\CURRENT.',
    'D:\qq-ai-assistant\app\CON', 'D:\qq-ai-assistant\app\release-20261018-010203-CON',
    '\\?\D:\QQ-AI-Assistant\App\release-20261018-010203-0123456789abcdef0123456789abcdef',
    'D:/QQ-AI-Assistant/App/release-20261018-010203-0123456789abcdef0123456789abcdef',
    'D:\QQ-AI-Assistant\App-extra\release-20261018-010203-0123456789abcdef0123456789abcdef')) {
    Invoke-SyntheticVersionedCase 'reject malformed managed release path' {
        $null = Assert-SyntheticVersionedThrows { Assert-VersionedReleaseDirectory $badDirectory -AllowCurrent } 'An unsafe release path was accepted.'
    }
}
Invoke-SyntheticVersionedCase 'full payload permits newly added assemblies' {
    $entries = @((New-SyntheticVersionedEntry 'QqAiAssistant.App.dll'),
        (New-SyntheticVersionedEntry 'QqAiAssistant.NewAi.dll'),
        (New-SyntheticVersionedEntry 'runtimes\win-x64\native\library.dll'))
    $map = New-VersionedPayloadMap $entries
    Assert-SyntheticVersioned ($map.Count -eq 3 -and $map.ContainsKey('QQAIASSISTANT.NEWAI.DLL')) 'Versioned payload incorrectly used app-only update restrictions.'
}
foreach ($badPath in @('', ' ', '.', '..', '\rooted.dll', 'C:\bad.dll', '\\server\share\file.dll',
    'folder/forward.dll', 'folder\..\bad.dll', 'folder\.\bad.dll', 'folder\\bad.dll',
    'folder\trailing.', 'folder\trailing ', 'bad?.dll', 'bad*.dll', 'file.dll:stream',
    'Fixtures\sample.ndjson', 'nested\fixtures\sample.ndjson', 'NUL.dll', 'dir\COM1',
    ('bad' + [char]0 + '.dll'))) {
    Invoke-SyntheticVersionedCase 'reject unsafe manifest path' {
        $null = Assert-SyntheticVersionedThrows { New-VersionedPayloadMap @((New-SyntheticVersionedEntry $badPath)) } 'An unsafe payload path was accepted.'
    }
}
Invoke-SyntheticVersionedCase 'reject duplicate case-insensitive metadata missing and invalid payloads' {
    $null = Assert-SyntheticVersionedThrows { New-VersionedPayloadMap @((New-SyntheticVersionedEntry 'a.dll'), (New-SyntheticVersionedEntry 'A.DLL')) } 'Duplicate payload paths were accepted.'
    $null = Assert-SyntheticVersionedThrows { New-VersionedPayloadMap @() } 'An empty manifest was accepted.'
    foreach ($length in @(-1, 'wrong', '9223372036854775808')) {
        $null = Assert-SyntheticVersionedThrows { New-VersionedPayloadMap @((New-SyntheticVersionedEntry 'a.dll' $length)) } 'An invalid length was accepted.'
    }
    foreach ($hash in @('', ('A' * 63), ('A' * 65), ('G' * 64))) {
        $null = Assert-SyntheticVersionedThrows { New-VersionedPayloadMap @((New-SyntheticVersionedEntry 'a.dll' 100 $hash)) } 'An invalid SHA was accepted.'
    }
    $null = Assert-SyntheticVersionedThrows { New-VersionedPayloadMap @([pscustomobject]@{Path = 'a.dll'; Sha256 = 'A' * 64}) } 'Missing payload metadata was accepted.'
}
Invoke-SyntheticVersionedCase 'only exact current or release project manifests prove ownership' {
    Assert-VersionedManifestIdentity (New-SyntheticVersionedManifest) 'D:\QQ-AI-Assistant\App\current'
    Assert-VersionedManifestIdentity (New-SyntheticVersionedManifest $release) $release
    foreach ($field in @('Schema', 'Configuration', 'LaunchArguments', 'FixturesIncluded', 'LivePath', 'BuildPath', 'VolumeUniqueId')) {
        $marker = New-SyntheticVersionedManifest
        $marker.$field = if ($field -ceq 'FixturesIncluded') { 'false' }
            elseif ($field -ceq 'VolumeUniqueId') { '' } else { 'invalid' }
        $null = Assert-SyntheticVersionedThrows { Assert-VersionedManifestIdentity $marker 'D:\QQ-AI-Assistant\App\current' } 'A foreign or malformed manifest proved ownership.'
    }
    $marker = New-SyntheticVersionedManifest
    $marker.Files = @($marker.Files | Where-Object Path -ne 'QqAiAssistant.App.exe')
    $null = Assert-SyntheticVersionedThrows { Assert-VersionedManifestIdentity $marker 'D:\QQ-AI-Assistant\App\current' } 'An incomplete payload proved ownership.'
}
Invoke-SyntheticVersionedCase 'only new build requires pinned full engine while old release ownership remains valid' {
    Assert-VersionedNewBuildPayload -Entries (New-SyntheticVersionedNewBuild) -EngineManifest (New-SyntheticVersionedEngineManifest)
    Assert-VersionedManifestIdentity (New-SyntheticVersionedManifest $release) $release
    $old = New-SyntheticVersionedManifest $release
    Assert-SyntheticVersioned (@($old.Files | Where-Object Path -like 'ThirdParty\Harness\*').Count -eq 0) 'The old-release fixture unexpectedly includes the new engine.'
    foreach ($required in @('QqAiAssistant.App.exe', 'QqAiAssistant.App.dll', 'QqAiAssistant.App.deps.json',
        'QqAiAssistant.App.runtimeconfig.json', 'Assets\Brand\nju-app.ico', 'ThirdParty\Harness\qqai-opencode.exe', 'ThirdParty\Harness\engine-manifest.json')) {
        $entries = @(New-SyntheticVersionedNewBuild | Where-Object Path -cne $required)
        $null = Assert-SyntheticVersionedThrows {
            Assert-VersionedNewBuildPayload -Entries $entries -EngineManifest (New-SyntheticVersionedEngineManifest)
        } 'A new Release missing a required payload file was accepted.'
    }
}
Invoke-SyntheticVersionedCase 'new engine metadata and inventory must match the pinned executable' {
    foreach ($field in @('version', 'sha256', 'fileName', 'bytes')) {
        $manifest = New-SyntheticVersionedEngineManifest
        $manifest.$field = if ($field -ceq 'bytes') { 1L } else { 'wrong' }
        $null = Assert-SyntheticVersionedThrows {
            Assert-VersionedNewBuildPayload -Entries (New-SyntheticVersionedNewBuild) -EngineManifest $manifest
        } 'Invalid engine manifest metadata was accepted.'
        $manifest = New-SyntheticVersionedEngineManifest
        $manifest.PSObject.Properties.Remove($field)
        $null = Assert-SyntheticVersionedThrows {
            Assert-VersionedNewBuildPayload -Entries (New-SyntheticVersionedNewBuild) -EngineManifest $manifest
        } 'Missing engine manifest metadata was accepted.'
    }
    foreach ($field in @('Length', 'Sha256')) {
        $entries = @(New-SyntheticVersionedNewBuild)
        $engine = $entries | Where-Object Path -ceq 'ThirdParty\Harness\qqai-opencode.exe'
        $engine.$field = if ($field -ceq 'Length') { 1L } else { 'B' * 64 }
        $null = Assert-SyntheticVersionedThrows {
            Assert-VersionedNewBuildPayload -Entries $entries -EngineManifest (New-SyntheticVersionedEngineManifest)
        } 'An engine inventory mismatch was accepted.'
    }
}
Invoke-SyntheticVersionedCase 'normal install still refuses a running owned client and does not inspect its release' {
    $events = [Collections.Generic.List[string]]::new()
    Assert-VersionedActiveClientPolicy -Clients @() -VerifyRelease { $events.Add('verify') }
    $null = Assert-SyntheticVersionedThrows {
        Assert-VersionedActiveClientPolicy -Clients @((New-SyntheticVersionedClient $release)) -VerifyRelease { $events.Add('verify') }
    } 'Normal installation accepted an active assistant.'
    Assert-SyntheticVersioned ($events.Count -eq 0) 'Normal client refusal called the release verifier.'
}
Invoke-SyntheticVersionedCase 'explicit next launch accepts only releases that pass the complete ownership verifier' {
    $verified = [Collections.Generic.List[string]]::new()
    Assert-VersionedActiveClientPolicy -Clients @((New-SyntheticVersionedClient $release)) -NextLaunch -VerifyRelease {
        param($directory)
        $verified.Add($directory)
        Assert-VersionedManifestIdentity (New-SyntheticVersionedManifest $directory) $directory
    }
    Assert-SyntheticVersioned ($verified.Count -eq 1 -and $verified[0] -ceq $release) 'Next-launch mode did not verify the active release.'
    foreach ($cause in @('manifest-corruption', 'inventory-mismatch', 'ACL-failure', 'volume-mismatch')) {
        $failure = Assert-SyntheticVersionedThrows {
            Assert-VersionedActiveClientPolicy -Clients @((New-SyntheticVersionedClient $release)) -NextLaunch -VerifyRelease { throw $cause }
        } 'Next-launch mode accepted a failed active release verification.'
        Assert-SyntheticVersioned ($failure.Contains($cause)) 'Next-launch mode swallowed an ownership verification failure.'
    }
}
foreach ($directory in @('D:\QQ-AI-Assistant\App\current', 'D:\QQ-AI-Assistant\App\preview',
    'D:\QQ-AI-Assistant\Build\bin\QqAiAssistant.App\Release\net10.0-windows10.0.19041.0',
    ($release + '\child'), ($release + '\..\other'))) {
    Invoke-SyntheticVersionedCase 'next launch rejects unowned mutable or nested running-client locations' {
        $events = [Collections.Generic.List[string]]::new()
        $null = Assert-SyntheticVersionedThrows {
            Assert-VersionedActiveClientPolicy -Clients @((New-SyntheticVersionedClient $directory)) -NextLaunch -VerifyRelease { $events.Add('verify') }
        } 'An unknown running client path was accepted.'
        Assert-SyntheticVersioned ($events.Count -eq 0) 'An unknown process reached the trusted-release verifier.'
    }
}
Invoke-SyntheticVersionedCase 'all active clients must pass and malformed duplicate or wrong-image identities fail' {
    $second = $release.Replace('0123456789abcdef0123456789abcdef', 'fedcba9876543210fedcba9876543210')
    $verified = [Collections.Generic.List[string]]::new()
    Assert-VersionedActiveClientPolicy -Clients @((New-SyntheticVersionedClient $release 1), (New-SyntheticVersionedClient $second 2)) -NextLaunch -VerifyRelease {
        param($directory)
        $verified.Add($directory)
    }
    Assert-SyntheticVersioned (($verified -join '|') -ceq "$release|$second") 'Not every running client was verified.'
    foreach ($field in @('ProcessId', 'ExecutablePath', 'StartUtcTicks')) {
        $client = New-SyntheticVersionedClient $release
        $client.$field = if ($field -ceq 'ExecutablePath') { "$release\other.exe" } else { 0 }
        $null = Assert-SyntheticVersionedThrows {
            Assert-VersionedActiveClientPolicy -Clients @($client) -NextLaunch -VerifyRelease { }
        } 'An invalid running process identity was accepted.'
        $client = New-SyntheticVersionedClient $release
        $client.PSObject.Properties.Remove($field)
        $null = Assert-SyntheticVersionedThrows {
            Assert-VersionedActiveClientPolicy -Clients @($client) -NextLaunch -VerifyRelease { }
        } 'An incomplete running process identity was accepted.'
    }
    $null = Assert-SyntheticVersionedThrows {
        Assert-VersionedActiveClientPolicy -Clients @((New-SyntheticVersionedClient $release 1), (New-SyntheticVersionedClient $release 1)) -NextLaunch -VerifyRelease { }
    } 'Duplicate running process identities were accepted.'
}
Invoke-SyntheticVersionedCase 'same name alone never proves shortcut ownership' {
    Assert-VersionedShortcutState (New-SyntheticVersionedShortcut) 'D:\QQ-AI-Assistant\App\current'
    Assert-VersionedShortcutState (New-SyntheticVersionedShortcut $release) $release
    foreach ($field in @('TargetPath', 'Arguments', 'WorkingDirectory', 'IconLocation', 'WindowStyle')) {
        $state = New-SyntheticVersionedShortcut
        $state.$field = if ($field -ceq 'WindowStyle') { 3 } else { 'foreign' }
        $null = Assert-SyntheticVersionedThrows { Assert-VersionedShortcutState $state 'D:\QQ-AI-Assistant\App\current' } 'A same-name foreign shortcut was accepted.'
    }
}
Invoke-SyntheticVersionedCase 'success preflights writes and reads back with no rollback' {
    $events = [Collections.Generic.List[string]]::new()
    Invoke-VersionedShortcutCommit -Preflight { $events.Add('preflight') } -WriteShortcut { $events.Add('write') } -VerifyInstalled {
        $events.Add('verify-new')
    } -RestoreShortcut { $events.Add('restore') } -VerifyRestored { $events.Add('verify-old') }
    Assert-SyntheticVersioned (($events -join '|') -ceq 'preflight|write|verify-new') 'Successful shortcut commit order changed.'
}
Invoke-SyntheticVersionedCase 'preflight failure changes nothing and does not restore untouched file' {
    $events = [Collections.Generic.List[string]]::new()
    $null = Assert-SyntheticVersionedThrows {
        Invoke-VersionedShortcutCommit -Preflight { $events.Add('preflight'); throw 'preflight-failure' } -WriteShortcut {
            $events.Add('write')
        } -VerifyInstalled { $events.Add('verify-new') } -RestoreShortcut { $events.Add('restore') } -VerifyRestored { $events.Add('verify-old') }
    } 'Preflight failure was swallowed.'
    Assert-SyntheticVersioned (($events -join '|') -ceq 'preflight') 'Preflight failure touched the shortcut.'
}
foreach ($stage in @('write', 'verify-new')) {
    Invoke-SyntheticVersionedCase 'failed write or installed readback restores previous state then verifies' {
        $events = [Collections.Generic.List[string]]::new()
        $state = @{shortcut = 'old'}
        $failure = Assert-SyntheticVersionedThrows {
            Invoke-VersionedShortcutCommit -Preflight { $events.Add('preflight') } -WriteShortcut {
                $state.shortcut = 'new'; $events.Add('write'); if ($stage -ceq 'write') { throw 'write-failed-after-mutation' }
            } -VerifyInstalled { $events.Add('verify-new'); throw 'new-readback-failed' } -RestoreShortcut {
                $state.shortcut = 'old'; $events.Add('restore')
            } -VerifyRestored { $events.Add('verify-old'); Assert-SyntheticVersioned ($state.shortcut -ceq 'old') 'Previous shortcut was not restored.' }
        } 'A shortcut failure was swallowed.'
        $expected = if ($stage -ceq 'write') { 'preflight|write|restore|verify-old' } else { 'preflight|write|verify-new|restore|verify-old' }
        Assert-SyntheticVersioned (($events -join '|') -ceq $expected) 'Failed commit did not perform ordered rollback and readback.'
        Assert-SyntheticVersioned ($failure.Contains('verified restored')) 'Verified rollback did not report its state.'
    }
}
Invoke-SyntheticVersionedCase 'recovery errors aggregate without skipping readback or original cause' {
    $events = [Collections.Generic.List[string]]::new()
    $failure = Assert-SyntheticVersionedThrows {
        Invoke-VersionedShortcutCommit -Preflight { } -WriteShortcut { throw 'original-write-error' } -VerifyInstalled { } -RestoreShortcut {
            $events.Add('restore'); throw 'restore-error'
        } -VerifyRestored { $events.Add('verify-old'); throw 'old-readback-error' }
    } 'Rollback failure was swallowed.'
    Assert-SyntheticVersioned (($events -join '|') -ceq 'restore|verify-old') 'A rollback error skipped readback.'
    foreach ($fragment in @('original-write-error', 'restore-error', 'old-readback-error', 'Recovery requires attention')) {
        Assert-SyntheticVersioned ($failure.Contains($fragment)) 'Recovery result omitted original or rollback failure.'
    }
}
Invoke-SyntheticVersionedCase 'installer preserves processes current and MCP configuration' {
    $text = $installerAst.Extent.Text
    Assert-SyntheticVersioned ($text -notmatch '(?im)^\s*(Stop-Process|taskkill|Start-Process|Remove-Item|Invoke-Expression)\b') 'The installer contains a forbidden operational action.'
    Assert-SyntheticVersioned ($text -notmatch 'Win32_Process|config\.toml|--pipe') 'The installer changed the MCP configuration or queried QQ processes.'
    Assert-SyntheticVersioned ($text -match "AppRelativeDotNet = '../../Toolchain/dotnet'") 'The private same-depth D runtime search was lost.'
    Assert-SyntheticVersioned ($text -match 'Assert-VersionedClientStopped') 'The normal client-closure precondition is missing.'
    Assert-SyntheticVersioned ($text -notmatch '\.Kill\s*\(|TerminateProcess|CreateProcess|\.Start\s*\(') 'The installer acquired a process mutation path.'
    Assert-SyntheticVersioned (@($installerAst.ParamBlock.Parameters | Where-Object { $_.Name.VariablePath.UserPath -ceq 'NextLaunch' }).Count -eq 1) 'Explicit next-launch mode is missing.'
    $readbacks = @($installerAst.FindAll({ param($node)
        $node -is [Management.Automation.Language.CommandAst] -and $node.GetCommandName() -ceq 'Assert-VersionedClientState'
    }, $true))
    Assert-SyntheticVersioned ($readbacks.Count -eq 3) 'Initial preflight, commit preflight and installed readback must all verify the client state.'
    $owned = @($installerAst.FindAll({ param($node)
        $node -is [Management.Automation.Language.FunctionDefinitionAst] -and $node.Name -ceq 'Assert-VersionedOwnedDirectory'
    }, $false))[0].Extent.Text
    foreach ($check in @('Assert-VersionedManagedPath', 'Assert-VersionedManifestIdentity', 'Assert-DDriveVolumeIdentityCurrent', 'Assert-VersionedInventory')) {
        Assert-SyntheticVersioned ($owned.Contains($check)) 'Active release verification lost a manifest, volume, ACL or inventory check.'
    }
}

[pscustomobject]@{
    Passed = $true; Cases = $script:caseCount; Assertions = $script:assertCount; SyntheticOnly = $true
    InstallerExecuted = $false; DesktopReadOrWritten = $false; LivePayloadRead = $false
    ProcessOrCimOrKillCalled = $false; ApplicationLaunched = $false; ArchiveRead = $false
} | ConvertTo-Json -Compress
