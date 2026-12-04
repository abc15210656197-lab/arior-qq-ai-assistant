using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using QqAiAssistant.Contracts.Messages;
using QqAiAssistant.Contracts.Sources;
using QqAiAssistant.Core.Storage;
using QqAiAssistant.Platform.Windows.Storage;
using QqAiAssistant.Search.Authorization;

namespace QqAiAssistant.Platform.Windows.Tests.Storage;

public sealed class EncryptedAttachmentTests
{
    private static readonly string Id = new('A', 64);

    [Fact]
    public void AVisualStatusCacheSurvivesReopenWithoutInventingTextOrTextOffsets()
    {
        using var fixture = new Fixture();
        var manifest = VisualStatusManifest();
        var payload = VisualStatusPayload();
        using (var archive = fixture.Open())
        {
            archive.BindAccount("10001");
            archive.SaveAttachment("10001", Id, null, manifest, [new(1, payload, IsStatusOnly: true)]);
        }
        using var reopened = fixture.Open();
        var unit = Assert.Single(reopened.ReadAttachmentUnits("10001", Id));
        Assert.True(unit.IsStatusOnly);
        Assert.Equal(0, unit.StartOffset);
        Assert.Equal(0, unit.TextLength);
        Assert.Equal(string.Empty, JsonNode.Parse(unit.Payload)!["Text"]!.GetValue<string>());
        Assert.Equal(unit, reopened.ReadAttachmentAtOffset("10001", Id, 0));
        Assert.Null(reopened.ReadAttachmentAtOffset("10001", Id, 1));
        Assert.Equal(manifest, reopened.ReadAttachmentInfo("10001", Id)!.Manifest);
    }

    [Theory]
    [InlineData("payload_text")]
    [InlineData("payload_visuals")]
    [InlineData("payload_status")]
    [InlineData("payload_ocr")]
    [InlineData("manifest_format")]
    [InlineData("manifest_characters")]
    [InlineData("manifest_status")]
    [InlineData("manifest_units")]
    public void InvalidVisualStatusCannotUseTheZeroLengthException(string change)
    {
        using var fixture = new Fixture(); using var archive = fixture.Open(); archive.BindAccount("10001");
        var manifest = JsonNode.Parse(VisualStatusManifest())!;
        var payload = JsonNode.Parse(VisualStatusPayload())!;
        switch (change)
        {
            case "payload_text": payload["Text"] = "invented content"; break;
            case "payload_visuals": payload["HasUnreadVisuals"] = false; break;
            case "payload_status": payload["IsStatusOnly"] = false; break;
            case "payload_ocr": payload["IsOcr"] = true; break;
            case "manifest_format": manifest["Format"] = "txt"; break;
            case "manifest_characters": manifest["TextCharacters"] = 1; break;
            case "manifest_status": manifest["IsStatusOnly"] = false; break;
            case "manifest_units": manifest["UnitCount"] = 2; break;
        }
        Assert.Throws<ArgumentException>(() => archive.SaveAttachment("10001", Id, null, manifest.ToJsonString(),
            [new(1, payload.ToJsonString(), IsStatusOnly: true)]));
        Assert.Null(archive.ReadAttachmentInfo("10001", Id));
    }

    [Fact]
    public void OrdinaryEmptyTextStillCannotBeSavedAsACompletedCache()
    {
        using var fixture = new Fixture(); using var archive = fixture.Open(); archive.BindAccount("10001");
        Assert.Throws<ArgumentException>(() => archive.SaveAttachment("10001", Id, null, VisualStatusManifest(),
            [new(1, VisualStatusPayload())]));
        Assert.Null(archive.ReadAttachmentInfo("10001", Id));
    }

    private static string VisualStatusManifest() => JsonSerializer.Serialize(new
    { Id, Format = "pdf", UnitCount = 1, TextCharacters = 0, HasUnreadVisuals = true, IsStatusOnly = true });
    private static string VisualStatusPayload() => JsonSerializer.Serialize(new
    { Number = 1, Locator = "Visual status only", Text = string.Empty, IsOcr = false, HasUnreadVisuals = true, IsStatusOnly = true });

    [Fact]
    public void ChunksSurviveReopenWithoutPlaintextAndOffsetsAreBounded()
    {
        using var fixture = new Fixture();
        using (var archive = fixture.Open())
        {
            archive.BindAccount("10001");
            archive.SaveAttachment("10001", Id, null, "synthetic manifest", [new(1, "SYNTHETIC_ATTACHMENT_SECRET_7C6E", 0, 5), new(2, "second", 5, 3)]);
        }
        using (var archive = fixture.Open())
        {
            Assert.Equal(2, archive.ReadAttachmentInfo("10001", Id)!.UnitCount);
            Assert.Single(archive.ReadAttachmentUnits("10001", Id, 1, 1));
            Assert.Equal(2, archive.ReadAttachmentAtOffset("10001", Id, 5)!.Number);
            Assert.Null(archive.ReadAttachmentAtOffset("10001", Id, 9));
            Assert.ThrowsAny<Exception>(() => archive.ReadAttachmentInfo("10002", Id));
        }
        Assert.DoesNotContain("SYNTHETIC_ATTACHMENT_SECRET_7C6E", Encoding.UTF8.GetString(File.ReadAllBytes(fixture.PathName)), StringComparison.Ordinal);
    }

    [Fact]
    public void FailedValidationOrIdentityConflictDoesNotReplaceACompletedCache()
    {
        using var fixture = new Fixture(); using var archive = fixture.Open(); archive.BindAccount("10001");
        archive.SaveAttachment("10001", Id, null, "manifest", [new(1, "first", 0, 5)]);
        Assert.Throws<InvalidDataException>(() => archive.SaveAttachment("10001", Id, null, "changed", [new(1, "changed", 0, 7)]));
        Assert.Throws<ArgumentException>(() => archive.SaveAttachment("10001", new string('B', 64), null, "manifest", [new(1, "first", 1, 5)]));
        Assert.Throws<ArgumentException>(() => archive.SaveAttachment("10001", "bad/path", null, "manifest", [new(1, "first", 0, 5)]));
        Assert.Equal("first", Assert.Single(archive.ReadAttachmentUnits("10001", Id)).Payload);
    }

    [Fact]
    public void QqAttachmentCannotClaimAnAbsentOriginalMessage()
    {
        using var fixture = new Fixture(); using var archive = fixture.Open(); archive.BindAccount("10001");
        Assert.Throws<InvalidDataException>(() => archive.SaveAttachment("10001", Id, "absent", "manifest", [new(1, "first", 0, 5)]));
        Assert.Null(archive.ReadAttachmentInfo("10001", Id));
    }

    [Fact]
    public void ClearLibraryParsedTextRetainsOriginalMetadataAndMakesNoPhysicalShrinkClaim()
    {
        using var fixture = new Fixture();
        var blobId = new string('D', 64);
        const string manifest = "SYNTHETIC_LIBRARY_MANIFEST_RETAINED";
        const string payload = "SYNTHETIC_LIBRARY_PARSED_TEXT";
        DateTimeOffset? importedAt;
        using (var archive = fixture.Open())
        {
            archive.BindAccount("10001");
            archive.SaveAttachment("10001", Id, null, manifest, [new(1, payload, 0, payload.Length)]);
            archive.SaveLibraryAsset("10001", Id, blobId, 321, manifest, sourcePosition: 2);
            var before = Assert.Single(archive.ReadLibraryAssets("10001"));
            importedAt = before.ImportedAt;
            Assert.NotNull(importedAt);
            Assert.Equal(1, before.ParsedUnits);
            Assert.Equal(Encoding.UTF8.GetByteCount(payload), before.ParsedPayloadBytes);
            Assert.Equal(Encoding.UTF8.GetByteCount(payload), archive.ClearAttachmentTextCache("10001", Id));
            Assert.Null(archive.ReadAttachmentInfo("10001", Id));
            Assert.Throws<InvalidDataException>(() => archive.ReadAttachmentUnits("10001", Id));
        }
        using (var reopened = fixture.Open())
        {
            var retained = Assert.Single(reopened.ReadLibraryAssets("10001"));
            Assert.Equal(Id, retained.Id);
            Assert.Equal(blobId, retained.BlobId);
            Assert.Equal(321, retained.OriginalBytes);
            Assert.Equal(manifest, retained.Manifest);
            Assert.Equal(2, retained.SourcePosition);
            Assert.Equal(importedAt, retained.ImportedAt);
            Assert.Equal(0, retained.ParsedPayloadBytes);
            Assert.Equal(0, retained.ParsedUnits);
            Assert.Equal(0, reopened.ClearAttachmentTextCache("10001", Id));
            Assert.Single(reopened.ReadLibraryAssets("10001"));
        }
        Assert.DoesNotContain(manifest, Encoding.UTF8.GetString(File.ReadAllBytes(fixture.PathName)), StringComparison.Ordinal);
        Assert.DoesNotContain(payload, Encoding.UTF8.GetString(File.ReadAllBytes(fixture.PathName)), StringComparison.Ordinal);
    }

    [Fact]
    public void LegacyParsedOnlyFileStaysListedAndClearRetainsItsLibraryMetadata()
    {
        using var fixture = new Fixture(); using var archive = fixture.Open(); archive.BindAccount("10001");
        archive.SaveAttachment("10001", Id, null, "synthetic parsed-only manifest", [new(1, "first", 0, 5)]);
        var legacy = Assert.Single(archive.ReadLibraryAssets("10001"));
        Assert.Null(legacy.BlobId);
        Assert.Null(legacy.ImportedAt);
        Assert.Equal(1, legacy.ParsedUnits);
        archive.ClearAttachmentTextCache("10001", Id);
        var retained = Assert.Single(archive.ReadLibraryAssets("10001"));
        Assert.Equal(legacy.Manifest, retained.Manifest);
        Assert.Null(retained.BlobId);
        Assert.Null(retained.ImportedAt);
        Assert.Equal(0, retained.ParsedUnits);
    }

    [Fact]
    public void DeletingOneLibraryEntryKeepsSharedBlobReferencesUntilTheLastEntryIsRemoved()
    {
        using var fixture = new Fixture(); using var archive = fixture.Open(); archive.BindAccount("10001");
        var secondId = new string('B', 64); var sharedBlob = new string('D', 64);
        foreach (var id in new[] { Id, secondId })
        {
            archive.SaveAttachment("10001", id, null, "synthetic shared " + id, [new(1, "first", 0, 5)]);
            archive.SaveLibraryAsset("10001", id, sharedBlob, 321, "synthetic shared " + id);
        }
        Assert.Equal(2, archive.CountLibraryBlobReferences("10001", sharedBlob));
        archive.ClearAttachmentTextCache("10001", Id);
        Assert.Equal(2, archive.CountLibraryBlobReferences("10001", sharedBlob));
        archive.ClearAttachmentTextCache("10001", Id, removeLibraryEntry: true);
        Assert.Equal(1, archive.CountLibraryBlobReferences("10001", sharedBlob));
        Assert.Equal(secondId, Assert.Single(archive.ReadLibraryAssets("10001")).Id);
        Assert.Equal("first", Assert.Single(archive.ReadAttachmentUnits("10001", secondId)).Payload);
        archive.ClearAttachmentTextCache("10001", secondId, removeLibraryEntry: true);
        Assert.Equal(0, archive.CountLibraryBlobReferences("10001", sharedBlob));
        Assert.Empty(archive.ReadLibraryAssets("10001"));
        Assert.Null(archive.ReadAttachmentInfo("10001", secondId));
    }

    [Fact]
    public void ClearingOrDeletingAQQAttachmentNeverDeletesItsOriginalMessage()
    {
        using var fixture = new Fixture(); using var archive = fixture.Open(); archive.BindAccount("10001");
        var message = SourceMessage(); archive.Ingest([message]);
        archive.SaveAttachment("10001", Id, message.Message.MessageId, "synthetic QQ manifest", [new(1, "first", 0, 5)]);
        archive.SaveLibraryAsset("10001", Id, new string('D', 64), 321, "synthetic QQ manifest", sourcePosition: 0);
        archive.ClearAttachmentTextCache("10001", Id);
        var saved = Assert.Single(archive.SnapshotMessages());
        Assert.Equal(message.Message.MessageId, saved.MessageId);
        Assert.Equal(message.Message.VisibleText, saved.VisibleText);
        archive.ClearAttachmentTextCache("10001", Id, removeLibraryEntry: true);
        Assert.Empty(archive.ReadLibraryAssets("10001"));
        Assert.Equal(message.Message.MessageId, Assert.Single(archive.SnapshotMessages()).MessageId);
    }

    [Fact]
    public void ForeignAccountCannotReadClearDeleteOrChangeLibraryMetadata()
    {
        using var fixture = new Fixture(); using var archive = fixture.Open(); archive.BindAccount("10001");
        var blob = new string('D', 64);
        archive.SaveAttachment("10001", Id, null, "owned manifest", [new(1, "first", 0, 5)]);
        archive.SaveLibraryAsset("10001", Id, blob, 321, "owned manifest");
        Assert.Throws<InvalidOperationException>(() => archive.ReadLibraryAssets("10002"));
        Assert.Throws<InvalidOperationException>(() => archive.CountLibraryBlobReferences("10002", blob));
        Assert.Throws<InvalidOperationException>(() => archive.ClearAttachmentTextCache("10002", Id));
        Assert.Throws<InvalidOperationException>(() => archive.ClearAttachmentTextCache("10002", Id, removeLibraryEntry: true));
        Assert.Throws<InvalidOperationException>(() => archive.SaveLibraryAsset("10002", Id, blob, 321, "foreign replacement"));
        Assert.Throws<InvalidOperationException>(() => archive.BindAccount("10002"));
        var retained = Assert.Single(archive.ReadLibraryAssets("10001"));
        Assert.Equal("owned manifest", retained.Manifest);
        Assert.Equal(1, retained.ParsedUnits);
        Assert.Equal(1, archive.CountLibraryBlobReferences("10001", blob));
        Assert.Equal("first", Assert.Single(archive.ReadAttachmentUnits("10001", Id)).Payload);
    }

    [Fact]
    public void ClearingAnUnknownIdentityDoesNotTouchAnyOtherFile()
    {
        using var fixture = new Fixture(); using var archive = fixture.Open(); archive.BindAccount("10001");
        archive.SaveAttachment("10001", Id, null, "owned manifest", [new(1, "first", 0, 5)]);
        archive.SaveLibraryAsset("10001", Id, new string('D', 64), 321, "owned manifest");
        Assert.Equal(0, archive.ClearAttachmentTextCache("10001", new string('F', 64), removeLibraryEntry: true));
        Assert.Equal(Id, Assert.Single(archive.ReadLibraryAssets("10001")).Id);
        Assert.Equal("first", Assert.Single(archive.ReadAttachmentUnits("10001", Id)).Payload);
    }

    [Fact]
    public void AutomaticQqOriginalQueueSurvivesReopenAndDoesNotRestoreManuallyRemovedCopies()
    {
        const string account = "10001";
        var now = DateTimeOffset.UtcNow;
        var envelope = SourceMessage(new(0, MessageElementKind.Text, "消息正文"),
            new(1, MessageElementKind.Image, "[图片]"), new(2, MessageElementKind.File, "[文件 讲义.epub]"));
        using var fixture = new Fixture();
        using (var archive = fixture.Open())
        {
            archive.BindAccount(account);
            archive.Ingest([envelope]);
            archive.Ingest([envelope]);
            Assert.Equal(new[] { 1, 2 }, archive.ReadDueQqAttachmentDownloads(account, now, 32).Select(item => item.Position));
            // A conversation outside the allowed set keeps its items queued instead of returning them.
            Assert.Empty(archive.ReadDueQqAttachmentDownloads(account, now, 32, []));
            Assert.Empty(archive.ReadDueQqAttachmentDownloads(account, now, 32, ["qqg:not-this-group"]));
            Assert.Equal(new[] { 1, 2 }, archive.ReadDueQqAttachmentDownloads(account, now, 32,
                [envelope.Message.GroupId, "qqg:not-this-group"]).Select(item => item.Position));
            var file = Assert.Single(archive.ReadDueQqAttachmentDownloads(account, now, 32), item => item.Position == 2);
            archive.FinishQqAttachmentDownload(account, file, null, now.AddMinutes(2));
        }

        using var reopened = fixture.Open();
        var image = Assert.Single(reopened.ReadDueQqAttachmentDownloads(account, now, 32));
        Assert.Equal(envelope.Message.MessageId, image.MessageId);
        Assert.Equal(envelope.Message.ServerTimestampUtc, image.SentAtUtc);
        Assert.Equal(1, image.Position);
        Assert.Throws<InvalidOperationException>(() => reopened.ReadDueQqAttachmentDownloads("10002", now, 32));
        var blob = new string('D', 64);
        reopened.SaveLibraryAsset(account, Id, blob, 129L * 1024 * 1024, "synthetic QQ raw-only manifest", sourcePosition: 1);
        reopened.FinishQqAttachmentDownload(account, image, Id);
        Assert.Equal(blob, reopened.ReadRetainedQqAttachment(account, image.MessageId, image.Position)!.BlobId);
        reopened.ClearAttachmentTextCache(account, Id, removeLibraryEntry: true);
        reopened.Ingest([envelope]);
        Assert.Null(reopened.ReadRetainedQqAttachment(account, image.MessageId, image.Position));
        Assert.Empty(reopened.ReadDueQqAttachmentDownloads(account, now, 32));
        var remaining = Assert.Single(reopened.ReadDueQqAttachmentDownloads(account, now.AddMinutes(3), 32));
        Assert.Equal(2, remaining.Position);
        Assert.Equal(1, remaining.Attempts);

        reopened.ExecuteStorageDeletion(reopened.PreviewStorageDeletion(account, [envelope.Message.GroupId],
            envelope.Message.ServerTimestampUtc.AddDays(1), true, false));
        Assert.Empty(reopened.ReadDueQqAttachmentDownloads(account, now.AddMinutes(3), 32));
    }

    [Fact]
    public void AManuallyRetainedQqOriginalIsFoundOnlyByItsExactScopedSourceAndPosition()
    {
        const string account = "10001";
        var message = SourceMessage(new(0, MessageElementKind.Image, "[图片]"), new(1, MessageElementKind.Image, "[图片]"));
        var sourceId = message.Message.MessageId;
        var at = message.Message.ServerTimestampUtc;
        var scope = new QueryScope([message.Message.GroupId], at, at.AddTicks(1));
        var manifest = JsonSerializer.Serialize(new { SourceMessageId = sourceId });
        var original = new string('B', 64);
        using var fixture = new Fixture(); using var archive = fixture.Open(); archive.BindAccount(account);
        archive.Ingest([message]);
        archive.SaveAttachment(account, Id, sourceId, manifest, [new(1, "first", 0, 5)]);
        archive.SaveLibraryAsset(account, Id, original, 321, manifest, sourcePosition: 0);
        archive.SaveLibraryAsset(account, new string('C', 64), new string('D', 64), 321,
            JsonSerializer.Serialize(new { SourceMessageId = "another-message" }), sourcePosition: 0);
        archive.SaveLibraryAsset(account, new string('E', 64), new string('F', 64), 321, "legacy invalid JSON", sourcePosition: 0);

        Assert.Null(archive.ReadRetainedQqAttachment(account, sourceId, 0));
        Assert.Equal(original, archive.ReadScopedQqLibraryOriginal(account, scope, sourceId, 0));
        Assert.Equal((Id, original, 321L), archive.ReadScopedQqLibraryOriginalLocation(account, scope, sourceId, 0));
        Assert.Null(archive.ReadScopedQqLibraryOriginal(account, scope, sourceId, 1));
        Assert.Null(archive.ReadScopedQqLibraryOriginalLocation(account, scope, sourceId, 1));
        Assert.Null(archive.ReadScopedQqLibraryOriginal(account, new QueryScope(["20002"], at, at.AddTicks(1)), sourceId, 0));
        Assert.Null(archive.ReadScopedQqLibraryOriginal(account, new QueryScope([message.Message.GroupId], at.AddTicks(1), at.AddSeconds(1)), sourceId, 0));
        Assert.Throws<InvalidOperationException>(() => archive.ReadScopedQqLibraryOriginal("10002", scope, sourceId, 0));
        Assert.Throws<InvalidOperationException>(() => archive.ReadScopedQqLibraryOriginalLocation("10002", scope, sourceId, 0));

        using (var connection = new EncryptedSqliteConnection(fixture.PathName, fixture.Key))
        {
            var plan = connection.Query("""
                EXPLAIN QUERY PLAN SELECT id,blob_id,original_bytes FROM attachment_library
                WHERE account_id=? AND source_position=? AND
                CASE WHEN json_valid(manifest) THEN json_extract(manifest,'$.SourceMessageId') END = ?
                AND blob_id IS NOT NULL AND original_bytes>0 LIMIT 2
                """, account, 0, sourceId);
            Assert.Contains(plan, row => row[3]!.Contains("attachment_library_qq_source", StringComparison.Ordinal)
                && row[3]!.Contains("<expr>=?", StringComparison.Ordinal));
        }

        archive.ClearAttachmentTextCache(account, Id);
        Assert.Equal(original, archive.ReadScopedQqLibraryOriginal(account, scope, sourceId, 0));
        var anotherAsset = new string('1', 64);
        archive.SaveLibraryAsset(account, anotherAsset, original, 321, manifest, sourcePosition: 0);
        Assert.Equal(original, archive.ReadScopedQqLibraryOriginal(account, scope, sourceId, 0));
        Assert.Null(archive.ReadScopedQqLibraryOriginalLocation(account, scope, sourceId, 0));
        archive.SaveLibraryAsset(account, anotherAsset, new string('2', 64), 321, manifest, sourcePosition: 0);
        Assert.Null(archive.ReadScopedQqLibraryOriginal(account, scope, sourceId, 0));
    }

    [Fact]
    public void ScopedAttachmentQueueUsesPartialScopeIndexAndConnectionUsesExpandedPageCache()
    {
        const string account = "10001";
        var now = DateTimeOffset.UtcNow;
        var allowedGroup = new ConversationRef(account, ConversationKind.Group, "20001");
        var hiddenGroup = new ConversationRef(account, ConversationKind.Group, "20002");
        using var fixture = new Fixture();
        using (var archive = fixture.Open())
        {
            archive.BindAccount(account);
            var envelopes = new List<SourceMessageEnvelope>();
            for (var index = 0; index < 40; index++)
                envelopes.Add(SourceMessageFor(hiddenGroup, $"hidden-{index}", now.AddMinutes(-50 + index),
                    new MessageElement(0, MessageElementKind.Image, "[图片]")));
            var allowedOne = SourceMessageFor(allowedGroup, "allowed-1", now.AddMinutes(-5),
                new MessageElement(0, MessageElementKind.Image, "[图片]"));
            var allowedTwo = SourceMessageFor(allowedGroup, "allowed-2", now.AddMinutes(-4),
                new MessageElement(0, MessageElementKind.File, "[文件 讲义.pdf]"));
            envelopes.Add(allowedOne);
            envelopes.Add(allowedTwo);
            archive.Ingest(envelopes);

            var due = archive.ReadDueQqAttachmentDownloads(account, now, 32, [allowedGroup.ScopeKey]);
            Assert.Equal([allowedOne.Message.MessageId, allowedTwo.Message.MessageId],
                due.Select(item => item.MessageId).ToArray());
            Assert.All(due, item => Assert.Equal(allowedGroup.ScopeKey, item.ScopeKey));

            // Parsed byte cache stays exact across SaveAttachment and ClearAttachmentTextCache.
            var firstPayload = "第一段解析正文";
            var secondPayload = "第二段补充正文";
            var secondId = new string('B', 64);
            Assert.Equal(0, archive.GetParsedAttachmentBytes(account));
            archive.SaveAttachment(account, Id, null, "manifest-1", [new(1, firstPayload, 0, firstPayload.Length)]);
            Assert.Equal(Encoding.UTF8.GetByteCount(firstPayload), archive.GetParsedAttachmentBytes(account));
            archive.SaveAttachment(account, secondId, null, "manifest-2", [new(1, secondPayload, 0, secondPayload.Length)]);
            Assert.Equal(Encoding.UTF8.GetByteCount(firstPayload) + Encoding.UTF8.GetByteCount(secondPayload),
                archive.GetParsedAttachmentBytes(account));
            archive.ClearAttachmentTextCache(account, Id, removeLibraryEntry: true);
            Assert.Equal(Encoding.UTF8.GetByteCount(secondPayload), archive.GetParsedAttachmentBytes(account));
        }

        using var raw = new EncryptedSqliteConnection(fixture.PathName, fixture.Key);
        Assert.Equal("-65536", raw.Query("PRAGMA cache_size")[0][0]);
        var queuePlan = string.Join("\n", raw.Query(
            "EXPLAIN QUERY PLAN WITH matched AS MATERIALIZED (" +
            "SELECT message_id,group_id,source_position,attempts,due_ticks,rowid AS queue_rowid " +
            "FROM qq_attachment_downloads WHERE due_ticks IS NOT NULL AND due_ticks<=? AND group_id IN (?) " +
            "ORDER BY due_ticks,rowid LIMIT ?) " +
            "SELECT q.message_id,q.group_id,m.sent_ticks,q.source_position,q.attempts " +
            "FROM matched q JOIN messages m ON m.id=q.message_id ORDER BY q.due_ticks,q.queue_rowid",
            now.UtcTicks, allowedGroup.ScopeKey, 32).Select(row => row[3]));
        Assert.Contains("qq_attachment_downloads_scope_due", queuePlan, StringComparison.Ordinal);
        Assert.DoesNotContain("SCAN messages", queuePlan, StringComparison.Ordinal);

        var blobPlan = string.Join("\n", raw.Query(
            "EXPLAIN QUERY PLAN SELECT count(*) FROM attachment_library WHERE account_id=? AND blob_id=?",
            account, Id).Select(row => row[3]));
        Assert.Contains("attachment_library_account_blob", blobPlan, StringComparison.Ordinal);
    }

    [Fact]
    public void LegacyAttachmentQueueWithoutGroupIdColumnIsMigratedAndBackfilledOnScopedRead()
    {
        const string account = "10001";
        var now = DateTimeOffset.UtcNow;
        var allowedGroup = new ConversationRef(account, ConversationKind.Group, "20001");
        var hiddenGroup = new ConversationRef(account, ConversationKind.Group, "20002");
        var allowedEnvelope = SourceMessageFor(allowedGroup, "legacy-allowed", now.AddMinutes(-2),
            new MessageElement(0, MessageElementKind.Image, "[图片]"));
        var hiddenEnvelope = SourceMessageFor(hiddenGroup, "legacy-hidden", now.AddMinutes(-3),
            new MessageElement(0, MessageElementKind.Image, "[图片]"));
        using var fixture = new Fixture();
        using (var archive = fixture.Open())
        {
            archive.BindAccount(account);
            archive.Ingest([hiddenEnvelope, allowedEnvelope]);
        }

        // Rebuild qq_attachment_downloads using the legacy 5-column schema (without group_id).
        using (var raw = new EncryptedSqliteConnection(fixture.PathName, fixture.Key))
        {
            raw.Execute("BEGIN IMMEDIATE");
            raw.Execute("DROP INDEX IF EXISTS qq_attachment_downloads_scope_due");
            raw.Execute("DROP TABLE qq_attachment_downloads");
            raw.Execute("CREATE TABLE qq_attachment_downloads(message_id TEXT NOT NULL REFERENCES messages(id) ON DELETE CASCADE,source_position INTEGER NOT NULL,due_ticks INTEGER,attempts INTEGER NOT NULL DEFAULT 0,asset_id TEXT,PRIMARY KEY(message_id,source_position))");
            raw.Execute("CREATE INDEX qq_attachment_downloads_due ON qq_attachment_downloads(due_ticks) WHERE due_ticks IS NOT NULL");
            raw.Execute("INSERT INTO qq_attachment_downloads(message_id,source_position,due_ticks) VALUES(?,?,1)", hiddenEnvelope.Message.MessageId, 0);
            raw.Execute("INSERT INTO qq_attachment_downloads(message_id,source_position,due_ticks) VALUES(?,?,1)", allowedEnvelope.Message.MessageId, 0);
            raw.Execute("COMMIT");
        }

        using (var reopened = fixture.Open())
        {
            var due = reopened.ReadDueQqAttachmentDownloads(account, now, 32, [allowedGroup.ScopeKey]);
            var item = Assert.Single(due);
            Assert.Equal(allowedEnvelope.Message.MessageId, item.MessageId);
            Assert.Equal(allowedGroup.ScopeKey, item.ScopeKey);
        }

        using (var raw = new EncryptedSqliteConnection(fixture.PathName, fixture.Key))
        {
            Assert.Empty(raw.Query("SELECT 1 FROM qq_attachment_downloads WHERE due_ticks IS NOT NULL AND group_id IS NULL"));
            Assert.Single(raw.Query("SELECT 1 FROM sqlite_master WHERE type='index' AND name='qq_attachment_downloads_scope_due'"));
        }
    }

    private static SourceMessageEnvelope SourceMessage(params MessageElement[] elements)
    {
        var at = DateTimeOffset.Parse("2026-10-27T00:00:00Z", CultureInfo.InvariantCulture);
        var conversation = new ConversationRef("10001", ConversationKind.Group, "20001");
        return SourceMessageFor(conversation, "library-source-1", at, elements);
    }

    private static SourceMessageEnvelope SourceMessageFor(ConversationRef conversation, string nativeId, DateTimeOffset at,
        params MessageElement[] elements)
    {
        var message = new CanonicalMessage(MessageIdentity.CreateStableNative(conversation.ScopeKey, nativeId),
            conversation.ScopeKey, "合成文件群", "synthetic-sender", "合成发言人", at, at, at,
            elements.Length == 0 ? [new MessageElement(0, MessageElementKind.Text, "SYNTHETIC_ORIGINAL_MESSAGE_MUST_SURVIVE")] : elements,
            conversation);
        var observation = new MessageObservation("synthetic-obs-" + nativeId, message.MessageId,
            MessageSourceType.NapCatRealtime, "synthetic-library-batch", nativeId,
            Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("synthetic-" + nativeId))).ToLowerInvariant(), "synthetic/v1", "synthetic/1",
            new SourceTimestampMetadata(at.ToString("O", CultureInfo.InvariantCulture), SourceTimestampKind.Iso8601,
                SourceTimeZoneStatus.ExplicitOffset, originalUtcOffsetMinutes: 0, fractionalSecondDigits: 7), [], at);
        return new(message, observation);
    }

    private sealed class Fixture : IDisposable
    {
        private const string Parent = @"D:\QQ-AI-Assistant\Temp\encrypted-archive-tests";
        private readonly string _directory = System.IO.Path.Combine(Parent, Guid.NewGuid().ToString("N"));
        private readonly byte[] _key = RandomNumberGenerator.GetBytes(32);
        public string PathName => System.IO.Path.Combine(_directory, "attachments.db");
        public byte[] Key => _key;
        public Fixture()
        {
            ManagedPathGuard.ValidateExistingPathChain(FixedRuntimeLayout.CreateProduction(), _directory);
            Directory.CreateDirectory(_directory);
        }
        public EncryptedMessageArchive Open() => EncryptedMessageArchive.OpenForTests(PathName, _key);
        public void Dispose()
        {
            CryptographicOperations.ZeroMemory(_key);
            var resolved = System.IO.Path.GetFullPath(_directory);
            if (!string.Equals(System.IO.Path.GetDirectoryName(resolved), Parent, StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException();
            ManagedPathGuard.ValidateExistingPathChain(FixedRuntimeLayout.CreateProduction(), resolved);
            if (Directory.Exists(resolved)) Directory.Delete(resolved, true);
        }
    }
}
