using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using QqAiAssistant.Contracts.Messages;
using QqAiAssistant.Contracts.Sources;
using QqAiAssistant.Core.Storage;
using QqAiAssistant.Platform.Windows.Storage;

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
        using (var archive = fixture.Open())
        {
            archive.BindAccount("10001");
            archive.SaveAttachment("10001", Id, null, manifest, [new(1, payload, 0, payload.Length)]);
            archive.SaveLibraryAsset("10001", Id, blobId, 321, manifest, sourcePosition: 2);
            var before = Assert.Single(archive.ReadLibraryAssets("10001"));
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
        Assert.Equal(1, legacy.ParsedUnits);
        archive.ClearAttachmentTextCache("10001", Id);
        var retained = Assert.Single(archive.ReadLibraryAssets("10001"));
        Assert.Equal(legacy.Manifest, retained.Manifest);
        Assert.Null(retained.BlobId);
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

    private static SourceMessageEnvelope SourceMessage()
    {
        var at = DateTimeOffset.Parse("2026-10-27T00:00:00Z", CultureInfo.InvariantCulture);
        var conversation = new ConversationRef("10001", ConversationKind.Group, "20001");
        var message = new CanonicalMessage(MessageIdentity.CreateStableNative(conversation.ScopeKey, "library-source-1"),
            conversation.ScopeKey, "合成文件群", "synthetic-sender", "合成发言人", at, at, at,
            [new MessageElement(0, MessageElementKind.Text, "SYNTHETIC_ORIGINAL_MESSAGE_MUST_SURVIVE")], conversation);
        var observation = new MessageObservation("synthetic-library-observation", message.MessageId,
            MessageSourceType.NapCatRealtime, "synthetic-library-batch", "library-source-1",
            Convert.ToHexString(SHA256.HashData("synthetic library source payload"u8)).ToLowerInvariant(), "synthetic/v1", "synthetic/1",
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
