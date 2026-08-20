Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

function Assert-DDriveVolumeFacts {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)]
        [bool]$Present,

        [Parameter(Mandatory)]
        [int]$DriveType,

        [Parameter(Mandatory)]
        [string]$FileSystem,

        [Parameter(Mandatory)]
        [string]$HealthStatus,

        [Parameter(Mandatory)]
        [bool]$IsReady,

        [Parameter(Mandatory)]
        [UInt64]$FreeBytes,

        [Parameter(Mandatory)]
        [UInt64]$MinimumFreeBytes
    )

    if (-not $Present) {
        throw 'D: drive is not present.'
    }

    if ($DriveType -ne 3) {
        throw "D: must be a fixed local disk. Detected drive type: $DriveType."
    }

    if ($FileSystem -ne 'NTFS') {
        throw "D: must use NTFS. Detected: $FileSystem."
    }

    if ($HealthStatus -ne 'Healthy') {
        throw "D: must report Healthy. Detected: $HealthStatus."
    }

    if (-not $IsReady) {
        throw 'D: is not ready.'
    }

    if ($FreeBytes -lt $MinimumFreeBytes) {
        throw "D: has $FreeBytes free bytes; at least $MinimumFreeBytes are required."
    }
}

function Assert-DDriveRootFacts {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)]
        [bool]$IsDirectory,

        [Parameter(Mandatory)]
        [bool]$ReparsePoint,

        [Parameter(Mandatory)]
        [bool]$Writable
    )

    if (-not $IsDirectory) {
        throw 'Runtime root exists but is not a directory.'
    }

    if ($ReparsePoint) {
        throw 'Runtime root must not be a junction, symbolic link, or other reparse point.'
    }

    if (-not $Writable) {
        throw 'Runtime root is not writable.'
    }
}

function Assert-Sha512Match {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)]
        [string]$Expected,

        [Parameter(Mandatory)]
        [string]$Actual
    )

    $normalizedExpected = $Expected.Trim().ToLowerInvariant()
    $normalizedActual = $Actual.Trim().ToLowerInvariant()
    if ($normalizedExpected.Length -ne 128 -or $normalizedActual.Length -ne 128) {
        throw 'SHA-512 values must contain exactly 128 hexadecimal characters.'
    }

    if ($normalizedExpected -notmatch '^[0-9a-f]{128}$' -or $normalizedActual -notmatch '^[0-9a-f]{128}$') {
        throw 'SHA-512 values contain non-hexadecimal characters.'
    }

    if ($normalizedExpected -cne $normalizedActual) {
        throw "SHA-512 mismatch. Expected $normalizedExpected, got $normalizedActual."
    }
}

function Get-ApprovedAclSids {
    [CmdletBinding()]
    param()

    $currentUser = [System.Security.Principal.WindowsIdentity]::GetCurrent().User
    if ($null -eq $currentUser) {
        throw 'Could not resolve the current Windows user SID.'
    }

    @(
        $currentUser,
        [System.Security.Principal.SecurityIdentifier]::new(
            [System.Security.Principal.WellKnownSidType]::LocalSystemSid,
            $null),
        [System.Security.Principal.SecurityIdentifier]::new(
            [System.Security.Principal.WellKnownSidType]::BuiltinAdministratorsSid,
            $null)
    )
}

function Protect-DDriveRootAcl {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)]
        [string]$Path
    )

    $fullPath = [System.IO.Path]::GetFullPath($Path).TrimEnd('\')
    if ($fullPath -cne 'D:\QQ-AI-Assistant') {
        throw "Refusing to change ACL outside the fixed runtime root: $fullPath"
    }

    $acl = [System.Security.AccessControl.DirectorySecurity]::new()
    $acl.SetAccessRuleProtection($true, $false)
    $approvedSids = @(Get-ApprovedAclSids)
    $acl.SetOwner($approvedSids[0])

    $inheritance = [System.Security.AccessControl.InheritanceFlags]::ContainerInherit -bor `
        [System.Security.AccessControl.InheritanceFlags]::ObjectInherit
    $propagation = [System.Security.AccessControl.PropagationFlags]::None
    $allow = [System.Security.AccessControl.AccessControlType]::Allow

    foreach ($sid in $approvedSids) {
        $rule = [System.Security.AccessControl.FileSystemAccessRule]::new(
            $sid,
            [System.Security.AccessControl.FileSystemRights]::FullControl,
            $inheritance,
            $propagation,
            $allow)
        [void]$acl.AddAccessRule($rule)
    }

    Set-Acl -LiteralPath $fullPath -AclObject $acl
}

function Assert-DDriveRootAcl {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)]
        [string]$Path
    )

    $fullPath = [System.IO.Path]::GetFullPath($Path).TrimEnd('\')
    if ($fullPath -cne 'D:\QQ-AI-Assistant') {
        throw "Refusing to trust ACL outside the fixed runtime root: $fullPath"
    }

    $acl = Get-Acl -LiteralPath $fullPath
    if (-not $acl.AreAccessRulesProtected) {
        throw 'Runtime root must have inherited access rules disabled.'
    }

    $approvedSids = @(Get-ApprovedAclSids)
    $currentUserSid = $approvedSids[0]
    $ownerSid = ([System.Security.Principal.NTAccount]$acl.Owner).Translate(
        [System.Security.Principal.SecurityIdentifier])
    if ($ownerSid.Value -cne $currentUserSid.Value) {
        throw "Runtime root owner must be the current Windows user: $($ownerSid.Value)"
    }

    $approvedSidValues = [System.Collections.Generic.HashSet[string]]::new(
        [System.StringComparer]::OrdinalIgnoreCase)
    foreach ($sid in $approvedSids) {
        [void]$approvedSidValues.Add($sid.Value)
    }

    $approvedFullControl = [System.Collections.Generic.HashSet[string]]::new(
        [System.StringComparer]::OrdinalIgnoreCase)

    $rules = @($acl.Access)
    if ($rules.Count -ne $approvedSids.Count) {
        throw "Runtime root must contain exactly $($approvedSids.Count) canonical access rules."
    }

    $expectedInheritance = [System.Security.AccessControl.InheritanceFlags]::ContainerInherit -bor `
        [System.Security.AccessControl.InheritanceFlags]::ObjectInherit
    foreach ($rule in $rules) {
        $sid = $rule.IdentityReference.Translate(
            [System.Security.Principal.SecurityIdentifier])
        if (-not $approvedSidValues.Contains($sid.Value)) {
            throw "Unapproved trustee has access to runtime root: $($sid.Value)"
        }

        if ($rule.AccessControlType -ne [System.Security.AccessControl.AccessControlType]::Allow) {
            throw "Runtime root contains an unexpected deny rule for: $($sid.Value)"
        }

        if ($rule.IsInherited -or
            $rule.InheritanceFlags -ne $expectedInheritance -or
            $rule.PropagationFlags -ne [System.Security.AccessControl.PropagationFlags]::None) {
            throw "Runtime root trustee has non-canonical inheritance flags: $($sid.Value)"
        }

        if (($rule.FileSystemRights -band [System.Security.AccessControl.FileSystemRights]::FullControl) -eq
            [System.Security.AccessControl.FileSystemRights]::FullControl) {
            [void]$approvedFullControl.Add($sid.Value)
        }
        else {
            throw "Runtime root trustee lacks its canonical FullControl rule: $($sid.Value)"
        }
    }

    foreach ($requiredSid in $approvedSidValues) {
        if (-not $approvedFullControl.Contains($requiredSid)) {
            throw "Required trustee lacks FullControl on runtime root: $requiredSid"
        }
    }
}

function Assert-DDriveIsNotSystemVolume {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)]
        [string]$DVolumeId,

        [Parameter(Mandatory)]
        [string]$SystemVolumeId
    )

    if ([string]::IsNullOrWhiteSpace($DVolumeId) -or
        [string]::IsNullOrWhiteSpace($SystemVolumeId)) {
        throw 'Both D: and system volume identifiers must be available.'
    }

    if ($DVolumeId.Equals(
            $SystemVolumeId,
            [System.StringComparison]::OrdinalIgnoreCase)) {
        throw 'D: resolves to the same physical volume as the Windows system drive.'
    }
}

function Assert-DDrivePathChain {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)]
        [string]$Root,

        [Parameter(Mandatory)]
        [string]$Candidate
    )

    $normalizedRoot = [System.IO.Path]::GetFullPath($Root).TrimEnd('\')
    $normalizedCandidate = [System.IO.Path]::GetFullPath($Candidate).TrimEnd('\')
    $rootPrefix = $normalizedRoot + '\'
    if ($normalizedCandidate -ine $normalizedRoot -and
        -not $normalizedCandidate.StartsWith(
            $rootPrefix,
            [System.StringComparison]::OrdinalIgnoreCase)) {
        throw "Managed path escapes the fixed runtime root: $normalizedCandidate"
    }

    $rootItem = Get-Item -LiteralPath $normalizedRoot -Force -ErrorAction Stop
    if (($rootItem.Attributes -band [System.IO.FileAttributes]::ReparsePoint) -ne 0) {
        throw "Managed path contains a reparse point: $normalizedRoot"
    }

    if ($normalizedCandidate -ieq $normalizedRoot) {
        return
    }

    $relative = [System.IO.Path]::GetRelativePath(
        $normalizedRoot,
        $normalizedCandidate)
    $current = $normalizedRoot
    foreach ($segment in $relative.Split('\', [System.StringSplitOptions]::RemoveEmptyEntries)) {
        $current = Join-Path $current $segment
        if (-not (Test-Path -LiteralPath $current)) {
            continue
        }

        $item = Get-Item -LiteralPath $current -Force
        if (($item.Attributes -band [System.IO.FileAttributes]::ReparsePoint) -ne 0) {
            throw "Managed path contains a reparse point: $current"
        }
    }
}

function Assert-DDriveTreeHasNoReparse {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)]
        [string]$Root,

        [Parameter(Mandatory)]
        [string]$Tree
    )

    Assert-DDrivePathChain -Root $Root -Candidate $Tree
    if (-not (Test-Path -LiteralPath $Tree)) {
        return
    }

    $reparseItems = @(Get-ChildItem -LiteralPath $Tree -Recurse -Force -Attributes ReparsePoint)
    if ($reparseItems.Count -gt 0) {
        throw "Managed tree contains a reparse point: $($reparseItems[0].FullName)"
    }
}

Export-ModuleMember -Function `
    Assert-DDriveVolumeFacts, `
    Assert-DDriveRootFacts, `
    Assert-Sha512Match, `
    Protect-DDriveRootAcl, `
    Assert-DDriveRootAcl, `
    Assert-DDrivePathChain, `
    Assert-DDriveIsNotSystemVolume, `
    Assert-DDriveTreeHasNoReparse
