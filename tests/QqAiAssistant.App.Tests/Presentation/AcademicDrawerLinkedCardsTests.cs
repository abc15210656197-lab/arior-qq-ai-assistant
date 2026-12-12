using System.Collections.Concurrent;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Threading;
using QqAiAssistant.App.Presentation;
using QqAiAssistant.App.Services;
using QqAiAssistant.App.Services.AcademicWorkflow;

namespace QqAiAssistant.App.Tests.Presentation;

public sealed class AcademicDrawerLinkedCardsTests
{
    [Fact]
    public void PendingLinksStayInlineForSeparateTasksAndForCorrectionsWithoutHistory()
    {
        var source = new AcademicSource("first", "demo", "示例群", DateTimeOffset.UnixEpoch);
        var extra = source with { MessageId = "extra", SentAtUtc = source.SentAtUtc.AddDays(1) };
        var task = new AcademicCandidate("登记", AcademicItemKind.Task, "请登记。");
        var parent = new AcademicItem("owner", task, AcademicItemStatus.Review, [source]);
        var update = new AcademicItem("correction", task with { Change = AcademicChange.Update },
            AcademicItemStatus.Review, [extra], TargetItemId: parent.Id);
        var separate = update with { Id = "separate", Value = task with { Title = "领取凭证" } };

        static string InlineLink(AcademicItem owner, AcademicItem child) => Assert.Single(AcademicDrawer.BuildRelatedIndex(
            [owner, child], [], [], new HashSet<string> { "demo" }, new Dictionary<string, string>())
            .Items[owner.Id].PendingRelatedItems!).Id;

        Assert.Equal(update.Id, InlineLink(parent, update));
        var updated = parent with
        {
            Sources = [source, extra],
            PreviousValues = [new(task, source, extra.SentAtUtc)
                { FollowUp = new(new(source, task.Evidence), new(extra, "补充登记方式。"), "补充说明", null) }]
        };
        Assert.Equal(separate.Id, InlineLink(updated, separate));
    }

    [Fact]
    public void RegistrationAndRelatedCardsLinkBothWaysWithoutMixingEvidence()
    {
        var now = DateTimeOffset.UnixEpoch;
        AcademicItem Item(string id, string title = "同名工作坊") => new(id, new(title, AcademicItemKind.Notice, "原文" + id),
            AcademicItemStatus.Active, [new(id, "g", "群", now)]);
        var main = Item("main");
        main = main with { Value = main.Value with { Registration = new("同名工作坊") } };
        var result = Item("result", "录取名单") with { RelatedDeclinedRegistrationId = "main" };
        var qr = Item("qr", "查询二维码");
        var sibling = Item("sibling");
        var question = new AcademicClarificationQuestion("q", "", "", "", "是否报名？", "", result.Sources[0],
            "名单公布", AcademicClarificationStatus.Answered, "我已报名", now, now)
            { ActivityItemId = main.Id };
        var index = AcademicDrawer.BuildRelatedIndex([main, result, qr, sibling],
            [question], [], new HashSet<string> { "g" }, new Dictionary<string, string> { ["qr"] = main.Id });
        var thread = index.Items["main"];
        Assert.Equal(new[] { "qr", "result" }, thread.RelatedCards.Select(card => card.Id).Order().ToArray());
        Assert.Contains(thread.RelatedCards, card => card.Id == "result" && card.Title == "录取名单");
        Assert.Contains(index.Items[result.Id].RelatedCards, card => card.Id == main.Id && card.Title == main.Value.Title);
        Assert.Contains(index.Items[qr.Id].RelatedCards, card => card.Id == main.Id);
        Assert.Contains(index.Questions[question.Id].RelatedCards, card => card.Id == main.Id);
        Assert.Empty(index.Items.GetValueOrDefault(sibling.Id)?.RelatedCards ?? []);
        Assert.DoesNotContain(thread.EvidenceMessages,
            message => message.Quote == "我已报名" || message.Original.Source != main.Sources[0]);

        var another = Item("another") with { Sources = result.Sources };
        var ambiguous = AcademicDrawer.BuildRelatedIndex([main, result, another],
            [question with { ActivityItemId = null }], [], new HashSet<string> { "g" }, new Dictionary<string, string>());
        Assert.Empty(ambiguous.Questions.GetValueOrDefault(question.Id)?.RelatedCards ?? []);
    }
}

public sealed partial class GroupMemoryManagementRenderTests
{
    [Fact]
    [Trait("Case", "A-0043")]
    public void Academic_pending_task_update_has_one_history_disclosure() => host.Run(() => AsInApplication(() =>
    {
        var original = new AcademicSource("original", "demo", "示例群", DateTimeOffset.UtcNow.AddDays(-2));
        var correction = original with { MessageId = "correction", SentAtUtc = original.SentAtUtc.AddDays(1) };
        var supplement = original with { MessageId = "update", SentAtUtc = original.SentAtUtc.AddDays(2) };
        var value = new AcademicCandidate("样本", AcademicItemKind.Task, "请整理样本。", NeedsReview: true, DisplayTitle: "整理样本");
        var task = new AcademicItem("task", value, AcademicItemStatus.Review, [original, supplement], PreviousValues:
            [new(value, original, supplement.SentAtUtc)
                { FollowUp = new(new(original, value.Evidence), new(supplement, "样本需编号。"), "补充编号要求", null) }]);
        var change = new AcademicItem("change", value with
        {
            DisplayTitle = "实验室样本整理", Evidence = "蓝色样本暂不整理。", Change = AcademicChange.Update
        }, AcademicItemStatus.Review, [correction], TargetItemId: task.Id);
        var dir = Path.Combine(QqAiAssistant.Core.Storage.FixedRuntimeLayout.ProductionRoot, "Temp", "AcademicReplay", Guid.NewGuid().ToString("N"));
        try
        {
            using var replay = AcademicReplayDrawerSource.Open(dir, [task, change], []);
            var drawer = new AcademicDrawer(replay);
            var window = new Window
            {
                Content = drawer, Width = 1100, Height = 850, Left = -10000, Top = -10000,
                WindowStyle = WindowStyle.None, ShowInTaskbar = false, ShowActivated = false
            };
            try
            {
                window.Show();
                Layout(drawer, 1100, 850);
                var list = (ListBox)drawer.FindName("ItemList");
                var row = Assert.Single(list.Items.OfType<AcademicDrawer.AcademicDrawerRow>(), r => r.Item.Id == task.Id);
                WaitFor(() => row.Links.HasRelatedCards, "The asynchronous link index did not load.");
                list.ScrollIntoView(row);
                Layout(drawer, 1100, 850);
                var card = Assert.IsType<ListBoxItem>(list.ItemContainerGenerator.ContainerFromItem(row));
                var history = Find<Expander>(card, "HistoryExpander");
                Assert.True(history.IsVisible);
                Assert.False(history.IsExpanded);
                Assert.Equal("更新记录 · 1 次", history.Header);
                CaptureWhenRequested(drawer, "pending-task-closed.png");
                Assert.Empty(LinkedActions(card));

                Toggle(history, expanded: true);
                Layout(drawer, 1100, 850);
                Assert.Contains(Descendants(history).OfType<TextBlock>(), t => t.IsVisible && t.Text == "补充编号要求");
                WaitFor(() => Descendants(history).OfType<ContentControl>().Any(c =>
                    c.IsVisible && c.Name == "SnapshotHost" && c.Content is AcademicDrawer.AcademicDrawerRow),
                    "The previous task version did not load.");
                var link = Assert.Single(LinkedActions(card));
                Assert.Same(link, Assert.Single(LinkedActions(history)));
                Assert.Equal(change.Id, Assert.IsType<AcademicDrawer.RelatedCard>(link.DataContext).Id);
                Assert.Contains(Descendants(link).OfType<TextBlock>(), t => t.IsVisible && t.Text == "查看相关待办 · 实验室样本整理");
                Assert.DoesNotContain(Descendants(link).OfType<System.Windows.Shapes.Path>(), p => p.IsVisible);
                CaptureWhenRequested(drawer, "pending-task-open.png");
                Toggle(history, expanded: false);
                Layout(drawer, 1100, 850);
                Assert.Empty(LinkedActions(card));
                Assert.DoesNotContain(Descendants(history).OfType<ContentControl>(), c => c.IsVisible && c.Name == "SnapshotHost");
                Toggle(history, expanded: true);
                Layout(drawer, 1100, 850);
                Click(Assert.Single(LinkedActions(history)));
                WaitFor(() => list.Items.OfType<AcademicDrawer.AcademicDrawerRow>().Any(r => r.Item.Id == change.Id && r.OpenDetails),
                    "Opening the correction did not focus its own task.");
            }
            finally { drawer.Detach(); window.Close(); }
        }
        finally { if (Directory.Exists(dir)) Directory.Delete(dir, true); }
    }));

    [Fact]
    public void Academic_related_cards_navigate_between_cards_while_evidence_opens_qq_sources_and_selected_pictures() => host.Run(() =>
    {
        const string resultLink = "https://example.com/results/workshop?session=sample";
        const string originalQuote = "报名以群通知为准，录取结果请另行查询。";
        const string followUpSummary = "录取名单已公布";
        var now = DateTimeOffset.UtcNow;
        var original = new AcademicSource("original", "activity", "活动群", now);
        var supplement = original with { MessageId = "qr", SentAtUtc = now.AddMinutes(1) };
        var otherOriginal = original with { MessageId = "other-original", SentAtUtc = now.AddMinutes(2) };
        var otherSupplement = otherOriginal with { MessageId = "other-update", SentAtUtc = now.AddMinutes(3) };
        var item = PendingItem("main", "工作坊报名", original, supplement, originalQuote,
            $"扫描二维码即可查询录取结果，或打开 {resultLink} 查看。", followUpSummary, new("工作坊"));
        var other = PendingItem("other", "实验课报名", otherOriginal, otherSupplement,
            "实验课开始报名。", "实验课增加一个场次。", "实验课新增场次");
        var result = new AcademicItem("result", new("工作坊录取名单", AcademicItemKind.Notice, "公布录取名单。")
            { Details = "已公布录取名单，可核对姓名。" }, AcademicItemStatus.Active, [supplement])
            { RelatedDeclinedRegistrationId = item.Id, Disposition = AcademicItemDisposition.Read };
        var noHistory = new AcademicItem("no-history", new("资料说明", AcademicItemKind.Notice, "资料单独提交。"),
            AcademicItemStatus.Active, [original with { MessageId = "materials" }]) { Disposition = AcademicItemDisposition.Pending };
        var pendingChild = new AcademicItem("pending-child", new("提交材料", AcademicItemKind.Task, "请提交材料。"),
            AcademicItemStatus.Active, [original with { MessageId = "submit-materials" }], TargetItemId: noHistory.Id)
            { Disposition = AcademicItemDisposition.Pending };
        var question = new AcademicClarificationQuestion("answer", "报名", "工作坊", "工作坊", "你报名了吗？", "是否需要查看结果", supplement, "公布结果",
            AcademicClarificationStatus.Pending, null, now, now) { ActivityItemId = item.Id };
        var processedQuestion = new AcademicClarificationQuestion("answered", "出席", "工作坊", "工作坊", "你会到场吗？", "核对出席计划",
            supplement with { MessageId = "attendance", SentAtUtc = now.AddMinutes(4) }, "请确认是否到场",
            AcademicClarificationStatus.Answered, "会到场", now, now) { ActivityItemId = item.Id };
        var dir = Path.Combine(QqAiAssistant.Core.Storage.FixedRuntimeLayout.ProductionRoot, "Temp", "AcademicReplay", Guid.NewGuid().ToString("N"));
        try
        {
            var opened = new List<AcademicSource>();
            using var replay = AcademicReplayDrawerSource.Open(dir, [item, other, result, noHistory, pendingChild], [question, processedQuestion], openEvidence: source =>
            {
                opened.Add(source);
                return Task.CompletedTask;
            });
            var pendingId = Assert.Single(replay.GetSnapshot().Clarifications, entry => entry.Question == question.Question).Id;
            var processedId = Assert.Single(replay.GetSnapshot().Clarifications, entry => entry.Question == processedQuestion.Question).Id;
            var metadataReads = new ConcurrentQueue<AcademicSource>();
            var pictureOpens = new ConcurrentQueue<(AcademicSource Source, int Position)>();
            var bulkReads = new ConcurrentQueue<AcademicSource>();
            replay.EvidenceAttachments = source =>
            {
                metadataReads.Enqueue(source);
                if (source == supplement)
                    return [new(source, 2, AcademicMediaKind.Image, null, null), new(source, 3, AcademicMediaKind.File, null, null),
                        new(source, 5, AcademicMediaKind.Image, null, null)];
                return source == original ? [new(source, 0, AcademicMediaKind.Image, null, null)] : [];
            };
            replay.EvidenceImages = source =>
            {
                bulkReads.Enqueue(source);
                return AcademicEvidenceImages.None;
            };
            replay.EvidenceImageOpener = (source, position, _) =>
            {
                pictureOpens.Enqueue((source, position));
                return Task.FromResult<string?>(null);
            };
            AsInApplication(() =>
            {
                var drawer = new AcademicDrawer(replay);
                var host = new Window
                {
                    Content = drawer, Width = 1100, Height = 850, Left = -10000, Top = -10000,
                    WindowStyle = WindowStyle.None, ShowInTaskbar = false, ShowActivated = false
                };
                try
                {
                    host.Show();
                    Layout(drawer, 1100, 850);
                    var list = (ListBox)drawer.FindName("ItemList");
                    var mainRow = FindItem(item.Id);
                    var otherRow = FindItem(other.Id);
                    var noHistoryRow = FindItem(noHistory.Id);
                    Assert.Empty(list.Items.OfType<AcademicDrawer.ClarificationRow>());
                    WaitFor(() => mainRow.Links.HasRelatedCards && mainRow.Links.HasInlineClarifications &&
                        noHistoryRow.Links.HasPendingRelatedItems && otherRow.Links.HasEvidenceMessages, "The linked items and evidence did not resolve.");

                    Assert.False(noHistoryRow.HasUpdateHistory);
                    var parentCard = Realize(noHistoryRow);
                    var childLink = Assert.Single(LinkedActions(parentCard), button =>
                        button.DataContext is AcademicDrawer.RelatedCard { Id: "pending-child" });
                    Assert.DoesNotContain(Descendants(parentCard).OfType<Expander>(),
                        element => element.Name == "HistoryExpander" && element.IsVisible);
                    Click(childLink);
                    WaitFor(() => FindItem(pendingChild.Id).OpenDetails, "The visible pending link did not focus its actual item.");
                    Assert.DoesNotContain(LinkedActions(Realize(FindItem(pendingChild.Id))), button =>
                        button.DataContext is AcademicDrawer.RelatedCard { Id: "no-history" });

                    var standalone = Realize(FindItem(other.Id));
                    Assert.DoesNotContain(Descendants(standalone).OfType<Expander>(),
                        element => element.Name == "RelatedCardsExpander" && element.IsVisible);
                    var history = Find<Expander>(standalone, "HistoryExpander");
                    Assert.Equal("更新记录 · 1 次", history.Header);
                    Assert.True(history.IsVisible);
                    Assert.False(history.IsExpanded);
                    Toggle(history, expanded: true);
                    Layout(drawer, 1100, 850);
                    Assert.Contains(Descendants(history).OfType<TextBlock>(),
                        entry => entry.IsVisible && entry.Text == "实验课新增场次");
                    // The earlier version is drawn in the timeline, not behind a “查看当时的卡片” expander.
                    Assert.Contains(Descendants(history).OfType<ContentControl>(),
                        entry => entry.IsVisible && entry.Name == "SnapshotHost");
                    Toggle(history, expanded: false);
                    var card = Realize(FindItem(item.Id));
                    Assert.Empty(LinkedActions(card));
                    var questions = Find<ItemsControl>(card, "InlineClarifications");
                    Assert.True(questions.IsVisible);
                    Assert.Contains(questions.Items.OfType<AcademicDrawer.ClarificationRow>(), row => row.Id == pendingId);
                    Assert.Contains(questions.Items.OfType<AcademicDrawer.ClarificationRow>(), row => row.Id == processedId);
                    Assert.DoesNotContain(Descendants(card).OfType<Button>(), button => Equals(button.Content, "关联卡片"));
                    Assert.DoesNotContain(supplement, metadataReads);
                    Assert.DoesNotContain(otherSupplement, metadataReads);
                    Assert.Empty(bulkReads);
                    CaptureWhenRequested(drawer, "academic-related-cards-closed.png");

                    var mainHistory = ShowHistory(card);
                    WaitFor(() => LinkedActions(card).Count() == 1);
                    Assert.Equal(result.Value.Title, Assert.IsType<AcademicDrawer.RelatedCard>(Assert.Single(LinkedActions(card)).DataContext).Title);
                    Assert.All(Descendants(mainHistory).OfType<ContentControl>().Where(entry => entry.Name == "SnapshotHost"), entry =>
                    {
                        Assert.Empty(LinkedActions(entry));
                        Assert.DoesNotContain(Descendants(entry).OfType<ItemsControl>(), control =>
                            control.Name == "InlineClarifications" && control.IsVisible);
                    });
                    Assert.DoesNotContain(supplement, metadataReads);
                    Assert.Empty(opened);
                    Assert.Empty(pictureOpens);
                    Toggle(mainHistory, expanded: false);

                    card = Realize(FindItem(item.Id));
                    Assert.DoesNotContain(Descendants(card).OfType<Expander>(), expander => expander.Name == "EvidenceExpander");
                    Assert.DoesNotContain(Descendants(card).OfType<AcademicEvidenceBadge>(), badge => badge.IsVisible);
                    var opener = Find<Button>(card, "CardEvidenceButton");
                    Assert.Equal("依据", opener.Content);
                    Assert.Equal(Dock.Bottom, DockPanel.GetDock(opener));
                    var dialog = Assert.IsType<Grid>(drawer.FindName("EvidenceDialog"));
                    var evidence = Assert.IsType<AcademicEvidenceBadge>(drawer.FindName("EvidenceCard"));
                    Click(opener);
                    WaitFor(() => dialog.IsVisible, "The evidence dialog did not open.");
                    Assert.True(Assert.IsType<Border>(drawer.FindName("DialogBackdrop")).IsVisible);
                    Assert.True(evidence.RenderTransform.Value.IsIdentity);
                    WaitFor(() => Descendants(evidence).OfType<AcademicAttachmentStrip>().Any(ShowsSupplementPicture),
                        "The supplement did not show both image entries.");
                    var pictures = Assert.Single(Descendants(evidence).OfType<AcademicAttachmentStrip>(), ShowsSupplementPicture);
                    WaitFor(() => evidence.Opacity >= 0.999);
                    Assert.Single(Descendants(evidence).OfType<TextBlock>(),
                        text => text.IsVisible && LinkText.GetText(text)?.Contains(resultLink, StringComparison.Ordinal) == true);
                    CaptureWhenRequested(drawer, "academic-evidence-center.png");
                    Assert.Contains(supplement, metadataReads);
                    Assert.DoesNotContain(otherSupplement, metadataReads);
                    Assert.Empty(pictureOpens);
                    Assert.Empty(bulkReads);
                    var address = new Uri(resultLink);
                    Assert.Contains(Descendants(evidence).OfType<TextBlock>().Where(text => text.IsVisible)
                        .SelectMany(text => text.Inlines.OfType<Hyperlink>()), link =>
                        link.NavigateUri == address && !new TextRange(link.ContentStart, link.ContentEnd).Text.Contains(resultLink));
                    var photo = Assert.IsAssignableFrom<IEnumerable<AcademicCardAttachment>>(pictures.ItemsSource).Single(image =>
                        image.Source == supplement && image.ImagePosition == 5);
                    var pictureButton = Assert.Single(Descendants(pictures).OfType<Button>(),
                        button => AutomationProperties.GetName(button) == $"打开附件：{photo.Title}");
                    Click(pictureButton);
                    WaitFor(() => pictureOpens.Count == 1, "Clicking the second supplement picture did not launch it.");
                    Assert.Equal((supplement, 5), Assert.Single(pictureOpens));

                    var sourceBlock = Assert.IsAssignableFrom<Panel>(VisualTreeHelper.GetParent(pictures));
                    Click(Assert.Single(Descendants(sourceBlock).OfType<Button>(),
                        button => button.IsVisible && Equals(button.Content, "打开 QQ 原消息")));
                    WaitFor(() => opened.Count == 1 && !dialog.IsVisible, "The supplement did not open its QQ source message.");
                    Assert.Equal(supplement, opened[0]);
                    Assert.Empty(bulkReads);

                    ClickArchivedLink(Realize(FindItem(item.Id)), result.Id);
                    WaitFor(() => list.Items.OfType<AcademicDrawer.AcademicDrawerRow>().Any(row => row.Item.Id == result.Id));
                    Assert.DoesNotContain(list.Items.OfType<AcademicDrawer.AcademicDrawerRow>(), row => row.Item.Id == item.Id);

                    var resultCard = Realize(FindItem(result.Id));
                    Assert.Empty(LinkedActions(resultCard));
                    AssertPlainHistoryHeader(ShowHistory(resultCard));
                    ClickArchivedLink(resultCard, item.Id);
                    WaitFor(() => list.Items.OfType<AcademicDrawer.AcademicDrawerRow>().Any(row => row.Item.Id == item.Id));
                    Click(Assert.IsType<ToggleButton>(drawer.FindName("ClarificationHistoryButton")));
                    Assert.Contains(list.Items.OfType<AcademicDrawer.ClarificationRow>(),
                        row => row.Id == processedId && row.IsProcessed);
                    Assert.DoesNotContain(list.Items.OfType<AcademicDrawer.AcademicDrawerRow>(), row => row.Item.Id == item.Id);
                    Assert.Equal(supplement, Assert.Single(opened));

                    bool ShowsSupplementPicture(AcademicAttachmentStrip strip) =>
                        strip.IsVisible && strip.ItemsSource is IEnumerable<AcademicCardAttachment> pictures &&
                        pictures.Any(image => image.Source == supplement && image.ImagePosition == 5);

                    AcademicDrawer.AcademicDrawerRow FindItem(string id) => Assert.Single(list.Items.OfType<AcademicDrawer.AcademicDrawerRow>(),
                        row => row.Item.Id == id);

                    ListBoxItem Realize(object row)
                    {
                        list.ScrollIntoView(row);
                        Layout(drawer, 1100, 850);
                        return Assert.IsType<ListBoxItem>(list.ItemContainerGenerator.ContainerFromItem(row));
                    }

                    Expander ShowHistory(DependencyObject owner)
                    {
                        var expander = Assert.Single(Descendants(owner).OfType<Expander>(), element =>
                            element.Name == "HistoryExpander" && element.IsVisible);
                        if (!expander.IsExpanded) Toggle(expander, expanded: true);
                        Layout(drawer, 1100, 850);
                        return expander;
                    }

                    void ClickArchivedLink(DependencyObject owner, string id)
                    {
                        ShowHistory(owner);
                        WaitFor(() => LinkedActions(owner).Any(button => button.DataContext is AcademicDrawer.RelatedCard link && link.Id == id));
                        Click(Assert.Single(LinkedActions(owner), button => button.DataContext is AcademicDrawer.RelatedCard link && link.Id == id));
                    }

                    static void AssertPlainHistoryHeader(Expander expander) => Assert.Contains(
                        Descendants(ToggleHeader(expander)).OfType<TextBlock>(), label => label.IsVisible && label.Text == "更新记录");

                }
                finally { drawer.Detach(); host.Close(); }
            });
        }
        finally { if (Directory.Exists(dir)) Directory.Delete(dir, true); }
    });

    private static AcademicItem PendingItem(string id, string title, AcademicSource original, AcademicSource supplement,
        string originalQuote, string supplementQuote, string summary, AcademicRegistration? registration = null)
    {
        var value = new AcademicCandidate(title, AcademicItemKind.Task, originalQuote) { Registration = registration };
        return new(id, value, AcademicItemStatus.Active, [original, supplement], PreviousValues:
            [new(value, original, original.SentAtUtc) { FollowUp = new(new(original, originalQuote), new(supplement, supplementQuote), summary, null) }])
            { Disposition = AcademicItemDisposition.Pending };
    }

    private static T Find<T>(DependencyObject scope, string name) where T : FrameworkElement =>
        Assert.Single(Descendants(scope).OfType<T>(), element => element.Name == name);

    private static void Click(ButtonBase button) => button.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent, button));

    private static IEnumerable<Button> LinkedActions(DependencyObject card) =>
        Descendants(card).OfType<Button>().Where(button => button.IsVisible && button.DataContext is AcademicDrawer.RelatedCard);

    private static ToggleButton ToggleHeader(Expander expander) =>
        Assert.Single(Descendants(expander).OfType<ToggleButton>(), button => ReferenceEquals(button.TemplatedParent, expander));

    private static void Toggle(Expander expander, bool expanded)
    {
        Assert.NotEqual(expanded, expander.IsExpanded);
        Toggle(ToggleHeader(expander));
        WaitFor(() => expander.IsExpanded == expanded, "The disclosure header did not change its expanded state.");
        expander.Dispatcher.Invoke(() => { }, DispatcherPriority.DataBind);
    }

    private static void Toggle(ToggleButton button) =>
        ((IToggleProvider)new ToggleButtonAutomationPeer(button)).Toggle();

    private static void WaitFor(Func<bool> ready, string? description = null)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (!ready() && DateTime.UtcNow < deadline)
            Dispatcher.CurrentDispatcher.Invoke(() => Thread.Sleep(5), DispatcherPriority.ContextIdle);
        Assert.True(ready(), description);
    }
}
