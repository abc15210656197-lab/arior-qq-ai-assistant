using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using QqAiAssistant.Contracts.Messages;
using QqAiAssistant.Contracts.Sources;
using QqAiAssistant.Core.Storage;
using QqAiAssistant.Platform.Windows.Storage;
using QqAiAssistant.Search.Authorization;

namespace QqAiAssistant.Platform.Windows.Tests.Storage;

public sealed class NativeImageReferenceArchiveTests
{
    private static readonly DateTimeOffset At = DateTimeOffset.Parse("2026-10-28T00:00:00Z", CultureInfo.InvariantCulture);
    private const string Account = "10001";
    private const string Peer = "20001";

    [Theory]
    [InlineData(MessageSourceType.NapCatRealtime, "12345")]
    [InlineData(MessageSourceType.NapCatBackfill, "-2147483648")]
    [InlineData(MessageSourceType.NapCatRealtime, "9223372036854775807")]
    [InlineData(MessageSourceType.NapCatBackfill, "-9223372036854775808")]
    public void ProvenNativeReferencesSurviveReopenWithoutChangingOriginals(MessageSourceType kind, string native)
    {
        using var fixture = new Fixture();
        var envelope = Envelope(native, kind);
        using (var archive = fixture.Open()) { archive.BindAccount(Account); archive.Ingest([envelope]); }
        using var reopened = fixture.Open();
        var before = fixture.StoredMessage(envelope.Message.MessageId);
        var counts = reopened.Count();
        Assert.Equal(native, reopened.ReadScopedNativeMessageReference(Scope(), envelope.Message.MessageId));
        Assert.Equal(before, fixture.StoredMessage(envelope.Message.MessageId));
        Assert.Equal(counts, reopened.Count());
        Assert.Equal("[图片]", reopened.ReadScopedMessage(Scope(), envelope.Message.MessageId)!.VisibleText);
    }

    [Fact]
    public void MessageMustBeInsideTheExactConversationAndHalfOpenTimeWindow()
    {
        using var fixture = new Fixture(); using var archive = fixture.Open(); archive.BindAccount(Account);
        var envelope = Envelope("23456"); archive.Ingest([envelope]);
        var id = envelope.Message.MessageId;
        Assert.Null(archive.ReadScopedNativeMessageReference(new(["30001"], At, At.AddMinutes(1)), id));
        Assert.Null(archive.ReadScopedNativeMessageReference(new([Peer], At.AddTicks(1), At.AddMinutes(1)), id));
        Assert.Null(archive.ReadScopedNativeMessageReference(new([Peer], At.AddMinutes(-1), At), id));
        Assert.Null(archive.ReadScopedNativeMessageReference(Scope(), "msg_native_unavailable"));
        Assert.Equal("23456", archive.ReadScopedNativeMessageReference(new([Peer], At, At.AddTicks(1)), id));
    }

    [Fact]
    public void PrivatePeerReferencesCannotCrossTheBoundAccountScopeKey()
    {
        using var fixture = new Fixture(); using var archive = fixture.Open(); archive.BindAccount(Account);
        var conversation = new ConversationRef(Account, ConversationKind.Private, Peer);
        var envelope = Envelope("34567", conversation: conversation); archive.Ingest([envelope]);
        var samePeerOtherAccount = new ConversationRef("10002", ConversationKind.Private, Peer);
        Assert.Null(archive.ReadScopedNativeMessageReference(Scope(samePeerOtherAccount.ScopeKey), envelope.Message.MessageId));
        Assert.Equal("34567", archive.ReadScopedNativeMessageReference(Scope(conversation.ScopeKey), envelope.Message.MessageId));
    }

    [Fact]
    public void ImportedAndAmbiguousMessagesNeverGrantNativeLookup()
    {
        using var fixture = new Fixture(); using var archive = fixture.Open(); archive.BindAccount(Account);
        var imported = Envelope("45678", MessageSourceType.UserImport);
        var ambiguous = Envelope("56789", ambiguous: true);
        archive.Ingest([imported, ambiguous]);
        Assert.Null(archive.ReadScopedNativeMessageReference(Scope(), imported.Message.MessageId));
        Assert.Null(archive.ReadScopedNativeMessageReference(Scope(), ambiguous.Message.MessageId));
    }

    [Theory]
    [InlineData("../other.png")]
    [InlineData("https://example.org/image")]
    [InlineData("C:/synthetic/secret.png")]
    [InlineData("+67890")]
    [InlineData("678.90")]
    [InlineData("6e4")]
    [InlineData("9223372036854775808")]
    [InlineData("-9223372036854775809")]
    [InlineData("６７８９０")]
    [InlineData("-99999")]
    public void InvalidOrDifferentlyHashedReferencesAreNotReturned(string badReference)
    {
        using var fixture = new Fixture(); using var archive = fixture.Open(); archive.BindAccount(Account);
        var envelope = Envelope("67890"); archive.Ingest([envelope]);
        fixture.ReplaceObservation(envelope.Message.MessageId, Metadata(envelope.Message.MessageId, badReference));
        Assert.Null(archive.ReadScopedNativeMessageReference(Scope(), envelope.Message.MessageId));
    }

    [Theory]
    [InlineData("not-json")]
    [InlineData("array")]
    [InlineData("wrong-message")]
    [InlineData("wrong-source")]
    [InlineData("string-source")]
    [InlineData("numeric-reference")]
    [InlineData("missing-reference")]
    [InlineData("oversized")]
    public void MalformedObservationMetadataFailsClosed(string mutation)
    {
        using var fixture = new Fixture(); using var archive = fixture.Open(); archive.BindAccount(Account);
        var envelope = Envelope("78901"); archive.Ingest([envelope]);
        var id = envelope.Message.MessageId;
        var payload = mutation switch
        {
            "not-json" => "{",
            "array" => "[]",
            "wrong-message" => Metadata("msg_native_unrelated", "78901"),
            "wrong-source" => Metadata(id, "78901", MessageSourceType.UserImport),
            "string-source" => JsonSerializer.Serialize(new { MessageId = id, SourceType = "2", ExternalId = "78901" }),
            "numeric-reference" => JsonSerializer.Serialize(new { MessageId = id, SourceType = 2, ExternalId = 78901 }),
            "missing-reference" => JsonSerializer.Serialize(new { MessageId = id, SourceType = 2 }),
            "oversized" => new string('x', 65537),
            _ => throw new ArgumentException(nameof(mutation))
        };
        fixture.ReplaceObservation(id, payload);
        Assert.Null(archive.ReadScopedNativeMessageReference(Scope(), id));
    }

    [Theory]
    [InlineData(31, true)]
    [InlineData(32, false)]
    public void SearchIsBoundedToTheNewestThirtyTwoNativeObservations(int invalidLaterRows, bool found)
    {
        using var fixture = new Fixture(); using var archive = fixture.Open(); archive.BindAccount(Account);
        var envelope = Envelope("89012"); archive.Ingest([envelope]);
        for (var index = 0; index < invalidLaterRows; index++) fixture.AddObservation(envelope.Message.MessageId, index, "{}");
        Assert.Equal(found ? "89012" : null, archive.ReadScopedNativeMessageReference(Scope(), envelope.Message.MessageId));
    }

    [Fact]
    public void NewerNonNativeObservationsCannotSubstituteOrHideTheProvenNativeReference()
    {
        using var fixture = new Fixture(); using var archive = fixture.Open(); archive.BindAccount(Account);
        var envelope = Envelope("90123"); archive.Ingest([envelope]);
        for (var index = 0; index < 40; index++) fixture.AddObservation(envelope.Message.MessageId, index,
            Metadata(envelope.Message.MessageId, "11111", MessageSourceType.UserImport), MessageSourceType.UserImport);
        Assert.Equal("90123", archive.ReadScopedNativeMessageReference(Scope(), envelope.Message.MessageId));
    }

    [Fact]
    public void DisposedArchiveCannotReturnAReference()
    {
        using var fixture = new Fixture(); var archive = fixture.Open(); archive.Dispose();
        Assert.Throws<ObjectDisposedException>(() => archive.ReadScopedNativeMessageReference(Scope(), "msg_native_synthetic"));
    }

    private static QueryScope Scope(string group = Peer) => new([group], At, At.AddMinutes(1));
    private static string Metadata(string messageId, string native, MessageSourceType kind = MessageSourceType.NapCatRealtime) =>
        JsonSerializer.Serialize(new { MessageId = messageId, ExternalId = native, SourceType = (int)kind });

    private static SourceMessageEnvelope Envelope(string native, MessageSourceType kind = MessageSourceType.NapCatRealtime,
        ConversationRef? conversation = null, bool ambiguous = false)
    {
        conversation ??= new(Account, ConversationKind.Group, Peer);
        var elements = new MessageElement[] { new(0, MessageElementKind.Image, "[图片]",
            new Dictionary<string, string> { ["url"] = "D:/synthetic/retained-only.png", ["file"] = "synthetic.png" }) };
        var identity = ambiguous
            ? MessageIdentity.CreateAmbiguousHeuristic(conversation.ScopeKey, "synthetic-sender", At, elements, "one")
            : MessageIdentity.CreateStableNative(conversation.ScopeKey, "napcat:" + native);
        var message = new CanonicalMessage(identity, conversation.ScopeKey, "合成图片会话", "synthetic-sender", "合成发送人",
            At, At, At, elements, conversation);
        var observation = new MessageObservation("synthetic-native-image-" + native, message.MessageId, kind,
            "synthetic-native-image-batch", native,
            Convert.ToHexString(SHA256.HashData("synthetic image observation"u8)).ToLowerInvariant(), "synthetic/v1", "synthetic/1",
            new(At.ToString("O", CultureInfo.InvariantCulture), SourceTimestampKind.Iso8601,
                SourceTimeZoneStatus.ExplicitOffset, 0, 7), [], At);
        return new(message, observation);
    }

    private sealed class Fixture : IDisposable
    {
        private const string Parent = @"D:\QQ-AI-Assistant\Temp\encrypted-image-reference-tests";
        private readonly string _directory = Path.Combine(Parent, Guid.NewGuid().ToString("N"));
        private readonly byte[] _key = RandomNumberGenerator.GetBytes(32);
        private string DatabasePath => Path.Combine(_directory, "messages.db");
        public Fixture()
        { ManagedPathGuard.ValidateExistingPathChain(FixedRuntimeLayout.CreateProduction(), _directory); Directory.CreateDirectory(_directory); }
        internal EncryptedMessageArchive Open() => EncryptedMessageArchive.OpenForTests(DatabasePath, _key);
        internal string? StoredMessage(string id)
        { using var connection = new EncryptedSqliteConnection(DatabasePath, _key); return connection.Query("SELECT payload FROM messages WHERE id=?", id).Single()[0]; }
        internal void ReplaceObservation(string id, string payload)
        { using var connection = new EncryptedSqliteConnection(DatabasePath, _key); connection.Execute("UPDATE observations SET payload=? WHERE message_id=?", payload, id); }
        internal void AddObservation(string id, int index, string payload, MessageSourceType kind = MessageSourceType.NapCatRealtime)
        {
            using var connection = new EncryptedSqliteConnection(DatabasePath, _key);
            connection.Execute("INSERT INTO observations VALUES(?,?,?,?,?)", "synthetic-extra-" + index, id, (int)kind, "synthetic-extra-batch", payload);
        }
        public void Dispose()
        {
            CryptographicOperations.ZeroMemory(_key);
            var resolved = Path.GetFullPath(_directory);
            if (!string.Equals(Path.GetDirectoryName(resolved), Parent, StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException();
            ManagedPathGuard.ValidateExistingPathChain(FixedRuntimeLayout.CreateProduction(), resolved);
            if (Directory.Exists(resolved)) Directory.Delete(resolved, recursive: true);
        }
    }
}
