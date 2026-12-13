using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using QqAiAssistant.App.Presentation;
using QqAiAssistant.App.Services.AcademicWorkflow;
using QqAiAssistant.Platform.Windows.Storage;

namespace QqAiAssistant.App.Tests.Services;

public sealed class AcademicAssignmentRepeatTests : IDisposable
{
    private const string Account = "71001";
    private const string Group = "71002";
    private static readonly DateTimeOffset Start = new(2026, 10, 1, 5, 0, 0, TimeSpan.Zero);
    private static readonly AcademicSource First = new("original", Group, "合成课程群", Start, new string('A', 64));
    private static readonly AcademicSource Second = First with { MessageId = "attachment", SentAtUtc = Start.AddSeconds(14) };
    private static readonly DateOnly Due = new(2026, 10, 8);
    private readonly string _path = Path.Combine(@"D:\QQ-AI-Assistant\Temp", $"assignment-repeats-{Guid.NewGuid():N}.db");
    private readonly EncryptedMessageArchive _archive;

    public AcademicAssignmentRepeatTests()
    {
        _archive = EncryptedMessageArchive.OpenForTests(_path, RandomNumberGenerator.GetBytes(32));
        _archive.BindAccount(Account);
        Open().Enable([Group], Start);
    }

    private AcademicWorkflowStore Open() => new(_archive, Account);

    private static AcademicCandidate Task(string title, string heading, string evidence, string details, AcademicSource source) =>
        new(title, AcademicItemKind.Task, evidence, Details: details)
        {
            LayeredText = new(heading, [heading], []), LayeredTextEvidence = new(source, evidence)
        };

    private static AcademicCandidate Assignment => Task("PROJECT", "写作·习题与汇报", "Prepare exercises for Week 12",
        "完成在线课堂 Homework 中的写作练习，准备第12周写作测试；制作小组项目海报，尽早提交到课程 Group Work；第13周汇报限6分钟。海报注明分工。", First);

    private static AcademicCandidate Attachment => Task("Week 12", "写作课·习题与小组项目", "Week 12 in room 101",
        "完成在线课堂Homework中的写作作业，准备第12周写作测试；制作小组项目展示海报，尽早提交到课程Group Work；第13周汇报控制在6分钟内。海报须附参考文献。", Second)
        with { DateRole = AcademicDateRole.Unspecified, GroupCourse = "写作" };

    private static AcademicCandidate Notice => Task("本次课程期末论文", "天文·期末论文", "期末论文于10月8日21:00前上传",
        "完成两道研究题，第一道计算星等。通过课程平台上传论文，文档命名为专业姓名学号，提交后可查看或重新上传。", First)
        with { DisplayTitle = "天文·提交期末论文", Date = Due, Time = new(21, 0), DateRole = AcademicDateRole.Deadline,
            ScheduleEvidence = new(First, "10月8日21:00") };

    private static AcademicCandidate Pointer => Task("👆", "天文·期末论文", "👆",
        "自行完成期末论文，通过课程平台上传论文。上传入口 https://example.org/submit 。文档命名为专业姓名学号，提交后可以重新上传。题目数量要求未说明。", Second)
        .RequireModelReview("两题是否均须完成尚未确定。") with
        {
            DisplayTitle = "天文·提交期末论文",
            ScheduleProposals = [new(false, "天文·提交期末论文", Due, new(21, 0), null, null, new(Second, "👆"), "核对截止时间")
                { DateRole = AcademicDateRole.Deadline }]
        };

    private static void Receive(AcademicWorkflowStore store, AcademicSource source, params AcademicCandidate[] values)
    {
        Assert.True(store.Enqueue(source));
        store.Apply(Assert.Single(store.GetDueJobs(source.SentAtUtc, 10)), values, source.SentAtUtc);
    }

    [Fact]
    public void AdjacentMaterialAndTaskKeepBothVersionsAndSeparateExam()
    {
        var store = Open();
        Receive(store, First, Assignment);
        var original = Assert.Single(store.Snapshot(false).Items);
        Receive(store, Second, Attachment, new AcademicCandidate("写作测试", AcademicItemKind.Event, "Week 12", Date: Due));
        var items = Open().Snapshot(false).Items;
        Assert.Single(items, item => item.Value.Kind == AcademicItemKind.Event);
        var merged = Assert.Single(items, item => item.Value.Kind == AcademicItemKind.Task);
        Assert.Equal(original.Id, merged.Id);
        Assert.Null(merged.Value.Date);
        Assert.Contains("参考文献", merged.Value.Details);
        AssertVersions(merged, "注明分工");
    }

    [Fact]
    public void PointingMessageKeepsConfirmedDeadlineAndUnresolvedQuestionInSeparateBatches()
    {
        var store = Open();
        Receive(store, First, Notice);
        Receive(store, Second, Pointer);
        var merged = Assert.Single(Open().Snapshot(false).Items);
        Assert.Equal(Notice.ScheduleEvidence, merged.Value.ScheduleEvidence);
        Assert.Equal(Notice.Time, merged.Value.Time);
        Assert.True(merged.Value.NeedsReview);
        Assert.Equal(Pointer.ModelReason, merged.Value.ModelReason);
        Assert.Contains("https://example.org/submit", merged.Value.Details);
        Assert.DoesNotContain("完成两道", merged.Value.Details);
        AssertVersions(merged, "计算星等");
    }

    [Fact]
    public void LegacyPairRetainsReviewedIdentityTimeAndHistoryExactlyOnce()
    {
        var store = Open();
        Receive(store, Second, Pointer);
        var review = Assert.Single(store.Snapshot(false).Items);
        store.ResolveScheduleProposal(review.Id, Pointer.ScheduleProposals!.Value[0].Id, true, new HashSet<string> { Group });
        var confirmed = Assert.Single(store.Snapshot(false).Items);
        Assert.NotNull(confirmed.UserConfirmedScheduleSource);
        var (payload, _) = _archive.ReadAcademicWorkflowState(Account);
        var state = JsonNode.Parse(payload!)!.AsObject();
        state["ScheduleRepairVersion"] = 13;
        state["ScheduleRepairGroups"] = new JsonArray(Group);
        state["Items"]!.AsArray().Insert(0, JsonSerializer.SerializeToNode(new AcademicItem(
            Guid.NewGuid().ToString("N"), Notice, AcademicItemStatus.Active, [First])));
        _archive.WriteAcademicWorkflowState(Account, payload, state.ToJsonString(), [], []);

        Assert.True(Open().ApplyScheduleRepairs([Group], []));
        var merged = Assert.Single(Open().Snapshot(false).Items);
        Assert.Equal(confirmed.Id, merged.Id);
        Assert.Equal(confirmed.UserConfirmedScheduleSource, merged.UserConfirmedScheduleSource);
        Assert.Equal(confirmed.Value.ScheduleEvidence, merged.Value.ScheduleEvidence);
        Assert.Equal(confirmed.ReviewedScheduleProposalIds!.Value.ToArray(), merged.ReviewedScheduleProposalIds!.Value.ToArray());
        Assert.Equal(confirmed.Value.ModelReason, merged.Value.ModelReason);
        Assert.Contains(merged.PreviousValues!, entry => entry.ChangedAtUtc == confirmed.PreviousValues![0].ChangedAtUtc);
        AssertVersions(merged, "计算星等");
        Assert.False(Open().ApplyScheduleRepairs([Group], []));
    }

    private static void AssertVersions(AcademicItem merged, string originalDetail)
    {
        Assert.Equal([First, Second], merged.Sources);
        var versions = AcademicCardUpdates.VersionsFor(merged);
        Assert.Equal(2, versions.Count);
        Assert.Contains(originalDetail, versions.Single(version => version.Source == First).Value!.Details);
        Assert.Equal(merged.Value.Details, versions.Single(version => version.Source == Second).Value!.Details);
    }

    [Theory]
    [InlineData("publisher")]
    [InlineData("late")]
    [InlineData("different-week")]
    [InlineData("other-action")]
    [InlineData("different-audience")]
    [InlineData("different-time")]
    [InlineData("different-topic")]
    public void SharedCourseOrInstructionsAloneNeverJoinTasks(string difference)
    {
        var store = Open();
        var source = difference switch
        {
            "publisher" => Second with { PublisherKey = new string('B', 64) },
            "late" => Second with { SentAtUtc = Start.AddMinutes(30) },
            _ => Second
        };
        var withDeadline = difference is "different-time" or "different-topic";
        var other = difference switch
        {
            "different-week" => Attachment with { Details = Attachment.Details!.Replace("第12周", "第14周") },
            "other-action" => Attachment with { Details = "另交一篇课程反思，海报须附参考文献。" },
            "different-audience" => Attachment with { Audience = "第一组" },
            "different-time" => Pointer with { ScheduleProposals = [Pointer.ScheduleProposals!.Value[0] with { Time = new(20, 0) }] },
            "different-topic" => Pointer with { Title = "课程实验报告", DisplayTitle = "天文·提交实验报告", Evidence = "实验报告题目" },
            _ => Attachment
        };
        Receive(store, First, withDeadline ? Notice : Assignment);
        Receive(store, source, other with { LayeredTextEvidence = new(source, other.Evidence) });
        Assert.Equal(2, Open().Snapshot(false).Items.Count);
    }

    [Fact]
    public void TwoPossibleTargetsInOneBatchStaySeparate()
    {
        var store = Open();
        Assert.True(store.Enqueue(First));
        Assert.True(store.Enqueue(Second));
        var jobs = store.GetDueJobs(Second.SentAtUtc, 10);
        var another = Assignment with { Title = "OTHER PROJECT", DisplayTitle = "课程练习" };
        store.ApplyBatch([(jobs.Single(j => j.Source == First), [Assignment, another]),
            (jobs.Single(j => j.Source == Second), [Attachment])], Second.SentAtUtc);
        Assert.Equal(3, Open().Snapshot(false).Items.Count);
    }

    [Fact]
    public void BackfilledNoticePreservesExistingIdentityAndSourceOrder()
    {
        var store = Open();
        Receive(store, Second, Attachment);
        var existing = Assert.Single(store.Snapshot(false).Items);
        Receive(store, First, Assignment);
        var merged = Assert.Single(Open().Snapshot(false).Items);
        Assert.Equal(existing.Id, merged.Id);
        AssertVersions(merged, "注明分工");
    }

    [Fact]
    public void CompletedTaskIsNeverReplacedByAnAttachment()
    {
        var store = Open();
        Receive(store, First, Assignment);
        var existing = Assert.Single(store.Snapshot(false).Items);
        store.SetCompleted(existing.Id, true);
        Receive(store, Second, Attachment);
        var items = Open().Snapshot(false).Items;
        Assert.Equal(2, items.Count);
        Assert.True(items.Single(item => item.Id == existing.Id).IsCompleted);
    }

    [Fact]
    public void SimilarSummaryCannotOverruleIndependentSourceNumbers()
    {
        var store = Open();
        Receive(store, First, Assignment);
        var other = Attachment with { Evidence = "Week 19", LayeredTextEvidence = new(Second, "Week 19") };
        Receive(store, Second, other);
        Assert.Equal(2, Open().Snapshot(false).Items.Count);
    }

    [Theory]
    [InlineData("")]
    [InlineData("请另附参考文献。")]
    public void MatchingLongDescriptionCanHaveOneContinuousRun(string addendum)
    {
        var store = Open();
        Receive(store, First, Assignment);
        Receive(store, Second, Attachment with { Details = Assignment.Details + addendum });
        var merged = Assert.Single(Open().Snapshot(false).Items);
        Assert.Equal(Assignment.Details + addendum, merged.Value.Details);
        AssertVersions(merged, "注明分工");
    }

    public void Dispose()
    {
        _archive.Dispose();
        foreach (var suffix in new[] { "", "-wal", "-shm", "-journal" }) File.Delete(_path + suffix);
    }
}
