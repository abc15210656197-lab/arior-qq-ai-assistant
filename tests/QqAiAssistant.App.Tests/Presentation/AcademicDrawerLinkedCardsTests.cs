using System.Collections.Concurrent;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Threading;
using QqAiAssistant.App.Presentation;
using QqAiAssistant.App.Services;
using QqAiAssistant.App.Services.AcademicWorkflow;

namespace QqAiAssistant.App.Tests.Presentation;

public sealed class AcademicDrawerLinkedCardsTests
{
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
        Assert.Equal(new[] { "q", "qr", "result" }, thread.RelatedCards.Select(card => card.Id).Order().ToArray());
        Assert.Contains(thread.RelatedCards, card => card.Id == "q" && card.IsClarification && card.Title == "是否报名？");
        Assert.Contains(thread.RelatedCards, card => card.Id == "result" && !card.IsClarification && card.Title == "录取名单");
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
        var question = new AcademicClarificationQuestion("answer", "报名", "工作坊", "工作坊", "你报名了吗？", "是否需要查看结果", supplement, "公布结果",
            AcademicClarificationStatus.Pending, null, now, now) { ActivityItemId = item.Id };
        var processedQuestion = new AcademicClarificationQuestion("answered", "出席", "工作坊", "工作坊", "你会到场吗？", "核对出席计划",
            supplement with { MessageId = "attendance", SentAtUtc = now.AddMinutes(4) }, "请确认是否到场",
            AcademicClarificationStatus.Answered, "会到场", now, now) { ActivityItemId = item.Id };
        var dir = Path.Combine(QqAiAssistant.Core.Storage.FixedRuntimeLayout.ProductionRoot, "Temp", "AcademicReplay", Guid.NewGuid().ToString("N"));
        try
        {
            var opened = new List<AcademicSource>();
            using var replay = AcademicReplayDrawerSource.Open(dir, [item, other, result], [question, processedQuestion], openEvidence: source =>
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
                    var clarificationRow = Assert.Single(list.Items.OfType<AcademicDrawer.ClarificationRow>(), row => row.Id == pendingId);
                    WaitFor(() => mainRow.Links.HasRelatedCards && clarificationRow.Links.HasRelatedCards &&
                        otherRow.Links.HasEvidenceMessages, "The linked cards and evidence did not resolve.");
                    var standalone = Realize(otherRow);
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
                    var card = Realize(mainRow);
                    var disclosure = Find<Expander>(card, "RelatedCardsExpander");
                    var title = Assert.Single(Descendants(card).OfType<TextBlock>(), text => text.IsVisible && text.Text == item.Value.Title);
                    var paper = Find<Border>(card, "ChecklistRowSurface");
                    var header = ToggleHeader(disclosure);
                    var headerTop = header.TranslatePoint(new(0, 0), card).Y;
                    Assert.Equal("关联卡片", disclosure.Header);
                    Assert.True(header.IsVisible && header.Focusable);
                    Assert.True(headerTop > title.TranslatePoint(new(0, title.ActualHeight), card).Y);
                    Assert.InRange(headerTop - paper.TranslatePoint(new(0, paper.ActualHeight), card).Y, -8, 44);
                    Assert.False(disclosure.IsExpanded);
                    Assert.False(mainRow.Links.IsExpanded);
                    Assert.False(clarificationRow.Links.IsExpanded);
                    Assert.Empty(LinkedActions(disclosure));
                    Assert.DoesNotContain(Descendants(card).OfType<TextBlock>(),
                        text => text.Inlines.OfType<InlineUIContainer>().Any(inline => inline.Child is Button { Content: int }));
                    Assert.DoesNotContain(Descendants(card).OfType<Button>(),
                        button => AutomationProperties.GetName(button).StartsWith("查看引用", StringComparison.Ordinal));
                    // The attachment strip may already read a visible card's primary-source metadata.
                    Assert.DoesNotContain(supplement, metadataReads);
                    Assert.DoesNotContain(otherSupplement, metadataReads);
                    Assert.Empty(pictureOpens);
                    Assert.Empty(bulkReads);
                    CaptureWhenRequested(drawer, "academic-related-cards-collapsed.png");

                    Toggle(disclosure, expanded: true);
                    Assert.True(mainRow.Links.IsExpanded);
                    Assert.False(clarificationRow.Links.IsExpanded);
                    Layout(drawer, 1100, 850);
                    Assert.Equal(new[] { question.Question, processedQuestion.Question, result.Value.Title }.Order().ToArray(),
                        LinkedActions(disclosure).Select(button => Assert.IsType<AcademicDrawer.RelatedCard>(button.DataContext).Title).Order().ToArray());
                    Assert.DoesNotContain(Descendants(disclosure).OfType<FrameworkElement>(),
                        element => element.IsVisible && element.Name is "OpenOriginalButton" or "PictureItems");
                    Assert.DoesNotContain(supplement, metadataReads);
                    Assert.Empty(opened);
                    Assert.Empty(pictureOpens);
                    CaptureWhenRequested(drawer, "academic-related-cards-expanded.png");
                    Toggle(disclosure, expanded: false);
                    Layout(drawer, 1100, 850);
                    Assert.False(mainRow.Links.IsExpanded);
                    Assert.Empty(LinkedActions(disclosure));

                    var questionCard = Realize(clarificationRow);
                    var questionDisclosure = Find<Expander>(questionCard, "RelatedCardsExpander");
                    Toggle(questionDisclosure, expanded: true);
                    Layout(drawer, 1100, 850);
                    Assert.True(clarificationRow.Links.IsExpanded);
                    Assert.False(mainRow.Links.IsExpanded);
                    Assert.Contains(LinkedActions(questionDisclosure),
                        button => button.DataContext is AcademicDrawer.RelatedCard { Id: "main" });
                    Toggle(questionDisclosure, expanded: false);

                    card = Realize(mainRow);
                    var evidence = Find<Expander>(card, "EvidenceExpander");
                    Assert.False(evidence.IsExpanded);
                    var evidencePill = Assert.Single(Descendants(card).OfType<ToggleButton>(),
                        button => button.IsVisible && Equals(button.Content, "依据"));
                    Toggle(evidencePill);
                    WaitFor(() => evidence.IsExpanded, "The evidence pill did not open the card evidence.");
                    Layout(drawer, 1100, 850);
                    Assert.False(mainRow.Links.IsExpanded);
                    var evidencePanel = Assert.Single(Descendants(evidence).OfType<AcademicRelatedEvidence>());
                    var messages = Assert.IsType<ItemsControl>(evidencePanel.FindName("MessageItems"));
                    WaitFor(() => messages.Items.OfType<AcademicRelatedEvidence.MessageRow>()
                        .Any(row => row.Message.Original.Source == supplement),
                        "The loaded evidence panel did not materialize the supplement.");
                    Layout(drawer, 1100, 850);
                    var supplementMessage = Assert.Single(messages.Items.OfType<AcademicRelatedEvidence.MessageRow>(),
                        row => row.Message.Original.Source == supplement);
                    var supplementRow = Assert.IsAssignableFrom<DependencyObject>(messages.ItemContainerGenerator.ContainerFromItem(supplementMessage));
                    var supplementPictures = Find<ItemsControl>(supplementRow, "PictureItems");
                    WaitFor(() => supplementPictures.Items.Count == 2, "The supplement did not show both image entries.");
                    Layout(drawer, 1100, 850);
                    Assert.Contains(supplement, metadataReads);
                    Assert.DoesNotContain(otherSupplement, metadataReads);
                    Assert.Empty(pictureOpens);
                    Assert.Empty(bulkReads);

                    var compactLink = Assert.Single(Descendants(evidence).OfType<TextBlock>()
                        .Where(text => text.IsVisible).SelectMany(text => text.Inlines.OfType<Hyperlink>()),
                        link => link.NavigateUri == new Uri(resultLink));
                    Assert.Equal(new Uri(resultLink), compactLink.NavigateUri);
                    Assert.DoesNotContain(resultLink, new TextRange(compactLink.ContentStart, compactLink.ContentEnd).Text);
                    CaptureWhenRequested(drawer, "academic-card-evidence-expanded.png");

                    var secondPicture = Assert.IsAssignableFrom<DependencyObject>(supplementPictures.ItemContainerGenerator.ContainerFromIndex(1));
                    var supplementPicture = Assert.Single(Descendants(secondPicture)
                        .OfType<Button>(), button => button.IsVisible);
                    Assert.Equal("查看查询码 2", supplementPicture.Content);
                    Click(supplementPicture);
                    WaitFor(() => pictureOpens.Count == 1, "Clicking the second supplement picture did not launch it.");
                    Assert.Equal((supplement, 5), Assert.Single(pictureOpens));
                    Assert.Empty(bulkReads);
                    Click(SourceButton(supplement));
                    WaitFor(() => opened.Count == 1 && list.IsEnabled, "The supplement did not open its QQ source message.");
                    Assert.Equal(supplement, opened[0]);

                    // The original notice is also independently openable from the same evidence section.
                    Click(SourceButton(original));
                    WaitFor(() => opened.Count == 2 && list.IsEnabled, "The original notice did not open its QQ source message.");
                    Assert.Equal(original, opened[1]);
                    Assert.Equal((supplement, 5), Assert.Single(pictureOpens));
                    Assert.Empty(bulkReads);

                    Toggle(evidencePill);
                    WaitFor(() => !evidence.IsExpanded);
                    disclosure = Find<Expander>(Realize(mainRow), "RelatedCardsExpander");
                    Toggle(disclosure, expanded: true);
                    Layout(drawer, 1100, 850);
                    Click(Assert.Single(LinkedActions(disclosure), button =>
                        button.DataContext is AcademicDrawer.RelatedCard { Id: "result" }));
                    WaitFor(() => list.Items.OfType<AcademicDrawer.AcademicDrawerRow>().Any(row => row.Item.Id == result.Id));
                    Assert.DoesNotContain(list.Items.OfType<AcademicDrawer.AcademicDrawerRow>(), row => row.Item.Id == item.Id);
                    var resultRow = FindItem(result.Id);
                    Assert.True(resultRow.IsDetailsExpanded);
                    Assert.False(resultRow.Links.IsExpanded);
                    var resultDisclosure = Find<Expander>(Realize(resultRow), "RelatedCardsExpander");
                    Toggle(resultDisclosure, expanded: true);
                    Layout(drawer, 1100, 850);
                    Click(Assert.Single(LinkedActions(resultDisclosure), button =>
                        button.DataContext is AcademicDrawer.RelatedCard { Id: "main" }));
                    WaitFor(() => list.Items.OfType<AcademicDrawer.AcademicDrawerRow>().Any(row => row.Item.Id == item.Id));
                    var returned = FindItem(item.Id);
                    Assert.True(returned.IsDetailsExpanded);
                    var returnedDisclosure = Find<Expander>(Realize(returned), "RelatedCardsExpander");
                    if (!returnedDisclosure.IsExpanded) Toggle(returnedDisclosure, expanded: true);
                    Layout(drawer, 1100, 850);
                    Click(Assert.Single(LinkedActions(returnedDisclosure), button =>
                        button.DataContext is AcademicDrawer.RelatedCard { IsClarification: true } cardLink && cardLink.Id == processedId));
                    Assert.Contains(list.Items.OfType<AcademicDrawer.ClarificationRow>(),
                        row => row.Id == processedId && row.IsProcessed);
                    Assert.DoesNotContain(list.Items.OfType<AcademicDrawer.AcademicDrawerRow>(), row => row.Item.Id == item.Id);
                    Assert.Equal(new[] { supplement, original }, opened);
                    Assert.Equal((supplement, 5), Assert.Single(pictureOpens));

                    AcademicDrawer.AcademicDrawerRow FindItem(string id) => Assert.Single(list.Items.OfType<AcademicDrawer.AcademicDrawerRow>(),
                        row => row.Item.Id == id);

                    ListBoxItem Realize(object row)
                    {
                        list.ScrollIntoView(row);
                        Layout(drawer, 1100, 850);
                        return Assert.IsType<ListBoxItem>(list.ItemContainerGenerator.ContainerFromItem(row));
                    }

                    Button SourceButton(AcademicSource source) => Assert.Single(Descendants(evidence).OfType<Button>(),
                        button => button.IsVisible && button.DataContext is AcademicDrawer.AcademicDrawerEvidence link && link.Source == source);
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

    private static void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent, button));

    private static IEnumerable<Button> LinkedActions(Expander expander) =>
        Descendants(expander).OfType<Button>().Where(button => button.IsVisible &&
            AutomationProperties.GetName(button).StartsWith("打开关联卡片", StringComparison.Ordinal));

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
