[CmdletBinding()]
param()

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

# One exported diagnostic configuration only. Never recurse, alter access rules,
# accept a caller-selected target/SID, or change any QQ data file.
$runtimeRoot = 'D:\QQ-AI-Assistant'
$configurationPath = 'D:\QQ-AI-Assistant\Temp\procmon-setup\configuration\ProcmonConfiguration.pmc'
$expectedWriteUtc = [DateTime]::Parse('2026-10-16T00:36:37.9037999Z',
    [Globalization.CultureInfo]::InvariantCulture,
    [Globalization.DateTimeStyles]::RoundtripKind)

try {
    $identity = [Security.Principal.WindowsIdentity]::GetCurrent()
    for ($directory = [IO.DirectoryInfo]::new([IO.Path]::GetDirectoryName($configurationPath));
        $null -ne $directory; $directory = $directory.Parent) {
        if (-not $directory.Exists -or ($directory.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
            throw 'Configuration ancestor verification failed.'
        }
    }
    $file = Get-Item -LiteralPath $configurationPath -Force
    if ($file.PSIsContainer -or ($file.Attributes -band [IO.FileAttributes]::ReparsePoint) -or
        $file.Length -ne 2967 -or $file.LastWriteTimeUtc -ne $expectedWriteUtc) {
        throw 'The exported configuration changed; repair refused.'
    }
    $rootAcl = Get-Acl -LiteralPath $runtimeRoot
    $expectedUserSid = $rootAcl.GetOwner([Security.Principal.SecurityIdentifier])
    if (-not $identity.User.Equals($expectedUserSid)) {
        throw 'The current Windows identity is not the runtime owner.'
    }
    $fileAcl = Get-Acl -LiteralPath $configurationPath
    if ($fileAcl.GetOwner([Security.Principal.SecurityIdentifier]).Value -cne 'S-1-5-32-544') {
        throw 'The file is not the observed administrator-owned export.'
    }
    $accessBefore = $fileAcl.GetSecurityDescriptorSddlForm([Security.AccessControl.AccessControlSections]::Access)
    $inheritanceBefore = $fileAcl.AreAccessRulesProtected
    $readGuard = [IO.File]::Open($configurationPath, [IO.FileMode]::Open,
        [IO.FileAccess]::Read, [IO.FileShare]::Read)
    try {
        $sha = [Security.Cryptography.SHA256]::Create()
        try { $hashBefore = [BitConverter]::ToString($sha.ComputeHash($readGuard)) }
        finally { $sha.Dispose() }

        $fileAcl.SetOwner($expectedUserSid)
        Set-Acl -LiteralPath $configurationPath -AclObject $fileAcl

        $after = Get-Acl -LiteralPath $configurationPath
        if (-not $after.GetOwner([Security.Principal.SecurityIdentifier]).Equals($expectedUserSid) -or
            $after.GetSecurityDescriptorSddlForm([Security.AccessControl.AccessControlSections]::Access) -cne $accessBefore -or
            $after.AreAccessRulesProtected -ne $inheritanceBefore) {
            throw 'Owner/access readback did not agree.'
        }
        $readGuard.Position = 0
        $sha = [Security.Cryptography.SHA256]::Create()
        try { $hashAfter = [BitConverter]::ToString($sha.ComputeHash($readGuard)) }
        finally { $sha.Dispose() }
        if ($hashBefore -cne $hashAfter) { throw 'Configuration bytes changed during repair.' }
    } finally { $readGuard.Dispose() }
    Write-Output 'Exact diagnostic configuration owner repaired; access rules and bytes unchanged.'
    exit 0
} catch {
    Write-Error 'Exact configuration owner repair did not complete; inspect owner metadata before retrying.'
    exit 1
}
