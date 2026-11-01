[CmdletBinding()]
param()

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$repoRoot = Split-Path -Parent $PSScriptRoot
$sourceRoots = @($repoRoot)

$forbiddenPatterns = @(
    '(?i)C:\\',
    '(?i)%APPDATA%',
    '(?i)%LOCALAPPDATA%',
    '(?i)%TEMP%',
    '(?i)%TMP%',
    'Environment\.SpecialFolder',
    'Path\.GetTempPath\s*\(',
    'Path\.GetTempFileName\s*\('
)

$violations = [System.Collections.Generic.List[string]]::new()
foreach ($sourceRoot in $sourceRoots) {
    if (-not (Test-Path -LiteralPath $sourceRoot)) {
        continue
    }

    $files = Get-ChildItem -LiteralPath $sourceRoot -Recurse -File |
        Where-Object {
            $_.FullName -notlike "$(Join-Path $repoRoot 'docs')\*" -and
            $_.FullName -ne $PSCommandPath -and
            $_.Extension -in @(
                '.cs',
                '.csproj',
                '.props',
                '.targets',
                '.json',
                '.ps1',
                '.psm1',
                '.config',
                '.sln')
        }

    foreach ($file in $files) {
        $lineNumber = 0
        foreach ($line in [System.IO.File]::ReadLines($file.FullName)) {
            $lineNumber++
            foreach ($pattern in $forbiddenPatterns) {
                if ($line -match $pattern) {
                    $relativePath = [System.IO.Path]::GetRelativePath($repoRoot, $file.FullName)
                    if ($relativePath -eq 'eng\Test-BuildPathGuard.ps1' -and
                        $line -match "C:\\QQ-AI-Assistant-Blocked-Probe") {
                        continue
                    }

                    # Exact read-only synthetic redaction/denial assertions, not
                    # production destinations or general test-file exemptions.
                    if ($relativePath -eq 'tests\QqAiAssistant.SourceProbe.Tests\TraceDiagnosticTests.cs' -and
                        $line.Trim() -cin @(
                            'Assert.Equal(@"C:\Users\<user>\Tencent\<id>\file_<id>.db",',
                            'TracePathMapper.Sanitize(@"C:\Users\private-person\Tencent\123456789\file_ABCDEF0123456789.db"));',
                            'Assert.DoesNotContain("\n", TracePathMapper.Sanitize("C:\\file\nname"));',
                            '[InlineData(@"C:\unrelated.etl")]')) {
                        continue
                    }

                    # Exact synthetic denial inputs. They must never become a
                    # fallback location for the local-only animation browser.
                    if (($relativePath -eq 'tests\QqAiAssistant.App.Tests\Presentation\SplashHostTests.cs' -and
                        $line.Trim() -ceq '[InlineData(@"C:\Users\synthetic\AppData\Local\WebView2Splash")]') -or
                        ($relativePath -eq 'tests\QqAiAssistant.Platform.Windows.Tests\Security\SplashManagedChildAclPolicyTests.cs' -and
                        $line.Trim() -ceq '[InlineData(@"C:\QQ-AI-Assistant\Temp\WebView2Splash\EBWebView\Default\Cache")]') -or
                        ($relativePath -eq 'eng\Test-ManagedChildAclPolicy.ps1' -and
                        $line.Trim() -ceq '''C:\QQ-AI-Assistant\Temp\WebView2Splash\EBWebView\Default\Cache'')) {')) {
                        continue
                    }

                    # Two exact synthetic negatives for transient cache scans;
                    # neither is a runtime destination or a file-wide waiver.
                    if (($relativePath -eq 'tests\QqAiAssistant.Platform.Windows.Tests\Security\SplashTransientMissingPolicyTests.cs' -and
                        $line.Trim() -ceq '[InlineData(@"C:\QQ-AI-Assistant\Temp\WebView2Splash\removed")]') -or
                        ($relativePath -eq 'eng\Test-ManagedChildAclPolicy.ps1' -and
                        $line.Trim() -ceq '''C:\QQ-AI-Assistant\Temp\WebView2Splash\removed'',')) {
                        continue
                    }

                    # The user requested a desktop entry; only this exact known-folder
                    # lookup is permitted. All application/runtime artifacts stay on D:.
                    if ($relativePath -in @('eng\Install-Preview.ps1', 'eng\Install-VersionedLive.ps1') -and
                        $line -ceq '$desktopPath = [Environment]::GetFolderPath([Environment+SpecialFolder]::DesktopDirectory)') {
                        continue
                    }

                    # Exact read-only comparisons in the completed diagnostic,
                    # plus a negative installer input. None is a write target.
                    if ($relativePath -eq 'eng\Get-ProcmonGapFacts.ps1' -and $line.Trim() -cin @(
                        'if(a[o]=="FileSystemControl"&&a[f].Equals(@"C:\Windows\System32\conhost.exe",StringComparison.OrdinalIgnoreCase))Add(result.ConhostControls,a[r]+" | "+a[d]);',
                        'if(a[o]=="WriteFile"&&a[f].Equals(@"C:\$CachedWriteThrough",StringComparison.OrdinalIgnoreCase))Add(result.CachedWriteDetails,a[r]+" | "+a[d]);')) {
                        continue
                    }
                    if ($relativePath -eq 'eng\Test-LiveAppUpdate.ps1' -and
                        $line -ceq '$invalidPaths = @('''', '' '', ''.'', ''..'', ''\rooted.dll'', ''C:\rooted.dll'', ''\\server\share\file.dll'',') {
                        continue
                    }
                    # Exact negative inputs and inherited-environment assertions for
                    # the local proxy; these are synthetic, never storage targets.
                    if ($relativePath -eq 'eng\Test-VersionedLive.ps1' -and $line.Trim() -cin @(
                        'foreach ($badDirectory in @(''C:\QQ-AI-Assistant\App\release-20261018-010203-0123456789abcdef0123456789abcdef'',',
                        'foreach ($badPath in @('''', '' '', ''.'', ''..'', ''\rooted.dll'', ''C:\bad.dll'', ''\\server\share\file.dll'',') ) {
                        continue
                    }
                    if ($relativePath -eq 'tests\QqAiAssistant.App.Tests\Services\LocalProxyRuntimePolicyTests.cs' -and $line.Trim() -cin @(
                        '[InlineData("binaryPath", "C:\\other.exe")]',
                        '[InlineData("authDirectory", "C:\\existing-codex-auth")]',
                        '["USERPROFILE"] = @"C:\Users\fictional-user",',
                        '["TEMP"] = @"C:\Temp",',
                        '["TMP"] = @"C:\Temp",',
                        '["WRITABLE_PATH"] = @"C:\elsewhere"',
                        'Assert.Equal(@"C:\Temp", inherited["TEMP"]);',
                        '[InlineData("saved token C:\\Users\\fictional-user\\auth.json")]')) {
                        continue
                    }

                    $violations.Add("${relativePath}:${lineNumber}: $line")
                }
            }
        }
    }
}

if ($violations.Count -gt 0) {
    throw "Forbidden C-drive or implicit system storage reference detected:`n$($violations -join "`n")"
}

$artifactDirectories = Get-ChildItem -LiteralPath $repoRoot -Recurse -Directory -Force |
    Where-Object { $_.Name -in @('bin', 'obj', 'TestResults', '.nuget', '.dotnet') }

if (@($artifactDirectories).Count -gt 0) {
    $paths = $artifactDirectories.FullName -join "`n"
    throw "Build or package artifacts leaked into the source workspace:`n$paths"
}

$temporaryWpfProjects = Get-ChildItem -LiteralPath $repoRoot -Recurse -File -Force |
    Where-Object { $_.Name -match '(?i)_wpftmp\.(cs|vb)proj$' }

if (@($temporaryWpfProjects).Count -gt 0) {
    $paths = $temporaryWpfProjects.FullName -join "`n"
    throw "Temporary WPF projects leaked into the source workspace:`n$paths"
}

# Local CLR types in WPF XAML trigger MarkupCompilePass2, whose pinned SDK
# creates a transient *_wpftmp project beside the source project before the
# child project can apply our D-drive guards. Keep this prototype on pass 1.
$localXamlNamespaces = Get-ChildItem -LiteralPath $repoRoot -Recurse -File -Filter '*.xaml' |
    Select-String -Pattern 'clr-namespace:'

if (@($localXamlNamespaces).Count -gt 0) {
    $locations = $localXamlNamespaces |
        ForEach-Object { "$($_.Path):$($_.LineNumber): $($_.Line)" }
    throw "Local CLR XAML types would create a C-side WPF temporary project:`n$($locations -join "`n")"
}

Write-Host 'Source path policy passed.'
