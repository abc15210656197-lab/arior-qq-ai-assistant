using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using QqAiAssistant.Contracts.Messages;
using QqAiAssistant.Contracts.Sources;
using QqAiAssistant.Core.Storage;
using QqAiAssistant.Platform.Windows.Storage;
using QqAiAssistant.Search.Authorization;

namespace QqAiAssistant.Platform.Windows.Tests.Storage;

public sealed class GroupMentionArchiveTests
{
    private const string Account = "10001";
    private const string Target = "30011";
    private const string WrongGroupTarget = "30012";
    private const string FutureTarget = "30013";
    private static readonly DateTimeOffset Sent = new(2026, 8, 28, 1, 0, 0, TimeSpan.Zero);
    private static readonly ConversationRef Group = new(Account, ConversationKind.Group, "20002");

    [Fact]
    public void DisplayProjectionUsesThePriorAuthorizedGroupSenderAndKeepsTheArchivedSourceUnchanged()
    {
        using var directory = new TestArchive();
        var anchor = Envelope(Group, "7", "30001", "发布者", Sent,
            [Mention(0, Target), Mention(1, WrongGroupTarget), Mention(2, FutureTarget), Mention(3, QqMention.All),
                new MessageElement(4, MessageElementKind.Text, "请查看采样安排。")]);
        var otherGroup = new ConversationRef(Account, ConversationKind.Group, "20003");
        using (var archive = directory.Open())
        {
            archive.BindAccount(Account);
            archive.Ingest([
                Envelope(Group, "1", Target, "早期显示名", Sent.AddHours(-3)),
                Envelope(Group, "2", Target, "同群历史显示名", Sent.AddHours(-2)),
                Envelope(Group, "3", Target, Target, Sent.AddHours(-1)),
                Envelope(otherGroup, "4", WrongGroupTarget, "仅在另一群出现的标签", Sent.AddMinutes(-20)),
                Envelope(Group, "5", FutureTarget, "以后才出现的标签", Sent.AddMinutes(10)),
                Envelope(Group, "6", Target, "发送后才改的名字", Sent.AddMinutes(20)),
                anchor
            ]);
        }

        using var reopened = directory.Open();
        var withinHistory = new QueryScope([Group.ScopeKey], Sent.AddHours(-2), Sent.AddTicks(1));
        var afterHistory = new QueryScope([Group.ScopeKey], Sent.AddHours(-1), Sent.AddTicks(1));
        var original = reopened.ReadScopedMessage(withinHistory, anchor.Message.MessageId)!;
        Assert.Null(original.Elements[0].QqMentionDisplayName);
        Assert.Single(reopened.ReadFullScope(afterHistory).Where(item => item.MessageId == original.MessageId),
            item => item.Elements[0].QqMentionDisplayName is null);

        var projected = reopened.ReadFullScope(withinHistory).Single(item => item.MessageId == original.MessageId);
        var inbox = reopened.GetConversationPage(Group.ScopeKey).Messages.Single(item => item.MessageId == original.MessageId);
        foreach (var row in new[] { projected, inbox })
        {
            Assert.Equal("同群历史显示名", row.Elements[0].QqMentionDisplayName);
            Assert.False(row.Elements[0].IsCurrentQqMentionDisplayName);
            Assert.Equal("@同群历史显示名", QqMention.DisplayText(row.Elements[0]));
            Assert.Equal("@" + Target, row.Elements[0].Text);
            Assert.Equal(Target, row.Elements[0].Attributes["target_id"]);
            Assert.All(row.Elements.Skip(1), element => Assert.Null(element.QqMentionDisplayName));
            Assert.Equal(original.VisibleText, row.VisibleText);
        }

        Assert.Equal(0, reopened.Ingest([anchor]).NewMessages);
        Assert.Equal(0, reopened.Ingest([anchor]).NewObservations);
        Assert.Null(reopened.ReadScopedMessage(withinHistory, original.MessageId)!.Elements[0].QqMentionDisplayName);
        Assert.Throws<InvalidOperationException>(() => reopened.ResolveAcademicMentionDisplayNames("10009", original, withinHistory.StartUtcInclusive));
    }

    private static MessageElement Mention(int position, string target) => new(position, MessageElementKind.Mention,
        target == QqMention.All ? "@全体成员" : "@" + target, new Dictionary<string, string> { ["target_id"] = target });

    private static SourceMessageEnvelope Envelope(ConversationRef conversation, string nativeId, string sender,
        string displayName, DateTimeOffset sent, IReadOnlyList<MessageElement>? elements = null)
    {
        var identity = MessageIdentity.CreateStableNative(conversation.ScopeKey, "napcat:" + nativeId);
        var message = new CanonicalMessage(identity, conversation.ScopeKey, "合成群", sender, displayName,
            sent, sent, sent, elements ?? [new(0, MessageElementKind.Text, "合成历史正文")], conversation);
        var observation = new MessageObservation("synthetic-obs-" + identity.MessageId, identity.MessageId,
            MessageSourceType.NapCatRealtime, "synthetic-batch", nativeId,
            Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(nativeId))), "synthetic/v1", "synthetic/1",
            new SourceTimestampMetadata(sent.ToString("O", CultureInfo.InvariantCulture),
                SourceTimestampKind.Iso8601, SourceTimeZoneStatus.ExplicitOffset,
                originalUtcOffsetMinutes: 0, fractionalSecondDigits: 7), [], sent);
        return new(message, observation);
    }

    private sealed class TestArchive : IDisposable
    {
        private static readonly string Parent = @"D:\QQ-AI-Assistant\Temp\encrypted-archive-tests";
        private readonly string _directory = Path.Combine(Parent, Guid.NewGuid().ToString("N"));
        private readonly byte[] _key = RandomNumberGenerator.GetBytes(32);

        public TestArchive()
        {
            ManagedPathGuard.ValidateExistingPathChain(FixedRuntimeLayout.CreateProduction(), _directory);
            Directory.CreateDirectory(_directory);
        }

        internal EncryptedMessageArchive Open() => EncryptedMessageArchive.OpenForTests(Path.Combine(_directory, "messages.db"), _key);

        public void Dispose()
        {
            CryptographicOperations.ZeroMemory(_key);
            ManagedPathGuard.ValidateExistingPathChain(FixedRuntimeLayout.CreateProduction(), _directory);
            if (!string.Equals(Path.GetDirectoryName(Path.GetFullPath(_directory)), Parent, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Synthetic test directory escaped its D-drive parent.");
            Directory.Delete(_directory, recursive: true);
        }
    }
}
