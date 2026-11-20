using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using QqAiAssistant.Contracts.Messages;
using QqAiAssistant.Contracts.Sources;
using QqAiAssistant.Core.Storage;
using QqAiAssistant.Platform.Windows.Storage;
using QqAiAssistant.Search.Authorization;

namespace QqAiAssistant.Platform.Windows.Tests.Storage;

/// <summary>Synthetic NapCat-era and SnowLuma observations of the same QQ messages; no live QQ data.</summary>
public sealed class SnowLumaMergeTests
{
    private const string Account = "10001";
    private const string Group = "20002";
    private const string Sender = "30003";
    private static readonly DateTimeOffset Start = new(2026, 10, 30, 8, 0, 0, TimeSpan.Zero);
    private static readonly ConversationRef Conversation = new(Account, ConversationKind.Group, Group);

    [Fact]
    public void UniqueMatchKeepsTheNapCatMessageAndRecordsTheSnowLumaObservationOnIt()
    {
        using var directory = new TestDirectory();
        using var archive = Open(directory);
        var old = NapCat("-71", "明早交作业", Start);
        archive.Ingest([old]);

        var report = archive.IngestHistory([SnowLuma("120288", "-511866213", "明早交作业", Start, backfill: true)]);
        // Repeated intake of the same SnowLuma message resolves through the recorded alias.
        archive.Ingest([SnowLuma("120288", "-511866213", "明早交作业", Start, backfill: false)]);

        Assert.Equal(0, report.NewMessages);
        var stored = Assert.Single(archive.SnapshotMessages());
        Assert.Equal(old.Message.MessageId, stored.MessageId);
        Assert.Equal("明早交作业", stored.VisibleText);
        var scope = new QueryScope([Group], Start, Start.AddSeconds(1));
        Assert.Equal("sl:-511866213:120288", archive.ReadScopedNativeMessageReference(scope, stored.MessageId, snowLuma: true));
        Assert.Equal("-71", archive.ReadScopedNativeMessageReference(scope, stored.MessageId));
    }

    [Fact]
    public void IdenticalMessagesInOneSecondAreNeverMerged()
    {
        using var directory = new TestDirectory();
        using var archive = Open(directory);
        archive.Ingest([NapCat("-1", "收到", Start), NapCat("-2", "收到", Start)]);

        archive.Ingest([SnowLuma("500", "11", "收到", Start, backfill: false)]);

        Assert.Equal(3, archive.SnapshotMessages().Count);
    }

    [Fact]
    public void TwoSnowLumaCopiesInOneBatchStaySeparateFromTheOlderMessage()
    {
        using var directory = new TestDirectory();
        using var archive = Open(directory);
        archive.Ingest([NapCat("-1", "收到", Start)]);

        archive.Ingest([SnowLuma("500", "11", "收到", Start, backfill: false), SnowLuma("501", "12", "收到", Start, backfill: false)]);

        Assert.Equal(3, archive.SnapshotMessages().Count);
    }

    [Fact]
    public void AnOlderMessageIsClaimedAtMostOnce()
    {
        using var directory = new TestDirectory();
        using var archive = Open(directory);
        var old = NapCat("-1", "收到", Start);
        archive.Ingest([old]);
        archive.Ingest([SnowLuma("500", "11", "收到", Start, backfill: false)]);

        // A second, different QQ message with the same text in the same second is its own record.
        archive.Ingest([SnowLuma("501", "12", "收到", Start, backfill: false)]);

        var messages = archive.SnapshotMessages();
        Assert.Equal(2, messages.Count);
        Assert.Contains(messages, message => message.MessageId == old.Message.MessageId);
    }

    [Fact]
    public void DifferentContentOrSenderIsNotMerged()
    {
        using var directory = new TestDirectory();
        using var archive = Open(directory);
        archive.Ingest([NapCat("-1", "收到", Start)]);

        archive.Ingest([SnowLuma("500", "11", "收到了", Start, backfill: false),
            SnowLuma("501", "12", "收到", Start, backfill: false, sender: "40004")]);

        Assert.Equal(3, archive.SnapshotMessages().Count);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void OutgoingNativeReplyRequiresOneEarlierProvenTargetWithinScope(bool collision)
    {
        using var directory = new TestDirectory();
        using var archive = Open(directory);
        var old = NapCat("71", "分组安排", Start);
        archive.Ingest([old]);
        archive.IngestHistory([SnowLuma("181", "-32", "分组安排", Start, backfill: true)]);
        if (collision) archive.Ingest([SnowLuma("182", "-32", "同一短编号的另一条消息", Start.AddHours(1), false)]);
        var sent = Start.AddDays(3);
        var reply = Envelope(MessageIdentity.CreateStableNative(Group, "qqseq:230"), "sl:14:230", "请留意", sent,
            Sender, MessageSourceType.SnowLumaRealtime, "onebot11-snowluma/v1", replyTo: "-32");
        archive.Ingest([reply]);
        var scope = new QueryScope([Group], Start, sent.AddSeconds(1), allowContext: true);
        var targets = archive.ReadAcademicReplyTargets(scope, reply.Message);
        if (collision) Assert.Empty(targets);
        else Assert.Equal(old.Message.MessageId, Assert.Single(targets).MessageId);
        Assert.Empty(archive.ReadAcademicReplyTargets(new([Group], sent.AddHours(-1), sent.AddSeconds(1), true), reply.Message));
        Assert.Empty(archive.ReadAcademicReplyTargets(new(["44004"], Start, sent.AddSeconds(1), true), reply.Message));
        Assert.Empty(archive.ReadAcademicReplyTargets(new([Group], Start, sent.AddSeconds(1)), reply.Message));
    }

    private static EncryptedMessageArchive Open(TestDirectory directory)
    {
        var archive = directory.Open();
        archive.BindAccount(Account);
        return archive;
    }

    private static SourceMessageEnvelope NapCat(string nativeId, string text, DateTimeOffset at) =>
        Envelope(MessageIdentity.CreateStableNative(Group, "napcat:" + nativeId), nativeId, text, at, Sender,
            MessageSourceType.NapCatRealtime, "onebot11-napcat/v1");

    private static SourceMessageEnvelope SnowLuma(string sequence, string messageId, string text, DateTimeOffset at,
        bool backfill, string sender = Sender) =>
        Envelope(MessageIdentity.CreateStableNative(Group, "qqseq:" + sequence), SourceNativeIdentity.SnowLumaExternalId(messageId, sequence),
            text, at, sender, backfill ? MessageSourceType.SnowLumaBackfill : MessageSourceType.SnowLumaRealtime, "onebot11-snowluma/v1");

    private static SourceMessageEnvelope Envelope(MessageIdentity identity, string externalId, string text, DateTimeOffset sent,
        string sender, MessageSourceType source, string schema, string? replyTo = null)
    {
        var observed = sent.AddMinutes(1);
        var message = new CanonicalMessage(identity, Group, "合成课程群", sender, "合成同学", sent, observed, observed,
            replyTo is null ? [new(0, MessageElementKind.Text, text)] :
            [new(0, MessageElementKind.ReplyReference, "[回复]", new Dictionary<string, string> { ["native_id"] = replyTo }),
                new(1, MessageElementKind.Text, text)], Conversation);
        var observation = new MessageObservation("obs-" + Guid.NewGuid().ToString("N"), identity.MessageId, source, "synthetic-batch",
            externalId, Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(externalId))).ToLowerInvariant(), schema, "qqai-onebot/v1",
            new SourceTimestampMetadata(sent.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture), SourceTimestampKind.UnixSeconds,
                SourceTimeZoneStatus.Absent, null, 0), [], observed);
        return new SourceMessageEnvelope(message, observation);
    }

    private sealed class TestDirectory : IDisposable
    {
        private const string Parent = @"D:\QQ-AI-Assistant\Temp\encrypted-archive-tests";
        private readonly string _path = Path.Combine(Parent, Guid.NewGuid().ToString("N"));
        private readonly byte[] _key = RandomNumberGenerator.GetBytes(32);
        internal TestDirectory()
        {
            ManagedPathGuard.ValidateExistingPathChain(FixedRuntimeLayout.CreateProduction(), _path);
            Directory.CreateDirectory(_path);
        }
        internal EncryptedMessageArchive Open() => EncryptedMessageArchive.OpenForTests(Path.Combine(_path, "messages.db"), _key);
        public void Dispose()
        {
            CryptographicOperations.ZeroMemory(_key);
            var resolved = Path.GetFullPath(_path);
            if (!string.Equals(Path.GetDirectoryName(resolved), Parent, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Synthetic test directory escaped its D-drive parent.");
            ManagedPathGuard.ValidateExistingPathChain(FixedRuntimeLayout.CreateProduction(), resolved);
            if (Directory.Exists(resolved)) Directory.Delete(resolved, recursive: true);
        }
    }
}
