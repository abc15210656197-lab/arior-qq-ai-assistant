using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using QqAiAssistant.Contracts.Messages;
using QqAiAssistant.Contracts.Sources;
using QqAiAssistant.Core.Storage;
using QqAiAssistant.Platform.Windows.Storage;
using QqAiAssistant.Search.Catalog;

namespace QqAiAssistant.Platform.Windows.Tests.Storage;

/// <summary>Entirely synthetic messages and unique temporary encrypted database files.</summary>
public sealed class AcademicHistoryReceiptTests
{
    private const string Account = "10001";
    private const string Group = "20002";
    private const string OtherGroup = "20003";
    private static readonly DateTimeOffset Start = new(2026, 11, 8, 4, 0, 0, TimeSpan.Zero);

    [Fact]
    public void HistoryMessageAndReceiptCommitTogetherAndDuplicatePagesDoNotCreateNewReceipts()
    {
        using var fixture = new Fixture();
        using var archive = fixture.Open();
        var original = Envelope(Group, "original");
        archive.IngestHistory([original]);
        var fresh = Envelope(Group, "fresh");
        var conflict = Envelope(Group, "original", text: "不同的原文");
        Assert.Throws<MessageIdentityConflictException>(() =>
            archive.IngestHistory([fresh, conflict], Set(fresh.Message.MessageId)));
        Assert.Equal(1, archive.Count().Messages);
        Assert.Empty(archive.ReadAcademicRealtimeReceipts(Account, 12));

        Assert.Equal(1, archive.IngestHistory([fresh], Set(fresh.Message.MessageId)).NewMessages);
        Assert.Equal(0, archive.IngestHistory([fresh], Set(fresh.Message.MessageId)).NewMessages);
        var receipt = Assert.Single(archive.ReadAcademicRealtimeReceiptArrivals(Account, 12));
        Assert.Equal(fresh.Message.MessageId, receipt.Message.MessageId);
        Assert.Equal(fresh.Message.FirstObservedAtUtc, receipt.FirstObservedAtUtc);
        archive.CompleteAcademicRealtimeReceipts(Account, [receipt.Message.MessageId]);
        archive.IngestHistory([fresh], Set(fresh.Message.MessageId));
        Assert.Empty(archive.ReadAcademicRealtimeReceipts(Account, 12));
    }

    [Fact]
    public void FilteringBeforeReceiptLimitRetainsUnavailableGroupsAcrossRestart()
    {
        using var fixture = new Fixture();
        var first = Envelope(Group, "first");
        var second = Envelope(Group, "second");
        var available = Envelope(OtherGroup, "available");
        using (var archive = fixture.Open())
            archive.IngestHistory([first, second, available], Set(first.Message.MessageId, second.Message.MessageId, available.Message.MessageId));

        using (var reopened = fixture.Open())
        {
            Assert.Empty(reopened.ReadAcademicRealtimeReceipts(Account, 1, []));
            var receipt = Assert.Single(reopened.ReadAcademicRealtimeReceipts(Account, 1, [OtherGroup]));
            Assert.Equal(available.Message.MessageId, receipt.MessageId);
            reopened.CompleteAcademicRealtimeReceipts(Account, [receipt.MessageId]);
            Assert.Equal(2, reopened.ReadAcademicRealtimeReceipts(Account, 12, [Group]).Count);
            Assert.Throws<InvalidOperationException>(() => reopened.ReadAcademicRealtimeReceipts("99999", 1, []));
        }
        using var final = fixture.Open();
        Assert.Equal(new[] { first.Message.MessageId, second.Message.MessageId },
            final.ReadAcademicRealtimeReceipts(Account, 12, [Group]).Select(receipt => receipt.MessageId));
        Assert.Empty(final.ReadAcademicRealtimeReceipts(Account, 12, [OtherGroup]));
    }

    [Fact]
    public void ReceiptSelectionRejectsUnknownPrivateAndUnauthenticatedMessages()
    {
        using var fixture = new Fixture();
        using var archive = fixture.Open();
        var group = Envelope(Group, "group");
        var privateMessage = Envelope(Group, "private", kind: ConversationKind.Private);
        var realtime = Envelope(Group, "realtime", source: MessageSourceType.NapCatRealtime);
        Assert.Throws<ArgumentException>(() => archive.IngestHistory([group], Set("not-in-this-page")));
        Assert.Throws<ArgumentException>(() => archive.IngestHistory([privateMessage], Set(privateMessage.Message.MessageId)));
        Assert.Throws<ArgumentException>(() => archive.IngestHistory([realtime], Set(realtime.Message.MessageId)));
        Assert.Equal(0, archive.Count().Messages);
        Assert.Empty(archive.ReadAcademicRealtimeReceipts(Account, 12));

        archive.IngestHistory([group, privateMessage], Set(group.Message.MessageId));
        Assert.Equal(group.Message.MessageId, Assert.Single(archive.ReadAcademicRealtimeReceipts(Account, 12)).MessageId);
    }

    private static HashSet<string> Set(params string[] ids) => new(ids, StringComparer.Ordinal);

    private static SourceMessageEnvelope Envelope(string group, string nativeId, string text = "完全合成的通知",
        ConversationKind kind = ConversationKind.Group, MessageSourceType source = MessageSourceType.NapCatBackfill)
    {
        var conversation = new ConversationRef(Account, kind, group);
        var identity = MessageIdentity.CreateStableNative(conversation.ScopeKey, "napcat:" + nativeId);
        var message = new CanonicalMessage(identity, conversation.ScopeKey, "合成会话", "30003", "合成发送者",
            Start, Start, Start, [new MessageElement(0, MessageElementKind.Text, text)], conversation);
        var observation = new MessageObservation("synthetic-obs-" + identity.MessageId, identity.MessageId, source,
            "synthetic-receipt-batch", nativeId, Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(nativeId))).ToLowerInvariant(),
            "synthetic/v1", "synthetic/1", new SourceTimestampMetadata(Start.ToString("O", CultureInfo.InvariantCulture),
                SourceTimestampKind.Iso8601, SourceTimeZoneStatus.ExplicitOffset, originalUtcOffsetMinutes: 0, fractionalSecondDigits: 7), [], Start);
        return new(message, observation);
    }

    private sealed class Fixture : IDisposable
    {
        private readonly byte[] _key = RandomNumberGenerator.GetBytes(32);
        private readonly string _path = Path.Combine(@"D:\QQ-AI-Assistant\Temp",
            "academic-receipt-test-" + Guid.NewGuid().ToString("N") + ".db");

        internal EncryptedMessageArchive Open()
        {
            var archive = EncryptedMessageArchive.OpenForTests(_path, _key);
            archive.BindAccount(Account);
            return archive;
        }

        public void Dispose()
        {
            CryptographicOperations.ZeroMemory(_key);
            foreach (var suffix in new[] { string.Empty, "-wal", "-shm", "-journal" }) File.Delete(_path + suffix);
        }
    }
}
