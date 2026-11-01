using System.Security.AccessControl;
using System.Security.Principal;
using QqAiAssistant.Platform.Windows.Security;
using QqAiAssistant.Platform.Windows.Tests.Storage;

namespace QqAiAssistant.Platform.Windows.Tests.Security;

[Collection(ManagedRuntimeTreeInspectionCollection.Name)]
public sealed class WindowsAclInspectionContextTests
{
    [Fact]
    public void ContextContainsOnlyTheCapturedUserAndTwoApprovedSystemTrustees()
    {
        var context = WindowsAcl.CaptureInspectionContext();
        using var identity = WindowsIdentity.GetCurrent();

        Assert.Equal(identity.User, context.CurrentUser);
        Assert.Equal(3, context.ApprovedTrusteeCount);
        Assert.True(context.IsApproved(context.CurrentUser));
        Assert.True(context.IsApproved(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null)));
        Assert.True(context.IsApproved(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null)));
        Assert.False(context.IsApproved(new SecurityIdentifier(WellKnownSidType.WorldSid, null)));
        Assert.NotSame(context, WindowsAcl.CaptureInspectionContext());
    }

    [Fact]
    public void SharedContextStillReadsChangedFileAndDirectoryAclsOnEveryCall()
    {
        // A tiny isolated fixture, never the production archive or a full-tree scan.
        var parent = Path.Combine(@"D:\QQ-AI-Assistant\Temp", $"acl-context-test-{Guid.NewGuid():N}");
        var directory = Path.Combine(parent, "child");
        var file = Path.Combine(parent, "child.bin");
        Directory.CreateDirectory(parent);
        try
        {
            var context = WindowsAcl.CaptureInspectionContext();
            var rootAcl = new DirectorySecurity();
            rootAcl.SetOwner(context.CurrentUser);
            rootAcl.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
            foreach (var trustee in new[] { context.CurrentUser,
                         new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
                         new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null) })
                rootAcl.AddAccessRule(new FileSystemAccessRule(trustee, FileSystemRights.FullControl,
                    InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
                    PropagationFlags.None, AccessControlType.Allow));
            new DirectoryInfo(parent).SetAccessControl(rootAcl);
            Directory.CreateDirectory(directory);
            using (File.Create(file)) { }

            Assert.True(WindowsAcl.Inspect(parent, context).IsAcceptable);
            Assert.True(WindowsAcl.InspectManagedChild(directory, isDirectory: true, context).IsAcceptable);
            Assert.True(WindowsAcl.InspectManagedChild(file, isDirectory: false, context).IsAcceptable);
            Assert.True(WindowsAcl.InspectManagedChild(file).IsAcceptable);

            var directoryAcl = new DirectoryInfo(directory).GetAccessControl();
            directoryAcl.SetAccessRuleProtection(isProtected: true, preserveInheritance: true);
            new DirectoryInfo(directory).SetAccessControl(directoryAcl);
            var fileAcl = new FileInfo(file).GetAccessControl();
            fileAcl.AddAccessRule(new FileSystemAccessRule(
                new SecurityIdentifier(WellKnownSidType.WorldSid, null), FileSystemRights.Read, AccessControlType.Allow));
            new FileInfo(file).SetAccessControl(fileAcl);

            Assert.False(WindowsAcl.InspectManagedChild(directory, isDirectory: true, context).IsAcceptable);
            Assert.False(WindowsAcl.InspectManagedChild(file, isDirectory: false, context).IsAcceptable);
            Assert.False(WindowsAcl.InspectManagedChild(file).IsAcceptable);
        }
        finally
        {
            if (File.Exists(file)) File.Delete(file);
            if (Directory.Exists(directory)) Directory.Delete(directory);
            Directory.Delete(parent);
        }
    }
}
