[CmdletBinding()]
param()

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$savedSystemDrive = $env:SystemDrive
try {
    $env:SystemDrive = 'Z:'
    $result = & (Join-Path $PSScriptRoot 'Verify-DDrive.ps1') -AsJson |
        ConvertFrom-Json
    $systemRoot = [IO.Path]::GetPathRoot([Environment]::SystemDirectory)
    if ([string]::IsNullOrWhiteSpace($systemRoot)) {
        throw 'The authoritative Windows system root is unavailable.'
    }

    $systemLetter = $systemRoot.TrimEnd('\').TrimEnd(':')
    $expected = [string](Get-Volume -DriveLetter $systemLetter).UniqueId
    if ([string]$result.SystemVolumeUniqueId -cne $expected) {
        throw 'D-drive verification trusted the mutable SystemDrive environment variable.'
    }
}
finally {
    $env:SystemDrive = $savedSystemDrive
}

Write-Host 'System volume identity came from the Windows system directory, not SystemDrive.'
