using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using QqAiAssistant.Core.Storage;
using QqAiAssistant.Platform.Windows.Security;

namespace QqAiAssistant.Platform.Windows.Storage;

/// <summary>Creates a verified local copy for an explicit open or reveal action.</summary>
public sealed class OpenedAttachmentStore(VerifiedRuntimeLayout runtime)
{
    private const int BufferSize = 64 * 1024;
    private const int MaximumNameLength = 144;
    private static readonly char[] InvalidNameCharacters = Path.GetInvalidFileNameChars();
    // Temporary plaintext copies must not latch the primary archive write gate on transient AV/viewer I/O errors.
    private readonly StorageWriteGate _writeGate = runtime.CreateIsolatedWriteGate();

    private int _swept;

    // A copy made for "open" is decrypted plaintext. It must outlive the viewer that opened it, so it is not removed
    // right away; copies not touched for a day are removed (once per run). A file still open elsewhere is skipped.
    private void SweepOldCopies(string root)
    {
        if (Interlocked.Exchange(ref _swept, 1) != 0) return;
        try
        {
            CheckPath(root);
            if (!Directory.Exists(root)) return;
            var cutoff = DateTime.UtcNow.AddDays(-1);
            foreach (var folder in Directory.EnumerateDirectories(root))
                if (Directory.GetLastWriteTimeUtc(folder) < cutoff)
                    try
                    {
                        CheckPath(folder);
                        Directory.Delete(folder, recursive: true);
                    }
                    catch (Exception error) when (error is IOException or UnauthorizedAccessException or StoragePreflightException) { }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or StoragePreflightException) { }
    }

    public async Task<string> MaterializeAsync(string sourceIdentity, string originalName, Stream original,
        Action verifySource, CancellationToken token)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceIdentity);
        ArgumentNullException.ThrowIfNull(original);
        ArgumentNullException.ThrowIfNull(verifySource);
        if (!original.CanRead || !original.CanSeek || original.Length <= 0)
            throw new InvalidDataException("The original attachment is not a readable snapshot.");

        token.ThrowIfCancellationRequested();
        verifySource();
        var length = original.Length;
        original.Position = 0;
        var digest = await SHA256.HashDataAsync(original, token).ConfigureAwait(false);
        original.Position = 0;
        var key = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(
            sourceIdentity + "\n" + Convert.ToHexString(digest))));
        var name = SafeFileName(originalName);
        var root = Path.Combine(runtime.Temp, "OpenedAttachments");
        SweepOldCopies(root);
        var candidate = await FindCopyAsync().ConfigureAwait(false);
        if (candidate.Exists)
        {
            token.ThrowIfCancellationRequested();
            verifySource();
            return candidate.Path;
        }

        return await _writeGate.ExecuteAsync<string>(StorageWriteKind.Attachment, length, async cancellation =>
        {
            verifySource();
            candidate = await FindCopyAsync().ConfigureAwait(false);
            if (candidate.Exists)
            {
                cancellation.ThrowIfCancellationRequested();
                verifySource();
                return candidate.Path;
            }

            var folder = Path.GetDirectoryName(candidate.Path)!;
            ManagedPathGuard.CreateDirectory(runtime.Layout, folder);
            var pending = Path.Combine(folder, $".arior-{Guid.NewGuid():N}.pending");
            var pendingCreated = false;
            try
            {
                CheckPath(pending);
                await using (var output = new FileStream(pending, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                    BufferSize, FileOptions.Asynchronous | FileOptions.SequentialScan))
                {
                    pendingCreated = true;
                    await original.CopyToAsync(output, BufferSize, cancellation).ConfigureAwait(false);
                    if (output.Length != length) throw new InvalidDataException("The attachment snapshot changed during copying.");
                    await output.FlushAsync(cancellation).ConfigureAwait(false);
                }

                cancellation.ThrowIfCancellationRequested();
                verifySource();
                CheckPath(pending);
                CheckPath(candidate.Path);
                File.Move(pending, candidate.Path);
                pendingCreated = false;
                CheckPath(candidate.Path);
                return candidate.Path;
            }
            finally
            {
                if (pendingCreated)
                {
                    try { CheckPath(pending); File.Delete(pending); }
                    catch (Exception error) when (error is IOException or UnauthorizedAccessException or StoragePreflightException)
                    { /* Leave an unexpectedly changed path untouched. */ }
                }
            }
        }, token).ConfigureAwait(false);

        async Task<(string Path, bool Exists)> FindCopyAsync()
        {
            for (var attempt = 0; attempt < 32; attempt++)
            {
                token.ThrowIfCancellationRequested();
                var folder = attempt == 0 ? key : key + "-" + attempt.ToString(CultureInfo.InvariantCulture);
                var path = Path.Combine(root, folder, name);
                CheckPath(path);
                if (!Path.Exists(path)) return (path, false);
                if (!File.Exists(path)) continue;

                try
                {
                    await using var cached = new FileStream(path, FileMode.Open, FileAccess.Read,
                        FileShare.Read, BufferSize, FileOptions.Asynchronous | FileOptions.SequentialScan);
                    if (cached.Length != length) continue;
                    var cachedDigest = await SHA256.HashDataAsync(cached, token).ConfigureAwait(false);
                    if (digest.AsSpan().SequenceEqual(cachedDigest)) return (path, true);
                }
                catch (IOException) { /* An open or edited copy does not prevent making another. */ }
            }
            throw new InvalidDataException("The attachment has too many conflicting local copies.");
        }
    }

    private void CheckPath(string path)
    {
        ManagedPathGuard.ValidateExistingPathChain(runtime.Layout, path);
        if (!WindowsAcl.Inspect(runtime.Root).IsAcceptable)
            throw new UnauthorizedAccessException("The managed attachment folder is unavailable.");
        for (var current = path; !current.Equals(runtime.Root, StringComparison.OrdinalIgnoreCase);
             current = Path.GetDirectoryName(current)!)
        {
            if (Path.Exists(current) && !WindowsAcl.InspectManagedChild(current).IsAcceptable)
                throw new UnauthorizedAccessException("The managed attachment path is unavailable.");
        }
    }

    internal static string SafeFileName(string originalName)
    {
        ArgumentNullException.ThrowIfNull(originalName);
        var leaf = originalName.AsSpan()[(originalName.AsSpan().LastIndexOfAny('\\', '/') + 1)..];
        var builder = new StringBuilder(leaf.Length);
        foreach (var character in leaf)
            builder.Append(InvalidNameCharacters.Contains(character) || char.IsControl(character) ||
                char.GetUnicodeCategory(character) == UnicodeCategory.Format ? '_' : character);
        var name = builder.ToString().Trim().TrimEnd(' ', '.');
        if (name.Length == 0) return "QQ附件";
        var deviceName = name.Split('.', 2)[0].TrimEnd().ToUpperInvariant();
        if (deviceName is "CON" or "PRN" or "AUX" or "NUL" or "CONIN$" or "CONOUT$" ||
            deviceName.Length == 4 && (deviceName.StartsWith("COM", StringComparison.Ordinal) ||
                deviceName.StartsWith("LPT", StringComparison.Ordinal)) &&
                (char.IsAsciiDigit(deviceName[3]) || deviceName[3] is '¹' or '²' or '³')) name = "_" + name;
        if (name.Length <= MaximumNameLength) return name;

        var extension = Path.GetExtension(name);
        var stem = Path.GetFileNameWithoutExtension(name);
        if (extension.Length > 20) extension = string.Empty;
        var limit = Math.Min(MaximumNameLength - extension.Length, stem.Length);
        if (limit > 0 && char.IsHighSurrogate(stem[limit - 1])) limit--;
        var shortened = stem[..limit].TrimEnd(' ', '.');
        return (shortened.Length == 0 ? "QQ附件" : shortened) + extension;
    }
}
