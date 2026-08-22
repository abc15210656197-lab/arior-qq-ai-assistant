using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;

namespace QqAiAssistant.Platform.Windows.Security;

public sealed record WindowsAclReport(
    string Path,
    bool InheritanceDisabled,
    bool OwnerIsCurrentUser,
    bool CanonicalRulesPresent,
    IReadOnlyList<string> UnapprovedTrustees)
{
    public bool IsAcceptable =>
        InheritanceDisabled &&
        OwnerIsCurrentUser &&
        CanonicalRulesPresent &&
        UnapprovedTrustees.Count == 0;
}

public sealed record WindowsManagedChildAclReport(
    string Path,
    bool InheritanceEnabled,
    bool OwnerIsCurrentUser,
    bool CanonicalInheritedRulesPresent,
    IReadOnlyList<string> UnapprovedTrustees)
{
    public bool IsAcceptable =>
        InheritanceEnabled &&
        OwnerIsCurrentUser &&
        CanonicalInheritedRulesPresent &&
        UnapprovedTrustees.Count == 0;
}

public static class WindowsAcl
{
    [SupportedOSPlatform("windows10.0.19041")]
    public static WindowsAclReport Inspect(string directoryPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directoryPath);

        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 19041))
        {
            throw new PlatformNotSupportedException(
                "Windows 10 version 2004 or newer is required.");
        }

        var fullPath = Path.GetFullPath(directoryPath);
        var security = new DirectoryInfo(fullPath).GetAccessControl(
            AccessControlSections.Access | AccessControlSections.Owner);
        var currentUser = WindowsIdentity.GetCurrent().User ??
            throw new InvalidOperationException("The current Windows user SID is unavailable.");
        var approved = new HashSet<SecurityIdentifier>
        {
            currentUser,
            new(WellKnownSidType.LocalSystemSid, null),
            new(WellKnownSidType.BuiltinAdministratorsSid, null)
        };
        var canonicalSids = new HashSet<SecurityIdentifier>();
        var unapprovedTrustees = new List<string>();
        var rules = security.GetAccessRules(
                includeExplicit: true,
                includeInherited: true,
                targetType: typeof(SecurityIdentifier))
            .OfType<FileSystemAccessRule>()
            .ToArray();
        var expectedInheritance =
            InheritanceFlags.ContainerInherit |
            InheritanceFlags.ObjectInherit;

        foreach (var rule in rules)
        {
            if (rule.IdentityReference is not SecurityIdentifier sid)
            {
                unapprovedTrustees.Add(rule.IdentityReference.Value);
                continue;
            }

            if (!approved.Contains(sid))
            {
                unapprovedTrustees.Add(sid.Value);
                continue;
            }

            if (rule.AccessControlType is AccessControlType.Allow &&
                !rule.IsInherited &&
                rule.InheritanceFlags == expectedInheritance &&
                rule.PropagationFlags == PropagationFlags.None &&
                (rule.FileSystemRights & FileSystemRights.FullControl) ==
                FileSystemRights.FullControl)
            {
                canonicalSids.Add(sid);
            }
            else
            {
                unapprovedTrustees.Add($"non-canonical:{sid.Value}");
            }
        }

        var owner = security.GetOwner(typeof(SecurityIdentifier)) as SecurityIdentifier;

        return new WindowsAclReport(
            fullPath,
            security.AreAccessRulesProtected,
            owner?.Equals(currentUser) is true,
            rules.Length == approved.Count && approved.All(canonicalSids.Contains),
            unapprovedTrustees);
    }

    [SupportedOSPlatform("windows10.0.19041")]
    public static WindowsManagedChildAclReport InspectManagedChild(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);

        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 19041))
        {
            throw new PlatformNotSupportedException(
                "Windows 10 version 2004 or newer is required.");
        }

        var fullPath = Path.GetFullPath(path);
        var isDirectory = Directory.Exists(fullPath);
        FileSystemSecurity security;
        if (isDirectory)
        {
            security = new DirectoryInfo(fullPath).GetAccessControl(
                AccessControlSections.Access | AccessControlSections.Owner);
        }
        else if (File.Exists(fullPath))
        {
            security = new FileInfo(fullPath).GetAccessControl(
                AccessControlSections.Access | AccessControlSections.Owner);
        }
        else
        {
            throw new FileNotFoundException("Managed ACL target does not exist.", fullPath);
        }

        var currentUser = WindowsIdentity.GetCurrent().User ??
            throw new InvalidOperationException("The current Windows user SID is unavailable.");
        var approved = CreateApprovedTrustees(currentUser);
        var canonicalSids = new HashSet<SecurityIdentifier>();
        var unapprovedTrustees = new List<string>();
        var rules = security.GetAccessRules(
                includeExplicit: true,
                includeInherited: true,
                targetType: typeof(SecurityIdentifier))
            .OfType<FileSystemAccessRule>()
            .ToArray();
        var expectedInheritance = isDirectory
            ? InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit
            : InheritanceFlags.None;

        foreach (var rule in rules)
        {
            if (rule.IdentityReference is not SecurityIdentifier sid ||
                !approved.Contains(sid))
            {
                unapprovedTrustees.Add(rule.IdentityReference.Value);
                continue;
            }

            if (rule.AccessControlType is AccessControlType.Allow &&
                rule.IsInherited &&
                rule.InheritanceFlags == expectedInheritance &&
                rule.PropagationFlags == PropagationFlags.None &&
                (rule.FileSystemRights & FileSystemRights.FullControl) ==
                FileSystemRights.FullControl)
            {
                canonicalSids.Add(sid);
            }
            else
            {
                unapprovedTrustees.Add($"non-canonical:{sid.Value}");
            }
        }

        var owner = security.GetOwner(typeof(SecurityIdentifier)) as SecurityIdentifier;
        return new WindowsManagedChildAclReport(
            fullPath,
            InheritanceEnabled: !security.AreAccessRulesProtected,
            OwnerIsCurrentUser: owner?.Equals(currentUser) is true,
            CanonicalInheritedRulesPresent:
                rules.Length == approved.Count && approved.All(canonicalSids.Contains),
            unapprovedTrustees);
    }

    private static HashSet<SecurityIdentifier> CreateApprovedTrustees(
        SecurityIdentifier currentUser) =>
        [
            currentUser,
            new(WellKnownSidType.LocalSystemSid, null),
            new(WellKnownSidType.BuiltinAdministratorsSid, null)
        ];
}
