[CmdletBinding()]
param()

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$devEnvironment = & (Join-Path $PSScriptRoot 'Enter-DevEnvironment.ps1')
$dotnetExe = Join-Path $devEnvironment.DotnetRoot 'dotnet.exe'
$repoRoot = Split-Path -Parent $PSScriptRoot
$solutionPath = Join-Path $repoRoot 'QqAiAssistant.sln'

if (-not (Test-Path -LiteralPath $dotnetExe)) {
    throw 'D-drive .NET SDK is not installed.'
}

if (-not (Test-Path -LiteralPath $solutionPath)) {
    throw 'Solution has not been created yet.'
}

$blockedRoot = 'C:\QQ-AI-Assistant-Blocked-Probe'
& $dotnetExe build $solutionPath --no-restore "-p:BaseOutputPath=$blockedRoot\bin\" 2>&1 | Out-Null
if ($LASTEXITCODE -eq 0) {
    throw 'MSBuild accepted a C-drive BaseOutputPath override.'
}

if (Test-Path -LiteralPath $blockedRoot) {
    throw "The rejected build created a C-drive artifact directory: $blockedRoot"
}

$blockedRestoreRoot = 'D:\QQ-AI-Assistant-Blocked-Restore-Probe'
if (Test-Path -LiteralPath $blockedRestoreRoot) {
    throw "Blocked restore probe path already exists: $blockedRestoreRoot"
}

$coreProject = Join-Path $repoRoot 'src\QqAiAssistant.Core\QqAiAssistant.Core.csproj'
& $dotnetExe restore $coreProject --no-cache "-p:RestorePackagesPath=$blockedRestoreRoot\packages\" 2>&1 | Out-Null
if ($LASTEXITCODE -eq 0) {
    throw 'MSBuild accepted a RestorePackagesPath outside the approved package root.'
}

if (Test-Path -LiteralPath $blockedRestoreRoot) {
    throw "The rejected restore created an out-of-boundary directory: $blockedRestoreRoot"
}

$savedPreflight = $env:QQAiDDrivePreflight
$env:QQAiDDrivePreflight = $null
try {
    & $dotnetExe build $solutionPath --no-restore 2>&1 | Out-Null
    if ($LASTEXITCODE -eq 0) {
        throw 'MSBuild ran without the D-drive preflight capability.'
    }
}
finally {
    $env:QQAiDDrivePreflight = $savedPreflight
}

& $dotnetExe restore $coreProject --no-cache '-p:RestorePackagesPath=' 2>&1 | Out-Null
if ($LASTEXITCODE -eq 0) {
    throw 'MSBuild accepted an empty RestorePackagesPath override.'
}

Write-Host 'Build and restore path overrides were rejected before creating artifacts.'
