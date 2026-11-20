using System.IO;
using System.Security.Cryptography;
using QqAiAssistant.App.Services.AcademicWorkflow;
using QqAiAssistant.Platform.Windows.Storage;

namespace QqAiAssistant.App.Tests.Services;

public sealed class AcademicItemRecheckTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 12, 1, 0, 0, TimeSpan.Zero);
    private const string Official = "10002";
    private const string Community = "10003";
    private const string Quote = "有的有的，和之前安排一样，周六晚上在仙林，周日晚上在鼓楼。";
    private static readonly HashSet<string> Available = new(StringComparer.Ordinal) { Official, Community };

    [Fact]
    public void RecheckPersistsQuotedSubjectWhenTheReminderHasNoVerifiedSchedule()
    {
        using var fixture = new Fixture();
        var store = fixture.Open();
        store.Enable([Official], Now.AddDays(-3));
        var anchor = new AcademicSource("reminder", Official, "课程群", Now.AddHours(-1));
        var full = anchor with { MessageId = "original", SentAtUtc = Now.AddDays(-1) };
        var value = new AcademicCandidate("参加活动", AcademicItemKind.Event, "请尽快到会场参加活动。", NeedsReview: true);
        Assert.True(store.Enqueue(anchor));
        store.Apply(Assert.Single(store.GetDueJobs(Now, 1)), [value], Now);
        var item = Assert.Single(store.Snapshot().Items);
        var batch = store.GetItemRecheckBatch(item.Id, Available, Now)!;
        var updated = value with { DisplayTitle = "流体力学专题讲座", SubjectEvidence = new(full, "流体力学专题讲座") };
        var matches = AcademicWorkflowController.MatchItemRecheckCandidates(batch, [updated]);
        Assert.Equal(1, store.ApplyItemRecheckBatch(batch, matches, Available, Now)!.Updated);
        var stored = Assert.Single(fixture.Open().Snapshot().Items);
        Assert.Equal(item.Id, stored.Id);
        Assert.Equal(updated.SubjectEvidence, stored.Value.SubjectEvidence);
        Assert.Equal(updated.DisplayTitle, stored.Value.DisplayTitle);
        Assert.Null(stored.Value.Date);
    }

    [Fact]
    public void RecheckUpdatesBothVenuesFromOneSourceWithoutAppendingOrTouchingAnotherSource()
    {
        using var fixture = new Fixture();
        var store = Seed(fixture);
        var before = store.Snapshot().Items;
        var selected = before.Single(item => item.Value.Location == "仙林");
        var unrelated = before.Single(item => item.Value.Title == "其他通知");
        var batch = Assert.IsType<AcademicItemRecheckBatch>(store.GetItemRecheckBatch(selected.Id, Available, Now));
        Assert.Equal(2, batch.Targets.Count);
        Assert.All(batch.Targets, target => Assert.Equal("arrangement", target.Source.MessageId));
        var results = AcademicWorkflowController.MatchItemRecheckCandidates(batch, Recovered());
        Assert.All(results, result => Assert.NotNull(result.Candidate));
        Assert.Equal(2, Assert.IsType<AcademicItemRecheckResult>(store.ApplyItemRecheckBatch(batch, results, Available, Now)).Updated);

        var after = fixture.Open().Snapshot().Items;
        Assert.Equal(before.Select(item => item.Id).Order(), after.Select(item => item.Id).Order());
        Assert.Equal(unrelated.Value, after.Single(item => item.Id == unrelated.Id).Value);
        var xianlin = after.Single(item => item.Id == selected.Id);
        Assert.Equal(new DateOnly(2026, 11, 14), xianlin.Value.Date);
        Assert.Equal("仙林校区教室", xianlin.Value.Location);
        Assert.Equal("英语口语角", xianlin.Value.DisplayTitle);
        Assert.Equal(AcademicItemStatus.Review, xianlin.Status);
        Assert.Equal(Quote, Assert.Single(xianlin.PreviousValues!).Value.Evidence);
        Assert.Equal(new DateOnly(2026, 11, 15), after.Single(item => item.Value.Location == "鼓楼校区教室").Value.Date);
    }

    [Fact]
    public void AmbiguousSameSourceCandidatesCannotBeAppliedToBothVenues()
    {
        using var fixture = new Fixture();
        var store = Seed(fixture);
        var selected = store.Snapshot().Items.First(item => item.Value.Location == "仙林");
        var batch = store.GetItemRecheckBatch(selected.Id, Available, Now)!;
        var results = AcademicWorkflowController.MatchItemRecheckCandidates(batch,
            [new("英语口语角", AcademicItemKind.Event, Quote, Date: new(2026, 11, 14), NeedsReview: true)]);
        Assert.All(results, result => Assert.Null(result.Candidate));
        var outcome = store.ApplyItemRecheckBatch(batch, results, Available, Now)!;
        Assert.Equal(0, outcome.Updated);
        Assert.Equal(2, outcome.Unmatched);
        Assert.All(store.Snapshot().Items.Where(item => item.Sources.Any(source => source.MessageId == "arrangement")),
            item => Assert.Null(item.Value.Date));
    }

    [Theory]
    [InlineData("grounded", true)]
    [InlineData("unmatched quote", false)]
    [InlineData("empty", false)]
    [InlineData("sibling", false)]
    [InlineData("new candidate", false)]
    [InlineData("adopted", false)]
    [InlineData("kept", false)]
    public void RecheckOnlyDismissesAnUntouchedUniqueItemOnExplicitMatchingBackgroundEvidence(string response, bool dismisses)
    {
        using var fixture = new Fixture();
        var store = Seed(fixture);
        var selected = store.Snapshot().Items.First(item => response == "sibling"
            ? item.Value.Location == "仙林" : item.Value.Title == "其他通知");
        if (response == "adopted") store.Approve(selected.Id);
        if (response == "kept") store.KeepProfileItem(selected.Id);
        var feedbackCount = store.ReadFeedback().Count;
        var batch = store.GetItemRecheckBatch(selected.Id, Available, Now)!;
        var extraction = Background(batch.Source.MessageId, response switch
        {
            "empty" => null,
            "unmatched quote" => "这只是闲聊。",
            _ => selected.Value.Evidence
        });
        if (response == "new candidate")
            extraction[batch.Source.MessageId] = [new("另一种事项", AcademicItemKind.Event, selected.Value.Evidence)];
        var matches = AcademicWorkflowController.MatchItemRecheckCandidates(batch, extraction[batch.Source.MessageId]);
        var outcome = store.ApplyItemRecheckBatch(batch, matches, Available, Now, learningResults: extraction)!;

        Assert.Equal(dismisses ? 1 : 0, outcome.Dismissed);
        store = fixture.Open();
        var stored = Assert.Single(store.Snapshot().Items, item => item.Id == selected.Id);
        Assert.Equal(dismisses ? AcademicItemStatus.Dismissed : response == "adopted" ? AcademicItemStatus.Active : selected.Status, stored.Status);
        Assert.Equal(selected.Value.Evidence, stored.Value.Evidence);
        Assert.Equal(feedbackCount, store.ReadFeedback().Count);
        Assert.All(store.Snapshot().Items.Where(item => item.Id != selected.Id),
            item => Assert.NotEqual(AcademicItemStatus.Dismissed, item.Status));
    }

    [Fact]
    public void ExplicitRecheckCanDismissAnAutomaticOfficialItemButBulkResummaryKeepsIt()
    {
        using var fixture = new Fixture();
        var store = fixture.Open();
        store.Enable([Official], Now.AddDays(-3));
        var source = new AcademicSource("active-notice", Official, "测试通知群", Now.AddHours(-1));
        Assert.True(store.Enqueue(source));
        var candidate = new AcademicCandidate("训练", AcademicItemKind.Event, "测试学院的同学周五参加训练。",
            Date: new DateOnly(2026, 11, 13));
        store.Apply(Assert.Single(store.GetDueJobs(Now, 1)), [candidate], Now);
        var item = Assert.Single(store.Snapshot().Items);
        Assert.Equal(AcademicItemStatus.Active, item.Status);

        var version = store.Snapshot().AuthorizationVersion;
        var extraction = Background(source.MessageId, candidate.Evidence);
        store.StartResummary(version, force: true);
        var target = Assert.Single(store.GetResummaryBatch(Available, version, maximumSources: 6).Targets);
        store.ApplyResummaryBatch([(target, null)], version, extracted: extraction);
        Assert.Equal(AcademicItemStatus.Active, Assert.Single(store.Snapshot().Items).Status);

        var batch = store.GetItemRecheckBatch(item.Id, Available, Now)!;
        var results = AcademicWorkflowController.MatchItemRecheckCandidates(batch, []);
        Assert.Equal(1, store.ApplyItemRecheckBatch(batch, results, Available, Now, learningResults: extraction)!.Dismissed);
        Assert.Equal(AcademicItemStatus.Dismissed, Assert.Single(fixture.Open().Snapshot().Items).Status);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ResummaryKeepsRejectedItemsAndNeverRecordsManualFeedbackForModelExclusions(bool rejected)
    {
        using var fixture = new Fixture();
        var store = Seed(fixture);
        var version = store.Snapshot().AuthorizationVersion;
        store.StartResummary(version, force: true);
        var target = Assert.Single(store.GetResummaryBatch(Available, version, maximumSources: 6).Targets,
            target => target.Source.MessageId == "unrelated");
        var extraction = Background(target.Source.MessageId, target.Original.Value.Evidence);
        var rejectedSources = rejected ? new HashSet<string>(StringComparer.Ordinal) { target.Source.MessageId } : null;
        var accepted = store.ApplyResummaryBatch([(target, null)], version, rejectedSources, extracted: extraction);

        Assert.Equal(!rejected, accepted.Contains(target.Source));
        store = fixture.Open();
        var progress = store.GetResummaryBatch(Available, version, maximumSources: 6);
        Assert.Equal(rejected ? 1 : 0, progress.Rejected);
        Assert.Equal(rejected ? 0 : 1, progress.Updated);
        Assert.DoesNotContain(progress.Targets, entry => entry.Original.Id == target.Original.Id);
        var item = Assert.Single(store.Snapshot().Items, item => item.Id == target.Original.Id);
        Assert.Equal(rejected ? AcademicItemStatus.Review : AcademicItemStatus.Dismissed, item.Status);
        Assert.Empty(store.ReadFeedback());
    }

    private static AcademicExtractionResult Background(string messageId, string? quote)
    {
        var extraction = new AcademicExtractionResult { [messageId] = [] };
        if (quote is not null) extraction.BackgroundQuotes[messageId] = quote;
        return extraction;
    }

    [Fact]
    public void AConflictingNewDateKeepsTheSavedDateAndRequestsReview()
    {
        using var fixture = new Fixture();
        var store = Seed(fixture);
        var selected = store.Snapshot().Items.First(item => item.Value.Location == "仙林");
        var first = store.GetItemRecheckBatch(selected.Id, Available, Now)!;
        store.ApplyItemRecheckBatch(first, AcademicWorkflowController.MatchItemRecheckCandidates(first, Recovered()), Available, Now);
        var next = store.GetItemRecheckBatch(selected.Id, Available, Now.AddMinutes(1))!;
        var candidates = Recovered();
        candidates[0] = candidates[0] with { Date = new(2026, 11, 21) };
        var outcome = store.ApplyItemRecheckBatch(next, AcademicWorkflowController.MatchItemRecheckCandidates(next, candidates), Available, Now.AddMinutes(1))!;
        Assert.Equal(1, outcome.Conflicted);
        var retained = store.Snapshot().Items.Single(item => item.Id == selected.Id);
        Assert.Equal(new DateOnly(2026, 11, 14), retained.Value.Date);
        Assert.Contains("不一致", retained.Value.ReviewReason);
        Assert.Equal(AcademicItemStatus.Review, retained.Status);
    }

    [Theory]
    [InlineData("edit")]
    [InlineData("complete")]
    [InlineData("dismiss")]
    public void AUserDecisionWhileTheModelIsRunningWinsOverTheOldResult(string action)
    {
        using var fixture = new Fixture();
        var store = Seed(fixture);
        var selected = store.Snapshot().Items.Single(item => action == "complete"
            ? item.Value.Title == "其他通知" : item.Value.Location == "仙林");
        if (action == "complete") store.Approve(selected.Id);
        var batch = store.GetItemRecheckBatch(selected.Id, Available, Now)!;
        if (action == "edit") store.SaveManual(selected.Id, selected.Value with { Location = "用户修正教室" });
        else if (action == "complete") store.SetCompleted(selected.Id, true);
        else store.Dismiss(selected.Id);
        var saved = store.Snapshot().Items.Single(item => item.Id == selected.Id);
        var outcome = store.ApplyItemRecheckBatch(batch, AcademicWorkflowController.MatchItemRecheckCandidates(batch, Recovered()), Available, Now)!;
        Assert.Equal(1, outcome.Skipped);
        var after = store.Snapshot().Items.Single(item => item.Id == selected.Id);
        Assert.Equal(saved.Value, after.Value);
        Assert.Equal(saved.Status, after.Status);
        Assert.Equal(saved.IsCompleted, after.IsCompleted);
        Assert.Equal(saved.IsManual, after.IsManual);
        Assert.Null(store.GetItemRecheckBatch(selected.Id, Available, Now));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void HiddenOrRevokedGroupsCannotStartOrCommitARecheck(bool revoke)
    {
        using var fixture = new Fixture();
        var store = Seed(fixture);
        var selected = store.Snapshot().Items.First(item => item.Value.Location == "仙林");
        var batch = store.GetItemRecheckBatch(selected.Id, Available, Now)!;
        var allowed = new HashSet<string>(Available, StringComparer.Ordinal);
        if (revoke) store.SetCommunityScope([], Now);
        else allowed.Remove(Community);
        Assert.Null(store.GetItemRecheckBatch(selected.Id, allowed, Now));
        Assert.Null(store.ApplyItemRecheckBatch(batch, AcademicWorkflowController.MatchItemRecheckCandidates(batch, Recovered()), allowed, Now));
        Assert.Null(store.Snapshot().Items.Single(item => item.Id == selected.Id).Value.Date);
    }

    [Fact]
    public void AShorterNewQuoteDoesNotDiscardEvidenceForTheRetainedFuzzyTime()
    {
        using var fixture = new Fixture();
        var store = Seed(fixture, withScheduleWording: true);
        var selected = store.Snapshot().Items.Single(item => item.Value.Location == "仙林");
        var batch = store.GetItemRecheckBatch(selected.Id, Available, Now)!;
        var results = batch.Targets.Select(target => (target, target.Original.Id == selected.Id
            ? new AcademicCandidate("英语口语角", AcademicItemKind.Event, "在仙林", Date: selected.Value.Date,
                Location: "仙林校区教室", NeedsReview: true) : (AcademicCandidate?)null)).ToArray();
        var outcome = store.ApplyItemRecheckBatch(batch, results, Available, Now)!;
        Assert.Equal(1, outcome.Updated);
        var updated = fixture.Open().Snapshot().Items.Single(item => item.Id == selected.Id);
        Assert.Equal("晚上", updated.Value.ScheduleWording);
        Assert.Equal(Quote, updated.Value.Evidence);
        Assert.Equal("仙林校区教室", updated.Value.Location);
    }

    [Fact]
    public void CrossGroupScheduleEvidenceRejectsTheEntireRecheckWithoutPartialWrites()
    {
        using var fixture = new Fixture();
        var store = Seed(fixture);
        var before = store.Snapshot().Items;
        var selected = before.Single(item => item.Value.Location == "仙林");
        var batch = store.GetItemRecheckBatch(selected.Id, Available, Now)!;
        var candidates = Recovered();
        candidates[1] = candidates[1] with
        {
            ScheduleEvidence = new(new("foreign-arrangement", Official, "其他测试群", Now.AddDays(-1)), "周日在鼓楼。")
        };
        var matches = AcademicWorkflowController.MatchItemRecheckCandidates(batch, candidates);
        Assert.Throws<ArgumentException>(() => store.ApplyItemRecheckBatch(batch, matches, Available, Now));
        var after = fixture.Open().Snapshot().Items;
        Assert.Equal(before.Select(item => item.Value), after.Select(item => item.Value));
    }

    [Theory]
    [InlineData("可能与此前口语角询问有关，活动名称及具体地点仍需核实。", null)]
    [InlineData("周六晚上在仙林", "周六晚上在仙林")]
    public void FreshRecheckDropsOldModelGuessesButKeepsDirectlyQuotedDetails(string oldDetails, string? expected)
    {
        using var fixture = new Fixture();
        var store = Seed(fixture, details: oldDetails);
        var selected = store.Snapshot().Items.Single(item => item.Value.Location == "仙林");
        var batch = store.GetItemRecheckBatch(selected.Id, Available, Now)!;
        var candidates = Recovered();
        Assert.All(candidates, candidate => Assert.Null(candidate.Details));
        store.ApplyItemRecheckBatch(batch, AcademicWorkflowController.MatchItemRecheckCandidates(batch, candidates), Available, Now);
        var updated = fixture.Open().Snapshot().Items.Single(item => item.Id == selected.Id);
        Assert.Equal(expected, updated.Value.Details);
        Assert.Equal(oldDetails, Assert.Single(updated.PreviousValues!).Value.Details);
        Assert.Equal("英语口语角", updated.Value.DisplayTitle);
        Assert.Equal(new DateOnly(2026, 11, 14), updated.Value.Date);
    }

    private static AcademicCandidate[] Recovered() =>
    [
        new("英语口语角", AcademicItemKind.Event, Quote, Date: new(2026, 11, 14), Location: "仙林校区教室", NeedsReview: true),
        new("英语口语角", AcademicItemKind.Event, Quote, Date: new(2026, 11, 15), Location: "鼓楼校区教室", NeedsReview: true)
    ];

    private static AcademicWorkflowStore Seed(Fixture fixture, bool withScheduleWording = false, string? details = null)
    {
        var store = fixture.Open();
        store.Enable([Official], Now.AddDays(-3));
        store.SetCommunityScope([Community], Now);
        var scope = store.Snapshot();
        var xianlin = new AcademicCandidate("日程待核对", AcademicItemKind.Event, Quote,
            Date: withScheduleWording ? new DateOnly(2026, 11, 14) : null, Location: "仙林", NeedsReview: true, Details: details)
            { ScheduleWording = withScheduleWording ? "晚上" : null };
        store.TryApplyCommunityBatch(scope.CommunityAuthorizationVersion, scope.CommunityThroughUtc!.Value, Now,
        [
            (new("arrangement", Community, "测试活动群", Now.AddHours(-3)),
                [xianlin,
                 new("日程待核对", AcademicItemKind.Event, Quote, Location: "鼓楼", NeedsReview: true)]),
            (new("unrelated", Community, "测试活动群", Now.AddHours(-2)),
                [new("其他通知", AcademicItemKind.Task, "本周五提交报名材料。", NeedsReview: true)])
        ]);
        Assert.Equal(3, store.Snapshot().Items.Count);
        return store;
    }

    private sealed class Fixture : IDisposable
    {
        private readonly byte[] _key = RandomNumberGenerator.GetBytes(32);
        private readonly string _path = Path.Combine(@"D:\QQ-AI-Assistant\Temp", "academic-recheck-" + Guid.NewGuid().ToString("N") + ".db");
        private EncryptedMessageArchive? _archive;
        public AcademicWorkflowStore Open()
        {
            _archive?.Dispose();
            _archive = EncryptedMessageArchive.OpenForTests(_path, _key);
            _archive.BindAccount("10001");
            return new(_archive, "10001");
        }
        public void Dispose()
        {
            _archive?.Dispose();
            CryptographicOperations.ZeroMemory(_key);
            foreach (var suffix in new[] { "", "-wal", "-shm", "-journal" }) File.Delete(_path + suffix);
        }
    }
}
