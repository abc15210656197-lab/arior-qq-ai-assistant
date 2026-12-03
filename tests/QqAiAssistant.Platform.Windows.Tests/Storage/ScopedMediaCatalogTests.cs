using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using QqAiAssistant.Contracts.Messages;
using QqAiAssistant.Contracts.Sources;
using QqAiAssistant.Core.Storage;
using QqAiAssistant.Platform.Windows.Storage;
using QqAiAssistant.Search.Authorization;

namespace QqAiAssistant.Platform.Windows.Tests.Storage;

public sealed class ScopedMediaCatalogTests
{
    private const string Account = "10001", Group = "20001";
    private static readonly DateTimeOffset Start = new(2026, 10, 29, 0, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData(MessageElementKind.File)]
    [InlineData(MessageElementKind.Image)]
    public void CatalogListsOnlyMatchingElementsInTheSelectedScopeNewestFirst(MessageElementKind kind)
    {
        using var fixture = new Fixture();
        using var archive = fixture.Open();
        archive.BindAccount(Account);
        var older = Envelope("one", Group, Start, kind);
        var newer = Envelope("two", Group, Start.AddMinutes(2), kind);
        var tied = Envelope("three", Group, newer.Message.ServerTimestampUtc, kind);
        var otherKind = kind == MessageElementKind.File ? MessageElementKind.Image : MessageElementKind.File;
        archive.Ingest([older, newer, tied, Envelope("before", Group, Start.AddTicks(-1), kind),
            Envelope("end-boundary", Group, Start.AddHours(1), kind), Envelope("other-group", "20002", Start, kind),
            Envelope("false-positive", Group, Start.AddMinutes(3), kind, literal: true),
            Envelope("other-kind", Group, Start, otherKind)]);

        var page = ReadCatalog(archive, kind, Scope());

        Assert.True(page.ListingIsComplete);
        var expected = new[] { newer.Message.MessageId, tied.Message.MessageId }
            .OrderDescending(StringComparer.Ordinal).Append(older.Message.MessageId);
        Assert.Equal(expected, page.Messages.Select(item => item.MessageId));
        Assert.All(page.Messages, item => Assert.Contains(item.Elements, element => element.Kind == kind));
        Assert.Equal(8, archive.Count().Messages);
    }

    [Fact]
    public void FullReadMediaCatalogKeepsEveryMatchingElementAcrossEqualTimestampPages()
    {
        using var fixture = new Fixture();
        using var archive = fixture.Open();
        archive.BindAccount(Account);
        var files = Enumerable.Range(1, 300).Select(index => Envelope("paged-" + index, Group, Start)).ToArray();
        archive.Ingest(files.Concat([Envelope("other-group", "20002", Start),
            Envelope("out-of-scope", Group, Start.AddHours(1)),
            Envelope("literal", Group, Start, literal: true)]).ToArray());

        var entries = archive.ReadScopedMediaElements(Scope(), MessageElementKind.File);

        Assert.Equal(files.Select(file => file.Message.MessageId).OrderDescending(StringComparer.Ordinal),
            entries.Select(entry => entry.MessageId));
        Assert.All(entries, entry =>
        {
            Assert.Equal(Group, entry.GroupId);
            Assert.Equal(Start, entry.SentAtUtc);
            Assert.Equal(0, entry.ElementPosition);
            Assert.Equal("123", entry.DeclaredSize);
        });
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

    [Theory]
    [InlineData(MessageElementKind.File)]
    [InlineData(MessageElementKind.Image)]
    public void SentinelReportsIncompleteEvenWhenTheOnlyReadCandidateIsLiteralText(MessageElementKind kind)
    {
        using var fixture = new Fixture();
        using var archive = fixture.Open();
        archive.BindAccount(Account);
        var newestMedia = Envelope("newest-media", Group, Start.AddSeconds(1), kind);
        archive.Ingest([Envelope("old", Group, Start, kind), newestMedia,
            Envelope("newest-text", Group, Start.AddSeconds(2), kind, literal: true)]);

        var textOnly = ReadCatalog(archive, kind, Scope(), maximum: 1);
        var withMedia = ReadCatalog(archive, kind, Scope(), maximum: 2);

        Assert.False(textOnly.ListingIsComplete);
        Assert.Empty(textOnly.Messages);
        Assert.False(withMedia.ListingIsComplete);
        Assert.Equal(newestMedia.Message.MessageId, Assert.Single(withMedia.Messages).MessageId);
        Assert.Equal(3, archive.Count().Messages);
    }

    [Theory]
    [InlineData(MessageElementKind.File)]
    [InlineData(MessageElementKind.Image)]
    public void LiteralMarkerAloneProducesACompleteEmptyListing(MessageElementKind kind)
    {
        using var fixture = new Fixture();
        using var archive = fixture.Open();
        archive.BindAccount(Account);
        archive.Ingest([Envelope("ordinary-text", Group, Start, kind, literal: true)]);

        var page = ReadCatalog(archive, kind, Scope());

        Assert.Empty(page.Messages);
        Assert.True(page.ListingIsComplete);
    }

    [Theory]
    [InlineData(MessageElementKind.File)]
    [InlineData(MessageElementKind.Image)]
    public void CancelledOrInvalidCatalogRequestsDoNotChangeTheArchive(MessageElementKind kind)
    {
        using var fixture = new Fixture();
        using var archive = fixture.Open();
        archive.BindAccount(Account);
        archive.Ingest([Envelope("retained", Group, Start, kind)]);
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        Assert.ThrowsAny<OperationCanceledException>(() => ReadCatalog(archive, kind, Scope(), token: cancellation.Token));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            ReadCatalog(archive, kind, Scope(), maximum: EncryptedMessageArchive.MaximumFullReadMessages + 1));
        Assert.Throws<InvalidOperationException>(() =>
            ReadCatalog(archive, kind, new QueryScope(["qqdm:10002:20001"], Start, Start.AddHours(1))));
        Assert.Equal(1, archive.Count().Messages);
    }

    [Theory]
    [InlineData(MessageElementKind.File, false)]
    [InlineData(MessageElementKind.File, true)]
    [InlineData(MessageElementKind.Image, false)]
    [InlineData(MessageElementKind.Image, true)]
    public void CatalogRejectsAnIndexTimestampInconsistentWithThePayload(MessageElementKind kind, bool outsideScope)
    {
        using var fixture = new Fixture();
        using var archive = fixture.Open();
        archive.BindAccount(Account);
        var source = Envelope("inconsistent-time", Group, outsideScope ? Start.AddHours(1) : Start, kind);
        var verified = Envelope("verified", Group, Start.AddSeconds(1), kind);
        archive.Ingest([source, verified]);
        using (var connection = fixture.OpenConnection())
            connection.Execute("UPDATE messages SET sent_ticks=? WHERE id=?", Start.AddTicks(1).UtcTicks, source.Message.MessageId);

        var error = Assert.Throws<InvalidDataException>(() => ReadCatalog(archive, kind, Scope()));

        Assert.Equal(kind == MessageElementKind.File
            ? "Scoped file index is inconsistent."
            : "Scoped image index is inconsistent.", error.Message);
    }

    private static (IReadOnlyList<CanonicalMessage> Messages, bool ListingIsComplete) ReadCatalog(
        EncryptedMessageArchive archive, MessageElementKind kind, QueryScope scope,
        int maximum = EncryptedMessageArchive.MaximumFullReadMessages, CancellationToken token = default)
    {
        if (kind == MessageElementKind.File)
        {
            var files = archive.ReadScopedFileMessages(scope, maximum, token);
            return (files.Messages, files.ListingIsComplete);
        }
        var images = archive.ReadScopedImageMessages(scope, maximum, token);
        return (images.Messages, images.ListingIsComplete);
    }

    private static QueryScope Scope() => new([Group], Start, Start.AddHours(1));
    private static SourceMessageEnvelope Envelope(string native, string peer, DateTimeOffset at,
        MessageElementKind kind = MessageElementKind.File, bool literal = false)
    {
        var conversation = new ConversationRef(Account, ConversationKind.Group, peer);
        var marker = kind == MessageElementKind.File ? "[文件 synthetic.pdf]" : "[图片]";
        var attributes = kind == MessageElementKind.File && !literal
            ? new Dictionary<string, string> { ["file_id"] = "synthetic-file-" + native, ["size"] = "123" }
            : null;
        var element = literal ? new MessageElement(0, MessageElementKind.Text, marker + " only literal text")
            : new MessageElement(0, kind, marker, attributes);
        var message = new CanonicalMessage(MessageIdentity.CreateStableNative(conversation.ScopeKey, "napcat:" + native),
            conversation.ScopeKey, "合成资料群", "synthetic-sender", "合成发送人", at, at, at, [element], conversation);
        var observation = new MessageObservation("synthetic-media-observation-" + native, message.MessageId, MessageSourceType.NapCatRealtime,
            "synthetic-media-batch", native, Convert.ToHexString(SHA256.HashData("synthetic observation"u8)).ToLowerInvariant(),
            "synthetic/v1", "synthetic/1", new(at.ToString("O", CultureInfo.InvariantCulture), SourceTimestampKind.Iso8601,
                SourceTimeZoneStatus.ExplicitOffset, 0, 7), [], at);
        return new(message, observation);
    }
    private sealed class Fixture : IDisposable
    {
        private const string Parent = @"D:\QQ-AI-Assistant\Temp\scoped-media-catalog-tests";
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
