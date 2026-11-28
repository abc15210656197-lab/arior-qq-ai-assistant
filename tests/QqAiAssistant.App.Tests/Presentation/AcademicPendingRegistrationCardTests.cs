using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Threading;
using QqAiAssistant.App.Presentation;
using QqAiAssistant.App.Services.AcademicWorkflow;

namespace QqAiAssistant.App.Tests.Presentation;

public sealed partial class GroupMemoryManagementRenderTests
{
    [Fact]
    public void PendingScheduleSuggestionKeepsOriginalRegistrationVisibleAndCountsItOnce() => host.Run(() =>
    {
        var day = new DateOnly(2027, 4, 15);
        var source = new AcademicSource("registration", "workshop", "活动通知", DateTimeOffset.UnixEpoch);
        var original = new AcademicScheduleEvidence(source, "4月15日17:00前报名。");
        var sessionEvidence = new AcademicScheduleEvidence(source, "周六有上午场和下午场。");
        var updated = new AcademicScheduleEvidence(source with
        {
            MessageId = "newer-notice",
            SentAtUtc = source.SentAtUtc.AddDays(1)
        }, "周六另有活动。");
        var suggestion = new AcademicScheduleProposal(false, "工作坊报名", day.AddDays(2), null, null, null,
            updated, "同一事项有不同的日期或时段，请对照来源。");
        var item = new AcademicItem("accepted-registration", new("工作坊报名", AcademicItemKind.Task,
            original.Quote, Date: day, Time: new(17, 0), ScheduleEvidence: original, DateRole: AcademicDateRole.Deadline)
        {
            Registration = new("工作坊")
            {
                Sessions =
                [
                    new(day.AddDays(2), new(11, 0), new(12, 0), "甲教室", null, sessionEvidence) { Title = "上午场" },
                    new(day.AddDays(2), new(14, 0), new(15, 0), "乙教室", null, sessionEvidence) { Title = "下午场" }
                ]
            },
            ScheduleProposals = [suggestion]
        }, AcademicItemStatus.Active, [source, updated.Source])
        {
            Disposition = AcademicItemDisposition.Pending
        };
        var snapshot = new AcademicWorkflowSnapshot(true, source.SentAtUtc, [source.GroupId], [item],
            0, 0, true, true, null, 1);
        (string ItemId, string ProposalId, bool Accept)? resolved = null;
        var fixture = new SyntheticSource(snapshot, [])
        {
            BeforeResolveProposal = (itemId, proposalId, accept) =>
            {
                resolved = (itemId, proposalId, accept);
                return Task.CompletedTask;
            }
        };
        var drawer = new AcademicDrawer(fixture);
        try
        {
            AsInApplication(() =>
            {
                var agenda = Assert.IsType<ToggleButton>(drawer.FindName("AllAgendaTab"));
                agenda.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent, agenda));
                Layout(drawer);
                var list = Assert.IsType<ListBox>(drawer.FindName("ItemList"));
                var count = Assert.IsType<TextBlock>(drawer.FindName("ReviewCount"));
                var parent = Assert.IsType<AcademicDrawer.AcademicDrawerRow>(Assert.Single(list.Items));
                Assert.Equal(item.Id, parent.PersistedItemId);
                Assert.Equal("1 项", count.Text);
                Assert.Equal((day, new TimeOnly(17, 0)), (parent.Item.Value.Date!.Value, parent.Item.Value.Time!.Value));
                var attached = Assert.Single(parent.AttachedProposals);
                Assert.Equal(suggestion.Id, attached.Proposal.Id);
                // Two sessions are listed directly, one line each under its time slot.
                var texts = Descendants(list).OfType<TextBlock>().Where(text => text.Visibility == Visibility.Visible)
                    .Select(text => text.Text).ToArray();
                Assert.Contains("上午场", texts);
                Assert.Contains("下午场", texts);
                Assert.Contains("上午 11:00–12:00 · 1 场", texts);
                Assert.Contains("下午 14:00–15:00 · 1 场", texts);
                var cardButtons = Descendants(list).OfType<Button>().Where(button => button.IsEnabled).ToArray();
                Assert.Contains(cardButtons, button => button.DataContext == parent && Equals(button.Content, "我要报名"));
                Assert.Contains(cardButtons, button => button.DataContext == parent && Equals(button.Content, "不参加"));
                var buttons = cardButtons.Where(button =>
                    button.DataContext is AcademicDrawer.ProposalRow proposal && proposal.Key == attached.Key).ToArray();
                Assert.Contains(buttons, button => Equals(button.Content, "采用"));
                Assert.Contains(buttons, button => Equals(button.Content, "修改"));
                var discard = Assert.Single(buttons, button => Equals(button.Content, "舍弃"));
                discard.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent, discard));
                var limit = DateTime.UtcNow.AddSeconds(5);
                while (list.Items.OfType<AcademicDrawer.AcademicDrawerRow>().Single().HasAttachedProposals && DateTime.UtcNow < limit)
                    Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.ContextIdle);
                Drain(drawer.SnapshotRefreshTask);
                var retained = Assert.IsType<AcademicDrawer.AcademicDrawerRow>(Assert.Single(list.Items));
                Assert.True(resolved.HasValue);
                Assert.Equal((item.Id, suggestion.Id, false), resolved.GetValueOrDefault());
                Assert.Empty(retained.AttachedProposals);
                Assert.Equal(item.Id, retained.PersistedItemId);
                Assert.Equal(2, retained.Item.GetRegistrationSessions().Count);
                Assert.Equal("1 项", count.Text);
            });
        }
        finally { drawer.Detach(); }
    });
}
