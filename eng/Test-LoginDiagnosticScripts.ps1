[CmdletBinding()]
param()

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$tokens = $null
$parseErrors = $null
$recordPath = Join-Path $PSScriptRoot 'Record-LoginPathTrace.ps1'
$recordAst = [Management.Automation.Language.Parser]::ParseFile($recordPath, [ref]$tokens, [ref]$parseErrors)
if ($parseErrors.Count) { throw 'Diagnostic recorder parse failed.' }
$launcherPath = Join-Path $PSScriptRoot 'Start-NapCatLoginTest.ps1'
$null = [Management.Automation.Language.Parser]::ParseFile($launcherPath, [ref]$tokens, [ref]$parseErrors)
if ($parseErrors.Count) { throw 'Diagnostic launcher parse failed.' }
$functions = @($recordAst.FindAll({ param($node)
    $node -is [Management.Automation.Language.FunctionDefinitionAst] -and $node.Name -ceq 'Write-NewMetadata'
}, $false))
if ($functions.Count -ne 1) { throw 'Expected the exact metadata publisher.' }
# Load this pure filesystem helper only. Never execute recorder/launcher top-level
# code, WPR, UAC, QQ, panel authentication, or real data paths during regression tests.
. ([scriptblock]::Create($functions[0].Extent.Text))
$testRoot = 'D:\QQ-AI-Assistant\Temp\diagnostic-script-tests'
$sessionPath = Join-Path $testRoot ([Guid]::NewGuid().ToString('N'))
# The production module uses modern Path APIs; keep this synthetic harness
# compatible with Windows PowerShell/.NET Framework too. Check existing
# ancestors before creating even the fixed GUID-only test directory.
for ($ancestor = [IO.DirectoryInfo]::new($sessionPath); $null -ne $ancestor; $ancestor = $ancestor.Parent) {
    if ($ancestor.Exists -and ($ancestor.Attributes -band [IO.FileAttributes]::ReparsePoint)) { throw 'Linked synthetic-test ancestor.' }
}
New-Item -ItemType Directory -Path $sessionPath -Force | Out-Null
for ($ancestor = [IO.DirectoryInfo]::new($sessionPath); $null -ne $ancestor; $ancestor = $ancestor.Parent) {
    if ($ancestor.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw 'Linked synthetic-test path.' }
}
$script:ownerChecks = 0
$script:rejectOwnership = $false
$script:expectedFinal = Join-Path $sessionPath 'trace-ready.json'
function Set-OwnDiagnosticFileOwner([string]$Path) {
    if ([IO.File]::Exists($script:expectedFinal) -or
        [IO.Path]::GetDirectoryName($Path) -cne $sessionPath -or
        [IO.Path]::GetFileName($Path) -cnotmatch '^metadata-[a-f0-9]{32}\.tmp$') {
        throw 'Final metadata was published before ownership was established.'
    }
    $script:ownerChecks++
    if ($script:rejectOwnership) { throw 'Synthetic ownership failure.' }
}

$readyPath = $script:expectedFinal
Write-NewMetadata $readyPath @{Started=$true;StartedAtUtc='2026-01-01T00:00:00.0000000+00:00';Synthetic=$true}
$published = Get-Content -LiteralPath $readyPath -Raw | ConvertFrom-Json
if ($published.Started -ne $true -or $published.Synthetic -ne $true -or $script:ownerChecks -ne 1) { throw 'Atomic metadata projection failed.' }
if (@(Get-ChildItem -LiteralPath $sessionPath -Filter 'metadata-*.tmp' -File).Count) { throw 'Successful publish retained a pending file.' }
$originalHash = (Get-FileHash -LiteralPath $readyPath -Algorithm SHA256).Hash
$rejected = $false
try { Write-NewMetadata $readyPath @{Started=$false} } catch { $rejected = $true }
if (-not $rejected -or (Get-FileHash -LiteralPath $readyPath -Algorithm SHA256).Hash -cne $originalHash) { throw 'Existing metadata was overwritten.' }

$script:expectedFinal = Join-Path $sessionPath 'trace-stopping.json'
$script:rejectOwnership = $true
$rejected = $false
try { Write-NewMetadata $script:expectedFinal @{Synthetic=$true} } catch { $rejected = $true }
if (-not $rejected -or [IO.File]::Exists($script:expectedFinal) -or
    @(Get-ChildItem -LiteralPath $sessionPath -Filter 'metadata-*.tmp' -File).Count) { throw 'Failed ownership published or retained metadata.' }
$rejected = $false
try { Write-NewMetadata (Join-Path $sessionPath 'unexpected.json') @{Synthetic=$true} } catch { $rejected = $true }
if (-not $rejected -or [IO.File]::Exists((Join-Path $sessionPath 'unexpected.json'))) { throw 'Unknown metadata name was accepted.' }

# Verify environment isolation on a new, never-started child process descriptor.
$launcherText = [IO.File]::ReadAllText($launcherPath)
$environmentPattern = '(?s)foreach \(\$name in @\(\$start.Environment.Keys\)\) \{.*?\r?\n\}'
$environmentMatch = [regex]::Match($launcherText, $environmentPattern)
if (-not $environmentMatch.Success) { throw 'Expected the bounded child-environment sanitizer.' }
$start = [Diagnostics.ProcessStartInfo]::new('not-started.exe')
$start.Environment['NAPCAT_TEST_HOOK'] = 'synthetic'
$start.Environment['NODE_OPTIONS'] = 'synthetic'
$start.Environment['NODE_V8_COVERAGE'] = 'synthetic'
$start.Environment['ELECTRON_RUN_AS_NODE'] = 'synthetic'
$start.Environment['HTTP_PROXY'] = 'synthetic-preserved'
. ([scriptblock]::Create($environmentMatch.Value))
foreach ($name in @('NAPCAT_TEST_HOOK','NODE_OPTIONS','NODE_V8_COVERAGE','ELECTRON_RUN_AS_NODE')) {
    if ($start.Environment.ContainsKey($name)) { throw 'A child loader override survived.' }
}
if ($start.Environment['HTTP_PROXY'] -cne 'synthetic-preserved') { throw 'Proxy configuration was changed.' }
if (-not ([IO.File]::ReadAllText($recordPath)).Contains("Join-Path ([Environment]::SystemDirectory) 'wpr.exe'")) { throw 'WPR is not pinned to the Windows system directory.' }
@{Passed=$true;SyntheticOnly=$true;QQOrRecorderStarted=$false;TestDirectory=$sessionPath} | ConvertTo-Json -Compress
