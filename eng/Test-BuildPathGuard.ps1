[CmdletBinding()]
param()

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$devEnvironment = & (Join-Path $PSScriptRoot 'Enter-DevEnvironment.ps1')
Import-Module (Join-Path $PSScriptRoot 'DDrivePolicy.psm1') -Force
$dotnetExe = Join-Path $devEnvironment.DotnetRoot 'dotnet.exe'
$repoRoot = Split-Path -Parent $PSScriptRoot
$solutionPath = Join-Path $repoRoot 'QqAiAssistant.sln'

if (-not (Test-Path -LiteralPath $dotnetExe)) {
    throw 'D-drive .NET SDK is not installed.'
}

if (-not (Test-Path -LiteralPath $solutionPath)) {
    throw 'Solution has not been created yet.'
}

$receipt = New-DDriveBuildReceipt `
    -VolumeUniqueId $devEnvironment.VolumeUniqueId `
    -SdkVersion '10.0.400'
try {
    $blockedRoot = 'C:\QQ-AI-Assistant-Blocked-Probe'
    & $dotnetExe build $solutionPath --no-restore "-p:BaseOutputPath=$blockedRoot\bin\" 2>&1 | Out-Null
    if ($LASTEXITCODE -eq 0) {
        throw 'MSBuild accepted a C-drive BaseOutputPath override.'
    }

    if (Test-Path -LiteralPath $blockedRoot) {
        throw "The rejected build created a C-drive artifact directory: $blockedRoot"
    }

    $coreProject = Join-Path $repoRoot 'src\QqAiAssistant.Core\QqAiAssistant.Core.csproj'
    & $dotnetExe build $coreProject --no-restore "-p:OutDir=$blockedRoot\out\" 2>&1 | Out-Null
    if ($LASTEXITCODE -eq 0) {
        throw 'MSBuild accepted a C-drive OutDir override.'
    }

    if (Test-Path -LiteralPath $blockedRoot) {
        throw "The rejected OutDir created a C-drive artifact directory: $blockedRoot"
    }

    $blockedRestoreRoot = 'D:\QQ-AI-Assistant-Blocked-Restore-Probe'
    if (Test-Path -LiteralPath $blockedRestoreRoot) {
        throw "Blocked restore probe path already exists: $blockedRestoreRoot"
    }

    & $dotnetExe restore $coreProject --no-cache "-p:RestorePackagesPath=$blockedRestoreRoot\packages\" 2>&1 | Out-Null
    if ($LASTEXITCODE -eq 0) {
        throw 'MSBuild accepted a RestorePackagesPath outside the approved package root.'
    }

    if (Test-Path -LiteralPath $blockedRestoreRoot) {
        throw "The rejected restore created an out-of-boundary directory: $blockedRestoreRoot"
    }

    & $dotnetExe restore $coreProject --no-cache "-p:RestoreOutputPath=$blockedRoot\restore\" 2>&1 | Out-Null
    if ($LASTEXITCODE -eq 0) {
        throw 'MSBuild accepted a C-drive RestoreOutputPath override.'
    }

    if (Test-Path -LiteralPath $blockedRoot) {
        throw "The rejected RestoreOutputPath created a C-drive artifact directory: $blockedRoot"
    }

    & $dotnetExe pack $coreProject --no-restore "-p:NuspecOutputPath=$blockedRoot\nuspec\" 2>&1 | Out-Null
    if ($LASTEXITCODE -eq 0) {
        throw 'MSBuild accepted a C-drive NuspecOutputPath override.'
    }

    if (Test-Path -LiteralPath $blockedRoot) {
        throw "The rejected NuspecOutputPath created a C-drive artifact directory: $blockedRoot"
    }

    & $dotnetExe msbuild $coreProject -t:GenerateRestoreGraphFile "-p:RestoreGraphOutputPath=$blockedRoot\restore-graph.dg" 2>&1 | Out-Null
    if ($LASTEXITCODE -eq 0) {
        throw 'MSBuild accepted a C-drive RestoreGraphOutputPath override.'
    }

    if (Test-Path -LiteralPath $blockedRoot) {
        throw "The rejected RestoreGraphOutputPath created a C-drive artifact directory: $blockedRoot"
    }

    $receiptVariables = @(
        'QQAiDDriveReceiptPath',
        'QQAiDDriveReceiptNonce',
        'QQAiDDriveVolumeHash',
        'QQAiDDriveSdkVersion',
        'QQAiDDriveReceiptExpiresUtcTicks')
    $savedReceiptEnvironment = @{}
    foreach ($name in $receiptVariables) {
        $savedReceiptEnvironment[$name] = [Environment]::GetEnvironmentVariable($name)
        Remove-Item -LiteralPath "Env:$name" -ErrorAction SilentlyContinue
    }
    $env:QQAiDDrivePreflight = 'verified-v1'
    try {
        & $dotnetExe build $solutionPath --no-restore 2>&1 | Out-Null
        if ($LASTEXITCODE -eq 0) {
            throw 'MSBuild accepted the obsolete fixed preflight marker.'
        }
    }
    finally {
        Remove-Item -LiteralPath 'Env:QQAiDDrivePreflight' -ErrorAction SilentlyContinue
        foreach ($name in $receiptVariables) {
            [Environment]::SetEnvironmentVariable(
                $name,
                [string]$savedReceiptEnvironment[$name])
        }
    }

    $savedNonce = $env:QQAiDDriveReceiptNonce
    $env:QQAiDDriveReceiptNonce = '0' * 32
    try {
        & $dotnetExe build $solutionPath --no-restore 2>&1 | Out-Null
        if ($LASTEXITCODE -eq 0) {
            throw 'MSBuild accepted a nonce-mismatched build receipt.'
        }
    }
    finally {
        $env:QQAiDDriveReceiptNonce = $savedNonce
    }

    $originalReceipt = [IO.File]::ReadAllText($receipt.Path)
    $originalExpiry = $env:QQAiDDriveReceiptExpiresUtcTicks
    $expiredTicks = [DateTime]::UtcNow.AddMinutes(-1).Ticks
    $env:QQAiDDriveReceiptExpiresUtcTicks = [string]$expiredTicks
    [IO.File]::WriteAllText(
        $receipt.Path,
        "v1|$($receipt.Nonce)|$($receipt.VolumeHash)|$($receipt.SdkVersion)|$expiredTicks",
        [Text.UTF8Encoding]::new($false))
    try {
        & $dotnetExe build $solutionPath --no-restore 2>&1 | Out-Null
        if ($LASTEXITCODE -eq 0) {
            throw 'MSBuild accepted an expired build receipt.'
        }
    }
    finally {
        $env:QQAiDDriveReceiptExpiresUtcTicks = $originalExpiry
        [IO.File]::WriteAllText(
            $receipt.Path,
            $originalReceipt,
            [Text.UTF8Encoding]::new($false))
    }

    & $dotnetExe restore $coreProject --no-cache '-p:RestorePackagesPath=' 2>&1 | Out-Null
    if ($LASTEXITCODE -eq 0) {
        throw 'MSBuild accepted an empty RestorePackagesPath override.'
    }

    Write-Host 'Build receipts and artifact path overrides failed closed.'
}
finally {
    Remove-DDriveBuildReceipt -Path $receipt.Path
}
