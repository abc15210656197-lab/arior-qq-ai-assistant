[CmdletBinding()]
param()

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
Import-Module (Join-Path $PSScriptRoot 'DDrivePolicy.psm1') -Force

$failures = [System.Collections.Generic.List[string]]::new()

function Assert-Throws {
    param(
        [Parameter(Mandatory)]
        [string]$Name,

        [Parameter(Mandatory)]
        [scriptblock]$Action
    )

    try {
        & $Action
        $script:failures.Add("$Name did not throw.")
    }
    catch {
        Write-Host "PASS: $Name"
    }
}

Assert-DDriveVolumeFacts -Present $true -DriveType 3 -FileSystem NTFS -HealthStatus Healthy -IsReady $true -FreeBytes 15GB -MinimumFreeBytes 15GB
Assert-DDriveRootFacts -IsDirectory $true -ReparsePoint $false -Writable $true
$validHash = 'a' * 128
Assert-Sha512Match -Expected $validHash -Actual $validHash.ToUpperInvariant()
Write-Host 'PASS: valid boundary facts'

Assert-Throws 'missing drive' { Assert-DDriveVolumeFacts -Present $false -DriveType 0 -FileSystem '' -HealthStatus '' -IsReady $false -FreeBytes 0 -MinimumFreeBytes 15GB }
Assert-Throws 'non-fixed drive' { Assert-DDriveVolumeFacts -Present $true -DriveType 2 -FileSystem NTFS -HealthStatus Healthy -IsReady $true -FreeBytes 20GB -MinimumFreeBytes 15GB }
Assert-Throws 'non-NTFS drive' { Assert-DDriveVolumeFacts -Present $true -DriveType 3 -FileSystem ReFS -HealthStatus Healthy -IsReady $true -FreeBytes 20GB -MinimumFreeBytes 15GB }
Assert-Throws 'unhealthy drive' { Assert-DDriveVolumeFacts -Present $true -DriveType 3 -FileSystem NTFS -HealthStatus Warning -IsReady $true -FreeBytes 20GB -MinimumFreeBytes 15GB }
Assert-Throws 'unready drive' { Assert-DDriveVolumeFacts -Present $true -DriveType 3 -FileSystem NTFS -HealthStatus Healthy -IsReady $false -FreeBytes 20GB -MinimumFreeBytes 15GB }
Assert-Throws 'insufficient free space' { Assert-DDriveVolumeFacts -Present $true -DriveType 3 -FileSystem NTFS -HealthStatus Healthy -IsReady $true -FreeBytes 14GB -MinimumFreeBytes 15GB }
Assert-Throws 'root is a reparse point' { Assert-DDriveRootFacts -IsDirectory $true -ReparsePoint $true -Writable $true }
Assert-Throws 'root is read-only' { Assert-DDriveRootFacts -IsDirectory $true -ReparsePoint $false -Writable $false }
Assert-Throws 'hash mismatch' { Assert-Sha512Match -Expected ('a' * 128) -Actual ('b' * 128) }
Assert-Throws 'malformed hash' { Assert-Sha512Match -Expected 'abc' -Actual 'abc' }
Assert-DDriveIsNotSystemVolume -DVolumeId 'volume-d' -SystemVolumeId 'volume-c'
Write-Host 'PASS: D drive differs from system volume'
Assert-Throws 'D drive aliases system volume' {
    Assert-DDriveIsNotSystemVolume -DVolumeId 'same-volume' -SystemVolumeId 'SAME-VOLUME'
}

Assert-DDriveRootAcl -Path 'D:\QQ-AI-Assistant'
Write-Host 'PASS: restricted runtime ACL'

$aclTestRoot = "D:\QQ-AI-Assistant\Temp\acl-tree-$([Guid]::NewGuid().ToString('N'))"
New-Item -ItemType Directory -Path $aclTestRoot | Out-Null
try {
    $security = Get-Acl -LiteralPath $aclTestRoot
    $security.SetAccessRuleProtection($true, $true)
    $security.AddAccessRule(
        [System.Security.AccessControl.FileSystemAccessRule]::new(
            [System.Security.Principal.SecurityIdentifier]::new(
                [System.Security.Principal.WellKnownSidType]::WorldSid,
                $null),
            [System.Security.AccessControl.FileSystemRights]::ReadAndExecute,
            [System.Security.AccessControl.InheritanceFlags]::ContainerInherit -bor
                [System.Security.AccessControl.InheritanceFlags]::ObjectInherit,
            [System.Security.AccessControl.PropagationFlags]::None,
            [System.Security.AccessControl.AccessControlType]::Allow))
    Set-Acl -LiteralPath $aclTestRoot -AclObject $security
    Assert-Throws 'protected child ACL' {
        Assert-DDriveManagedTreeAcl -Root 'D:\QQ-AI-Assistant'
    }
}
finally {
    if (Test-Path -LiteralPath $aclTestRoot) {
        [System.IO.Directory]::Delete($aclTestRoot, $true)
    }
}

Assert-DDriveManagedTreeAcl -Root 'D:\QQ-AI-Assistant'
Write-Host 'PASS: inherited managed-tree ACLs'

$junctionTestRoot = "D:\QQ-AI-Assistant\Temp\path-chain-$([Guid]::NewGuid().ToString('N'))"
$junctionPath = Join-Path $junctionTestRoot 'redirect'
New-Item -ItemType Directory -Path $junctionTestRoot | Out-Null
try {
    New-Item -ItemType Junction -Path $junctionPath -Target $PSScriptRoot | Out-Null
    Assert-Throws 'intermediate junction' {
        Assert-DDrivePathChain `
            -Root 'D:\QQ-AI-Assistant' `
            -Candidate (Join-Path $junctionPath 'outside.txt')
    }
}
finally {
    if (Test-Path -LiteralPath $junctionPath) {
        [System.IO.Directory]::Delete($junctionPath)
    }

    if (Test-Path -LiteralPath $junctionTestRoot) {
        Remove-Item -LiteralPath $junctionTestRoot
    }
}

if ($failures.Count -gt 0) {
    $failures | ForEach-Object { Write-Error $_ }
    exit 1
}

Write-Host 'All D-drive policy tests passed.'
