using System.Security.AccessControl;
using System.Security.Principal;
using QqAiAssistant.Platform.Windows.Security;

namespace QqAiAssistant.Platform.Windows.Tests.Security;

public sealed class WindowsAclTests
{
    [Fact]
    public void Inspect_RejectsAnUnapprovedReadOnlyTrustee()
    {
        var directory = CreateTestDirectory();
        try
        {
            var security = CreateCanonicalAcl();
            security.AddAccessRule(new FileSystemAccessRule(
                new SecurityIdentifier(WellKnownSidType.WorldSid, null),
                FileSystemRights.ReadAndExecute,
                InheritanceFlags.ContainerInherit |
                InheritanceFlags.ObjectInherit,
                PropagationFlags.None,
                AccessControlType.Allow));
            new DirectoryInfo(directory).SetAccessControl(security);

            var report = WindowsAcl.Inspect(directory);

            Assert.False(report.IsAcceptable);
            Assert.NotEmpty(report.UnapprovedTrustees);
        }
        finally
        {
            Directory.Delete(directory);
        }
    }

    [Fact]
    public void Inspect_RejectsNonCanonicalInheritanceFlags()
    {
        var directory = CreateTestDirectory();
        try
        {
            var currentUser = WindowsIdentity.GetCurrent().User ??
                throw new InvalidOperationException("Current SID unavailable.");
            var security = CreateCanonicalAcl(skipCurrentUser: true);
            security.AddAccessRule(new FileSystemAccessRule(
                currentUser,
                FileSystemRights.FullControl,
                InheritanceFlags.None,
                PropagationFlags.None,
                AccessControlType.Allow));
            new DirectoryInfo(directory).SetAccessControl(security);

            Assert.False(WindowsAcl.Inspect(directory).IsAcceptable);
        }
        finally
        {
            Directory.Delete(directory);
        }
    }

    [Fact]
    public void InspectManagedChild_AcceptsAChildThatOnlyInheritsCanonicalRules()
    {
        var parent = CreateTestDirectory();
        var child = Path.Combine(parent, "child");
        try
        {
            new DirectoryInfo(parent).SetAccessControl(CreateCanonicalAcl());
            Directory.CreateDirectory(child);

            Assert.True(WindowsAcl.InspectManagedChild(child).IsAcceptable);
        }
        finally
        {
            Directory.Delete(parent, recursive: true);
        }
    }

    [Fact]
    public void InspectManagedChild_RejectsProtectedChildWithExtraTrustee()
    {
        var parent = CreateTestDirectory();
        var child = Path.Combine(parent, "child");
        try
        {
            new DirectoryInfo(parent).SetAccessControl(CreateCanonicalAcl());
            Directory.CreateDirectory(child);
            var childSecurity = new DirectoryInfo(child).GetAccessControl();
            childSecurity.SetAccessRuleProtection(
                isProtected: true,
                preserveInheritance: true);
            childSecurity.AddAccessRule(new FileSystemAccessRule(
                new SecurityIdentifier(WellKnownSidType.WorldSid, null),
                FileSystemRights.ReadAndExecute,
                InheritanceFlags.ContainerInherit |
                InheritanceFlags.ObjectInherit,
                PropagationFlags.None,
                AccessControlType.Allow));
            new DirectoryInfo(child).SetAccessControl(childSecurity);

            Assert.False(WindowsAcl.InspectManagedChild(child).IsAcceptable);
        }
        finally
        {
            Directory.Delete(parent, recursive: true);
        }
    }

    private static string CreateTestDirectory()
    {
        var path = Path.Combine(
            @"D:\QQ-AI-Assistant\Temp",
            $"acl-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(path);
        return path;
    }

    private static DirectorySecurity CreateCanonicalAcl(
        bool skipCurrentUser = false)
    {
        var currentUser = WindowsIdentity.GetCurrent().User ??
            throw new InvalidOperationException("Current SID unavailable.");
        var trustees = new List<SecurityIdentifier>
        {
            new(WellKnownSidType.LocalSystemSid, null),
            new(WellKnownSidType.BuiltinAdministratorsSid, null)
        };
        if (!skipCurrentUser)
        {
            trustees.Add(currentUser);
        }

        var security = new DirectorySecurity();
        security.SetOwner(currentUser);
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        foreach (var trustee in trustees)
        {
            security.AddAccessRule(new FileSystemAccessRule(
                trustee,
                FileSystemRights.FullControl,
                InheritanceFlags.ContainerInherit |
                InheritanceFlags.ObjectInherit,
                PropagationFlags.None,
                AccessControlType.Allow));
        }

        return security;
    }
}
