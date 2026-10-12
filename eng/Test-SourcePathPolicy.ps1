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

                    # The user requested a desktop entry; only this exact known-folder
                    # lookup is permitted. All application/runtime artifacts stay on D:.
                    if ($relativePath -eq 'eng\Install-Preview.ps1' -and
                        $line -ceq '$desktopPath = [Environment]::GetFolderPath([Environment+SpecialFolder]::DesktopDirectory)') {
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
