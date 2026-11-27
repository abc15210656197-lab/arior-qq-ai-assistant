using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using QqAiAssistant.Contracts.Messages;
using QqAiAssistant.Contracts.Sources;
using QqAiAssistant.Core.Storage;
using QqAiAssistant.Platform.Windows.Storage;
using QqAiAssistant.Search.Authorization;

namespace QqAiAssistant.Platform.Windows.Tests.Storage;

public sealed class ScopedFileCatalogTests
{
    private const string Account = "10001", Group = "20001";
    private static readonly DateTimeOffset Start = new(2026, 10, 29, 0, 0, 0, TimeSpan.Zero);

    [Fact]
    public void CatalogListsOnlyFileElementsFromTheSelectedGroupAndHalfOpenTimeRangeNewestFirst()
    {
        using var fixture = new Fixture(); using var archive = fixture.Open(); archive.BindAccount(Account);
        var older = Envelope("one", Group, Start);
        var newer = Envelope("two", Group, Start.AddMinutes(2));
        archive.Ingest([older, newer, Envelope("before", Group, Start.AddTicks(-1)),
            Envelope("end-boundary", Group, Start.AddHours(1)), Envelope("other-group", "20002", Start),
            Envelope("false-positive", Group, Start.AddMinutes(3), file: false)]);

        var page = archive.ReadScopedFileMessages(Scope());

        Assert.True(page.ListingIsComplete);
        Assert.Equal(new[] { newer.Message.MessageId, older.Message.MessageId }, page.Messages.Select(item => item.MessageId));
        Assert.All(page.Messages, item => Assert.Contains(item.Elements, element => element.Kind == MessageElementKind.File));
        Assert.Equal(6, archive.Count().Messages);
    }

    [Fact]
    public void PreparedLegacyFileRequiresTheExactAuthorizedSourceAndPosition()
    {
        using var fixture = new Fixture();
        using var archive = fixture.Open();
        archive.BindAccount(Account);
        var selected = Envelope("selected", Group, Start);
        var other = Envelope("other", "20002", Start);
        var atEnd = Envelope("too-late", Group, Start.AddHours(1));
        archive.Ingest([selected, other, atEnd]);

        var blob = new string('F', 64);
        archive.SaveLibraryAsset(Account, new string('0', 64), blob, 5, "invalid legacy JSON", sourcePosition: 0);
        void Save(char key, SourceMessageEnvelope source)
        {
            var id = new string(key, 64);
            var sourceId = source.Message.MessageId;
            var manifest = JsonSerializer.Serialize(new { SourceMessageId = sourceId });
            archive.SaveAttachment(Account, id, sourceId, manifest, [new(1, "first", 0, 5)]);
            archive.SaveLibraryAsset(Account, id, blob, 5, manifest, sourcePosition: 0);
        }
        Save('1', other);
        Save('2', atEnd);
        Save('B', selected);
        Save('A', selected);

        var scope = Scope();
        var result = archive.ReadScopedPreparedQqAttachment(Account, scope, selected.Message.MessageId, 0);
        Assert.NotNull(result);
        Assert.Equal(new string('A', 64), result.Id);
        Assert.Equal(1, result.ParsedUnits);
        Assert.Null(archive.ReadScopedPreparedQqAttachment(Account, scope, other.Message.MessageId, 0));
        Assert.Null(archive.ReadScopedPreparedQqAttachment(Account, scope, atEnd.Message.MessageId, 0));
        Assert.Null(archive.ReadScopedPreparedQqAttachment(Account, scope, selected.Message.MessageId, 1));
        Assert.Null(archive.ReadRetainedQqAttachment(Account, selected.Message.MessageId, 0));
    }

    [Fact]
    public void ScopedMessageLookupExcludesOtherGroupsAndTimesBeforeDecodingTheirContent()
    {
        using var fixture = new Fixture();
        using var archive = fixture.Open();
        archive.BindAccount(Account);
        var selected = Envelope("readable", Group, Start);
        var other = Envelope("foreign", "20002", Start);
        var atEnd = Envelope("after-window", Group, Start.AddHours(1));
        archive.Ingest([selected, other, atEnd]);
        using (var connection = fixture.OpenConnection())
            connection.Execute("UPDATE messages SET payload=? WHERE id IN (?,?)", "malformed synthetic payload",
                other.Message.MessageId, atEnd.Message.MessageId);

        var scope = Scope();
        Assert.Null(archive.ReadScopedMessage(scope, other.Message.MessageId));
        Assert.Null(archive.ReadScopedMessage(scope, atEnd.Message.MessageId));
        Assert.Equal(selected.Message.MessageId, archive.ReadScopedMessage(scope, selected.Message.MessageId)?.MessageId);
    }

    [Fact]
    public void SentinelReportsIncompleteInsteadOfClaimingAllCandidatesWereListed()
    {
        using var fixture = new Fixture(); using var archive = fixture.Open(); archive.BindAccount(Account);
        var older = Envelope("old", Group, Start); var newest = Envelope("new", Group, Start.AddSeconds(1));
        archive.Ingest([older, newest]);

        var page = archive.ReadScopedFileMessages(Scope(), maximum: 1);

        Assert.False(page.ListingIsComplete);
        Assert.Equal(newest.Message.MessageId, Assert.Single(page.Messages).MessageId);
        Assert.Equal(2, archive.Count().Messages);
    }

    [Fact]
    public void FileNamesInPlainTextAreNotMisrepresentedAsDownloadableFiles()
    {
        using var fixture = new Fixture(); using var archive = fixture.Open(); archive.BindAccount(Account);
        archive.Ingest([Envelope("ordinary-text", Group, Start, file: false)]);

        var page = archive.ReadScopedFileMessages(Scope());

        Assert.Empty(page.Messages); Assert.True(page.ListingIsComplete);
    }

    [Fact]
    public void CancelledOrInvalidCatalogRequestsDoNotChangeTheArchive()
    {
        using var fixture = new Fixture(); using var archive = fixture.Open(); archive.BindAccount(Account);
        archive.Ingest([Envelope("retained", Group, Start)]);
        using var cancellation = new CancellationTokenSource(); cancellation.Cancel();

        Assert.ThrowsAny<OperationCanceledException>(() => archive.ReadScopedFileMessages(Scope(), token: cancellation.Token));
        Assert.Throws<ArgumentOutOfRangeException>(() => archive.ReadScopedFileMessages(Scope(), maximum: EncryptedMessageArchive.MaximumFullReadMessages + 1));
        Assert.Throws<InvalidOperationException>(() => archive.ReadScopedFileMessages(new QueryScope(["qqdm:10002:20001"], Start, Start.AddHours(1))));
        Assert.Equal(1, archive.Count().Messages);
    }

    private static QueryScope Scope() => new([Group], Start, Start.AddHours(1));
    private static SourceMessageEnvelope Envelope(string native, string peer, DateTimeOffset at, bool file = true)
    {
        var conversation = new ConversationRef(Account, ConversationKind.Group, peer);
        var element = file ? new MessageElement(0, MessageElementKind.File, "[文件 synthetic.pdf]",
            new Dictionary<string, string> { ["file_id"] = "synthetic-file-" + native, ["size"] = "123" })
            : new MessageElement(0, MessageElementKind.Text, "[文件 ordinary-text.pdf] only literal text");
        var message = new CanonicalMessage(MessageIdentity.CreateStableNative(conversation.ScopeKey, "napcat:" + native),
            conversation.ScopeKey, "合成文件群", "synthetic-sender", "合成发送人", at, at, at, [element], conversation);
        var observation = new MessageObservation("synthetic-file-observation-" + native, message.MessageId, MessageSourceType.NapCatRealtime,
            "synthetic-file-batch", native, Convert.ToHexString(SHA256.HashData("synthetic observation"u8)).ToLowerInvariant(),
            "synthetic/v1", "synthetic/1", new(at.ToString("O", CultureInfo.InvariantCulture), SourceTimestampKind.Iso8601,
                SourceTimeZoneStatus.ExplicitOffset, 0, 7), [], at);
        return new(message, observation);
    }
    private sealed class Fixture : IDisposable
    {
        private const string Parent = @"D:\QQ-AI-Assistant\Temp\scoped-file-catalog-tests";
        private readonly string _directory = Path.Combine(Parent, Guid.NewGuid().ToString("N"));
        private readonly byte[] _key = RandomNumberGenerator.GetBytes(32);
        internal Fixture() { ManagedPathGuard.ValidateExistingPathChain(FixedRuntimeLayout.CreateProduction(), _directory); Directory.CreateDirectory(_directory); }
        internal EncryptedMessageArchive Open() => EncryptedMessageArchive.OpenForTests(Path.Combine(_directory, "synthetic.db"), _key);
        internal EncryptedSqliteConnection OpenConnection() => new(Path.Combine(_directory, "synthetic.db"), _key);
        public void Dispose()
        {
            CryptographicOperations.ZeroMemory(_key);
            var resolved = Path.GetFullPath(_directory);
            if (!string.Equals(Path.GetDirectoryName(resolved), Parent, StringComparison.OrdinalIgnoreCase) ||
                !Guid.TryParseExact(Path.GetFileName(resolved), "N", out _)) throw new InvalidOperationException("Invalid synthetic cleanup target.");
            ManagedPathGuard.ValidateExistingPathChain(FixedRuntimeLayout.CreateProduction(), resolved);
            if (Directory.Exists(resolved)) Directory.Delete(resolved, recursive: true);
        }
    }
}
