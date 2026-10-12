[CmdletBinding()]
param()

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
Import-Module (Join-Path $PSScriptRoot 'DDrivePolicy.psm1') -Force

$verification = & (Join-Path $PSScriptRoot 'Verify-DDrive.ps1') -MinimumFreeBytes 2GB -AsJson |
    ConvertFrom-Json

$runtimeRoot = 'D:\QQ-AI-Assistant'
$paths = [ordered]@{
    DotnetRoot = Join-Path $runtimeRoot 'Toolchain\dotnet'
    DotnetHome = Join-Path $runtimeRoot 'Toolchain\home'
    NuGetPackages = Join-Path $runtimeRoot 'Toolchain\nuget\packages'
    NuGetHttpCache = Join-Path $runtimeRoot 'Toolchain\nuget\http-cache'
    NuGetScratch = Join-Path $runtimeRoot 'Toolchain\nuget\scratch'
    NuGetPluginsCache = Join-Path $runtimeRoot 'Toolchain\nuget\plugins-cache'
    Temp = Join-Path $runtimeRoot 'Temp\dev'
    Downloads = Join-Path $runtimeRoot 'Temp\downloads'
    BuildBin = Join-Path $runtimeRoot 'Build\bin'
    BuildObj = Join-Path $runtimeRoot 'Build\obj'
    TestResults = Join-Path $runtimeRoot 'Build\test-results'
}

foreach ($path in $paths.Values) {
    Assert-DDrivePathChain -Root $runtimeRoot -Candidate $path
    New-Item -ItemType Directory -Path $path -Force | Out-Null
    Assert-DDrivePathChain -Root $runtimeRoot -Candidate $path
}

Assert-DDriveTreeHasNoReparse -Root $runtimeRoot -Tree (Join-Path $runtimeRoot 'Toolchain')
Assert-DDriveTreeHasNoReparse -Root $runtimeRoot -Tree (Join-Path $runtimeRoot 'Build')
Assert-DDriveManagedTreeAcl -Root $runtimeRoot

$env:DOTNET_ROOT = $paths.DotnetRoot
$env:DOTNET_CLI_HOME = $paths.DotnetHome
$env:NUGET_PACKAGES = $paths.NuGetPackages
$env:NUGET_HTTP_CACHE_PATH = $paths.NuGetHttpCache
$env:NUGET_SCRATCH = $paths.NuGetScratch
$env:NUGET_PLUGINS_CACHE_PATH = $paths.NuGetPluginsCache
$env:TEMP = $paths.Temp
$env:TMP = $paths.Temp
$env:DOTNET_NOLOGO = '1'
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$env:DOTNET_SKIP_FIRST_TIME_EXPERIENCE = '1'
$env:DOTNET_GENERATE_ASPNET_CERTIFICATE = 'false'
$env:DOTNET_ADD_GLOBAL_TOOLS_TO_PATH = 'false'
$env:NUGET_XMLDOC_MODE = 'skip'
$result = [ordered]@{}
foreach ($entry in $paths.GetEnumerator()) {
    $result[$entry.Key] = $entry.Value
}
$result.VolumeUniqueId = [string]$verification.VolumeUniqueId
[pscustomobject]$result
