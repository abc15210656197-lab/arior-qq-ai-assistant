[CmdletBinding()]
param(
    [ValidateSet('Debug', 'Release')]
    [string]$Configuration = 'Debug'
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

& (Join-Path $PSScriptRoot 'Bootstrap.ps1') | Out-Null
$devEnvironment = & (Join-Path $PSScriptRoot 'Enter-DevEnvironment.ps1')
$dotnetExe = Join-Path $devEnvironment.DotnetRoot 'dotnet.exe'
$solutionPath = Join-Path (Split-Path -Parent $PSScriptRoot) 'QqAiAssistant.sln'

if (-not (Test-Path -LiteralPath $dotnetExe)) {
    throw 'D-drive .NET SDK is not installed. Run eng\Bootstrap.ps1 first.'
}

if (-not (Test-Path -LiteralPath $solutionPath)) {
    throw 'Solution has not been created yet.'
}

& $dotnetExe restore $solutionPath --use-lock-file
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

& $dotnetExe build $solutionPath --configuration $Configuration --no-restore
exit $LASTEXITCODE
