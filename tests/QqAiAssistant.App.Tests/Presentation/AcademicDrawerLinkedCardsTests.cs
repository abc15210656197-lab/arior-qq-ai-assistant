using System.IO;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Interop;
using System.Windows.Threading;
using QqAiAssistant.App.Presentation;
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
                { FollowUp = new(new(first, "报名通知"), new(next, "查询二维码"), "公布结果", null) }])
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
            replay.EvidenceImages = source => source.MessageId == "qr"
                ? new([picture], true, null) : QqAiAssistant.App.Services.AcademicEvidenceImages.None;
            using var host = new HwndSource(new HwndSourceParameters("Related messages", 1100, 850)
                { PositionX = -10000, PositionY = -10000, WindowStyle = unchecked((int)0x80000000) });
            AsInApplication(() =>
            {
                var drawer = new AcademicDrawer(replay);
                try
                {
                    host.RootVisual = drawer;
                    Layout(drawer, 1100, 850);
                    var list = (ListBox)drawer.FindName("ItemList");
                    var deadline = DateTime.UtcNow.AddSeconds(5);
                    while (DateTime.UtcNow < deadline && Descendants(list).OfType<ToggleButton>()
                               .Count(toggle => Equals(toggle.Content, "补充") && toggle.IsVisible) < 2)
                        Dispatcher.CurrentDispatcher.Invoke(() => Thread.Sleep(5), DispatcherPriority.ContextIdle);
                    var toggles = Descendants(list).OfType<ToggleButton>().Where(toggle => Equals(toggle.Content, "补充") && toggle.IsVisible).ToArray();
                    Assert.Equal(2, toggles.Length);
                    var toggle = Assert.Single(toggles, button => button.DataContext is AcademicDrawer.AcademicDrawerRow);
                    ((IToggleProvider)new ToggleButtonAutomationPeer(toggle).GetPattern(PatternInterface.Toggle)!).Toggle();
                    Layout(drawer, 1100, 850);
                    deadline = DateTime.UtcNow.AddSeconds(5);
                    bool PictureVisible() => Descendants(list).OfType<Image>().Any(image => image.IsVisible &&
                        image.Source is not null && Equals(image.ToolTip, "QQ 原图（本机预览）"));
                    while (DateTime.UtcNow < deadline && !PictureVisible())
                        Dispatcher.CurrentDispatcher.Invoke(() => Thread.Sleep(5), DispatcherPriority.ContextIdle);
                    Assert.True(PictureVisible());
                    var qr = Assert.Single(Descendants(list).OfType<Button>(), b => b.IsVisible &&
                        b.DataContext is AcademicDrawer.AcademicDrawerEvidence { Source.MessageId: "qr" });
                    qr.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent, qr));
                    Assert.Equal(next, opened);
                    var answer = Assert.Single(Descendants(list).OfType<Button>(), b => b.IsVisible && Equals(b.Content, "去回答"));
                    answer.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent, answer));
                    Assert.Contains(list.Items.Cast<object>(), row => row is AcademicDrawer.ClarificationRow { Question: "你报名了吗？", CanDismiss: true });
                }
                finally { drawer.Detach(); host.RootVisual = null; }
            });
        }
        finally { if (Directory.Exists(dir)) Directory.Delete(dir, true); }
    }
}
