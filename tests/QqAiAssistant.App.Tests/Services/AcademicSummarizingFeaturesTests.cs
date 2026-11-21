using System.IO;
using System.Security.Cryptography;
using QqAiAssistant.App.Presentation;
using QqAiAssistant.App.Services.AcademicWorkflow;
using QqAiAssistant.App.Services.LocalAi;
using QqAiAssistant.Platform.Windows.Storage;

namespace QqAiAssistant.App.Tests.Services;

public sealed class AcademicSummarizingFeaturesTests
{
    private static readonly DateTimeOffset BaseTime = new(2026, 11, 21, 10, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task PureInformationalNoticeExtractsWithoutSpuriousReviewAndFlowsThroughReadRestore()
    {
        var source = new AcademicSource("notice-info-1", "20001", "线性代数课程群", BaseTime);
        var notice = new AcademicNotice(source, "期中考试成绩已上传至教学立方，同学们可自行登录查看。", "任课老师");
        var reply = """
            [{
              "source": "m1",
              "disposition": "actionable",
              "decision_reason": "课程成绩已公布，属于值得知晓的重要纯通知。",
              "items": [{
                "title": "期中考试成绩已上传",
                "display_title": "线性代数期中考试成绩已公布",
                "display_title_sources": [{"source": "m1", "quote": "期中考试成绩已上传至教学立方"}],
                "kind": "notice",
                "summary": "成绩已传教学立方，可自行查看。",
                "evidence": "期中考试成绩已上传至教学立方，同学们可自行登录查看。",
                "change": "create",
                "target_item": null,
                "needs_review": false,
                "review_reason": null,
                "course": null,
                "group_course": "线性代数",
                "audience": null,
                "relevance": "uncertain",
                "audience_quote": null,
                "memory_quote": null,
                "relevance_reason": null,
                "location": null,
                "details": null,
                "date_role": "unspecified",
                "date_options": null,
                "date": null,
                "date_quote": null,
                "time": null,
                "time_quote": null,
                "end_time": null,
                "end_time_quote": null,
                "schedule_source": null,
                "schedule_evidence": null
              }]
            }]
            """;
        var extractor = new AcademicNoticeExtractor(new StubAiClient(reply));
        var extracted = await extractor.ExtractAsync([notice]);
        var candidate = Assert.Single(extracted[source.MessageId]);
        Assert.Equal(AcademicItemKind.Notice, candidate.Kind);
        Assert.False(candidate.NeedsReview);
        Assert.Null(candidate.Date);
        Assert.Equal("知晓通知", AcademicDrawer.ScheduleTimeLabel(candidate));

        using var fixture = new TestArchive();
        var store = fixture.Open();
        store.Enable([source.GroupId], BaseTime.AddMinutes(-10));
        Assert.True(store.Enqueue(source));
        var job = Assert.Single(store.GetDueJobs(BaseTime, 4));
        store.Apply(job, [candidate], BaseTime);

        var saved = Assert.Single(store.Snapshot(false).Items);
        Assert.Equal(AcademicItemKind.Notice, saved.Value.Kind);
        Assert.Equal(AcademicItemDisposition.Pending, saved.GetDisposition());

        store.SetItemDisposition(saved.Id, AcademicItemDisposition.Read);
        var readItem = Assert.Single(store.Snapshot(false).Items);
        Assert.Equal(AcademicItemDisposition.Read, readItem.GetDisposition());

        store.RestoreReadItem(saved.Id);
        var restored = Assert.Single(store.Snapshot(false).Items);
        Assert.Equal(AcademicItemDisposition.Pending, restored.GetDisposition());
    }

    [Fact]
    public void PerGroupQuietWindowDebouncesActiveGroupWithoutBlockingQuietGroups()
    {
        using var fixture = new TestArchive();
        var store = fixture.Open();
        Assert.Equal(AcademicLearningSettings.DefaultOfficialGroupQuietWindowMinutes,
            store.ReadLearningSnapshot().Settings.OfficialGroupQuietWindowMinutes);

        store.Enable(["group-a", "group-b"], BaseTime.AddHours(-1));
        store.EnqueueBatch([
            new AcademicSource("a1", "group-a", "群A", BaseTime),
            new AcademicSource("a2", "group-a", "群A", BaseTime.AddMinutes(2)),
            new AcademicSource("b1", "group-b", "群B", BaseTime)
        ]);

        // At t+4min: group-b has been quiet 4 min (>= 3 min) so it is ready;
        // group-a's latest message was at t+2min (only 2 min quiet), so it waits until t+5min.
        var at4 = store.GetDueJobsWithQuietWindow(BaseTime.AddMinutes(4), 12, null,
            TimeSpan.FromMinutes(3), bypassQuietWindow: false, out var nextWake, out var waitingCount);
        Assert.Equal(["b1"], at4.Select(j => j.Source.MessageId).ToArray());
        Assert.Equal(2, waitingCount);
        Assert.Equal(BaseTime.AddMinutes(5), nextWake);

        // At t+5min: group-a becomes quiet for 3 minutes and both messages release together.
        var at5 = store.GetDueJobsWithQuietWindow(BaseTime.AddMinutes(5), 12, null,
            TimeSpan.FromMinutes(3), bypassQuietWindow: false, out nextWake, out waitingCount);
        Assert.Equal(["a1", "b1", "a2"], at5.Select(j => j.Source.MessageId).ToArray());
        Assert.Equal(0, waitingCount);
        Assert.Null(nextWake);

        // Manual refresh bypasses the quiet window immediately.
        var forced = store.GetDueJobsWithQuietWindow(BaseTime.AddMinutes(2.5), 12, null,
            TimeSpan.FromMinutes(3), bypassQuietWindow: true, out nextWake, out waitingCount);
        Assert.Equal(3, forced.Count);
        Assert.Equal(0, waitingCount);
    }

    [Fact]
    public async Task NoticeDeadlineRedlineAndManualRejectClarificationSuppressionHold()
    {
        // 1. Notice with deadline violates Summarizing structural fence: date_role forced unspecified, 24:00 stripped, flagged for review.
        var source = new AcademicSource("notice-bad-ddl", "20001", "软件工程群", BaseTime);
        var notice = new AcademicNotice(source, "请于11月25日24:00前提交作业", "助教");
        var badNoticeReply = """
            [{
              "source": "m1",
              "disposition": "actionable",
              "decision_reason": "测试结构红线。",
              "items": [{
                "title": "提交作业",
                "display_title": "软件工程提交作业",
                "display_title_sources": [{"source": "m1", "quote": "提交作业"}],
                "kind": "notice",
                "summary": "11月25日24:00前提交",
                "evidence": "请于11月25日24:00前提交作业",
                "change": "create",
                "target_item": null,
                "needs_review": false,
                "review_reason": null,
                "course": null,
                "group_course": "软件工程",
                "audience": null,
                "relevance": "uncertain",
                "audience_quote": null,
                "memory_quote": null,
                "relevance_reason": null,
                "location": null,
                "details": null,
                "date_role": "deadline",
                "date_options": null,
                "date": "2026-11-25",
                "date_quote": "11月25日",
                "time": "24:00",
                "time_quote": "24:00",
                "end_time": null,
                "end_time_quote": null,
                "schedule_source": null,
                "schedule_evidence": null
              }]
            }]
            """;
        var extracted = await new AcademicNoticeExtractor(new StubAiClient(badNoticeReply)).ExtractAsync([notice]);
        var candidate = Assert.Single(extracted[source.MessageId]);
        Assert.Equal(AcademicItemKind.Notice, candidate.Kind);
        Assert.Equal(AcademicDateRole.Unspecified, candidate.DateRole);
        Assert.Null(candidate.Time);
        Assert.True(candidate.NeedsReview);
        Assert.Contains("截止时间", candidate.ReviewReason);

        // 2. Store-level structural fence refuses saving Notice with DateRole.Deadline directly.
        using var fixture = new TestArchive();
        var store = fixture.Open();
        store.Enable(["20001"], BaseTime.AddHours(-1));
        store.Enqueue(source);
        var job = Assert.Single(store.GetDueJobs(BaseTime, 4));
        Assert.Throws<ArgumentException>(() => store.Apply(job, [candidate with { DateRole = AcademicDateRole.Deadline }], BaseTime));

        // 3. D-107: Manual reject rule hit suppresses stray questions & prompt states anti-over-generalization.
        var rule = store.AddManualRejectRule("拼多多砍一刀", BaseTime);
        var dynamicPrompt = store.BuildDynamicMemoryPrompt(new HashSet<string> { "20001" }, [notice]);
        Assert.Contains("绝不外推", dynamicPrompt);
        Assert.Contains("也不新增提问/待确认", dynamicPrompt);

        var rejectWithQuestionReply = $$"""
            [{
              "source": "m1",
              "disposition": "background",
              "decision_reason": "命中手动拒收规则：拼多多砍一刀",
              "rejected_rule_id": "{{rule.Id}}",
              "items": [],
              "questions": [{
                "topic": "preference",
                "subject": "拼多多",
                "question": "要不要关注？",
                "reason": "不应生成的问题",
                "evidence": "请于11月25日24:00前提交作业"
              }]
            }]
            """;
        var rejectedExtracted = await new AcademicNoticeExtractor(new StubAiClient(rejectWithQuestionReply)).ExtractAsync([notice]);
        Assert.Empty(rejectedExtracted[source.MessageId]);
        Assert.Empty(AcademicExtractionResult.Questions(rejectedExtracted));
    }

    private sealed class StubAiClient(string answer) : ILocalAiClient
    {
        public Task<IReadOnlyList<AiModel>> GetModelsAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<AiModel>>([new("gpt-6.1-terra")]);

        public Task<AiCompletion> CompleteAsync(AiRequest request, CancellationToken cancellationToken = default) =>
            Task.FromResult(new AiCompletion(answer, AiCompletionStatus.Completed, "stop"));
    }

    private sealed class TestArchive : IDisposable
    {
        private readonly string _path = Path.Combine(Path.GetTempPath(), $"arior-sum-features-{Guid.NewGuid():N}.db");
        private readonly byte[] _key = RandomNumberGenerator.GetBytes(32);
        private EncryptedMessageArchive? _archive;

        internal AcademicWorkflowStore Open()
        {
            _archive ??= EncryptedMessageArchive.OpenForTests(_path, _key);
            _archive.BindAccount("10001");
            return new AcademicWorkflowStore(_archive, "10001");
        }

        public void Dispose()
        {
            _archive?.Dispose();
            CryptographicOperations.ZeroMemory(_key);
            foreach (var suffix in new[] { "", "-wal", "-shm", "-journal" })
                if (File.Exists(_path + suffix)) File.Delete(_path + suffix);
        }
    }
}
