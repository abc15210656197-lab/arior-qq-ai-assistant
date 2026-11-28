using QqAiAssistant.App.Presentation;
using QqAiAssistant.App.Services.AcademicWorkflow;

namespace QqAiAssistant.App.Tests.Presentation;

public sealed class AcademicDrawerRelatedMessageDataTests
{
    private static readonly DateTimeOffset OriginalTime = new(2026, 10, 20, 2, 0, 0, TimeSpan.Zero);

    [Fact]
    public void DuplicateFollowUpKeepsSummaryAndChronologicalMessageOrder()
    {
        var original = Source("original");
        var earlier = Source("a", 1);
        var later = Source("z", 1);
        var item = Item("card", original, later, earlier) with
        {
            PreviousValues =
            [
                FollowUp(original, later, "新通知列出改后的集合地点。", "地点改为教学楼东门。"),
                FollowUp(original, earlier, "先在活动室集合。", null)
            ]
        };
        var related = Item("notice", later);
        var parents = new Dictionary<string, string> { [related.Id] = item.Id };
        var thread = AcademicDrawer.BuildRelatedIndex([related, item], [], [], Groups("g"), parents).Items[item.Id];

        Assert.Collection(thread.Messages,
            message => Assert.Equal(original, message.Original.Source),
            message => Assert.Equal(earlier, message.Original.Source),
            message => Assert.Equal(later, message.Original.Source));
        Assert.Collection(thread.Supplements,
            message => Assert.Equal("先在活动室集合。", message.Text),
            message =>
            {
                Assert.Equal("地点改为教学楼东门。", message.Text);
                Assert.Equal("新通知列出改后的集合地点。", message.Quote);
            });
    }

    [Fact]
    public void OlderLinkedNoticeUsesMatchingSavedExcerptWithoutAdmittingBackgroundMessages()
    {
        var main = Item("card", Source("original"));
        var child = Item("notice", Source("change", 3));
        var background = Source("private-reply", 4);
        var parents = new Dictionary<string, string> { [child.Id] = main.Id };
        var run = Run("official", AcademicProcessingRunMode.Official,
            Entry(child.Sources[0], "本人临时请假。", AcademicProcessingEntryOutcome.Background),
            Entry(background, "我也有事。", AcademicProcessingEntryOutcome.Background),
            Entry(Source("change", 1), "这是同编号的旧消息。", AcademicProcessingEntryOutcome.Notice));
        var acceptedRun = Run("accepted", AcademicProcessingRunMode.Official,
            Entry(child.Sources[0], "周二请改走北门。", AcademicProcessingEntryOutcome.Notice));
        var index = AcademicDrawer.BuildRelatedIndex([main, child], [], [run, acceptedRun], Groups("g"), parents);

        var thread = index.Items[main.Id];
        Assert.Equal(2, thread.Messages.Count);
        var supplement = Assert.Single(thread.Supplements);
        Assert.Equal(child.Sources[0], supplement.Original.Source);
        Assert.Equal("周二请改走北门。", supplement.Text);
        Assert.DoesNotContain(thread.Messages, message => message.Original.Source == background);

        var withoutAccepted = AcademicDrawer.BuildRelatedIndex([main, child], [], [run], Groups("g"), parents);
        Assert.Null(Assert.Single(withoutAccepted.Items[main.Id].Supplements).Text);
    }

    [Fact]
    public void ImageOnlyFollowUpAndUnauthorizedSourceDoNotProduceInventedSummary()
    {
        var original = Source("original");
        var photo = Source("image", 2);
        var unauthorized = Source("private", 3) with { IsCommunity = true };
        var item = Item("card", original, photo, unauthorized) with
        {
            PreviousValues = [FollowUp(original, photo, "[图片]", null), FollowUp(original, unauthorized, "未授权文字。", "未授权摘要。")]
        };
        var index = AcademicDrawer.BuildRelatedIndex([item], [], [], Groups("g"), new Dictionary<string, string>(), Groups());

        var messages = index.Items[item.Id].Messages;
        Assert.Equal(2, messages.Count);
        var supplement = Assert.Single(index.Items[item.Id].Supplements);
        Assert.Equal(photo, supplement.Original.Source);
        Assert.Null(supplement.Text);
    }

    [Fact]
    public void UnauthorizedLinkedChildDoesNotAddAReferenceToAnOriginalOnlyCard()
    {
        var main = Item("card", Source("original"));
        var child = Item("notice", Source("other", 1) with { IsCommunity = true });
        var parents = new Dictionary<string, string> { [child.Id] = main.Id };

        var index = AcademicDrawer.BuildRelatedIndex([main, child], [], [], Groups("g"), parents, Groups());

        Assert.Empty(index.Items);
    }

    [Fact]
    public void RelatedMessagesStartClosedAndCollapseIfThreadIsRemoved()
    {
        var links = new AcademicDrawer.CardLinks();
        var thread = new AcademicDrawer.RelatedThread([], []);

        links.Update(thread);
        Assert.True(links.HasThread);
        Assert.False(links.IsExpanded);
        links.IsExpanded = true;
        links.Update(thread with { OriginalSignupId = "signup" });
        Assert.True(links.IsExpanded);

        links.Update(null);
        Assert.False(links.HasThread);
        Assert.False(links.IsExpanded);
    }

    private static AcademicSource Source(string id, int minutes = 0) => new(id, "g", "通知群", OriginalTime.AddMinutes(minutes));

    private static AcademicItem Item(string id, params AcademicSource[] sources) =>
        new(id, new AcademicCandidate("活动通知", AcademicItemKind.Notice, "") { EvidenceUnverified = true },
            AcademicItemStatus.Active, sources);

    private static AcademicRevision FollowUp(AcademicSource original, AcademicSource update, string quote, string? summary) =>
        new(new AcademicCandidate("活动通知", AcademicItemKind.Notice, "原通知正文。"), original, update.SentAtUtc)
        {
            FollowUp = new(new(original, "原通知正文。"), new(update, quote), summary, null)
        };

    private static HashSet<string> Groups(params string[] ids) => new(ids, StringComparer.Ordinal);

    private static AcademicProcessingRunEntry Entry(AcademicSource source, string text, AcademicProcessingEntryOutcome outcome) =>
        new(source.MessageId, source.SentAtUtc, null, text, outcome, null, []);

    private static AcademicProcessingRunRecord Run(string id, AcademicProcessingRunMode mode, params AcademicProcessingRunEntry[] entries) =>
        new(id, OriginalTime, OriginalTime.AddHours(1), mode, "g", "通知群", null,
            AcademicProcessingRunStatus.Succeeded, entries.Length, 0, 0, 0, 0, null, entries);
}
