#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Threading;

namespace QqAiAssistant.SecurityPolicy;

/// <summary>Only browser-owned descendants may vanish during a live cache scan.</summary>
public static class ManagedSplashCachePolicy
{
    public static bool IsMissingPath(Exception exception) =>
        (exception is FileNotFoundException or DirectoryNotFoundException) &&
        (exception.HResult == unchecked((int)0x80070002) || exception.HResult == unchecked((int)0x80070003));

    public static bool IsTransientMissingDescendant(string path, Exception exception)
    {
        if (!IsMissingPath(exception) || string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path)) return false;
        var fullPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        return fullPath.StartsWith(ManagedChildAclInspector.SplashProfile + Path.DirectorySeparatorChar,
            StringComparison.OrdinalIgnoreCase);
    }
}

/// <summary>Shared live traversal; no file attributes or descriptor decisions are cached.</summary>
public static class ManagedTreeTraversal
{
    public static string? FindFirstViolation(string root, Action<string> validateDirectory,
        Func<string, IEnumerable<string>> enumerateChildren, Func<string, FileAttributes> readAttributes,
        Func<string, bool, bool> aclIsAcceptable, bool allowTransientSplashMissing = false,
        Action? validateTransientBoundary = null, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(root)) throw new ArgumentException("A managed root is required.", nameof(root));
        if (validateDirectory is null) throw new ArgumentNullException(nameof(validateDirectory));
        if (enumerateChildren is null) throw new ArgumentNullException(nameof(enumerateChildren));
        if (readAttributes is null) throw new ArgumentNullException(nameof(readAttributes));
        if (aclIsAcceptable is null) throw new ArgumentNullException(nameof(aclIsAcceptable));
        if (allowTransientSplashMissing && validateTransientBoundary is null)
            throw new ArgumentNullException(nameof(validateTransientBoundary));
        var normalizedRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        var pendingDirectories = new Stack<string>();
        pendingDirectories.Push(normalizedRoot);
        while (pendingDirectories.TryPop(out var directory))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var validatingTransientBoundary = false;
            try
            {
                // Ancestors and a queued directory are checked again before
                // enumeration, including directories replaced while queued.
                validateDirectory(directory);
                if (!string.Equals(directory, normalizedRoot, StringComparison.OrdinalIgnoreCase))
                {
                    var attributes = readAttributes(directory);
                    if ((attributes & FileAttributes.ReparsePoint) != 0)
                        return $"Managed path contains a reparse point: {directory}";
                    if ((attributes & FileAttributes.Directory) == 0)
                        return $"Managed directory changed to a file: {directory}";
                    if (!aclIsAcceptable(directory, true))
                        return $"Managed path has an untrusted owner or ACL: {directory}";
                }
                // This try also covers lazy GetEnumerator/MoveNext/Dispose
                // failures. A missing directory cannot hide a missing boundary:
                // the fixed root/Temp/profile are rechecked before any skip.
                foreach (var path in enumerateChildren(directory))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var fullPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
                    if (!string.Equals(Path.GetDirectoryName(fullPath), directory, StringComparison.OrdinalIgnoreCase))
                        return $"Managed tree enumeration escaped its directory: {fullPath}";
                    try
                    {
                        var attributes = readAttributes(fullPath);
                        if ((attributes & FileAttributes.ReparsePoint) != 0)
                            return $"Managed path contains a reparse point: {fullPath}";
                        var isDirectory = (attributes & FileAttributes.Directory) != 0;
                        if (!aclIsAcceptable(fullPath, isDirectory))
                            return $"Managed path has an untrusted owner or ACL: {fullPath}";
                        if (isDirectory) pendingDirectories.Push(fullPath);
                    }
                    catch (Exception exception) when (allowTransientSplashMissing &&
                        ManagedSplashCachePolicy.IsTransientMissingDescendant(fullPath, exception))
                    {
                        // A boundary failure must escape unchanged. In
                        // particular the outer lazy-enumeration handler must
                        // not retry and forgive it if an ancestor reappears.
                        validatingTransientBoundary = true;
                        validateTransientBoundary!();
                        validatingTransientBoundary = false;
                    }
                }
            }
            catch (Exception exception) when (!validatingTransientBoundary && allowTransientSplashMissing &&
                ManagedSplashCachePolicy.IsTransientMissingDescendant(directory, exception))
            {
                validateTransientBoundary!();
            }
        }
        return null;
    }
}

/// <summary>Pure descriptor inspection shared verbatim by runtime and PowerShell preflight.</summary>
public sealed class ManagedChildAclInspector
{
    public const string SplashProfile = @"D:\QQ-AI-Assistant\Temp\WebView2Splash";
    // Shared by the desktop host and the one-time cache repair operation.
    public const string RuntimeMutexName = @"Local\QqAiAssistant.ManagedRuntime";
    // Pinned to the observed WebView2 cache capability. Never accept arbitrary
    // capability SIDs or infer trust from a browser version/name prefix.
    public const string CacheCapabilitySid = "S-1-15-3-1024-383163529-2283503678-3996510087-3897825583-3293653302-8786444-1403901404-1483412307";
    private const int ModifySynchronize = 0x001301BF;
    private const int GenericModifyTemplate = unchecked((int)0xE0010000);
    private const int ExecuteOnly = 0x20;
    private readonly SecurityIdentifier _currentUser;
    private readonly HashSet<SecurityIdentifier> _approved;

    public ManagedChildAclInspector(SecurityIdentifier currentUser)
    {
        _currentUser = currentUser ?? throw new ArgumentNullException(nameof(currentUser));
        _approved = new HashSet<SecurityIdentifier>
        {
            currentUser,
            new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
            new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null)
        };
    }

    // No file or directory is read here. Callers must still reject reparse points,
    // validate ancestors, and fetch a fresh owner/DACL for every actual entry.
    public ManagedChildAclDecision Inspect(string path, bool isDirectory, FileSystemSecurity security)
    {
        if (string.IsNullOrWhiteSpace(path)) throw new ArgumentException("An ACL path is required.", nameof(path));
        if (security is null) throw new ArgumentNullException(nameof(security));
        var owner = security.GetOwner(typeof(SecurityIdentifier)) as SecurityIdentifier;
        var rules = security.GetAccessRules(true, true, typeof(SecurityIdentifier))
            .OfType<FileSystemAccessRule>().ToArray();
        var expectedInheritance = isDirectory ? InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit : InheritanceFlags.None;
        var canonical = new HashSet<SecurityIdentifier>();
        var canonicalCount = 0;
        var extras = new List<FileSystemAccessRule>();
        var invalid = new List<string>();
        foreach (var rule in rules)
        {
            if (rule.IdentityReference is SecurityIdentifier sid && _approved.Contains(sid))
            {
                if (rule.AccessControlType == AccessControlType.Allow && rule.IsInherited &&
                    rule.InheritanceFlags == expectedInheritance && rule.PropagationFlags == PropagationFlags.None &&
                    (rule.FileSystemRights & FileSystemRights.FullControl) == FileSystemRights.FullControl)
                {
                    canonical.Add(sid);
                    canonicalCount++;
                }
                else invalid.Add("non-canonical:" + sid.Value);
            }
            else extras.Add(rule);
        }
        if (!AllowsSplashExtras(path, isDirectory, extras))
            invalid.AddRange(extras.Select(rule => rule.IdentityReference.Value));
        return new ManagedChildAclDecision(!security.AreAccessRulesProtected, owner?.Equals(_currentUser) == true,
            canonicalCount == _approved.Count && _approved.SetEquals(canonical), invalid.ToArray());
    }

    private static bool AllowsSplashExtras(string path, bool isDirectory, IReadOnlyList<FileSystemAccessRule> extras)
    {
        if (extras.Count == 0) return true;
        if (!Path.IsPathFullyQualified(path)) return false;
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        var defaultProfile = Path.Combine(SplashProfile, "EBWebView", "Default");
        foreach (var leaf in new[] { "Cache", "Network", "Shared Dictionary" })
        {
            var boundary = Path.Combine(defaultProfile, leaf);
            var isBoundary = string.Equals(full, boundary, StringComparison.OrdinalIgnoreCase);
            if (!isBoundary && !full.StartsWith(boundary + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) continue;
            // The exact boundary may only be a directory. Its explicit two ACEs
            // become two inherited directory ACEs, or one inherited file ACE.
            if (isBoundary && !isDirectory) return false;
            if (extras.Any(rule => rule.IdentityReference.Value != CacheCapabilitySid ||
                rule.AccessControlType != AccessControlType.Allow || rule.IsInherited != !isBoundary)) return false;
            if (!isDirectory)
                return extras.Count == 1 && IsRule(extras[0], ModifySynchronize, InheritanceFlags.None, PropagationFlags.None);
            return extras.Count == 2 &&
                extras.Count(rule => IsRule(rule, ModifySynchronize, InheritanceFlags.None, PropagationFlags.None)) == 1 &&
                extras.Count(rule => IsRule(rule, GenericModifyTemplate,
                    InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.InheritOnly)) == 1;
        }
        if (isDirectory || extras.Count != 1) return false;
        var parent = Path.GetDirectoryName(full);
        if (!string.Equals(parent, Path.Combine(defaultProfile, "Local Storage", "leveldb"), StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(parent, Path.Combine(defaultProfile, "Session Storage"), StringComparison.OrdinalIgnoreCase)) return false;
        var execute = extras[0];
        // Chromium marks these direct storage files as non-executable. This is
        // the observed Everyone EXECUTE deny, not a grant to another trustee.
        return execute.IdentityReference.Value == "S-1-1-0" && execute.AccessControlType == AccessControlType.Deny &&
            !execute.IsInherited && IsRule(execute, ExecuteOnly, InheritanceFlags.None, PropagationFlags.None);
    }

    private static bool IsRule(FileSystemAccessRule rule, int mask, InheritanceFlags inheritance, PropagationFlags propagation) =>
        (int)rule.FileSystemRights == mask && rule.InheritanceFlags == inheritance && rule.PropagationFlags == propagation;
}

public sealed class ManagedChildAclDecision
{
    public ManagedChildAclDecision(bool inheritanceEnabled, bool ownerIsCurrentUser, bool canonicalInheritedRulesPresent,
        IReadOnlyList<string> unapprovedTrustees)
    {
        InheritanceEnabled = inheritanceEnabled; OwnerIsCurrentUser = ownerIsCurrentUser;
        CanonicalInheritedRulesPresent = canonicalInheritedRulesPresent; UnapprovedTrustees = unapprovedTrustees;
    }
    public bool InheritanceEnabled { get; }
    public bool OwnerIsCurrentUser { get; }
    public bool CanonicalInheritedRulesPresent { get; }
    public IReadOnlyList<string> UnapprovedTrustees { get; }
    public bool IsAcceptable => InheritanceEnabled && OwnerIsCurrentUser && CanonicalInheritedRulesPresent && UnapprovedTrustees.Count == 0;
}
