using QqAiAssistant.App.Presentation;
using QqAiAssistant.App.Services.AcademicWorkflow;

namespace QqAiAssistant.App.Tests.Presentation;

public sealed class AcademicDrawerRelatedMessageDataTests
{
    private static readonly DateTimeOffset OriginalTime = new(2026, 10, 20, 2, 0, 0, TimeSpan.Zero);

    [Fact]
    public void DuplicateEvidenceKeepsSummaryAndChronologicalOrderWithoutCopyingTheLinkedCardSources()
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
        var related = Item("notice", Source("notice", 3));
        var parents = new Dictionary<string, string> { [related.Id] = item.Id };
        var thread = AcademicDrawer.BuildRelatedIndex([related, item], [], [], Groups("g"), parents).Items[item.Id];

        Assert.Collection(thread.EvidenceMessages.Where(message => message.Original.Source != original),
            message => Assert.Equal(earlier, message.Original.Source),
            message => Assert.Equal(later, message.Original.Source));
        Assert.Collection(thread.EvidenceMessages.Where(message => message.IsSupplement),
            message => Assert.Equal("先在活动室集合。", message.Text),
            message =>
            {
                Assert.Equal("地点改为教学楼东门。", message.Text);
                Assert.Equal("新通知列出改后的集合地点。", message.Quote);
            });
        Assert.Equal(related.Id, Assert.Single(thread.RelatedCards).Id);
    }

    [Fact]
    public void LedgerEnrichesOnlyTheCardWithTheExactEvidenceSource()
    {
        var main = Item("card", Source("original"));
        var childOriginal = Source("child");
        var change = Source("change", 3);
        var child = Item("notice", childOriginal, change) with
        {
            PreviousValues = [FollowUp(childOriginal, change, "[图片]", null)]
        };
        var background = Source("private-reply", 4);
        var parents = new Dictionary<string, string> { [child.Id] = main.Id };
        var run = Run("official", AcademicProcessingRunMode.Official,
            Entry(change, "本人临时请假。", AcademicProcessingEntryOutcome.Background),
            Entry(background, "我也有事。", AcademicProcessingEntryOutcome.Background),
            Entry(Source("change", 1), "这是同编号的旧消息。", AcademicProcessingEntryOutcome.Notice));
        var acceptedRun = Run("accepted", AcademicProcessingRunMode.Official,
            Entry(change, "周二请改走北门。", AcademicProcessingEntryOutcome.Notice));
        var index = AcademicDrawer.BuildRelatedIndex([main, child], [], [run, acceptedRun], Groups("g"), parents);

        var thread = index.Items[child.Id];
        var supplement = Assert.Single(thread.EvidenceMessages, message => message.IsSupplement);
        Assert.Equal(change, supplement.Original.Source);
        Assert.Equal("周二请改走北门。", supplement.Text);
        Assert.DoesNotContain(thread.EvidenceMessages, message => message.Original.Source == background);
        Assert.DoesNotContain(index.Items[main.Id].EvidenceMessages, message => message.Original.Source == change);

        var withoutAccepted = AcademicDrawer.BuildRelatedIndex([main, child], [], [run], Groups("g"), parents);
        Assert.Null(Assert.Single(withoutAccepted.Items[child.Id].EvidenceMessages, message => message.IsSupplement).Text);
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

        var thread = index.Items[item.Id];
        Assert.Empty(thread.RelatedCards);
        Assert.DoesNotContain(thread.EvidenceMessages, message => message.Original.Source == unauthorized);
        var supplement = Assert.Single(thread.EvidenceMessages, message => message.IsSupplement);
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

        Assert.Empty(index.Items.GetValueOrDefault(main.Id)?.RelatedCards ?? []);
        Assert.DoesNotContain(child.Id, index.Items.Keys);
    }

    [Fact]
    public void RelatedCardsStartClosedAndCollapseIfOnlyEvidenceRemains()
    {
        var links = new AcademicDrawer.CardLinks();
        var thread = new AcademicDrawer.RelatedThread([new("signup", "原报名卡", "报名", null)], []);

        links.Update(thread);
        Assert.True(links.HasRelatedCards);
        Assert.False(links.IsExpanded);
        links.IsExpanded = true;
        links.Update(thread with { RelatedCards = [new("result", "录取名单", "补充通知", null)] });
        Assert.True(links.IsExpanded);

        links.Update(new([], [new("原通知", "原文", new(Source("original")))]));
        Assert.False(links.HasRelatedCards);
        Assert.True(links.HasEvidenceMessages);
        Assert.False(links.IsExpanded);
    }

    [Fact]
    public void PendingItemsAndQuestionsAreShownOnlyOnTheOwningCard()
    {
        var parent = Item("signup", Source("signup"));
        var pending = Item("pending", Source("result", 1)) with { TargetItemId = parent.Id };
        var read = Item("read", Source("location", 2)) with
        {
            TargetItemId = parent.Id, Disposition = AcademicItemDisposition.Read
        };
        var classifiedElsewhere = Item("unrelated", Source("other", 3)) with { TargetItemId = parent.Id };
        var question = new AcademicClarificationQuestion("question", "", "", "", "你报上了吗？", "", Source("question", 4),
            "请确认你是否参加。", AcademicClarificationStatus.Pending, null, OriginalTime, OriginalTime)
            { ActivityItemId = parent.Id };
        var answered = question with { Id = "answered", Status = AcademicClarificationStatus.Answered, Answer = "已报名" };
        var index = AcademicDrawer.BuildRelatedIndex([parent, pending, read, classifiedElsewhere], [question, answered], [],
            Groups("g"), new Dictionary<string, string>(), pendingItemIds: Groups(parent.Id, pending.Id));
        var links = new AcademicDrawer.CardLinks();
        links.Update(index.Items[parent.Id]);

        Assert.Equal(pending.Id, Assert.Single(links.PendingRelatedItems).Id);
        Assert.True(links.HasPendingRelatedItems);
        Assert.True(links.HasArchivedRelatedItems);
        Assert.Equal(new[] { read.Id, classifiedElsewhere.Id }, links.ArchivedRelatedItems.Select(item => item.Id).Order());
        Assert.Empty(index.Items[pending.Id].PendingRelatedItems!);
        Assert.Equal(parent.Id, Assert.Single(index.Items[pending.Id].RelatedCards).Id);
        Assert.Empty(index.Questions[question.Id].PendingRelatedItems ?? []);
        var owners = AcademicDrawer.FindClarificationOwners([parent, pending, read, classifiedElsewhere],
            [question, answered], Groups("g"), Groups("g"));
        Assert.Equal(parent.Id, owners[question.Id]);
        Assert.Equal(parent.Id, owners[answered.Id]);
    }

    [Fact]
    public void HandlingAChildUpdatesTheInlineListEvenIfItsRelationshipIsUnchanged()
    {
        var child = new AcademicDrawer.RelatedCard("result", "录取名单", "通知", null);
        var thread = new AcademicDrawer.RelatedThread([child], [], [child]);
        var links = new AcademicDrawer.CardLinks();
        links.Update(thread);
        var changed = new List<string?>();
        links.PropertyChanged += (_, args) => changed.Add(args.PropertyName);

        links.Update(thread with { PendingRelatedItems = [] });

        Assert.False(links.HasPendingRelatedItems);
        Assert.True(links.HasArchivedRelatedItems);
        Assert.Equal(child, Assert.Single(links.ArchivedRelatedItems));
        Assert.Contains(nameof(AcademicDrawer.CardLinks.PendingRelatedItems), changed);
        Assert.Contains(nameof(AcademicDrawer.CardLinks.HasArchivedRelatedItems), changed);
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
