#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.AccessControl;
using System.Security.Principal;

namespace QqAiAssistant.Build;

public static class ManagedAclScanner
{
    public static string? FindFirstViolation(string rootPath)
    {
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(rootPath));
        var currentUser = WindowsIdentity.GetCurrent().User ??
            throw new InvalidOperationException("Current Windows SID is unavailable.");
        var approved = new HashSet<SecurityIdentifier>
        {
            currentUser,
            new(WellKnownSidType.LocalSystemSid, null),
            new(WellKnownSidType.BuiltinAdministratorsSid, null)
        };
        var directories = new Stack<string>();
        directories.Push(root);
        var options = new EnumerationOptions
        {
            RecurseSubdirectories = false,
            IgnoreInaccessible = false,
            AttributesToSkip = 0,
            ReturnSpecialDirectories = false
        };

        while (directories.TryPop(out var directory))
        {
            foreach (var path in Directory.EnumerateFileSystemEntries(
                         directory,
                         "*",
                         options))
            {
                var attributes = File.GetAttributes(path);
                if ((attributes & FileAttributes.ReparsePoint) != 0)
                {
                    return $"reparse point: {path}";
                }

                var isDirectory = (attributes & FileAttributes.Directory) != 0;
                FileSystemSecurity security = isDirectory
                    ? new DirectoryInfo(path).GetAccessControl(
                        AccessControlSections.Access | AccessControlSections.Owner)
                    : new FileInfo(path).GetAccessControl(
                        AccessControlSections.Access | AccessControlSections.Owner);
                var owner = security.GetOwner(
                    typeof(SecurityIdentifier)) as SecurityIdentifier;
                if (owner is null || !currentUser.Equals(owner))
                {
                    return $"unexpected owner: {path}";
                }
                if (security.AreAccessRulesProtected)
                {
                    return $"protected child ACL: {path}";
                }

                var rules = security.GetAccessRules(
                        includeExplicit: true,
                        includeInherited: true,
                        targetType: typeof(SecurityIdentifier))
                    .OfType<FileSystemAccessRule>()
                    .ToArray();
                if (rules.Length != approved.Count)
                {
                    return $"unexpected rule count: {path}";
                }

                var expectedInheritance = isDirectory
                    ? InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit
                    : InheritanceFlags.None;
                var seen = new HashSet<SecurityIdentifier>();
                foreach (var rule in rules)
                {
                    if (rule.IdentityReference is not SecurityIdentifier sid ||
                        !approved.Contains(sid) ||
                        rule.AccessControlType != AccessControlType.Allow ||
                        !rule.IsInherited ||
                        rule.InheritanceFlags != expectedInheritance ||
                        rule.PropagationFlags != PropagationFlags.None ||
                        (rule.FileSystemRights & FileSystemRights.FullControl) !=
                        FileSystemRights.FullControl)
                    {
                        return $"non-canonical rule: {path}";
                    }

                    seen.Add(sid);
                }

                if (!approved.SetEquals(seen))
                {
                    return $"missing inherited trustee: {path}";
                }

                if (isDirectory)
                {
                    directories.Push(path);
                }
            }
        }

        return null;
    }
}
