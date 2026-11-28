using System.IO;
using System.Windows;
using System.Windows.Automation;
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
    private static void AssertRelatedMessagesDisclosure()
    {
        var now = DateTimeOffset.UtcNow;
        var first = new AcademicSource("original", "activity", "活动群", now);
        var next = first with { MessageId = "qr", SentAtUtc = now.AddMinutes(1) };
        var item = new AcademicItem("main", new("工作坊报名", AcademicItemKind.Task, "报名通知"), AcademicItemStatus.Active,
            [first, next], PreviousValues: [new(new("工作坊报名", AcademicItemKind.Task, "报名通知"), first, now)
                { FollowUp = new(new(first, "报名二维码，录取结果请另行查询。"), new(next, "扫描该二维码可以查询"), "公布结果", null) }])
            { Disposition = AcademicItemDisposition.Pending };
        var question = new AcademicClarificationQuestion("answer", "报名", "工作坊", "工作坊", "你报名了吗？", "是否需要查看结果", next, "公布结果",
            AcademicClarificationStatus.Pending, null, now, now);
        var dir = Path.Combine(QqAiAssistant.Core.Storage.FixedRuntimeLayout.ProductionRoot, "Temp", "AcademicReplay", Guid.NewGuid().ToString("N"));
        try
        {
            AcademicSource? opened = null;
            using var replay = AcademicReplayDrawerSource.Open(dir, [item], [question], openEvidence: source =>
            {
                opened = source;
                return Task.CompletedTask;
            });
            var picture = Convert.FromBase64String("R0lGODlhAQABAIAAAAAAAP///ywAAAAAAQABAAACAUwAOw==");
            var imageReads = new List<(string Message, int Position)>();
            replay.EvidenceAttachments = source => source.MessageId == "qr"
                ? [new(source, 2, AcademicMediaKind.Image, null, null), new(source, 5, AcademicMediaKind.Image, null, null)]
                : [new(source, 0, AcademicMediaKind.Image, null, null)];
            replay.EvidenceImages = _ => throw new InvalidOperationException("Footnotes should open one image position at a time.");
            replay.EvidenceImage = (source, position, _) =>
            {
                imageReads.Add((source.MessageId, position));
                return Task.FromResult(new AcademicEvidenceImages([picture], true, null));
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
                    var footnotes = Assert.Single(Descendants(list).OfType<AcademicMessageFootnotes>(),
                        control => control.DataContext is AcademicDrawer.AcademicDrawerRow);
                    WaitFor(() => footnotes.Thread?.Messages.Count == 2);
                    var title = Assert.IsType<TextBlock>(footnotes.TitleTarget);
                    Layout(drawer, 1100, 850);
                    var marker = Assert.IsType<Button>(Assert.Single(title.Inlines.OfType<InlineUIContainer>()).Child);
                    Assert.True(marker.IsVisible);
                    Assert.True(marker.Focusable);
                    Assert.StartsWith("查看引用 1", AutomationProperties.GetName(marker));
                    Assert.Empty(imageReads);

                    Click(marker);
                    var popup = Assert.IsType<Popup>(footnotes.FindName("FootnotePopup"));
                    var notePanel = Assert.IsType<Grid>(footnotes.FindName("NotePanel"));
                    var quote = Assert.IsType<Border>(footnotes.FindName("QuoteBody"));
                    var image = Assert.IsType<Image>(footnotes.FindName("CurrentPicture"));
                    WaitFor(() => popup.IsOpen && notePanel.IsVisible);
                    Assert.Equal(first, Assert.IsType<AcademicDrawer.RelatedMessage>(notePanel.DataContext).Original.Source);
                    var viewPictures = Assert.IsType<Button>(footnotes.FindName("ViewPictures"));
                    WaitFor(() => viewPictures.Visibility == Visibility.Visible);
                    Assert.Equal("查看图片", viewPictures.Content);
                    Assert.Equal(Visibility.Collapsed, quote.Visibility);
                    Click(Assert.IsType<Button>(footnotes.FindName("ToggleQuote")));
                    Assert.Equal(Visibility.Visible, quote.Visibility);
                    Assert.Null(image.Source);

                    Click(Assert.IsType<Button>(footnotes.FindName("NextNote")));
                    Assert.Equal(next, Assert.IsType<AcademicDrawer.RelatedMessage>(notePanel.DataContext).Original.Source);
                    Assert.Equal(Visibility.Collapsed, quote.Visibility);
                    WaitFor(() => viewPictures.Visibility == Visibility.Visible);
                    Assert.Equal("查看查询码", viewPictures.Content);
                    Assert.Empty(imageReads);
                    Click(viewPictures);
                    WaitFor(() => image.Source is not null);
                    Assert.Equal(("qr", 2), Assert.Single(imageReads));
                    Click(Assert.IsType<Button>(footnotes.FindName("NextPicture")));
                    WaitFor(() => imageReads.Count == 2 && image.Source is not null);
                    Assert.Equal(("qr", 5), imageReads[1]);
                    Click(Assert.IsType<Button>(footnotes.FindName("ClosePicture")));
                    Assert.Null(image.Source);
                    Assert.True(popup.IsOpen);
                    Click(Assert.Single(Descendants(notePanel).OfType<Button>(), button => Equals(button.Content, "打开 QQ 原消息")));
                    Assert.Equal(next, opened);
                    Assert.False(popup.IsOpen);

                    var latest = Assert.Single(Descendants(list).OfType<Button>(), button => ReferenceEquals(button.Tag, footnotes));
                    Click(latest);
                    WaitFor(() => popup.IsOpen && notePanel.IsVisible);
                    Assert.Equal(next, Assert.IsType<AcademicDrawer.RelatedMessage>(notePanel.DataContext).Original.Source);
                    Click(Assert.IsType<Button>(footnotes.FindName("CloseNote")));
                    Assert.False(popup.IsOpen);
                    var questions = Assert.IsType<Expander>(footnotes.FindName("RelatedQuestions"));
                    questions.IsExpanded = true;
                    Layout(drawer, 1100, 850);
                    var answer = Assert.Single(Descendants(list).OfType<Button>(), b => b.IsVisible && Equals(b.Content, "去回答"));
                    Click(answer);
                    Assert.Contains(list.Items.Cast<object>(), row => row is AcademicDrawer.ClarificationRow { Question: "你报名了吗？", CanDismiss: true });
                }
                finally { drawer.Detach(); host.Close(); }
            });
        }
        finally { if (Directory.Exists(dir)) Directory.Delete(dir, true); }

        static void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent, button));

        static void WaitFor(Func<bool> ready)
        {
            var deadline = DateTime.UtcNow.AddSeconds(5);
            while (!ready() && DateTime.UtcNow < deadline)
                Dispatcher.CurrentDispatcher.Invoke(() => Thread.Sleep(5), DispatcherPriority.ContextIdle);
            Assert.True(ready());
        }
    }
}
