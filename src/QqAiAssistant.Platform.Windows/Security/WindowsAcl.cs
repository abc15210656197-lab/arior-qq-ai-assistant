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
}
