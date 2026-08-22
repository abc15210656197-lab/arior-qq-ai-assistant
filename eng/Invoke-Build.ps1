[CmdletBinding()]
param(
    [ValidateSet('Debug', 'Release')]
    [string]$Configuration = 'Debug'
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

& (Join-Path $PSScriptRoot 'Bootstrap.ps1') | Out-Null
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

function Invoke-VerifiedDotNet {
    param(
        [Parameter(Mandatory)]
        [string[]]$Arguments
    )

    # A receipt belongs to exactly one child process. This keeps a slow restore
    # from consuming the lease later used by build and prevents stale receipts
    # from being silently reused by another SDK invocation.
    $receipt = New-DDriveBuildReceipt `
        -VolumeUniqueId $devEnvironment.VolumeUniqueId `
        -SdkVersion '10.0.400' `
        -LifetimeMinutes 30
    try {
        & $dotnetExe @Arguments | Out-Host
        return $LASTEXITCODE
    }
    finally {
        Remove-DDriveBuildReceipt -Path $receipt.Path
    }
}

$result = Invoke-VerifiedDotNet -Arguments @(
    'restore', $solutionPath, '--use-lock-file')
if ($result -eq 0) {
    $result = Invoke-VerifiedDotNet -Arguments @(
        'build', $solutionPath,
        '--configuration', $Configuration,
        '--no-restore')
}
exit $result
