using QqAiAssistant.App.Services.AcademicWorkflow;

namespace QqAiAssistant.App.Tests.Services;

public sealed class AcademicActivityClarificationTests
{
    private static readonly HashSet<string> Both = ["20002", "20003"];

    [Fact]
    public void Only_the_origin_and_a_verified_same_edition_can_read_the_saved_reply()
    {
        using var fixture = new AcademicDeferredClarificationTests.Fixture();
        var store = fixture.Open();
        var origin = fixture.Seed("20002", "木刻工坊十月班学员请领取材料。", 1);
        var forward = fixture.Seed("20003", "十月木刻班换了领材料的地点。", 2);
        var next = fixture.Seed("20003", "木刻工坊十一月班开放报名。", 3);
        store.Enable(Both, origin.Source.SentAtUtc.AddDays(-1));
        Apply(origin, [new("十月木刻班", AcademicItemKind.Task, origin.Text)]);
        Apply(next, [new("十一月木刻班", AcademicItemKind.Task, next.Text)]);
        var october = Assert.Single(store.Snapshot().Items, item => item.Sources.Contains(origin.Source));
        var november = Assert.Single(store.Snapshot().Items, item => item.Sources.Contains(next.Source));
        Assert.NotEqual(october.Id, november.Id);
        store.SaveClarificationProposals([new("participation", "十月班", "十月木刻班", "是否报名了十月班？",
            "要判断谁需要领取材料。", origin.Source, origin.Text)], Both, origin.Source.SentAtUtc);
        var saved = Assert.Single(store.ReadClarifications(Both));
        const string answer = "报名结果我还不确定。";
        store.AnswerClarification(saved.Id, answer, Both, forward.Source.SentAtUtc);
        store = fixture.Open();

        Assert.Contains(answer, store.BuildActivityClarificationContext(origin, Both));
        var catalog = new List<AcademicNotice> { forward, next };
        store.AttachSavedItemComparisons(catalog, Both);
        Assert.Null(store.BuildActivityClarificationContext(catalog[0], Both)); // A catalog hit is not a match.
        var matched = new AcademicCandidate("领材料地点变更", AcademicItemKind.Notice, forward.Text) { SameSavedItemId = october.Id };
        Assert.Contains(answer, store.BuildActivityClarificationContext(catalog[0], Both, [matched]));
        Assert.Null(store.BuildActivityClarificationContext(catalog[0], new HashSet<string> { "20003" }, [matched]));
        Assert.Null(store.BuildActivityClarificationContext(catalog[0], Both, [matched with { EvidenceUnverified = true }]));
        Assert.Null(store.BuildActivityClarificationContext(catalog[1], Both, [matched with { SameSavedItemId = november.Id }]));
        Apply(forward, [matched with { SourceOnly = true }]);
        Assert.Contains(answer, store.BuildActivityClarificationContext(forward, Both));
        Assert.DoesNotContain(answer, store.BuildClarificationPrompt(Both, Both));
        Assert.Equal(origin.Source, Assert.Single(store.ReadClarifications(Both)).Source);

        void Apply(AcademicNotice notice, IReadOnlyList<AcademicCandidate> candidates)
        {
            Assert.True(store.Enqueue(notice.Source));
            var job = Assert.Single(store.GetDueJobs(notice.Source.SentAtUtc.AddSeconds(1), 1));
            store.Apply(job, candidates, notice.Source.SentAtUtc.AddSeconds(1));
        }
    }
}
