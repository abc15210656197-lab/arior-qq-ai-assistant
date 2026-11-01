using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using QqAiAssistant.Contracts.Messages;
using QqAiAssistant.Core.Storage;
using QqAiAssistant.Platform.Windows.Storage;

namespace QqAiAssistant.Platform.Windows.Tests.Storage;

/// <summary>Diagnostics exercise synthetic encrypted files only, never a QQ account or production archive.</summary>
public sealed class ArchiveConflictDiagnosticsTests
{
    private const string Account = "912345678901";
    private const string Peer = "923456789012";
    private const string OldUrl = "https://sensitive.invalid/private-old-url";
    private const string NextUrl = "https://sensitive.invalid/private-next-url";
    private static readonly DateTimeOffset Sent = new(2026, 10, 20, 0, 0, 0, TimeSpan.Zero);
    private static readonly ConversationRef Conversation = new(Account, ConversationKind.Group, Peer);

    [Fact]
    public void CompareLeavesDatabaseBytesRowsHashesAndSchemaUnchangedAndReportsMissingSeparately()
    {
        using var directory = new TestDirectory();
        var original = Message();
        string[] beforeSchema;
        string[] beforeRows;
        using (var writer = directory.Seed(original))
        {
            beforeSchema = Schema(writer);
            beforeRows = Rows(writer);
        }
        // Close/checkpoint the synthetic writer before comparing main-file bytes.
        // SQLite legitimately holds a Windows write handle while that writer is alive.
        var beforeBytes = File.ReadAllBytes(directory.DatabasePath);
        using (var diagnostics = directory.Open())
        {
            var result = diagnostics.Compare([original, Message(nativeId: "sensitive-missing-id")]);
            Assert.Equal(2, result.ComparedMessages);
            Assert.Equal(1, result.FoundMessages);
            Assert.Equal(1, result.MissingMessages);
            Assert.Equal(1, result.MatchingCoreMessages);
            Assert.Equal(0, result.CoreConflictMessages);
            Assert.Empty(result.Differences);
        }
        Assert.Equal(beforeBytes, File.ReadAllBytes(directory.DatabasePath));
        using var reader = directory.ReadOnlyConnection();
        Assert.Equal(beforeSchema, Schema(reader));
        Assert.Equal(beforeRows, Rows(reader));
    }

    [Theory]
    [InlineData(MessageElementKind.Image)]
    [InlineData(MessageElementKind.File)]
    public void ResourceUrlChangesAreReportedOnlyAsResourceLocationDifferences(MessageElementKind kind)
    {
        using var directory = new TestDirectory();
        using var writer = directory.Seed(Message(kind: kind, attributes: new Dictionary<string, string> { ["url"] = OldUrl }));
        using var diagnostics = directory.Open();
        var result = diagnostics.Compare([Message(kind: kind, attributes: new Dictionary<string, string> { ["url"] = NextUrl })]);
        Assert.Equal(1, result.MatchingCoreMessages);
        Assert.Equal(0, result.CoreConflictMessages);
        Assert.Equal(1, result.ResourceLocationOnlyMessages);
        Assert.Equal(new ArchiveConflictDifference(ArchiveConflictField.Attribute, kind, ArchiveConflictAttributeField.Url, 1, true),
            Assert.Single(result.Differences));
        var missing = diagnostics.Compare([Message(kind: kind)]);
        Assert.Equal(1, missing.ResourceLocationOnlyMessages);
        Assert.True(Assert.Single(missing.Differences).ResourceLocationOnly);
    }

    [Fact]
    public void LinkUrlRemainsCoreContentAndCannotMasqueradeAsAResourceLocation()
    {
        using var directory = new TestDirectory();
        using var writer = directory.Seed(Message(kind: MessageElementKind.Link,
            attributes: new Dictionary<string, string> { ["url"] = OldUrl }));
        using var diagnostics = directory.Open();
        var result = diagnostics.Compare([Message(kind: MessageElementKind.Link,
            attributes: new Dictionary<string, string> { ["url"] = NextUrl })]);
        Assert.Equal(1, result.CoreConflictMessages);
        Assert.Equal(0, result.ResourceLocationOnlyMessages);
        Assert.False(Assert.Single(result.Differences).ResourceLocationOnly);
    }

    [Theory]
    [InlineData("file", ArchiveConflictAttributeField.File)]
    [InlineData("file_id", ArchiveConflictAttributeField.FileId)]
    [InlineData("size", ArchiveConflictAttributeField.Size)]
    [InlineData("busid", ArchiveConflictAttributeField.BusId)]
    [InlineData("native_id", ArchiveConflictAttributeField.NativeId)]
    [InlineData("message_id", ArchiveConflictAttributeField.MessageId)]
    [InlineData("target_id", ArchiveConflictAttributeField.TargetId)]
    [InlineData("forward_id", ArchiveConflictAttributeField.ForwardId)]
    [InlineData("segment_type", ArchiveConflictAttributeField.SegmentType)]
    [InlineData("sensitive-unknown-field-name", ArchiveConflictAttributeField.OtherAttribute)]
    [InlineData("URL", ArchiveConflictAttributeField.OtherAttribute)]
    public void AttributeNamesAreRestrictedToFixedCategoriesAndAllNonUrlChangesRemainCore(
        string field, ArchiveConflictAttributeField expected)
    {
        using var directory = new TestDirectory();
        using var writer = directory.Seed(Message(attributes: new Dictionary<string, string> { [field] = "sensitive-old-value" }));
        using var diagnostics = directory.Open();
        var result = diagnostics.Compare([Message(attributes: new Dictionary<string, string> { [field] = "sensitive-new-value" })]);
        Assert.Equal(1, result.CoreConflictMessages);
        Assert.Equal(new ArchiveConflictDifference(ArchiveConflictField.Attribute, MessageElementKind.Image, expected, 1, false),
            Assert.Single(result.Differences));
        var serialized = JsonSerializer.Serialize(result);
        Assert.DoesNotContain(field, serialized, StringComparison.Ordinal);
        Assert.DoesNotContain("sensitive", serialized, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(ArchiveConflictField.Identity)]
    [InlineData(ArchiveConflictField.Conversation)]
    [InlineData(ArchiveConflictField.Sender)]
    [InlineData(ArchiveConflictField.ServerTime)]
    [InlineData(ArchiveConflictField.ElementCount)]
    [InlineData(ArchiveConflictField.Kind)]
    [InlineData(ArchiveConflictField.Text)]
    public void CoreChangesAreCountedWithoutReturningAnyActualValue(ArchiveConflictField field)
    {
        using var directory = new TestDirectory();
        var original = Message();
        var stored = field switch
        {
            ArchiveConflictField.Identity => Copy(original, identity: MessageIdentity.Restore(original.MessageId,
                "sensitive-other-correlation", Peer, original.Identity.Kind)),
            ArchiveConflictField.Conversation => Copy(original, conversation: new ConversationRef("900000000000", ConversationKind.Group, Peer)),
            ArchiveConflictField.Sender => Copy(original, sender: "sensitive-other-sender"),
            ArchiveConflictField.ServerTime => Copy(original, time: Sent.AddSeconds(-1)),
            ArchiveConflictField.ElementCount => Copy(original, elements: [.. original.Elements,
                new MessageElement(1, MessageElementKind.Text, "sensitive-extra-body")]),
            ArchiveConflictField.Kind => Copy(original, elements: [new MessageElement(0, MessageElementKind.File, original.Elements[0].Text)]),
            ArchiveConflictField.Text => Copy(original, elements: [new MessageElement(0, MessageElementKind.Image, "sensitive-other-body")]),
            _ => throw new InvalidOperationException()
        };
        using var writer = directory.Seed(stored);
        using var diagnostics = directory.Open();
        var result = diagnostics.Compare([original]);
        Assert.Equal(1, result.CoreConflictMessages);
        Assert.Equal(0, result.MatchingCoreMessages);
        Assert.Equal(field, Assert.Single(result.Differences).Field);
        var rendered = JsonSerializer.Serialize(result) + result + string.Join(';', result.Differences);
        foreach (var sensitive in new[] { Account, Peer, original.MessageId, "sensitive", OldUrl, NextUrl })
            Assert.DoesNotContain(sensitive, rendered, StringComparison.Ordinal);
    }

    [Fact]
    public void LegacyNullGroupConversationRemainsCompatibleWithVerifiedGroupMetadata()
    {
        using var directory = new TestDirectory();
        var original = Message();
        var legacy = new CanonicalMessage(original.Identity, original.GroupId, original.GroupDisplayName,
            original.SenderId, original.SenderDisplayName, original.ServerTimestampUtc, original.FirstObservedAtUtc,
            original.LastObservedAtUtc, original.Elements);
        using var writer = directory.Seed(legacy);
        using var diagnostics = directory.Open();
        var result = diagnostics.Compare([original]);
        Assert.Equal(1, result.MatchingCoreMessages);
        Assert.Empty(result.Differences);
    }

    [Fact]
    public void CountAndIncomingAccountGuardsRejectBeforeComparingAndDisposedReaderIsClosed()
    {
        using var directory = new TestDirectory();
        using var writer = directory.Seed(Message());
        var diagnostics = directory.Open();
        Assert.Throws<ArgumentException>(() => diagnostics.Compare(Enumerable.Repeat(Message(), 51).ToArray()));
        Assert.Throws<ArgumentException>(() => diagnostics.Compare([Copy(Message(),
            conversation: new ConversationRef("900000000000", ConversationKind.Group, Peer))]));
        var original = Message();
        var missingMetadata = new CanonicalMessage(original.Identity, Peer, "sensitive-group", original.SenderId,
            "sensitive-sender", Sent, Sent, Sent, original.Elements);
        Assert.Throws<ArgumentException>(() => diagnostics.Compare([missingMetadata]));
        Assert.Equal(0, diagnostics.Compare([]).ComparedMessages);
        diagnostics.Dispose();
        diagnostics.Dispose();
        Assert.Throws<ObjectDisposedException>(() => diagnostics.Compare([original]));
    }

    [Fact]
    public void UnboundWrongAccountAndInvalidPayloadFailuresAreSafeAndDoNotCreateTables()
    {
        using var directory = new TestDirectory(bindAccount: false);
        using var writer = directory.Seed(Message());
        var before = Schema(writer);
        var unbound = Assert.Throws<InvalidOperationException>(() => directory.Open());
        Assert.Null(unbound.InnerException);
        Assert.Equal(before, Schema(writer));
        writer.Execute("INSERT INTO archive_account VALUES(1,?)", "900000000000");
        var other = Assert.Throws<InvalidOperationException>(() => directory.Open());
        Assert.DoesNotContain("900000000000", other.ToString(), StringComparison.Ordinal);
        writer.Execute("UPDATE archive_account SET account_id=?", Account);
        writer.Execute("UPDATE messages SET payload=?", "sensitive-invalid-json");
        using var diagnostics = directory.Open();
        var decode = Assert.Throws<InvalidOperationException>(() => diagnostics.Compare([Message()]));
        Assert.Null(decode.InnerException);
        Assert.DoesNotContain("sensitive", decode.ToString(), StringComparison.Ordinal);
        Assert.Equal(before, Schema(writer));
    }

    [Fact]
    public void PayloadSizeIsCheckedBeforeDecodingAnyUnboundedStoredPayload()
    {
        using var directory = new TestDirectory();
        using var writer = directory.Seed(Message());
        writer.Execute("UPDATE messages SET payload=zeroblob(?)", 8 * 1024 * 1024 + 1);
        var before = Rows(writer);
        using var diagnostics = directory.Open();
        var error = Assert.Throws<InvalidOperationException>(() => diagnostics.Compare([Message()]));
        Assert.Null(error.InnerException);
        Assert.Equal(before, Rows(writer));
    }

    [Fact]
    public void ResumeCursorIsQualifiedByExactConversationKindAndUtcTimeWindow()
    {
        using var directory = new TestDirectory();
        using var writer = directory.Seed();
        var end = Sent.AddDays(1);
        var friend = new ConversationRef(Account, ConversationKind.Private, Peer);
        Checkpoint(writer, Conversation, Sent, end, "opaque-group:-123", 0);
        Checkpoint(writer, friend, Sent, end, "opaque-friend:456", 0);
        Checkpoint(writer, Conversation, Sent.AddTicks(1), end, "other-start", 0);
        Checkpoint(writer, Conversation, Sent, end.AddTicks(1), "other-end", 0);
        var before = Schema(writer);
        using var diagnostics = directory.Open();
        Assert.Equal("opaque-group:-123", diagnostics.ReadHistoryResumeCursor(Conversation, Sent, end));
        Assert.Equal("opaque-group:-123", diagnostics.ReadHistoryResumeCursor(Conversation,
            Sent.ToOffset(TimeSpan.FromHours(8)), end.ToOffset(TimeSpan.FromHours(8))));
        Assert.Equal("opaque-friend:456", diagnostics.ReadHistoryResumeCursor(friend, Sent, end));
        Assert.Null(diagnostics.ReadHistoryResumeCursor(Conversation, Sent.AddTicks(2), end));
        Assert.Equal(before, Schema(writer));
    }

    [Fact]
    public void MissingAndCompletedResumeCheckpointsReturnNullWithoutReadingStatus()
    {
        using var directory = new TestDirectory();
        using var writer = directory.Seed();
        var end = Sent.AddDays(1);
        Checkpoint(writer, Conversation, Sent, end, "completed-anchor", 1);
        using var diagnostics = directory.Open();
        Assert.Null(diagnostics.ReadHistoryResumeCursor(Conversation, Sent, end));
        Assert.Null(diagnostics.ReadHistoryResumeCursor(Conversation, Sent.AddDays(-1), end));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("0")]
    [InlineData("has space")]
    [InlineData("has\tcontrol")]
    [InlineData("has\ncontrol")]
    [InlineData("不透明游标")]
    [InlineData("too-long")]
    public void InvalidIncompleteResumeCursorFailsClosedWithoutReturningLatestOrSensitiveText(string? cursor)
    {
        using var directory = new TestDirectory();
        using var writer = directory.Seed();
        var value = cursor == "too-long" ? new string('x', 161) : cursor;
        Checkpoint(writer, Conversation, Sent, Sent.AddDays(1), value, 0);
        using var diagnostics = directory.Open();
        var error = Assert.Throws<InvalidOperationException>(() =>
            diagnostics.ReadHistoryResumeCursor(Conversation, Sent, Sent.AddDays(1)));
        Assert.Null(error.InnerException);
        Assert.Equal("The exact history resume checkpoint is unavailable or invalid.", error.Message);
        Assert.DoesNotContain("sensitive-checkpoint-status", error.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void ResumeRejectsInvalidCompletedFlagChangedAccountAndInvalidInputs()
    {
        using var directory = new TestDirectory();
        using var writer = directory.Seed();
        var end = Sent.AddDays(1);
        Checkpoint(writer, Conversation, Sent, end, "opaque", 2);
        using var diagnostics = directory.Open();
        Assert.Throws<InvalidOperationException>(() => diagnostics.ReadHistoryResumeCursor(Conversation, Sent, end));
        Assert.Throws<ArgumentException>(() => diagnostics.ReadHistoryResumeCursor(
            new ConversationRef("900000000000", ConversationKind.Group, Peer), Sent, end));
        Assert.Throws<ArgumentException>(() => diagnostics.ReadHistoryResumeCursor(Conversation, Sent, Sent));
        Assert.Throws<ArgumentException>(() => diagnostics.ReadHistoryResumeCursor(Conversation, default, end));
        writer.Execute("UPDATE history_checkpoints SET completed=0");
        writer.Execute("UPDATE archive_account SET account_id=?", "900000000000");
        var error = Assert.Throws<InvalidOperationException>(() => diagnostics.ReadHistoryResumeCursor(Conversation, Sent, end));
        Assert.Null(error.InnerException);
        Assert.DoesNotContain("900000000000", error.ToString(), StringComparison.Ordinal);
        diagnostics.Dispose();
        Assert.Throws<ObjectDisposedException>(() => diagnostics.ReadHistoryResumeCursor(Conversation, Sent, end));
    }

    [Fact]
    public void ExistingSevenArgumentDiagnosticConstructionKeepsAnEmptyTransitionList()
    {
        var result = new ArchiveConflictDiagnosticResult(0, 0, 0, 0, 0, 0, []);
        Assert.Empty(result.ElementTransitions);
    }

    [Theory]
    [InlineData(MessageElementKind.Image, "[图片]", ArchiveSourcePlaceholder.None,
        MessageElementKind.Unknown, "[空消息]", ArchiveSourcePlaceholder.EmptyMessage)]
    [InlineData(MessageElementKind.Unknown, "[空消息]", ArchiveSourcePlaceholder.EmptyMessage,
        MessageElementKind.Image, "[图片]", ArchiveSourcePlaceholder.None)]
    [InlineData(MessageElementKind.Unknown, "[未解析消息段]", ArchiveSourcePlaceholder.UnparsedSegment,
        MessageElementKind.Unknown, "[合并转发]", ArchiveSourcePlaceholder.MergedForward)]
    [InlineData(MessageElementKind.Unknown, "[合并转发]", ArchiveSourcePlaceholder.MergedForward,
        MessageElementKind.Unknown, "[未解析消息段]", ArchiveSourcePlaceholder.UnparsedSegment)]
    [InlineData(MessageElementKind.Unknown, "sensitive-old-unknown-body", ArchiveSourcePlaceholder.Other,
        MessageElementKind.Unknown, "sensitive-new-unknown-body", ArchiveSourcePlaceholder.Other)]
    [InlineData(MessageElementKind.Text, "[空消息]", ArchiveSourcePlaceholder.None,
        MessageElementKind.Unknown, "[空消息]", ArchiveSourcePlaceholder.EmptyMessage)]
    [InlineData(MessageElementKind.Unknown, "[空消息] ", ArchiveSourcePlaceholder.Other,
        MessageElementKind.Unknown, "[空消息]", ArchiveSourcePlaceholder.EmptyMessage)]
    [InlineData(MessageElementKind.Unknown, "[未解析消息段]suffix", ArchiveSourcePlaceholder.Other,
        MessageElementKind.Unknown, "[未解析消息段]", ArchiveSourcePlaceholder.UnparsedSegment)]
    [InlineData(MessageElementKind.Text, "sensitive-original-body", ArchiveSourcePlaceholder.None,
        MessageElementKind.Image, "[图片]", ArchiveSourcePlaceholder.None)]
    public void ElementTransitionsUseExactUnknownConstantsAndNeverClassifyOrdinaryTextAsSourceFallback(
        MessageElementKind storedKind, string storedText, ArchiveSourcePlaceholder storedPlaceholder,
        MessageElementKind incomingKind, string incomingText, ArchiveSourcePlaceholder incomingPlaceholder)
    {
        using var directory = new TestDirectory();
        var original = Copy(Message(), elements: [new MessageElement(0, storedKind, storedText)]);
        var incoming = Copy(Message(), elements: [new MessageElement(0, incomingKind, incomingText)]);
        using var writer = directory.Seed(original);
        using var diagnostics = directory.Open();
        var result = diagnostics.Compare([incoming]);
        Assert.Equal(new ArchiveConflictElementTransition(storedKind, incomingKind, storedPlaceholder, incomingPlaceholder, 1),
            Assert.Single(result.ElementTransitions));
        var serialized = JsonSerializer.Serialize(result, new JsonSerializerOptions
        {
            Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
            Converters = { new JsonStringEnumConverter() }
        });
        foreach (var sensitive in new[] { storedText, incomingText, Account, Peer, original.MessageId })
            Assert.DoesNotContain(sensitive, serialized, StringComparison.Ordinal);
    }

    [Fact]
    public void TransitionAggregationContainsOnlyFixedKindsPlaceholdersAndCountsWithoutLeakingAttributeOrTextValues()
    {
        using var directory = new TestDirectory();
        var attributes = new Dictionary<string, string> { ["file"] = "sensitive-file-value",
            ["url"] = OldUrl, ["sensitive-attribute-name"] = "sensitive-attribute-value" };
        var original = Copy(Message(), elements: [new MessageElement(0, MessageElementKind.Image, "[图片]", attributes),
            new MessageElement(1, MessageElementKind.Image, "[图片]", attributes)]);
        var incoming = Copy(Message(), elements: [new MessageElement(0, MessageElementKind.Unknown, "[空消息]"),
            new MessageElement(1, MessageElementKind.Unknown, "[空消息]")]);
        using var writer = directory.Seed(original);
        using var diagnostics = directory.Open();
        var result = diagnostics.Compare([incoming]);
        Assert.Equal(1, result.CoreConflictMessages);
        Assert.Equal(new ArchiveConflictElementTransition(MessageElementKind.Image, MessageElementKind.Unknown,
            ArchiveSourcePlaceholder.None, ArchiveSourcePlaceholder.EmptyMessage, 2), Assert.Single(result.ElementTransitions));
        var rendered = JsonSerializer.Serialize(result, new JsonSerializerOptions
        {
            Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
            Converters = { new JsonStringEnumConverter() }
        }) + result + string.Join(';', result.ElementTransitions);
        foreach (var sensitive in new[] { "sensitive", Account, Peer, original.MessageId, OldUrl, "[图片]", "[空消息]" })
            Assert.DoesNotContain(sensitive, rendered, StringComparison.Ordinal);
    }

    private static void Checkpoint(EncryptedSqliteConnection connection, ConversationRef conversation,
        DateTimeOffset start, DateTimeOffset end, string? cursor, int completed) =>
        connection.Execute("INSERT INTO history_checkpoints VALUES(?,?,?,?,?,?)", conversation.ScopeKey,
            start.UtcTicks, end.UtcTicks, cursor, completed, "sensitive-checkpoint-status");

    private static CanonicalMessage Message(string nativeId = "sensitive-native-id", MessageElementKind kind = MessageElementKind.Image,
        IReadOnlyDictionary<string, string>? attributes = null) => new(
        MessageIdentity.CreateStableNative(Peer, nativeId), Peer, "sensitive-group", "sensitive-sender-id", "sensitive-sender-name",
        Sent, Sent, Sent, [new MessageElement(0, kind, "sensitive-original-body", attributes)], Conversation);

    private static CanonicalMessage Copy(CanonicalMessage original, MessageIdentity? identity = null,
        ConversationRef? conversation = null, string? sender = null, DateTimeOffset? time = null,
        IReadOnlyList<MessageElement>? elements = null) => new(identity ?? original.Identity, original.GroupId,
        original.GroupDisplayName, sender ?? original.SenderId, original.SenderDisplayName, time ?? original.ServerTimestampUtc,
        original.FirstObservedAtUtc, original.LastObservedAtUtc, elements ?? original.Elements, conversation ?? original.Conversation);

    private static string[] Schema(EncryptedSqliteConnection connection) => connection.Query("SELECT name,sql FROM sqlite_master ORDER BY name")
        .Select(row => JsonSerializer.Serialize(row)).ToArray();
    private static string[] Rows(EncryptedSqliteConnection connection) => connection.Query("SELECT id,payload,content_hash FROM messages ORDER BY id")
        .Select(row => JsonSerializer.Serialize(row)).ToArray();

    private sealed class TestDirectory : IDisposable
    {
        private const string Parent = @"D:\QQ-AI-Assistant\Temp\encrypted-conflict-diagnostic-tests";
        private readonly string _path = Path.Combine(Parent, Guid.NewGuid().ToString("N"));
        private readonly byte[] _key = RandomNumberGenerator.GetBytes(32);
        internal TestDirectory(bool bindAccount = true)
        {
            ManagedPathGuard.ValidateExistingPathChain(FixedRuntimeLayout.CreateProduction(), _path);
            Directory.CreateDirectory(_path);
            using var archive = EncryptedMessageArchive.OpenForTests(DatabasePath, _key);
            if (bindAccount) archive.BindAccount(Account);
        }
        internal string DatabasePath => Path.Combine(_path, "messages.db");
        internal EncryptedSqliteConnection Seed(params CanonicalMessage[] messages)
        {
            var connection = new EncryptedSqliteConnection(DatabasePath, _key);
            foreach (var message in messages)
                connection.Execute("INSERT INTO messages VALUES(?,?,?,?,?,?,?)", message.MessageId, message.GroupId,
                    message.SenderId, message.ServerTimestampUtc.UtcTicks, StoredMessageCodec.Encode(message),
                    message.VisibleText, "sensitive-legacy-hash");
            return connection;
        }
        internal ArchiveConflictDiagnostics Open() => ArchiveConflictDiagnostics.OpenForTests(DatabasePath, _key, Account);
        internal EncryptedSqliteConnection ReadOnlyConnection() => new(DatabasePath, _key, readOnly: true);
        public void Dispose()
        {
            CryptographicOperations.ZeroMemory(_key);
            var resolved = Path.GetFullPath(_path);
            if (!string.Equals(Path.GetDirectoryName(resolved), Parent, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("The synthetic diagnostic test path escaped its exact D-drive parent.");
            ManagedPathGuard.ValidateExistingPathChain(FixedRuntimeLayout.CreateProduction(), resolved);
            if (Directory.Exists(resolved)) Directory.Delete(resolved, recursive: true);
        }
    }
}
