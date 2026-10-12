[CmdletBinding()]
param()

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
Import-Module (Join-Path $PSScriptRoot 'DDrivePolicy.psm1') -Force

$devEnvironment = & (Join-Path $PSScriptRoot 'Enter-DevEnvironment.ps1')
$repoRoot = Split-Path -Parent $PSScriptRoot
$toolchainConfigPath = Join-Path $PSScriptRoot 'toolchain.json'
$toolchain = Get-Content -LiteralPath $toolchainConfigPath -Raw | ConvertFrom-Json
$sdk = $toolchain.dotnetSdk

function Assert-BootstrapVolumeIdentity {
    Assert-DDriveVolumeIdentityCurrent `
        -ExpectedVolumeId $devEnvironment.VolumeUniqueId
}

$sdkVersion = [string]$sdk.version
$sdkRid = [string]$sdk.rid
$archiveName = [string]$sdk.archiveName
if ($sdkVersion -notmatch '^\d+\.\d+\.\d+$') {
    throw "SDK version must contain only three numeric components: $sdkVersion"
}

if ($sdkRid -ne 'win-x64') {
    throw "Only the audited win-x64 SDK is allowed. Configured RID: $($sdk.rid)."
}

$expectedArchiveName = "dotnet-sdk-$sdkVersion-$sdkRid.zip"
if ($archiveName -cne $expectedArchiveName -or
    [System.IO.Path]::GetFileName($archiveName) -cne $archiveName) {
    throw "SDK archiveName must be the exact audited basename: $expectedArchiveName"
}

Assert-Sha512Match -Expected ([string]$sdk.sha512) -Actual ([string]$sdk.sha512)

$sdkUri = [Uri]$sdk.url
if ($sdkUri.Scheme -ne 'https' -or $sdkUri.Host -notin @('builds.dotnet.microsoft.com', 'dotnetcli.azureedge.net')) {
    throw "SDK URL is not an approved Microsoft HTTPS endpoint: $sdkUri"
}
if (-not [string]::IsNullOrEmpty($sdkUri.UserInfo) -or
    -not [string]::IsNullOrEmpty($sdkUri.Query) -or
    -not [string]::IsNullOrEmpty($sdkUri.Fragment) -or
    -not $sdkUri.AbsolutePath.EndsWith(
        "/$archiveName",
        [System.StringComparison]::Ordinal)) {
    throw "SDK URL must point directly to the audited archive basename: $sdkUri"
}

$dotnetExe = Join-Path $devEnvironment.DotnetRoot 'dotnet.exe'
$manifestPath = Join-Path $PSScriptRoot "manifests\dotnet-sdk-$sdkVersion-$sdkRid.sha512.json"
$resolvedManifest = [System.IO.Path]::GetFullPath($manifestPath)
$manifestRoot = [System.IO.Path]::GetFullPath((Join-Path $PSScriptRoot 'manifests')) + '\'
if (-not $resolvedManifest.StartsWith(
        $manifestRoot,
        [System.StringComparison]::OrdinalIgnoreCase)) {
    throw "Trusted SDK manifest escaped its source directory: $resolvedManifest"
}

function Get-SdkManifestEntries {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)]
        [string]$SdkRoot
    )

    Assert-DDrivePathChain -Root 'D:\QQ-AI-Assistant' -Candidate $SdkRoot
    $reparseItems = @(Get-ChildItem -LiteralPath $SdkRoot -Recurse -Force -Attributes ReparsePoint)
    if ($reparseItems.Count -gt 0) {
        throw "SDK tree contains a reparse point: $($reparseItems[0].FullName)"
    }

    @(
        Get-ChildItem -LiteralPath $SdkRoot -Recurse -File -Force |
            Sort-Object FullName |
            ForEach-Object {
                [ordered]@{
                    path = [System.IO.Path]::GetRelativePath($SdkRoot, $_.FullName)
                    length = $_.Length
                    sha512 = (Get-FileHash -LiteralPath $_.FullName -Algorithm SHA512).Hash.ToLowerInvariant()
                }
            }
    )
}

function Assert-SdkManifest {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)]
        [string]$SdkRoot,

        [Parameter(Mandatory)]
        [string]$Manifest
    )

    if (-not (Test-Path -LiteralPath $Manifest)) {
        throw "SDK integrity manifest is missing: $Manifest"
    }

    $expected = Get-Content -LiteralPath $Manifest -Raw | ConvertFrom-Json
    if ($expected.schemaVersion -ne 1 -or
        $expected.sdkVersion -ne $sdk.version -or
        $expected.rid -ne $sdk.rid -or
        $expected.archiveSha512 -ne ([string]$sdk.sha512).ToLowerInvariant()) {
        throw 'SDK integrity manifest metadata does not match the audited toolchain configuration.'
    }

    $actualEntries = @(Get-SdkManifestEntries -SdkRoot $SdkRoot)
    $expectedEntries = @($expected.files)
    if ($actualEntries.Count -ne $expectedEntries.Count) {
        throw "SDK file count changed. Expected $($expectedEntries.Count), got $($actualEntries.Count)."
    }

    for ($index = 0; $index -lt $expectedEntries.Count; $index++) {
        $wanted = $expectedEntries[$index]
        $actual = $actualEntries[$index]
        if ($wanted.path -cne $actual.path -or
            [long]$wanted.length -ne [long]$actual.length -or
            $wanted.sha512 -cne $actual.sha512) {
            throw "SDK integrity check failed at entry $index ($($wanted.path))."
        }
    }
}

function Remove-ManagedBootstrapArtifact {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)]
        [string]$Path
    )

    Assert-DDrivePathChain -Root 'D:\QQ-AI-Assistant' -Candidate $Path
    $item = Get-Item -LiteralPath $Path -Force
    if ($item.PSIsContainer) {
        $nestedReparse = @(Get-ChildItem -LiteralPath $Path -Recurse -Force -Attributes ReparsePoint)
        if ($nestedReparse.Count -gt 0) {
            throw "Refusing recursive cleanup because it contains a reparse point: $($nestedReparse[0].FullName)"
        }
    }

    Remove-Item -LiteralPath $Path -Recurse -Force
}

if (Test-Path -LiteralPath $dotnetExe) {
    Assert-DDrivePathChain -Root 'D:\QQ-AI-Assistant' -Candidate $dotnetExe
    Assert-SdkManifest -SdkRoot $devEnvironment.DotnetRoot -Manifest $manifestPath
    Assert-BootstrapVolumeIdentity
    $installedVersion = (& $dotnetExe --version).Trim()
    if ($installedVersion -ne $sdk.version) {
        throw "D-drive SDK directory contains $installedVersion, expected $($sdk.version). Refusing to overwrite it."
    }

    Write-Host "Verified existing .NET SDK $installedVersion at $dotnetExe"
    exit 0
}

if (Test-Path -LiteralPath $devEnvironment.DotnetRoot) {
    $existing = @(Get-ChildItem -LiteralPath $devEnvironment.DotnetRoot -Force)
    if ($existing.Count -gt 0) {
        throw "SDK target is non-empty but dotnet.exe is missing: $($devEnvironment.DotnetRoot)"
    }
}

# A new toolchain installation keeps the production capacity requirement.
# Reusing an already verified SDK only needs the smaller development reserve.
& (Join-Path $PSScriptRoot 'Verify-DDrive.ps1') -MinimumFreeBytes 15GB | Out-Null
$runId = [Guid]::NewGuid().ToString('N')
$partialPath = Join-Path $devEnvironment.Downloads "$archiveName.$runId.partial"
$archivePath = Join-Path $devEnvironment.Downloads "$archiveName.$runId.verified"
$stagingPath = Join-Path (Split-Path -Parent $devEnvironment.DotnetRoot) "dotnet-staging-$runId"
$primaryError = $null
$installedThisRun = $false

try {
    Assert-DDrivePathChain -Root 'D:\QQ-AI-Assistant' -Candidate $partialPath
    Assert-DDrivePathChain -Root 'D:\QQ-AI-Assistant' -Candidate $archivePath
    Assert-DDrivePathChain -Root 'D:\QQ-AI-Assistant' -Candidate $stagingPath
    Write-Host "Downloading audited .NET SDK $($sdk.version) to D:"
    $curl = Get-Command curl.exe -ErrorAction Stop
    & $curl.Source --fail --show-error --silent --proto '=https' --tlsv1.2 --connect-timeout 20 --retry 2 --output $partialPath $sdkUri.AbsoluteUri
    if ($LASTEXITCODE -ne 0) {
        throw "SDK download failed with curl exit code $LASTEXITCODE."
    }

    Assert-BootstrapVolumeIdentity
    $actualHash = (Get-FileHash -LiteralPath $partialPath -Algorithm SHA512).Hash
    $expectedHash = [string]$sdk.sha512
    Assert-Sha512Match -Expected $expectedHash -Actual $actualHash
    Move-Item -LiteralPath $partialPath -Destination $archivePath
    Assert-DDrivePathChain -Root 'D:\QQ-AI-Assistant' -Candidate $stagingPath
    New-Item -ItemType Directory -Path $stagingPath | Out-Null
    Assert-DDrivePathChain -Root 'D:\QQ-AI-Assistant' -Candidate $stagingPath
    Expand-Archive -LiteralPath $archivePath -DestinationPath $stagingPath
    Assert-SdkManifest -SdkRoot $stagingPath -Manifest $manifestPath
    Assert-BootstrapVolumeIdentity
    $stagedDotnet = Join-Path $stagingPath 'dotnet.exe'
    if (-not (Test-Path -LiteralPath $stagedDotnet)) {
        throw 'SDK archive did not contain dotnet.exe.'
    }

    $stagedVersion = (& $stagedDotnet --version).Trim()
    if ($stagedVersion -ne $sdk.version) {
        throw "Extracted SDK version $stagedVersion does not match $($sdk.version)."
    }

    if (Test-Path -LiteralPath $devEnvironment.DotnetRoot) {
        Assert-DDrivePathChain -Root 'D:\QQ-AI-Assistant' -Candidate $devEnvironment.DotnetRoot
        $remaining = @(Get-ChildItem -LiteralPath $devEnvironment.DotnetRoot -Force)
        if ($remaining.Count -gt 0) {
            throw "SDK target became non-empty during bootstrap: $($devEnvironment.DotnetRoot)"
        }

        Remove-Item -LiteralPath $devEnvironment.DotnetRoot
    }

    Move-Item -LiteralPath $stagingPath -Destination $devEnvironment.DotnetRoot
    $installedThisRun = $true
    Assert-SdkManifest -SdkRoot $devEnvironment.DotnetRoot -Manifest $manifestPath
    Assert-BootstrapVolumeIdentity
}
catch {
    $primaryError = $_
}
finally {
    $cleanupErrors = [System.Collections.Generic.List[string]]::new()
    foreach ($cleanupPath in @($partialPath, $archivePath, $stagingPath)) {
        if (-not (Test-Path -LiteralPath $cleanupPath)) {
            continue
        }

        try {
            Assert-BootstrapVolumeIdentity
            Assert-DDrivePathChain -Root 'D:\QQ-AI-Assistant' -Candidate $cleanupPath
            Remove-ManagedBootstrapArtifact -Path $cleanupPath
        }
        catch {
            $cleanupErrors.Add($_.Exception.Message)
        }
    }

    if ($null -ne $primaryError -and $installedThisRun) {
        foreach ($failedInstallPath in @($devEnvironment.DotnetRoot)) {
            if (-not (Test-Path -LiteralPath $failedInstallPath)) {
                continue
            }

            try {
                Assert-BootstrapVolumeIdentity
                Assert-DDrivePathChain -Root 'D:\QQ-AI-Assistant' -Candidate $failedInstallPath
                Remove-ManagedBootstrapArtifact -Path $failedInstallPath
            }
            catch {
                $cleanupErrors.Add($_.Exception.Message)
            }
        }
    }

    if ($cleanupErrors.Count -gt 0) {
        $cleanupMessage = $cleanupErrors -join '; '
        if ($null -ne $primaryError) {
            Write-Warning "Bootstrap cleanup also failed: $cleanupMessage"
        }
        else {
            $primaryError = [System.Management.Automation.ErrorRecord]::new(
                [System.InvalidOperationException]::new($cleanupMessage),
                'BootstrapCleanupFailed',
                [System.Management.Automation.ErrorCategory]::WriteError,
                $null)
        }
    }
}

if ($null -ne $primaryError) {
    throw $primaryError
}

Assert-SdkManifest -SdkRoot $devEnvironment.DotnetRoot -Manifest $manifestPath
Assert-BootstrapVolumeIdentity
$installedVersion = (& $dotnetExe --version).Trim()
if ($installedVersion -ne $sdk.version) {
    throw "Installed SDK version $installedVersion does not match $($sdk.version)."
}

Write-Host "Installed and verified .NET SDK $installedVersion at $dotnetExe"
& $dotnetExe --info
