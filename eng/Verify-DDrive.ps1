[CmdletBinding()]
param(
    [UInt64]$MinimumFreeBytes = 15GB,
    [switch]$AsJson
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
Import-Module (Join-Path $PSScriptRoot 'DDrivePolicy.psm1') -Force

$runtimeRoot = 'D:\QQ-AI-Assistant'
$expectedRoot = [System.IO.Path]::GetFullPath($runtimeRoot).TrimEnd('\')
if ($expectedRoot -cne 'D:\QQ-AI-Assistant') {
    throw "Runtime root resolved unexpectedly: $expectedRoot"
}

$logicalDisk = Get-CimInstance -ClassName Win32_LogicalDisk -Filter "DeviceID='D:'"
$volume = if ($null -ne $logicalDisk) { Get-Volume -DriveLetter D } else { $null }
$systemRoot = [System.IO.Path]::GetPathRoot([Environment]::SystemDirectory)
$systemDriveLetter = if (-not [string]::IsNullOrWhiteSpace($systemRoot)) {
    $systemRoot.TrimEnd('\').TrimEnd(':')
}
else {
    ''
}
$systemVolume = if (-not [string]::IsNullOrWhiteSpace($systemDriveLetter)) {
    Get-Volume -DriveLetter $systemDriveLetter
}
else {
    $null
}
$driveInfo = if ($null -ne $logicalDisk) { [System.IO.DriveInfo]::new('D') } else { $null }
$freeBytes = if ($null -ne $driveInfo -and $driveInfo.IsReady) { [UInt64]$driveInfo.AvailableFreeSpace } else { [UInt64]0 }

Assert-DDriveVolumeFacts `
    -Present ($null -ne $logicalDisk) `
    -DriveType $(if ($null -ne $logicalDisk) { [int]$logicalDisk.DriveType } else { 0 }) `
    -FileSystem $(if ($null -ne $volume) { [string]$volume.FileSystem } else { '' }) `
    -HealthStatus $(if ($null -ne $volume) { [string]$volume.HealthStatus } else { '' }) `
    -IsReady ($null -ne $driveInfo -and $driveInfo.IsReady) `
    -FreeBytes $freeBytes `
    -MinimumFreeBytes $MinimumFreeBytes

Assert-DDriveIsNotSystemVolume `
    -DVolumeId $(if ($null -ne $volume) { [string]$volume.UniqueId } else { '' }) `
    -SystemVolumeId $(if ($null -ne $systemVolume) { [string]$systemVolume.UniqueId } else { '' })

$rootCreated = $false
if (-not (Test-Path -LiteralPath $expectedRoot)) {
    New-Item -ItemType Directory -Path $expectedRoot | Out-Null
    $rootCreated = $true
}

$rootItem = Get-Item -LiteralPath $expectedRoot -Force
$rootIsReparsePoint = (($rootItem.Attributes -band [System.IO.FileAttributes]::ReparsePoint) -ne 0)
Assert-DDriveRootFacts -IsDirectory $rootItem.PSIsContainer -ReparsePoint $rootIsReparsePoint -Writable $true
try {
    Assert-DDriveRootAcl -Path $expectedRoot
}
catch {
    $existingChildren = @(Get-ChildItem -LiteralPath $expectedRoot -Force)
    if (-not $rootCreated -and $existingChildren.Count -gt 0) {
        throw 'A non-empty runtime root has an untrusted ACL. Refusing to repair it automatically.'
    }

    Protect-DDriveRootAcl -Path $expectedRoot
    Assert-DDriveRootAcl -Path $expectedRoot
}
Assert-DDrivePathChain -Root $expectedRoot -Candidate $expectedRoot
Assert-DDriveManagedTreeAcl -Root $expectedRoot

$probeName = ".write-probe-$([Guid]::NewGuid().ToString('N')).tmp"
$probePath = Join-Path $expectedRoot $probeName
$committedProbePath = "$probePath.ready"
$probeBytes = [System.Text.Encoding]::UTF8.GetBytes('qq-ai-assistant-storage-probe')
$stream = $null
try {
    $stream = [System.IO.FileStream]::new(
        $probePath,
        [System.IO.FileMode]::CreateNew,
        [System.IO.FileAccess]::Write,
        [System.IO.FileShare]::None,
        4096,
        [System.IO.FileOptions]::WriteThrough)
    $stream.Write($probeBytes, 0, $probeBytes.Length)
    $stream.Flush($true)
    $stream.Dispose()
    $stream = $null

    [System.IO.File]::Move($probePath, $committedProbePath)
    if (-not (Test-Path -LiteralPath $committedProbePath)) {
        throw 'Atomic rename probe did not produce its committed file.'
    }
}
finally {
    if ($null -ne $stream) {
        $stream.Dispose()
    }

    foreach ($candidateProbe in @($probePath, $committedProbePath)) {
        if (-not (Test-Path -LiteralPath $candidateProbe)) {
            continue
        }

        $resolvedProbe = [System.IO.Path]::GetFullPath($candidateProbe)
        if (-not $resolvedProbe.StartsWith($expectedRoot + '\', [System.StringComparison]::OrdinalIgnoreCase)) {
            throw "Refusing to remove probe outside runtime root: $resolvedProbe"
        }

        Remove-Item -LiteralPath $resolvedProbe -Force
    }
}

$result = [ordered]@{
    RuntimeRoot = $expectedRoot
    VolumeUniqueId = [string]$volume.UniqueId
    SystemVolumeUniqueId = [string]$systemVolume.UniqueId
    DriveType = 'Fixed'
    FileSystem = $volume.FileSystem
    HealthStatus = [string]$volume.HealthStatus
    FreeBytes = $freeBytes
    MinimumFreeBytes = $MinimumFreeBytes
    ReparsePoint = $rootIsReparsePoint
    Writable = $true
    AtomicMove = $true
    RestrictedAcl = $true
}

if ($AsJson) {
    $result | ConvertTo-Json -Depth 3
}
else {
    [pscustomobject]$result
}
