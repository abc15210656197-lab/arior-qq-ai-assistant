using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using QqAiAssistant.App.Presentation;
using QqAiAssistant.App.Services;
using QqAiAssistant.App.Services.Attachments;
using QqAiAssistant.Contracts.Messages;
using QqAiAssistant.Platform.Windows.Security;
using QqAiAssistant.Platform.Windows.Storage;
using Xunit.Abstractions;

namespace QqAiAssistant.App.Tests.Services;

public sealed class RetainedQqPdfFactAttribute : FactAttribute
{
    public RetainedQqPdfFactAttribute()
    {
        if (Environment.GetEnvironmentVariable("QQAI_RUN_RETAINED_QQ_PDF") != "1")
            Skip = "Explicit opt-in is required to check an existing QQ PDF from the local archive.";
    }
}

/// <summary>Read-only archive validation with one explicit copy under the managed temporary directory.</summary>
public sealed class RetainedQqPdfLiveDiagnosticTests(ITestOutputHelper output)
{
    [RetainedQqPdfFact]
    public async Task ARealRetainedQqGroupPdfParsesAndOpensAsAnIdenticalLocalFile()
    {
        var stage = "runtime";
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        var token = deadline.Token;
        try
        {
            var runtime = WindowsStorageProbe.RunForManagedApplication(AppContext.BaseDirectory, token);
            stage = "readonly_archive";
            var database = Path.Combine(runtime.Database, "messages.db");
            var keyPath = Path.Combine(runtime.State, "archive-key.dpapi");
            foreach (var path in new[] { database, keyPath })
            {
                ManagedPathGuard.ValidateExistingPathChain(runtime.Layout, path);
                if (!File.Exists(path) || !WindowsAcl.InspectManagedChild(path).IsAcceptable) throw new InvalidDataException();
            }
            using var connection = OpenReadOnly(database, keyPath);
            var account = connection.Query("SELECT account_id FROM archive_account WHERE singleton=1").Single()[0];
            if (string.IsNullOrWhiteSpace(account)) throw new InvalidDataException();

            stage = "find_retained_group_pdf";
            var originals = new ProtectedArtifactStore(runtime, ProtectedArtifactArea.OriginalAttachments);
            var candidates = connection.Query("""
                SELECT id, blob_id, original_bytes, manifest, source_position
                FROM attachment_library
                WHERE account_id=? AND blob_id IS NOT NULL AND original_bytes>0
                  AND instr(lower(manifest), '"format":"pdf"')>0
                  AND instr(manifest, '"SourceMessageId":"')>0
                ORDER BY original_bytes, id
                LIMIT 128
                """, account);
            var retained = FindRetainedPdf();
            if (retained is null)
            {
                stage = "no_retained_qq_group_pdf";
                throw new InvalidDataException();
            }

            var (id, blob, length, info, message, reference) = retained.Value;
            stage = "encrypted_original";
            using var original = originals.OpenOriginal(blob, token);
            if (original.Length != length) throw new InvalidDataException();
            var hash = await SHA256.HashDataAsync(original, token);
            var expectedBlob = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
                account + "\nraw\n" + Convert.ToHexString(hash))));
            if (!string.Equals(blob, expectedBlob, StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException();

            stage = "parse_local_pdf";
            original.Position = 0;
            var parsed = await new LocalAttachmentParser().ParseAsync(original, info.DisplayName, token);
            if (parsed.Format != "pdf") throw new InvalidDataException();
            var textCharacters = parsed.Units.Sum(unit => (long)unit.Text.Length);
            var renderedPage = false;
            if (textCharacters == 0)
            {
                stage = "render_scan_page";
                if (!parsed.HasUnreadVisuals) throw new InvalidDataException();
                original.Position = 0;
                var page = await AttachmentPdfPageReader.PrepareAsync(info, original, 1, token, message.MessageId);
                using var image = page.Image;
                renderedPage = page.PageCount >= 1 && page.Page == 1 && image.EncodedBytes.Length > 0;
                if (!renderedPage) throw new InvalidDataException();
            }

            stage = "materialize_local_copy";
            var store = new OpenedAttachmentStore(runtime);
            var pathToOpen = await store.MaterializeAsync("retained-qq-pdf-diagnostic\n" + Guid.NewGuid().ToString("N"),
                info.DisplayName, original, VerifySource, token);
            var openedRoot = Path.Combine(runtime.Temp, "OpenedAttachments") + Path.DirectorySeparatorChar;
            if (!pathToOpen.StartsWith(openedRoot, StringComparison.OrdinalIgnoreCase) || Path.GetFileName(pathToOpen) != info.DisplayName)
                throw new InvalidDataException();
            stage = "verify_opened_pdf_bytes";
            await using var copy = File.OpenRead(pathToOpen);
            var copiedHash = await SHA256.HashDataAsync(copy, token);
            if (copy.Length != length || !CryptographicOperations.FixedTimeEquals(hash, copiedHash)) throw new InvalidDataException();
            output.WriteLine(JsonSerializer.Serialize(new { Source = "retained_qq_group_pdf", ArchiveReadOnly = true,
                CandidateCount = candidates.Count, Bytes = length, ParsedUnits = parsed.Units.Count, TextCharacters = textCharacters,
                RenderedScanPage = renderedPage, OriginalNameMatches = true, OriginalHashMatches = true,
                LocalCopyUnderManagedTemp = true, QqContacted = false, ShellLaunched = false }));

            (string Id, string Blob, long Length, AttachmentDocumentInfo Info, CanonicalMessage Message,
                PresentationAttachment Reference)? FindRetainedPdf()
            {
                foreach (var row in candidates)
                {
                    token.ThrowIfCancellationRequested();
                    if (row is not [string assetId, string blobId, string bytes, string manifest, var position] ||
                        !long.TryParse(bytes, NumberStyles.None, CultureInfo.InvariantCulture, out var originalBytes) ||
                        JsonSerializer.Deserialize<AttachmentDocumentInfo>(manifest) is not { } item || item.Id != assetId ||
                        item.SourceMessageId is not { Length: > 0 } sourceId || item.Format != "pdf" ||
                        !string.Equals(Path.GetExtension(item.DisplayName), ".pdf", StringComparison.OrdinalIgnoreCase) ||
                        item.DisplayName != OpenedAttachmentStore.SafeFileName(item.DisplayName)) continue;
                    var archived = ReadMessage(sourceId);
                    if (archived is null || archived.Conversation is not { Kind: ConversationKind.Group } owner || owner.AccountId != account) continue;
                    var exact = new PresentationAttachment(sourceId, position is null ? null : int.Parse(position, CultureInfo.InvariantCulture),
                        item.DisplayName, IsImage: false);
                    if (LiveDesktopSession.MatchAnswerAttachment(archived, exact) is null || !originals.Contains(blobId)) continue;
                    return (assetId, blobId, originalBytes, item, archived, exact);
                }
                return null;
            }

            CanonicalMessage? ReadMessage(string sourceId)
            {
                var row = connection.Query("SELECT payload FROM messages WHERE id=?", sourceId).SingleOrDefault();
                return row?[0] is { } payload ? StoredMessageCodec.Decode(payload) : null;
            }

            void VerifySource()
            {
                token.ThrowIfCancellationRequested();
                var current = ReadMessage(message.MessageId);
                if (current is null || current.Conversation != message.Conversation || current.ServerTimestampUtc != message.ServerTimestampUtc ||
                    LiveDesktopSession.MatchAnswerAttachment(current, reference) is null ||
                    connection.Query("SELECT 1 FROM attachment_library WHERE account_id=? AND id=? AND blob_id=?",
                        account, id, blob).Count != 1) throw new InvalidDataException();
            }
        }
        catch (Exception failure)
        {
            var category = failure is AttachmentReadException attachment ? attachment.Code : failure.GetType().Name;
            throw new Xunit.Sdk.XunitException($"Retained QQ PDF diagnostic failed; stage={stage}; category={category}.");
        }
    }

    private static EncryptedSqliteConnection OpenReadOnly(string database, string keyPath)
    {
        using var protectedKeyFile = File.OpenRead(keyPath);
        if (protectedKeyFile.Length is < 32 or > 4096) throw new InvalidDataException();
        var protectedKey = new byte[(int)protectedKeyFile.Length];
        byte[]? key = null;
        try
        {
            protectedKeyFile.ReadExactly(protectedKey);
            key = WindowsProtectedSecret.Unprotect(protectedKey);
            return new EncryptedSqliteConnection(database, key, readOnly: true);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(protectedKey);
            if (key is not null) CryptographicOperations.ZeroMemory(key);
        }
    }
}
