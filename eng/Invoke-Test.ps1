[CmdletBinding()]
param(
    [ValidateSet('Debug', 'Release')]
    [string]$Configuration = 'Debug',

    [switch]$UseExistingBuild
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

if ($UseExistingBuild) {
    & (Join-Path $PSScriptRoot 'Bootstrap.ps1') | Out-Null
}
else {
    # Use the same preflight, restore, and build checks as the standalone build.
    # A failed build must never proceed to the test binaries left by an earlier run.
    & (Join-Path $PSScriptRoot 'Invoke-Build.ps1') -Configuration $Configuration
    if ($LASTEXITCODE -ne 0) {
        exit $LASTEXITCODE
    }
}

$devEnvironment = & (Join-Path $PSScriptRoot 'Enter-DevEnvironment.ps1')
Import-Module (Join-Path $PSScriptRoot 'DDrivePolicy.psm1') -Force
$dotnetExe = Join-Path $devEnvironment.DotnetRoot 'dotnet.exe'
$solutionPath = Join-Path (Split-Path -Parent $PSScriptRoot) 'QqAiAssistant.sln'

if (-not (Test-Path -LiteralPath $dotnetExe)) {
    throw 'D-drive .NET SDK is not installed. Run eng\Bootstrap.ps1 first.'
}

if (-not (Test-Path -LiteralPath $solutionPath)) {
    throw 'Solution has not been created yet.'
}

$receipt = New-DDriveBuildReceipt `
    -VolumeUniqueId $devEnvironment.VolumeUniqueId `
    -SdkVersion '10.0.400' `
    -LifetimeMinutes 30
$result = 1
try {
    # The Windows storage probe validates the entire managed tree. Running other
    # assemblies during that scan can remove a transient database mid-validation.
    & $dotnetExe test $solutionPath -m:1 --configuration $Configuration --no-restore --no-build --results-directory $devEnvironment.TestResults
    $result = $LASTEXITCODE
}
finally {
    Remove-DDriveBuildReceipt -Path $receipt.Path
}
exit $result
