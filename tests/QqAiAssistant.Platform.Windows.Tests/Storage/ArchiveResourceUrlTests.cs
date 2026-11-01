using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using QqAiAssistant.Contracts.Messages;
using QqAiAssistant.Contracts.Sources;
using QqAiAssistant.Core.Storage;
using QqAiAssistant.Platform.Windows.Storage;
using QqAiAssistant.Search.Catalog;

namespace QqAiAssistant.Platform.Windows.Tests.Storage;

/// <summary>Only synthetic messages and isolated, encrypted D-drive test databases.</summary>
public sealed class ArchiveResourceUrlTests
{
    private const string Group = "20002";
    private const string FirstUrl = "https://synthetic.invalid/resource?temporary=first";
    private const string NextUrl = "https://synthetic.invalid/resource?temporary=next";
    private static readonly DateTimeOffset Sent = new(2026, 10, 19, 0, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData(MessageElementKind.Image, "omitted", false)]
    [InlineData(MessageElementKind.Image, "added", false)]
    [InlineData(MessageElementKind.Image, "rotated", false)]
    [InlineData(MessageElementKind.File, "omitted", false)]
    [InlineData(MessageElementKind.File, "added", false)]
    [InlineData(MessageElementKind.File, "rotated", false)]
    [InlineData(MessageElementKind.Image, "omitted", true)]
    [InlineData(MessageElementKind.Image, "added", true)]
    [InlineData(MessageElementKind.Image, "rotated", true)]
    [InlineData(MessageElementKind.File, "omitted", true)]
    [InlineData(MessageElementKind.File, "added", true)]
    [InlineData(MessageElementKind.File, "rotated", true)]
    public void ResourceUrlChangesMergeObservationsWithoutChangingOriginalElementsIdOrStoredHash(
        MessageElementKind kind, string change, bool legacyHash)
    {
        using var directory = new TestDirectory();
        var originalUrl = change == "added" ? null : FirstUrl;
        var laterUrl = change == "omitted" ? null : NextUrl;
        var original = Envelope(Message("resource", kind, originalUrl), "first", MessageSourceType.NapCatRealtime);
        var later = Envelope(Message("resource", kind, laterUrl, observedAt: Sent.AddHours(2)),
            "second", MessageSourceType.NapCatBackfill);
        using (var archive = directory.Open()) archive.Ingest([original]);

        string storedHash;
        using (var connection = directory.OpenConnection())
        {
            // Model the exact pre-fix hash without migrating the row or its ID.
            if (legacyHash)
                connection.Execute("UPDATE messages SET content_hash=? WHERE id=?", LegacyHash(original.Message), original.Message.MessageId);
            storedHash = Assert.Single(connection.Query("SELECT content_hash FROM messages"))[0]!;
        }

        using (var archive = directory.Open())
        {
            var report = archive.IngestHistory([later]);
            Assert.Equal(0, report.NewMessages);
            Assert.Equal(1, report.ExistingMessages);
            Assert.Equal(new ArchiveCounts(1, 2), archive.Count());
            AssertOriginalRetained(original.Message, Assert.Single(archive.SnapshotMessages()));
            var replay = archive.IngestHistory([later]);
            Assert.Equal(0, replay.NewObservations);
            Assert.Equal(1, replay.ExistingObservations);
        }
        using (var connection = directory.OpenConnection())
        {
            var row = Assert.Single(connection.Query("SELECT id,content_hash,payload FROM messages"));
            Assert.Equal(original.Message.MessageId, row[0]);
            Assert.Equal(storedHash, row[1]);
            var stored = StoredMessageCodec.Decode(row[2]!);
            AssertOriginalRetained(original.Message, stored);
            Assert.Equal(Sent.AddHours(1), stored.FirstObservedAtUtc);
            Assert.Equal(Sent.AddHours(2), stored.LastObservedAtUtc);
            var sources = connection.Query("SELECT source FROM observations ORDER BY source");
            Assert.Equal(new[] { ((int)MessageSourceType.NapCatRealtime).ToString(CultureInfo.InvariantCulture),
                ((int)MessageSourceType.NapCatBackfill).ToString(CultureInfo.InvariantCulture) }, sources.Select(row => row[0]));
        }
    }

    [Theory]
    [InlineData("sender")]
    [InlineData("time")]
    [InlineData("text")]
    [InlineData("kind")]
    [InlineData("attribute-value")]
    [InlineData("attribute-added")]
    [InlineData("attribute-removed")]
    [InlineData("attribute-case")]
    [InlineData("position")]
    [InlineData("count")]
    [InlineData("identity-correlation")]
    [InlineData("scope")]
    public void UrlCompatibilityDoesNotAllowAnyOtherCoreDifferenceOrPartialBatchWrite(string change)
    {
        using var directory = new TestDirectory();
        using var archive = directory.Open();
        var original = Message("strict", MessageElementKind.Image, FirstUrl);
        archive.Ingest([Envelope(original, "strict-first", MessageSourceType.NapCatRealtime)]);
        var incoming = MutateCore(original, change);
        var before = archive.Count();
        Assert.Throws<MessageIdentityConflictException>(() => archive.IngestHistory([
            Envelope(Message("must-roll-back", MessageElementKind.File, null), "rollback", MessageSourceType.NapCatBackfill),
            Envelope(incoming, "strict-later", MessageSourceType.NapCatBackfill)]));
        Assert.Equal(before, archive.Count());
        AssertOriginalRetained(original, Assert.Single(archive.SnapshotMessages()));
    }

    [Fact]
    public void RealFileNameReadLaterMatchesTheOldUnnamedPlaceholderWithoutConflictOrRewrite()
    {
        using var directory = new TestDirectory();
        using var archive = directory.Open();
        CanonicalMessage FileMessage(string nativeId, string text) => new(MessageIdentity.CreateStableNative(Group, nativeId), Group,
            "Synthetic group", "synthetic-sender", "Synthetic sender", Sent, Sent.AddHours(1), Sent.AddHours(1),
            [new MessageElement(0, MessageElementKind.File, text, new Dictionary<string, string> { ["file_id"] = "uuid" })]);
        archive.Ingest([Envelope(FileMessage("unnamed", "[文件 未命名文件]"), "unnamed-first", MessageSourceType.NapCatRealtime)]);

        archive.IngestHistory([Envelope(FileMessage("unnamed", "[文件 期中复习.pdf]"), "named-later", MessageSourceType.NapCatBackfill)]);

        Assert.Equal("[文件 未命名文件]", Assert.Single(Assert.Single(archive.SnapshotMessages()).Elements).Text);
        // Two different real names for one message are still a content conflict.
        archive.Ingest([Envelope(FileMessage("named", "[文件 甲.pdf]"), "named-first", MessageSourceType.NapCatRealtime)]);
        Assert.Throws<MessageIdentityConflictException>(() => archive.IngestHistory([
            Envelope(FileMessage("named", "[文件 乙.pdf]"), "named-other", MessageSourceType.NapCatBackfill)]));
    }

    [Theory]
    [InlineData(MessageElementKind.Link)]
    [InlineData(MessageElementKind.Text)]
    [InlineData(MessageElementKind.Mention)]
    [InlineData(MessageElementKind.ReplyReference)]
    [InlineData(MessageElementKind.Unknown)]
    public void UrlOnAnyNonResourceElementRemainsImmutable(MessageElementKind kind)
    {
        using var directory = new TestDirectory();
        using var archive = directory.Open();
        var original = Message("immutable-link", kind, FirstUrl);
        archive.Ingest([Envelope(original, "link-first", MessageSourceType.NapCatRealtime)]);
        Assert.Throws<MessageIdentityConflictException>(() => archive.IngestHistory([
            Envelope(Message("immutable-link", kind, NextUrl), "link-next", MessageSourceType.NapCatBackfill)]));
        Assert.Equal(new ArchiveCounts(1, 1), archive.Count());
        AssertOriginalRetained(original, Assert.Single(archive.SnapshotMessages()));
    }

    [Fact]
    public void LegacyGroupMayAcquireVerifiedConversationButKeepsItsOriginalResourcePayloadAndHash()
    {
        using var directory = new TestDirectory();
        var original = Message("legacy-group", MessageElementKind.Image, FirstUrl);
        using (var archive = directory.Open()) archive.Ingest([Envelope(original, "legacy-first", MessageSourceType.NapCatRealtime)]);
        var legacyHash = LegacyHash(original);
        using (var connection = directory.OpenConnection())
            connection.Execute("UPDATE messages SET content_hash=?", legacyHash);
        using (var archive = directory.Open())
        {
            archive.BindAccount("10001");
            var incoming = Message("legacy-group", MessageElementKind.Image, null,
                conversation: new ConversationRef("10001", ConversationKind.Group, Group));
            archive.IngestHistory([Envelope(incoming, "legacy-backfill", MessageSourceType.NapCatBackfill)]);
            var stored = Assert.Single(archive.SnapshotMessages());
            AssertOriginalRetained(original, stored);
            Assert.Equal(incoming.Conversation, stored.Conversation);
        }
        using var check = directory.OpenConnection();
        Assert.Equal(legacyHash, Assert.Single(check.Query("SELECT content_hash FROM messages"))[0]);
    }

    private static CanonicalMessage MutateCore(CanonicalMessage original, string change)
    {
        var attributes = new Dictionary<string, string>(original.Elements[0].Attributes) { ["url"] = NextUrl };
        var text = original.Elements[0].Text;
        var kind = original.Elements[0].Kind;
        var sender = original.SenderId;
        var time = original.ServerTimestampUtc;
        var identity = original.Identity;
        var scope = original.GroupId;
        switch (change)
        {
            case "sender": sender = "different-sender"; break;
            case "time": time = time.AddTicks(1); break;
            case "text": text += " changed"; break;
            case "kind": kind = MessageElementKind.File; break;
            case "attribute-value": attributes["file"] = "different.png"; break;
            case "attribute-added": attributes.Add("size", "123"); break;
            case "attribute-removed": attributes.Remove("file"); break;
            case "attribute-case": attributes["URL"] = attributes["url"]; break;
            case "identity-correlation":
                identity = MessageIdentity.Restore(original.MessageId, "different-correlation", scope, original.Identity.Kind);
                break;
            case "scope":
                scope = "20003";
                identity = MessageIdentity.Restore(original.MessageId, original.Identity.CorrelationKey, scope, original.Identity.Kind);
                break;
        }
        MessageElement[] elements = [new(0, kind, text, attributes), new(1, MessageElementKind.Text, "synthetic tail")];
        if (change == "position")
            elements = [new(0, MessageElementKind.Text, "synthetic tail"), new(1, kind, text, attributes)];
        if (change == "count") elements = [elements[0]];
        return new CanonicalMessage(identity, scope, original.GroupDisplayName, sender, original.SenderDisplayName,
            time, original.FirstObservedAtUtc, original.LastObservedAtUtc, elements);
    }

    private static CanonicalMessage Message(string nativeId, MessageElementKind kind, string? url,
        DateTimeOffset? observedAt = null, ConversationRef? conversation = null)
    {
        var attributes = new Dictionary<string, string> { ["file"] = "synthetic-resource.png" };
        if (url is not null) attributes.Add("url", url);
        var observed = observedAt ?? Sent.AddHours(1);
        return new CanonicalMessage(MessageIdentity.CreateStableNative(Group, nativeId), Group, "Synthetic group",
            "synthetic-sender", "Synthetic sender", Sent, observed, observed,
            [new MessageElement(0, kind, "[synthetic resource]", attributes),
                new MessageElement(1, MessageElementKind.Text, "synthetic tail")], conversation);
    }

    private static SourceMessageEnvelope Envelope(CanonicalMessage message, string observationId, MessageSourceType source)
    {
        var observation = new MessageObservation("resource-" + observationId, message.MessageId, source,
            "resource-batch-" + observationId, "synthetic-native",
            Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(observationId))).ToLowerInvariant(),
            "synthetic/v1", "synthetic/1",
            new SourceTimestampMetadata(message.ServerTimestampUtc.ToString("O", CultureInfo.InvariantCulture),
                SourceTimestampKind.Iso8601, SourceTimeZoneStatus.ExplicitOffset, 0, 7), [], message.LastObservedAtUtc);
        return new SourceMessageEnvelope(message, observation);
    }

    private static string LegacyHash(CanonicalMessage message) => Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
    {
        message.MessageId, message.GroupId, message.SenderId, message.ServerTimestampUtc,
        Elements = message.Elements.Select(element => new
        {
            element.Position, element.Kind, element.Text,
            Attributes = element.Attributes.OrderBy(pair => pair.Key, StringComparer.Ordinal).ToArray()
        })
    })));

    private static void AssertOriginalRetained(CanonicalMessage expected, CanonicalMessage actual)
    {
        Assert.Equal(expected.Identity, actual.Identity);
        Assert.Equal(expected.GroupId, actual.GroupId);
        Assert.Equal(expected.SenderId, actual.SenderId);
        Assert.Equal(expected.ServerTimestampUtc, actual.ServerTimestampUtc);
        Assert.Equal(expected.Elements.Count, actual.Elements.Count);
        for (var index = 0; index < expected.Elements.Count; index++)
        {
            Assert.Equal(expected.Elements[index].Position, actual.Elements[index].Position);
            Assert.Equal(expected.Elements[index].Kind, actual.Elements[index].Kind);
            Assert.Equal(expected.Elements[index].Text, actual.Elements[index].Text);
            Assert.Equal(expected.Elements[index].Attributes, actual.Elements[index].Attributes);
        }
    }

    private sealed class TestDirectory : IDisposable
    {
        private const string Parent = @"D:\QQ-AI-Assistant\Temp\encrypted-resource-url-tests";
        private readonly string _directory = Path.Combine(Parent, Guid.NewGuid().ToString("N"));
        private readonly byte[] _key = RandomNumberGenerator.GetBytes(32);
        internal TestDirectory()
        {
            ManagedPathGuard.ValidateExistingPathChain(FixedRuntimeLayout.CreateProduction(), _directory);
            Directory.CreateDirectory(_directory);
        }
        private string DatabasePath => Path.Combine(_directory, "messages.db");
        internal EncryptedMessageArchive Open() => EncryptedMessageArchive.OpenForTests(DatabasePath, _key);
        internal EncryptedSqliteConnection OpenConnection() => new(DatabasePath, _key);
        public void Dispose()
        {
            CryptographicOperations.ZeroMemory(_key);
            var resolved = Path.GetFullPath(_directory);
            if (!string.Equals(Path.GetDirectoryName(resolved), Parent, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("The synthetic test path escaped its exact D-drive parent.");
            ManagedPathGuard.ValidateExistingPathChain(FixedRuntimeLayout.CreateProduction(), resolved);
            if (Directory.Exists(resolved)) Directory.Delete(resolved, recursive: true);
        }
    }
}
