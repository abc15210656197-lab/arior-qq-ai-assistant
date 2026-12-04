using System.IO;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using QqAiAssistant.App.Presentation;
using QqAiAssistant.App.Services.AcademicWorkflow;

namespace QqAiAssistant.App.Tests.Presentation;

public sealed partial class GroupMemoryManagementRenderTests
{
    [Fact]
    public void Academic_summary_toggle_acts_only_on_visibly_truncated_text() => host.Run(() =>
    {
        var now = DateTimeOffset.UtcNow;
        var source = new AcademicSource("summary", "workshop", "工作坊", now);
        var url = $"https://example.com/register?token={new string('a', 600)}";
        var compact = Item("compact", $"请填写[报名表]({url})。", source);
        var longSummary = Item("long", string.Join("\n", Enumerable.Repeat("请核对报名要求并准备材料。", 5)),
            source with { MessageId = "long-summary" });
        var snapshot = new AcademicWorkflowSnapshot(true, now, [source.GroupId], [longSummary, compact], 0, 0, true, true, null, 1);
        var drawer = new AcademicDrawer(new SyntheticSource(snapshot, []));
        var window = new Window
        {
            Content = drawer, Width = 1100, Height = 850, Left = -10000, Top = -10000,
            WindowStyle = WindowStyle.None, ShowInTaskbar = false, ShowActivated = false
        };
        try
        {
            window.Show();
            Layout(drawer, 1100, 850);
            var list = Assert.IsType<ListBox>(drawer.FindName("ItemList"));
            var toggles = Descendants(list).OfType<ToggleButton>().Where(button => button.Name == "CardSummaryToggle").ToArray();
            Assert.False(Assert.Single(toggles, button => button.DataContext is AcademicDrawer.AcademicDrawerRow row
                && row.Item.Id == compact.Id).IsVisible);

            var toggle = Assert.Single(toggles, button => button.DataContext is AcademicDrawer.AcademicDrawerRow row
                && row.Item.Id == longSummary.Id);
            var text = Assert.Single(Descendants(list).OfType<TextBlock>(), summary =>
                summary.Name == "CardSummaryText" && ReferenceEquals(summary.DataContext, toggle.DataContext));
            Assert.True(toggle.IsVisible);
            var hitPoint = toggle.TranslatePoint(new Point(toggle.ActualWidth / 2, toggle.ActualHeight / 2), window);
            var hit = Assert.IsAssignableFrom<DependencyObject>(window.InputHitTest(hitPoint));
            Assert.True(ReferenceEquals(hit, toggle) || toggle.IsAncestorOf(hit));
            var foldedHeight = text.ActualHeight;
            var peer = Assert.IsAssignableFrom<IToggleProvider>(new ToggleButtonAutomationPeer(toggle).GetPattern(PatternInterface.Toggle));

            peer.Toggle();
            Layout(drawer, 1100, 850);
            Assert.True(toggle.IsChecked);
            Assert.True(text.ActualHeight > foldedHeight);
            Assert.Contains(Descendants(toggle).OfType<TextBlock>(), label => label.Text == "收起摘要");

            peer.Toggle();
            Layout(drawer, 1100, 850);
            Assert.False(toggle.IsChecked);
            Assert.Equal(foldedHeight, text.ActualHeight);
            Assert.Contains(Descendants(toggle).OfType<TextBlock>(), label => label.Text == "展开摘要");
        }
        finally
        {
            drawer.Detach();
            window.Close();
        }

        static AcademicItem Item(string id, string details, AcademicSource source) =>
            new(id, new("经验分享会 · 报名", AcademicItemKind.Task, "报名原文", Details: details),
                AcademicItemStatus.Active, [source]) { Disposition = AcademicItemDisposition.Pending };
    });

    /// <summary>
    /// Opt-in visual check (QQAI_CARD_PREVIEW=1): renders a synthetic multi-update registration card folded, with its
    /// sessions listed, narrow, and with its update history open, to PNG files under D:\QQ-AI-Assistant\Temp\AcademicCardPreview.
    /// No archive or user data is read.
    /// </summary>
    [Fact]
    public void MultiUpdateRegistrationCardPreview() => host.Run(() =>
    {
        if (Environment.GetEnvironmentVariable("QQAI_CARD_PREVIEW") != "1") return;
        var now = DateTimeOffset.UtcNow;
        var today = AcademicScheduleClock.BeijingNow(now).Today;
        var group = "AI 技能提升工作坊【2026-2027学年】";
        var first = new AcademicSource("m-first", "workshop", group, now.AddDays(-6));
        var moved = first with { MessageId = "m-moved", SentAtUtc = now.AddDays(-4) };
        var latest = first with { MessageId = "m-latest", SentAtUtc = now.AddHours(-2) };
        var evidence = new AcademicScheduleEvidence(first, "11:00–12:00");
        AcademicRegistrationSession Session(int hour, string room, string title) =>
            new(today.AddDays(1), new(hour, 0), new(hour + 1, 0), room, null, evidence) { Title = title };
        var early = new[]
        {
            Session(11, "新教-202", "怎么用AI做PPT？"), Session(11, "新教-203", "Agent到底是什么：以Deepseek Harness为例"),
            Session(11, "新教-201", "给收藏夹装上一个大脑：零安装把小红书收藏变成AI知识库")
        };
        var all = new[]
        {
            early[0], early[1], Session(11, "新教-204", "给收藏夹装上一个大脑：零安装把小红书收藏变成AI知识库"),
            Session(11, "新教-301", "AI加速发展的今天，我们如何学习？"), Session(11, "新教-304", "AI如何帮我们搭起空中楼阁：0基础进入全新领域"),
            Session(11, "新教-302", "Where Are They Now? 搭建自己的交互式校友圈网站"), Session(14, "新教-202", "Personal Info Processor：夺回你的注意力")
        };
        const string details = "自愿报名，采用报名加互选模式。报名者须先完成所选讲题的课前任务并提交材料；讲师团队筛选参与者，入选结果于11月27日公布。报名及查询：南大表格";
        var v0 = new AcademicCandidate("第三期“AI技能提升工作坊”报名", AcademicItemKind.Task, "报名截止原文",
            Date: today.AddDays(-3), Time: AcademicClockTime.EndOfDay, DateRole: AcademicDateRole.Deadline, Details: details)
        {
            Registration = new("AI技能提升工作坊") { Sessions = [.. early] }
        };
        var v1 = v0 with { Date = today.AddDays(-2), Time = new(17, 0), Registration = new("AI技能提升工作坊") { Sessions = [.. all] } };
        var v2 = v1 with { Details = details + "下午场需在阿里云完成学生认证，带电脑。" };
        var item = new AcademicItem("workshop", v2, AcademicItemStatus.Active, [first, moved, latest], PreviousValues:
        [
            new AcademicRevision(v1, moved, latest.SentAtUtc)
            {
                FollowUp = new(new(moved, "截止与讲题"), new(latest, "下午场需在阿里云完成学生认证"),
                    "下午场需在阿里云完成学生认证，并带电脑、准备项目产品。", null)
            },
            new AcademicRevision(v0, first, moved.SentAtUtc)
            {
                FollowUp = new(new(first, "报名原文"), new(moved, "截止延长、新增讲题"), "截止延长到17:00，新增4个讲题。", null)
            }
        ])
        {
            Disposition = AcademicItemDisposition.Pending,
            UpdatesSeenAtUtc = now.AddDays(-3)
        };
        var snapshot = new AcademicWorkflowSnapshot(true, now, [first.GroupId], [item], 0, 0, true, true, null, 1);
        var drawer = new AcademicDrawer(new SyntheticSource(snapshot, []));
        try
        {
            AsInApplication(() =>
            {
                var agenda = Assert.IsType<ToggleButton>(drawer.FindName("AllAgendaTab"));
                agenda.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent, agenda));
                Layout(drawer, 820, 900);
                Capture(drawer, "card-folded.png");
                var list = Assert.IsType<ListBox>(drawer.FindName("ItemList"));
                var row = Assert.IsType<AcademicDrawer.AcademicDrawerRow>(Assert.Single(list.Items));
                Assert.True(row.HasUnseenUpdates);
                Layout(drawer, 560, 900);
                Capture(drawer, "card-narrow.png");
                row.IsSessionListExpanded = true;
                Layout(drawer, 820, 900);
                Capture(drawer, "card-sessions.png");
                row.IsSessionListExpanded = false;
                var history = Descendants(list).OfType<Expander>().First(expander => expander.Name == "HistoryExpander");
                history.IsExpanded = true;
                Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.ContextIdle);
                Layout(drawer, 820, 2600);
                Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.ContextIdle);
                Layout(drawer, 820, 2600);
                Capture(drawer, "card-history.png");
            });
        }
        finally { drawer.Detach(); }
    });

    private static void Capture(FrameworkElement frame, string name)
    {
        var folder = Path.Combine(QqAiAssistant.Core.Storage.FixedRuntimeLayout.ProductionRoot, "Temp", "AcademicCardPreview");
        Directory.CreateDirectory(folder);
        var bitmap = new RenderTargetBitmap((int)Math.Ceiling(frame.ActualWidth), (int)Math.Ceiling(frame.ActualHeight), 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(frame);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var output = new FileStream(Path.Combine(folder, name), FileMode.Create, FileAccess.Write);
        encoder.Save(output);
    }
}
