using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using QqAiAssistant.App.Services.AcademicWorkflow;
using QqAiAssistant.App.Services.LocalAi;
using QqAiAssistant.Contracts.Messages;
using QqAiAssistant.Platform.Windows.Storage;

namespace QqAiAssistant.App.Tests.Services;

public sealed class AcademicDeferredClarificationTests
{
    private const string Group = "20002", Other = "20003";
    private static readonly HashSet<string> Allowed = [Group, Other];
    private static readonly DateTimeOffset Start = new(2026, 10, 1, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Deferred_reminder_requires_a_dismissed_id_sent_with_this_notice_and_current_evidence()
    {
        var notice = new AcademicNotice(new("source", Other, "转发群", Start), "实验培训新增周五提交设备清单。");
        var row = JsonSerializer.SerializeToElement(new[] { new { reopen_question_id = "q", reason = "需本人决定是否领取设备。",
            evidence = notice.Text } });
        string Registry(string group, string status) => JsonSerializer.Serialize(new { question_registry = new
            { group_id = AcademicExtractionWire.BackgroundGroupId(group), status, question_id = "q" } });
        Assert.Empty(AcademicNoticeExtractor.ReadClarificationResolutions(row, notice, Registry(Group, "dismissed")));
        Assert.Empty(AcademicNoticeExtractor.ReadClarificationResolutions(row, notice, Registry(Other, "pending")));
        Assert.Empty(AcademicNoticeExtractor.ReadClarificationResolutions(row, notice with { Text = "其他消息" }, Registry(Other, "dismissed")));
        var scoped = notice with { ActivityClarificationContext = Registry(Group, "dismissed") };
        Assert.True(Assert.Single(AcademicNoticeExtractor.ReadClarificationResolutions(row, scoped, null)).ReopensDeferredQuestion);
        Assert.True(Assert.Single(AcademicNoticeExtractor.ReadClarificationResolutions(row, notice, Registry(Other, "dismissed"))).ReopensDeferredQuestion);
    }

    [Fact]
    public void Forward_and_retry_preserve_one_deferred_question_until_a_new_accepted_material_change()
    {
        using var fixture = new Fixture();
        var store = fixture.Open();
        store.Enable([Group, Other], Start.AddHours(-1));
        var first = fixture.Seed(Group, "第一期培训请学员签到。", 0);
        var forwarded = fixture.Seed(Other, "转发第一期培训签到海报。", 3);
        var changed = fixture.Seed(Other, "第一期培训新增提交清单，周五截止。", 5);
        var repeatedChange = fixture.Seed(Group, changed.Text, 8);
        var next = fixture.Seed(Group, "第二期培训请学员签到。", 9);
        var activity = AddActivity(first, null);
        var proposal = Proposal(first);
        Assert.Equal(1, store.SaveClarificationProposals([proposal], Allowed, Start));
        var id = Assert.Single(store.ReadClarifications(Allowed)).Id;
        store.DismissClarification(id, Allowed, Start.AddMinutes(1));
        AddActivity(forwarded, activity);
        Assert.Equal(0, store.SaveClarificationProposals([Proposal(forwarded)], Allowed, Start.AddMinutes(3)));
        store = fixture.Open();
        Assert.Equal(AcademicClarificationStatus.Dismissed, Assert.Single(store.ReadClarifications(Allowed)).Status);
        AddActivity(changed, activity);
        var decision = new AcademicClarificationResolution(id, "新增清单截止日期，需要决定是否提交。", changed.Source, changed.Text)
            { ReopensDeferredQuestion = true };
        Assert.Equal(0, store.SaveClarificationResolutions([decision], Allowed, [], Start.AddMinutes(5)));
        Assert.Equal(0, store.SaveClarificationResolutions([decision], new HashSet<string> { Other }, [changed.Source], Start.AddMinutes(5)));
        Assert.Equal(1, store.SaveClarificationResolutions([decision], Allowed, [changed.Source], Start.AddMinutes(5)));
        var pending = Assert.Single(store.ReadClarifications(Allowed));
        Assert.Equal(AcademicClarificationStatus.Pending, pending.Status);
        Assert.Null(pending.Answer);
        Assert.Equal(first.Source, pending.Source);
        Assert.Equal(new AcademicClarificationReminder(changed.Source, decision.Reason, changed.Text), Assert.Single(pending.Reminders));
        var hidden = Assert.Single(store.ReadClarifications(new HashSet<string> { Group }));
        Assert.Equal(AcademicClarificationStatus.Dismissed, hidden.Status);
        Assert.Empty(hidden.Reminders);
        store.DismissClarification(id, Allowed, Start.AddMinutes(6));
        store = fixture.Open();
        Assert.Equal(0, store.SaveClarificationResolutions([decision], Allowed, [changed.Source], Start.AddMinutes(7)));
        AddActivity(repeatedChange, activity);
        Assert.Equal(0, store.SaveClarificationResolutions([decision with { Source = repeatedChange.Source }],
            Allowed, [repeatedChange.Source], Start.AddMinutes(8)));
        AddActivity(next, null);
        Assert.Equal(0, store.SaveClarificationResolutions([decision with { Source = next.Source, Quote = next.Text }],
            Allowed, [next.Source], Start.AddMinutes(9)));
        Assert.Equal(1, store.SaveClarificationProposals([Proposal(next)], Allowed, Start.AddMinutes(9)));
        store.AnswerClarification(id, "我还没有决定。", Allowed, Start.AddMinutes(10));
        Assert.Equal("我还没有决定。", store.ReadClarifications(Allowed).Single(question => question.Id == id).Answer);

        string AddActivity(AcademicNotice notice, string? id)
        {
            store.Enqueue(notice.Source);
            var job = Assert.Single(store.GetDueJobs(notice.Source.SentAtUtc.AddSeconds(1), 20));
            var candidate = new AcademicCandidate(id is null ? notice.Text : "培训通知", AcademicItemKind.Task, notice.Text)
                { SameSavedItemId = id, SourceOnly = id is not null };
            store.Apply(job, [candidate], notice.Source.SentAtUtc.AddSeconds(1));
            return Assert.Single(store.Snapshot().Items, item => item.Sources.Contains(notice.Source)).Id;
        }
    }

    private static AcademicClarificationProposal Proposal(AcademicNotice notice) =>
        new("participation", "培训", "培训", "你参加本期培训吗？", "这会影响待办。", notice.Source, notice.Text);

    internal sealed class Fixture : IDisposable
    {
        private readonly byte[] _key = RandomNumberGenerator.GetBytes(32);
        private readonly string _path = Path.Combine(@"D:\QQ-AI-Assistant\Temp", $"deferred-{Guid.NewGuid():N}.db");
        private EncryptedMessageArchive? _archive;
        internal AcademicWorkflowStore Open()
        {
            _archive?.Dispose();
            _archive = EncryptedMessageArchive.OpenForTests(_path, _key);
            _archive.BindAccount("10001");
            return new(_archive, "10001");
        }
        internal AcademicNotice Seed(string group, string text, int minute)
        {
            var at = Start.AddMinutes(minute);
            var message = new CanonicalMessage(MessageIdentity.CreateStableNative(group, $"notice-{minute}"), group, "测试群", "30003",
                "发布者", at, at, at, [new(0, MessageElementKind.Text, text)], new("10001", ConversationKind.Group, group));
            using var connection = new EncryptedSqliteConnection(_path, _key);
            connection.Execute("INSERT INTO messages VALUES(?,?,?,?,?,?,?)", message.MessageId, group, message.SenderId,
                at.UtcTicks, StoredMessageCodec.Encode(message), text, "synthetic-deferred");
            return new(new(message.MessageId, group, message.GroupDisplayName, at), text);
        }
        public void Dispose()
        {
            _archive?.Dispose();
            CryptographicOperations.ZeroMemory(_key);
            foreach (var suffix in new[] { "", "-journal", "-wal", "-shm" }) File.Delete(_path + suffix);
        }
    }
}
