#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.AccessControl;
using System.Security.Principal;
using QqAiAssistant.SecurityPolicy;

namespace QqAiAssistant.Build;

public static class ManagedAclScanner
{
    public static string? FindFirstViolation(string rootPath)
    {
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(rootPath));
        using var identity = WindowsIdentity.GetCurrent();
        var currentUser = identity.User ??
            throw new InvalidOperationException("Current Windows SID is unavailable.");
        var inspector = new ManagedChildAclInspector(currentUser);
        var options = new EnumerationOptions
        {
            RecurseSubdirectories = false,
            IgnoreInaccessible = false,
            AttributesToSkip = 0,
            ReturnSpecialDirectories = false
        };

        return ManagedTreeTraversal.FindFirstViolation(root,
            directory => ValidateDirectoryChain(directory, inspectAllAncestorAcls: false),
            directory => Directory.EnumerateFileSystemEntries(directory, "*", options),
            File.GetAttributes, InspectChild,
            allowTransientSplashMissing: true,
            validateTransientBoundary: () => ValidateDirectoryChain(ManagedChildAclInspector.SplashProfile,
                inspectAllAncestorAcls: true));

        bool InspectChild(string path, bool isDirectory)
        {
            FileSystemSecurity security = isDirectory
                ? new DirectoryInfo(path).GetAccessControl(AccessControlSections.Access | AccessControlSections.Owner)
                : new FileInfo(path).GetAccessControl(AccessControlSections.Access | AccessControlSections.Owner);
            return inspector.Inspect(path, isDirectory, security).IsAcceptable;
        }

        void ValidateDirectoryChain(string directory, bool inspectAllAncestorAcls)
        {
            var fullPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
            if (!fullPath.Equals(root, StringComparison.OrdinalIgnoreCase) &&
                !fullPath.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Managed directory escaped the scan root.");
            var current = root;
            InspectDirectory(current, isRoot: true, inspectAcl: inspectAllAncestorAcls ||
                fullPath.Equals(root, StringComparison.OrdinalIgnoreCase));
            foreach (var segment in Path.GetRelativePath(root, fullPath).Split(Path.DirectorySeparatorChar))
            {
                if (segment == ".") continue;
                current = Path.Combine(current, segment);
                InspectDirectory(current, isRoot: false, inspectAcl: inspectAllAncestorAcls);
            }
        }

        void InspectDirectory(string path, bool isRoot, bool inspectAcl)
        {
            try
            {
                var attributes = File.GetAttributes(path);
                if ((attributes & FileAttributes.ReparsePoint) != 0 || (attributes & FileAttributes.Directory) == 0)
                    throw new InvalidOperationException($"Managed path is not a real directory: {path}");
                // The walker rereads every queued leaf's owner/DACL. Do not
                // multiply ancestor ACL reads for each deep sibling directory.
                if (!inspectAcl) return;
                if (!isRoot)
                {
                    if (!InspectChild(path, true))
                        throw new InvalidOperationException($"Non-canonical managed child ACL: {path}");
                    return;
                }
                // The root has the protected explicit owner/SYSTEM/Admin template;
                // every descendant instead requires the shared inherited template.
                var security = new DirectoryInfo(path).GetAccessControl(AccessControlSections.Access | AccessControlSections.Owner);
                var approved = new HashSet<SecurityIdentifier>
                {
                    currentUser, new(WellKnownSidType.LocalSystemSid, null), new(WellKnownSidType.BuiltinAdministratorsSid, null)
                };
                var rules = security.GetAccessRules(true, true, typeof(SecurityIdentifier)).OfType<FileSystemAccessRule>().ToArray();
                if (!security.AreAccessRulesProtected || !currentUser.Equals(security.GetOwner(typeof(SecurityIdentifier))) ||
                    rules.Length != approved.Count || rules.Any(rule =>
                        rule.IdentityReference is not SecurityIdentifier sid || !approved.Remove(sid) || rule.IsInherited ||
                        rule.AccessControlType != AccessControlType.Allow ||
                        rule.InheritanceFlags != (InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit) ||
                        rule.PropagationFlags != PropagationFlags.None ||
                        (rule.FileSystemRights & FileSystemRights.FullControl) != FileSystemRights.FullControl) || approved.Count != 0)
                    throw new InvalidOperationException($"Non-canonical managed root ACL: {path}");
            }
            catch (Exception exception) when (ManagedSplashCachePolicy.IsMissingPath(exception) &&
                !ManagedSplashCachePolicy.IsTransientMissingDescendant(path, exception))
            {
                throw new InvalidOperationException($"Required managed directory disappeared: {path}", exception);
            }
        }
    }
}
