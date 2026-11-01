using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using QqAiAssistant.SecurityPolicy;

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
        return Inspect(directoryPath, CaptureInspectionContext());
    }

    /// <summary>
    /// Captures only identity comparison facts for one synchronous inspection.
    /// No path, attributes, access rules, or prior acceptance are cached here.
    /// </summary>
    [SupportedOSPlatform("windows10.0.19041")]
    internal static WindowsAclInspectionContext CaptureInspectionContext()
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 19041))
        {
            throw new PlatformNotSupportedException(
                "Windows 10 version 2004 or newer is required.");
        }

        using var identity = WindowsIdentity.GetCurrent();
        return new WindowsAclInspectionContext(identity.User ??
            throw new InvalidOperationException("The current Windows user SID is unavailable."));
    }

    [SupportedOSPlatform("windows10.0.19041")]
    internal static WindowsAclReport Inspect(string directoryPath, WindowsAclInspectionContext context)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directoryPath);
        ArgumentNullException.ThrowIfNull(context);

        var fullPath = Path.GetFullPath(directoryPath);
        var security = new DirectoryInfo(fullPath).GetAccessControl(
            AccessControlSections.Access | AccessControlSections.Owner);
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

            if (!context.IsApproved(sid))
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
            owner?.Equals(context.CurrentUser) is true,
            rules.Length == context.ApprovedTrusteeCount && context.HasAllApproved(canonicalSids),
            unapprovedTrustees);
    }

    [SupportedOSPlatform("windows10.0.19041")]
    public static WindowsManagedChildAclReport InspectManagedChild(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var context = CaptureInspectionContext();
        var fullPath = Path.GetFullPath(path);
        var attributes = File.GetAttributes(fullPath);
        if ((attributes & FileAttributes.ReparsePoint) != 0)
            return new WindowsManagedChildAclReport(fullPath, false, false, false, ["reparse-point"]);
        return InspectManagedChild(fullPath, (attributes & FileAttributes.Directory) != 0, context);
    }

    [SupportedOSPlatform("windows10.0.19041")]
    internal static WindowsManagedChildAclReport InspectManagedChild(string path, bool isDirectory,
        WindowsAclInspectionContext context)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentNullException.ThrowIfNull(context);

        var fullPath = Path.GetFullPath(path);
        FileSystemSecurity security;
        if (isDirectory)
        {
            security = new DirectoryInfo(fullPath).GetAccessControl(
                AccessControlSections.Access | AccessControlSections.Owner);
        }
        else
        {
            security = new FileInfo(fullPath).GetAccessControl(
                AccessControlSections.Access | AccessControlSections.Owner);
        }

        var decision = context.ManagedChildInspector.Inspect(fullPath, isDirectory, security);
        return new WindowsManagedChildAclReport(
            fullPath,
            decision.InheritanceEnabled, decision.OwnerIsCurrentUser,
            decision.CanonicalInheritedRulesPresent, decision.UnapprovedTrustees);
    }
}

/// <summary>Operation-local, immutable trust identities, never ACL acceptance results.</summary>
internal sealed class WindowsAclInspectionContext
{
    private readonly HashSet<SecurityIdentifier> _approved;

    internal WindowsAclInspectionContext(SecurityIdentifier currentUser)
    {
        CurrentUser = currentUser ?? throw new ArgumentNullException(nameof(currentUser));
        ManagedChildInspector = new ManagedChildAclInspector(currentUser);
        _approved =
        [
            currentUser,
            new(WellKnownSidType.LocalSystemSid, null),
            new(WellKnownSidType.BuiltinAdministratorsSid, null)
        ];
    }

    internal SecurityIdentifier CurrentUser { get; }
    internal ManagedChildAclInspector ManagedChildInspector { get; }
    internal int ApprovedTrusteeCount => _approved.Count;
    internal bool IsApproved(SecurityIdentifier sid) => _approved.Contains(sid);
    internal bool HasAllApproved(IReadOnlySet<SecurityIdentifier> canonicalSids) =>
        _approved.All(canonicalSids.Contains);
}
