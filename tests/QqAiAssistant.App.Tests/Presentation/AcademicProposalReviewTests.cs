using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Interop;
using System.Windows.Threading;
using QqAiAssistant.App.Presentation;
using QqAiAssistant.App.Services.AcademicWorkflow;
using QqAiAssistant.Core.Storage;

namespace QqAiAssistant.App.Tests.Presentation;

public sealed partial class GroupMemoryManagementRenderTests
{
    private static void AssertActionsInPendingFolder()
    {
        var directory = Path.Combine(FixedRuntimeLayout.ProductionRoot, "Temp", "AcademicReplay", Guid.NewGuid().ToString("N"));
        var day = AcademicScheduleClock.BeijingNow(DateTimeOffset.UtcNow).Today.AddDays(2);
        var source = new AcademicSource("sample-review-message", "10002", "活动群", DateTimeOffset.UtcNow);
        var evidence = new AcademicScheduleEvidence(source, "本期含设计练习、材料实验和作品交流；具体时间和教室另行通知。");
        var first = new AcademicScheduleProposal(true, "设计练习", day, new(9, 30), new(10, 30),
            "甲室", evidence, "原文没有列出这一场的时间和地点。");
        var edit = first with { Title = "材料实验", Time = new(14, 0), EndTime = new(15, 0), Location = "乙室" };
        var decline = first with { Title = "作品交流", Time = new(18, 30), EndTime = new(19, 30), Location = "丙室" };
        var parent = new AcademicItem("sample-design-registration",
            new("工作坊报名", AcademicItemKind.Task, evidence.Quote, DateRole: AcademicDateRole.Deadline)
            {
                Registration = new("工作坊"), ScheduleProposals = [first, edit, decline]
            }, AcademicItemStatus.Active, [source])
        {
            Participation = AcademicParticipationDecision.Participating, Disposition = AcademicItemDisposition.Read
        };
        AcademicSource? openedSource = null;
        try
        {
            using (var replay = AcademicReplayDrawerSource.Open(directory, [parent], [], openEvidence: source =>
            {
                openedSource = source;
                return Task.CompletedTask;
            }))
                AsInApplication(() => Exercise(replay));
            using var reopened = AcademicReplayDrawerSource.Open(directory, [parent], []);
            var stored = Assert.Single(reopened.GetSnapshot().Workflow!.Items);
            Assert.Equal(parent.Id, stored.Id);
            Assert.Equal(AcademicItemDisposition.Read, stored.GetDisposition());
            Assert.Equal(parent.Participation, stored.Participation);
            Assert.Empty(stored.PendingScheduleProposals);
            var sessions = stored.GetRegistrationSessions();
            Assert.Equal(2, sessions.Count);
            Assert.Contains(sessions, session => session.Title == first.Title && session.Date == day &&
                session.Time == first.Time && session.EndTime == first.EndTime && session.Location == first.Location);
            Assert.Contains(sessions, session => session.Title == "材料实验（调整）" && session.Date == day.AddDays(1) &&
                session.Time == new TimeOnly(15, 25) && session.EndTime == new TimeOnly(16, 0) && session.Location == "丁室");
            Assert.Empty(AcademicDrawer.PlacedCalendarItems(reopened.GetSnapshot()));
        }
        finally
        {
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }

        void Exercise(AcademicReplayDrawerSource replay)
        {
            var drawer = new AcademicDrawer(replay);
            using var host = new HwndSource(new HwndSourceParameters("Schedule review fixture", 1040, 760)
            {
                PositionX = -10000, PositionY = -10000, WindowStyle = unchecked((int)0x80000000)
            });
            try
            {
                host.RootVisual = drawer;
                var rows = Assert.IsType<ListBox>(drawer.FindName("ItemList"));
                Click(Assert.IsType<ToggleButton>(drawer.FindName("AllAgendaTab")));
                Layout(drawer);
                Drain(drawer.SnapshotRefreshTask);
                var grouped = Assert.IsType<AcademicDrawer.ProposalGroupRow>(Assert.Single(rows.Items));
                Assert.Equal("工作坊", grouped.Title);
                Assert.Equal(3, ProposalCount());
                AssertProposalEvidence(first);
                Click(Action(Row(first.Title), "采用"));
                WaitForProposals(2);
                Assert.Equal(2, Assert.IsType<AcademicDrawer.ProposalGroupRow>(Assert.Single(rows.Items)).Rows.Length);

                Click(Action(Row(edit.Title), "修改"));
                Layout(drawer);
                var title = Assert.IsType<TextBox>(drawer.FindName("TitleInput"));
                Assert.Equal(edit.Title, title.Text);
                title.Text = "材料实验（调整）";
                var date = Assert.IsType<AcademicWheelPicker>(drawer.FindName("DateInput"));
                var start = Assert.IsType<AcademicWheelPicker>(drawer.FindName("TimeInput"));
                var end = Assert.IsType<AcademicWheelPicker>(drawer.FindName("EndTimeInput"));
                Assert.Equal((edit.Date, edit.Time, edit.EndTime), (date.SelectedDate, start.SelectedTime, end.SelectedTime));
                date.SelectedDate = day.AddDays(1);
                start.SelectedTime = new(15, 25);
                end.SelectedTime = new(16, 0);
                Assert.IsType<TextBox>(drawer.FindName("LocationInput")).Text = "丁室";
                Click(Assert.IsType<Button>(drawer.FindName("SaveItemButton")));
                WaitForProposals(1);
                Assert.Equal(decline.Title, Assert.IsType<AcademicDrawer.ProposalRow>(Assert.Single(rows.Items)).Title);
                AssertProposalEvidence(decline);
                Click(Action(Row(decline.Title), "舍弃"));
                WaitForProposals(0);
                Assert.Empty(rows.Items);
                Assert.Equal(true, Assert.IsType<ToggleButton>(drawer.FindName("AllAgendaTab")).IsChecked);

                int ProposalCount() => rows.Items.Cast<object>().Sum(entry => entry switch
                {
                    AcademicDrawer.ProposalGroupRow group => group.Rows.Length,
                    AcademicDrawer.ProposalRow => 1,
                    _ => 0
                });
                ContentPresenter Row(string label) => Assert.Single(Descendants(rows).OfType<ContentPresenter>(), presenter =>
                    presenter.Content is AcademicDrawer.ProposalRow proposal && proposal.Title == label);
                void AssertProposalEvidence(AcademicScheduleProposal proposal)
                {
                    var opener = Action(rows, "依据");
                    var dialog = Assert.IsType<Grid>(drawer.FindName("EvidenceDialog"));
                    Assert.False(dialog.IsVisible);
                    Assert.True(opener.IsVisible);
                    Click(opener);
                    var content = Assert.IsType<AcademicEvidenceBadge>(drawer.FindName("EvidenceCard"));
                    WaitFor(() => dialog.IsVisible && Descendants(content).OfType<TextBlock>().Any(
                        text => text.IsVisible && (LinkText.GetText(text) ?? text.Text) == proposal.Evidence.Quote));
                    openedSource = null;
                    var openOriginal = Assert.Single(Descendants(content).OfType<Button>(),
                        button => button.IsVisible && Equals(button.Content, "打开 QQ 原消息"));
                    Click(openOriginal);
                    WaitFor(() => !dialog.IsVisible);
                    Assert.Equal(proposal.Evidence.Source, openedSource);
                    Drain(drawer.SnapshotRefreshTask);
                    Layout(drawer);
                }

                void WaitForProposals(int count)
                {
                    var frame = new DispatcherFrame();
                    var until = DateTime.UtcNow.AddSeconds(12);
                    var timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(10) };
                    timer.Tick += (_, _) =>
                    {
                        if ((ProposalCount() == count && ((Grid)drawer.FindName("DrawerDialog")).Visibility != Visibility.Visible) ||
                            DateTime.UtcNow >= until) frame.Continue = false;
                    };
                    timer.Start();
                    try { Dispatcher.PushFrame(frame); }
                    finally { timer.Stop(); }
                    Drain(drawer.SnapshotRefreshTask);
                    Layout(drawer);
                    Assert.Equal(count, ProposalCount());
                    Assert.Equal(AcademicItemDisposition.Read, Assert.Single(replay.GetSnapshot().Workflow!.Items).GetDisposition());
                }
            }
            finally { drawer.Detach(); host.RootVisual = null; }
        }

        static Button Action(DependencyObject row, string label) => Assert.Single(Descendants(row).OfType<Button>(),
            button => Equals(button.Content, label));
        static void Click(ButtonBase button) => button.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent, button));
    }
}
