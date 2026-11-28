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
    public void FourRelatedCardsShareSourcesButSimilarRoundAndPrivateReplyStaySeparate()
    {
        var now = DateTimeOffset.UnixEpoch;
        AcademicItem Item(string id) => new(id, new("同名工作坊", AcademicItemKind.Notice, "原文" + id),
            AcademicItemStatus.Active, [new(id, "g", "群", now)]);
        var question = new AcademicClarificationQuestion("q", "", "", "", "是否报名？", "", Item("result").Sources[0],
            "名单公布", AcademicClarificationStatus.Answered, "我已报名", now, now);
        var index = AcademicDrawer.BuildRelatedIndex([Item("main"), Item("result"), Item("qr"), Item("sibling")],
            [question], [], new HashSet<string> { "g" }, new Dictionary<string, string> { ["result"] = "main", ["qr"] = "main" });
        var thread = index.Items["main"];
        Assert.Same(thread, index.Items["result"]);
        Assert.Same(thread, index.Items["qr"]);
        Assert.Same(thread, index.Questions["q"]);
        Assert.DoesNotContain("sibling", index.Items.Keys);
        Assert.Equal(3, thread.Messages.Count);
        Assert.Equal("main", thread.Messages[0].Original.Source.MessageId);
        Assert.Equal("我已报名", Assert.Single(thread.Questions).Answer);
        Assert.DoesNotContain(thread.Messages, message => message.Quote == "我已报名");

        var ambiguous = AcademicDrawer.BuildRelatedIndex([Item("main"), Item("result"), Item("another") with { Sources = Item("result").Sources }],
            [question], [], new HashSet<string> { "g" }, new Dictionary<string, string> { ["result"] = "main" });
        Assert.Empty(ambiguous.Questions);
    }
}

public sealed partial class GroupMemoryManagementRenderTests
{
    [Fact]
    public void Academic_related_messages_open_at_the_card_bottom_and_launch_only_the_selected_original() => host.Run(() =>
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
            $"扫描二维码即可查询录取结果，或打开 {resultLink} 查看。", followUpSummary);
        var other = PendingItem("other", "实验课报名", otherOriginal, otherSupplement,
            "实验课开始报名。", "实验课增加一个场次。", "实验课新增场次");
        var question = new AcademicClarificationQuestion("answer", "报名", "工作坊", "工作坊", "你报名了吗？", "是否需要查看结果", supplement, "公布结果",
            AcademicClarificationStatus.Pending, null, now, now);
        var dir = Path.Combine(QqAiAssistant.Core.Storage.FixedRuntimeLayout.ProductionRoot, "Temp", "AcademicReplay", Guid.NewGuid().ToString("N"));
        try
        {
            AcademicSource? opened = null;
            using var replay = AcademicReplayDrawerSource.Open(dir, [item, other], [question], openEvidence: source =>
            {
                opened = source;
                return Task.CompletedTask;
            });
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
                    WaitFor(() => mainRow.Links.Thread?.Messages.Count == 2 && otherRow.Links.Thread?.Messages.Count == 2);
                    Layout(drawer, 1100, 850);
                    var card = Assert.IsType<ListBoxItem>(list.ItemContainerGenerator.ContainerFromItem(mainRow));
                    var panel = Assert.Single(Descendants(card).OfType<AcademicRelatedMessages>());
                    var disclosure = Find<Expander>(panel, "MessagesExpander");
                    var messages = Assert.IsType<ItemsControl>(panel.FindName("MessageItems"));
                    var preview = Find<TextBlock>(panel, "CollapsedPreview");
                    var title = Assert.Single(Descendants(card).OfType<TextBlock>(), text => text.IsVisible && text.Text == item.Value.Title);
                    var paper = Find<Border>(card, "ChecklistRowSurface");
                    var header = ToggleHeader(disclosure);
                    var headerTop = header.TranslatePoint(new(0, 0), card).Y;
                    Assert.Equal("相关消息", disclosure.Header);
                    Assert.True(header.IsVisible && header.Focusable);
                    Assert.True(headerTop > title.TranslatePoint(new(0, title.ActualHeight), card).Y);
                    Assert.InRange(headerTop - paper.TranslatePoint(new(0, paper.ActualHeight), card).Y, -8, 5);
                    Assert.InRange(card.ActualHeight - header.TranslatePoint(new(0, header.ActualHeight), card).Y, 0, 24);
                    Assert.False(disclosure.IsExpanded);
                    Assert.False(mainRow.Links.IsExpanded);
                    Assert.False(otherRow.Links.IsExpanded);
                    Assert.False(messages.IsVisible);
                    Assert.True(preview.IsVisible);
                    Assert.Contains(followUpSummary, preview.Text);
                    Assert.DoesNotContain(Descendants(card).OfType<TextBlock>(),
                        text => text.Inlines.OfType<InlineUIContainer>().Any(inline => inline.Child is Button { Content: int }));
                    Assert.DoesNotContain(Descendants(card).OfType<Button>(),
                        button => AutomationProperties.GetName(button).StartsWith("查看引用", StringComparison.Ordinal));
                    // Existing attachment chips may read metadata for the visible cards' primary sources.
                    Assert.DoesNotContain(supplement, metadataReads);
                    Assert.DoesNotContain(otherSupplement, metadataReads);
                    Assert.Empty(pictureOpens);
                    Assert.Empty(bulkReads);
                    CaptureWhenRequested(drawer, "academic-related-messages-collapsed.png");

                    Toggle(disclosure, expanded: true);
                    Assert.True(mainRow.Links.IsExpanded);
                    Assert.False(otherRow.Links.IsExpanded);
                    Layout(drawer, 1100, 850);
                    Assert.True(messages.IsVisible);
                    Assert.False(preview.IsVisible);
                    Assert.Equal(2, messages.Items.Count);
                    var originalRow = Assert.IsAssignableFrom<DependencyObject>(messages.ItemContainerGenerator.ContainerFromIndex(0));
                    var supplementRow = Assert.IsAssignableFrom<DependencyObject>(messages.ItemContainerGenerator.ContainerFromIndex(1));
                    Assert.Contains(Descendants(originalRow).OfType<TextBlock>(), text => text.IsVisible && text.Text == "原通知");
                    Assert.Contains(Descendants(originalRow).OfType<TextBlock>(), text => text.IsVisible && text.Text == originalQuote);
                    Assert.Contains(Descendants(supplementRow).OfType<TextBlock>(), text => text.IsVisible && text.Text == "补充通知");
                    Assert.Contains(Descendants(supplementRow).OfType<TextBlock>(), text => text.IsVisible && text.Text.Contains(followUpSummary));
                    var originalPictures = Find<ItemsControl>(originalRow, "PictureItems");
                    var supplementPictures = Find<ItemsControl>(supplementRow, "PictureItems");
                    WaitFor(() => originalPictures.Items.Count == 1 && supplementPictures.Items.Count == 2,
                        "The expanded messages did not show their image entries.");
                    Layout(drawer, 1100, 850);
                    Assert.Contains(supplement, metadataReads);
                    Assert.DoesNotContain(otherSupplement, metadataReads);
                    Assert.Empty(pictureOpens);
                    Assert.Empty(bulkReads);

                    var quote = Find<Expander>(supplementRow, "QuoteExpander");
                    Assert.False(quote.IsExpanded);
                    Toggle(quote, expanded: true);
                    Layout(drawer, 1100, 850);
                    var compactLink = Assert.Single(Descendants(quote).OfType<TextBlock>()
                        .Where(text => text.IsVisible).SelectMany(text => text.Inlines.OfType<Hyperlink>()));
                    Assert.Equal(new Uri(resultLink), compactLink.NavigateUri);
                    Assert.DoesNotContain(resultLink, new TextRange(compactLink.ContentStart, compactLink.ContentEnd).Text);
                    CaptureWhenRequested(drawer, "academic-related-messages-expanded.png");

                    var originalPicture = Assert.Single(Descendants(originalPictures).OfType<Button>(), button => button.IsVisible);
                    var secondPicture = Assert.IsAssignableFrom<DependencyObject>(supplementPictures.ItemContainerGenerator.ContainerFromIndex(1));
                    var supplementPicture = Assert.Single(Descendants(secondPicture)
                        .OfType<Button>(), button => button.IsVisible);
                    Assert.Equal("查看原图", originalPicture.Content);
                    Assert.Equal("查看查询码 2", supplementPicture.Content);
                    Click(originalPicture);
                    WaitFor(() => pictureOpens.Count == 1, "A click on the original notice did not launch its single picture.");
                    Assert.Equal((original, 0), Assert.Single(pictureOpens));
                    Click(supplementPicture);
                    WaitFor(() => pictureOpens.Count == 2, "A click on the second supplement picture did not launch it.");
                    Assert.Equal(new[] { (original, 0), (supplement, 5) }, pictureOpens.ToArray());
                    Assert.Empty(bulkReads);
                    Click(Find<Button>(supplementRow, "OpenOriginalButton"));
                    WaitFor(() => opened == supplement, "The supplement did not open its QQ source message.");

                    Toggle(disclosure, expanded: false);
                    Layout(drawer, 1100, 850);
                    Assert.False(messages.IsVisible);
                    Assert.True(preview.IsVisible);
                    Assert.False(mainRow.Links.IsExpanded);
                    Assert.False(otherRow.Links.IsExpanded);
                    var otherCard = Assert.IsType<ListBoxItem>(list.ItemContainerGenerator.ContainerFromItem(otherRow));
                    var otherPanel = Assert.Single(Descendants(otherCard).OfType<AcademicRelatedMessages>());
                    var otherDisclosure = Find<Expander>(otherPanel, "MessagesExpander");
                    Toggle(otherDisclosure, expanded: true);
                    Assert.True(otherRow.Links.IsExpanded);
                    Assert.False(mainRow.Links.IsExpanded);
                    Toggle(otherDisclosure, expanded: false);
                    Toggle(disclosure, expanded: true);
                    Layout(drawer, 1100, 850);
                    Assert.Equal(new[] { (original, 0), (supplement, 5) }, pictureOpens.ToArray());
                    Assert.Empty(bulkReads);
                    var questions = Find<ItemsControl>(panel, "QuestionItems");
                    Click(Assert.Single(Descendants(questions).OfType<Button>(), button => button.IsVisible && Equals(button.Content, "去回答")));
                    Assert.Contains(list.Items.Cast<object>(), row => row is AcademicDrawer.ClarificationRow { Question: "你报名了吗？", CanDismiss: true });

                    AcademicDrawer.AcademicDrawerRow FindItem(string id) => Assert.Single(list.Items.OfType<AcademicDrawer.AcademicDrawerRow>(),
                        row => row.Item.Id == id);
                }
                finally { drawer.Detach(); host.Close(); }
            });
        }
        finally { if (Directory.Exists(dir)) Directory.Delete(dir, true); }
    });

    private static AcademicItem PendingItem(string id, string title, AcademicSource original, AcademicSource supplement,
        string originalQuote, string supplementQuote, string summary)
    {
        var value = new AcademicCandidate(title, AcademicItemKind.Task, "报名通知");
        return new(id, value, AcademicItemStatus.Active, [original, supplement], PreviousValues:
            [new(value, original, original.SentAtUtc) { FollowUp = new(new(original, originalQuote), new(supplement, supplementQuote), summary, null) }])
            { Disposition = AcademicItemDisposition.Pending };
    }

    private static T Find<T>(DependencyObject scope, string name) where T : FrameworkElement =>
        Assert.Single(Descendants(scope).OfType<T>(), element => element.Name == name);

    private static void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent, button));

    private static ToggleButton ToggleHeader(Expander expander) =>
        Assert.Single(Descendants(expander).OfType<ToggleButton>(), button => ReferenceEquals(button.TemplatedParent, expander));

    private static void Toggle(Expander expander, bool expanded)
    {
        Assert.NotEqual(expanded, expander.IsExpanded);
        ((IToggleProvider)new ToggleButtonAutomationPeer(ToggleHeader(expander))).Toggle();
        WaitFor(() => expander.IsExpanded == expanded, "The disclosure header did not change its expanded state.");
        expander.Dispatcher.Invoke(() => { }, DispatcherPriority.DataBind);
    }

    private static void WaitFor(Func<bool> ready, string? description = null)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (!ready() && DateTime.UtcNow < deadline)
            Dispatcher.CurrentDispatcher.Invoke(() => Thread.Sleep(5), DispatcherPriority.ContextIdle);
        Assert.True(ready(), description);
    }
}
