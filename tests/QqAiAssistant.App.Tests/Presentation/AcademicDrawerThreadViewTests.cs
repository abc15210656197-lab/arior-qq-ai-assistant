using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using QqAiAssistant.App.Presentation;
using QqAiAssistant.App.Services.AcademicWorkflow;

namespace QqAiAssistant.App.Tests.Presentation;

public sealed partial class GroupMemoryManagementRenderTests
{
    [Fact]
    public void Academic_whole_case_progress_moves_at_the_beijing_registration_deadline()
    {
        var deadline = new DateOnly(2027, 1, 2);
        var sessionDate = deadline.AddDays(1);
        var publication = new AcademicSource("notice", "workshops", "工作坊群", new(2027, 1, 1, 12, 0, 0, TimeSpan.Zero));
        var candidate = new AcademicCandidate("陶艺工作坊报名", AcademicItemKind.Task,
            "1月2日截止报名，1月3日下午2点开始。", Date: deadline, DateRole: AcademicDateRole.Deadline)
        {
            Registration = new("陶艺工作坊", new(sessionDate, new(14, 0), new(16, 0), null, null,
                new(publication, "1月3日下午2点开始")))
        };
        var item = new AcademicItem("workshop", candidate, AcademicItemStatus.Active, [publication]);
        var beforeMidnight = new DateTimeOffset(2027, 1, 2, 15, 59, 0, TimeSpan.Zero);

        var open = AcademicEventThreadPage.BuildProgress(item, beforeMidnight);
        var closed = AcademicEventThreadPage.BuildProgress(item, beforeMidnight.AddMinutes(1));

        Assert.Equal(["报名通知", "报名截止", "活动开始"], open.Select(step => step.Label));
        Assert.Equal("报名截止", Assert.Single(open, step => step.IsCurrent).Label);
        Assert.Equal("活动开始", Assert.Single(closed, step => step.IsCurrent).Label);
        Assert.True(closed[1].IsPast);
    }

    [Fact]
    public void Academic_whole_case_uses_validated_key_date_until_its_beijing_day_ends()
    {
        var source = new AcademicSource("dates", "workshops", "工作坊群", new(2027, 1, 1, 12, 0, 0, TimeSpan.Zero));
        var result = new AcademicScheduleEvidence(source, "1月3日公布入选结果。");
        var session = new AcademicRegistrationSession(new(2027, 1, 4), new(14, 0), null, null, null,
            new(source, "1月4日下午2点开始。"));
        var candidate = new AcademicCandidate("陶艺工作坊报名", AcademicItemKind.Task,
            "1月2日截止报名，1月3日公布入选结果，1月4日下午2点开始。", Date: new(2027, 1, 2), DateRole: AcademicDateRole.Deadline)
        {
            Registration = new("陶艺工作坊", session),
            LayeredText = new(null, [], [new("入选公布", new(2027, 1, 3), result)])
        };
        var item = new AcademicItem("workshop", candidate, AcademicItemStatus.Active, [source]);
        var beforeMidnight = new DateTimeOffset(2027, 1, 3, 15, 59, 0, TimeSpan.Zero);
        var numbers = new AcademicEvidenceSourceNumbers([source]);

        var waiting = AcademicEventThreadPage.BuildProgress(item, beforeMidnight, numbers);
        var afterResultDay = AcademicEventThreadPage.BuildProgress(item, beforeMidnight.AddMinutes(1), numbers);
        var manual = AcademicEventThreadPage.BuildProgress(item with { IsManual = true }, beforeMidnight, numbers);

        Assert.Equal(["报名通知", "报名截止", "入选公布", "活动开始"], waiting.Select(step => step.Label));
        var publication = Assert.Single(waiting, step => step.IsCurrent);
        Assert.Equal("入选公布", publication.Label);
        Assert.Equal("01-03", publication.DateLabel);
        Assert.Equal("①", publication.EvidenceNumber);
        Assert.Equal(result.Quote, Assert.Single(publication.EvidenceBadge!.Excerpts).Quote);
        Assert.Equal("活动开始", Assert.Single(afterResultDay, step => step.IsCurrent).Label);
        Assert.True(afterResultDay[2].IsPast);
        Assert.Equal(["报名通知", "报名截止", "活动开始"], manual.Select(step => step.Label));
    }

    [Fact]
    public void Academic_whole_case_shows_only_the_selected_case_and_restores_the_drawer_twice() => host.Run(() =>
    {
        var now = DateTimeOffset.UtcNow;
        var original = new AcademicSource("workshop-original", "workshops", "工作坊群", now.AddHours(-1));
        var change = original with { MessageId = "workshop-change", SentAtUtc = now.AddMinutes(-40) };
        var final = original with { MessageId = "workshop-final", SentAtUtc = now.AddMinutes(-15) };
        var initial = new AcademicCandidate("陶艺工作坊报名", AcademicItemKind.Event, "请在北厅集合。",
            Date: DateOnly.FromDateTime(now.UtcDateTime.AddDays(1)), Time: new(14, 0), Location: "北厅", DateRole: AcademicDateRole.Start);
        var historical = initial with { Title = "陶艺工作坊现场安排", Location = "东厅", Evidence = "集合地点改为东厅。" };
        var current = historical with { Title = "陶艺工作坊最终安排", Location = "西厅", Evidence = "集合地点改为西厅。" };
        var item = new AcademicItem("workshop", current, AcademicItemStatus.Active, [original, change, final], PreviousValues:
            [
                new(historical, change, final.SentAtUtc)
                {
                    FollowUp = new(new(change, historical.Evidence), new(final, current.Evidence), "集合地点改为西厅", null)
                },
                new(initial, original, change.SentAtUtc)
                {
                    FollowUp = new(new(original, initial.Evidence), new(change, historical.Evidence), "集合地点改为东厅", null)
                }
            ])
            { Disposition = AcademicItemDisposition.Held };
        var related = new AcademicItem("workshop-result", new("陶艺工作坊录取结果", AcademicItemKind.Notice, "名单已经公布。"),
            AcademicItemStatus.Active, [original with { MessageId = "workshop-result" }])
            { Disposition = AcademicItemDisposition.Read, RelatedDeclinedRegistrationId = item.Id };
        var question = new AcademicClarificationQuestion("workshop-question", "参加", "陶艺工作坊", "陶艺工作坊",
            "你会参加陶艺工作坊吗？", "确认场次", final, "请确认参加场次。", AcademicClarificationStatus.Answered,
            "会参加", now, now) { ActivityItemId = item.Id };
        var distractions = Enumerable.Range(1, 14).Select(number => new AcademicItem($"different-{number}",
            new($"另一期陶艺活动 {number}", AcademicItemKind.Notice, "此活动有自己的安排。"), AcademicItemStatus.Active,
            [original with { MessageId = $"different-{number}", SentAtUtc = now.AddMinutes(number) }])
            { Disposition = AcademicItemDisposition.Held }).ToArray();
        var directory = Path.Combine(QqAiAssistant.Core.Storage.FixedRuntimeLayout.ProductionRoot,
            "Temp", "AcademicReplay", Guid.NewGuid().ToString("N"));
        try
        {
            using var replay = AcademicReplayDrawerSource.Open(directory, [item, related, .. distractions], [question]);
            var scheduled = Assert.Single(AcademicDrawer.PlacedCalendarItems(replay.GetSnapshot()), entry => entry.Id == item.Id);
            Assert.Equal(current.Title, scheduled.Value.Title);
            AsInApplication(() =>
            {
                var drawer = new AcademicDrawer(replay);
                var window = new Window
                {
                    Content = drawer, Width = 1060, Height = 680, Left = -10000, Top = -10000,
                    WindowStyle = WindowStyle.None, ShowInTaskbar = false, ShowActivated = false
                };
                try
                {
                    window.Show();
                    Layout(drawer, 1060, 680);
                    var list = Assert.IsType<ListBox>(drawer.FindName("ItemList"));
                    var heldTab = Assert.IsType<ToggleButton>(drawer.FindName("HeldTab"));
                    heldTab.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent, heldTab));
                    var normalRow = Assert.Single(list.Items.OfType<AcademicDrawer.AcademicDrawerRow>(), row => row.Item.Id == item.Id);
                    WaitFor(() => normalRow.Links.HasRelatedCards, "The saved card relation was not loaded.");
                    Assert.Equal("15 项", Assert.IsType<TextBlock>(drawer.FindName("HeldCount")).Text);
                    var unrelated = Assert.Single(list.Items.OfType<AcademicDrawer.AcademicDrawerRow>(),
                        row => row.Item.Id == distractions[^1].Id);
                    var unrelatedCard = RealizeCard(unrelated);
                    Assert.Equal(unrelated.CardTone, Assert.Single(Descendants(unrelatedCard).OfType<AcademicCardHaloSurface>()).Tone);
                    Assert.DoesNotContain(Descendants(unrelatedCard).OfType<Button>(), action =>
                        action.IsVisible && action.Name == "OpenActivityThreadButton");
                    // Earlier versions live in the card's update history, not as separate cards in the list.
                    Assert.Empty(list.Items.OfType<AcademicDrawer.AcademicCardVersionRow>());
                    var normalCard = RealizeCard(normalRow);
                    Assert.NotEqual(AcademicCardTone.HistoryGray, normalRow.CardTone);
                    Assert.Equal(normalRow.CardTone, Assert.Single(Descendants(normalCard).OfType<AcademicCardHaloSurface>()).Tone);
                    var history = Assert.IsType<Expander>(CardHistory(normalCard).FindName("HistoryExpander"));
                    Assert.True(history.IsVisible);
                    Assert.False(history.IsExpanded);
                    Toggle(history, expanded: true);
                    var listScroll = Assert.Single(Descendants(list).OfType<ScrollViewer>(), viewer => viewer.Name == "PART_ScrollViewer");
                    Assert.True(heldTab.IsChecked == true);

                    var page = Assert.IsAssignableFrom<FrameworkElement>(drawer.FindName("ActivityThreadPage"));
                    for (var visit = 0; visit < 2; visit++)
                    {
                        var opener = RealizeOpener();
                        var startOffset = listScroll.VerticalOffset;
                        Assert.True(startOffset > 0, "The fixture must start at a nonzero scroll position.");
                        Assert.True(opener.IsVisible && opener.IsEnabled);
                        Assert.Equal("查看整件事", opener.Content);
                        var openerY = opener.TranslatePoint(new Point(), listScroll).Y;
                        Assert.InRange(openerY, 0, listScroll.ViewportHeight - opener.ActualHeight + 1);
                        Click(opener);
                        WaitFor(() => page.IsVisible && !list.IsVisible, "Opening the case did not hide the other cards.");
                        Layout(drawer, 1060, 680);
                        Assert.Contains(VisibleTexts(page), text => text == current.Title);
                        Assert.Contains(VisibleTexts(page), text => text == related.Value.Title);
                        Assert.Contains(VisibleTexts(page), text => text == question.Question);
                        Assert.DoesNotContain(VisibleTexts(drawer), text => text.StartsWith("另一期陶艺活动 ", StringComparison.Ordinal));
                        var progress = Find<ItemsControl>(page, "ProgressSteps");
                        Assert.Equal(["通知发布", "活动开始"], progress.Items.Cast<AcademicEventThreadPage.ProgressStep>().Select(step => step.Label));
                        Assert.Equal("活动开始", Assert.Single(progress.Items.Cast<AcademicEventThreadPage.ProgressStep>(), step => step.IsCurrent).Label);
                        Assert.Contains("现在", VisibleTexts(progress));
                        var latest = Find<ContentControl>(page, "CurrentCard");
                        Assert.Equal(normalRow.CardTone, Assert.Single(Descendants(latest).OfType<AcademicCardHaloSurface>(),
                            surface => surface.IsVisible && surface.DataContext is AcademicDrawer.AcademicDrawerRow { IsActivityThreadSnapshot: false }).Tone);
                        Assert.DoesNotContain(Descendants(latest).OfType<Expander>(), expander => expander.Name == "EvidenceExpander");
                        var timeline = CardHistory(latest);
                        var threadHistory = Assert.IsType<Expander>(timeline.FindName("HistoryExpander"));
                        Assert.True(threadHistory.IsVisible && threadHistory.IsExpanded);
                        var versions = Assert.IsType<ItemsControl>(timeline.FindName("HistoryItems"));
                        Assert.Equal(3, versions.Items.Count);
                        Assert.Single(versions.Items.Cast<AcademicTimelineEntry>(), entry => entry.IsCurrent);
                        WaitFor(() => Descendants(versions).OfType<AcademicCardHaloSurface>().Count(surface => surface.IsVisible) == 2,
                            "The two previous versions were not rendered inside the timeline.");
                        var previousCards = Descendants(page).OfType<AcademicCardHaloSurface>().Where(surface => surface.IsVisible &&
                            surface.DataContext is AcademicDrawer.AcademicDrawerRow { IsActivityThreadSnapshot: true }).ToArray();
                        Assert.Equal(2, previousCards.Length);
                        Assert.All(previousCards, surface =>
                        {
                            Assert.Equal(normalRow.CardTone, surface.Tone);
                            Assert.Contains(surface, Descendants(versions));
                        });
                        Assert.Contains(VisibleTexts(versions), text => text == initial.Title);
                        Assert.Contains(VisibleTexts(versions), text => text == historical.Title);
                        Assert.DoesNotContain(VisibleTexts(versions), text => text == current.Title);
                        if (visit == 0) CaptureWhenRequested(drawer, "academic-whole-case-expanded.png");

                        var back = Find<Button>(page, "BackButton");
                        Click(back);
                        WaitFor(() => list.IsVisible && !page.IsVisible, "Returning did not restore the previous list.");
                        try
                        {
                            WaitFor(() => CaseContainer() is { } visibleCard &&
                                Math.Abs(Opener(visibleCard).TranslatePoint(new Point(), listScroll).Y - openerY) <= 1);
                        }
                        catch (Xunit.Sdk.TrueException)
                        {
                            var actualY = CaseContainer() is { } restoredCard
                                ? Opener(restoredCard).TranslatePoint(new Point(), listScroll).Y.ToString("F1") : "unrealized";
                            Assert.Fail($"Visit {visit + 1} expected opener Y={openerY:F1}, offset={startOffset:F1}. " +
                                $"After return opener Y={actualY}, offset={listScroll.VerticalOffset:F1}, viewport={listScroll.ViewportHeight:F1}.");
                        }
                        Layout(drawer, 1060, 680);
                        Assert.True(heldTab.IsChecked == true);
                        normalCard = Assert.IsType<ListBoxItem>(CaseContainer());
                        Assert.InRange(Math.Abs(Opener(normalCard).TranslatePoint(new Point(), listScroll).Y - openerY), 0, 1);
                        Assert.True(Assert.IsType<Expander>(CardHistory(normalCard).FindName("HistoryExpander")).IsExpanded);
                    }

                    AcademicDrawer.AcademicDrawerRow CaseRow() => Assert.Single(list.Items.OfType<AcademicDrawer.AcademicDrawerRow>(),
                        row => row.PersistedItemId == item.Id);

                    ListBoxItem? CaseContainer() => list.ItemContainerGenerator.ContainerFromItem(CaseRow()) as ListBoxItem;

                    static Button Opener(ListBoxItem card) => Assert.Single(Descendants(card).OfType<Button>(), button =>
                        button.Name == "OpenActivityThreadButton" && ReferenceEquals(button.DataContext, card.DataContext));

                    Button RealizeOpener()
                    {
                        Button? opener = null;
                        WaitFor(() =>
                        {
                            if (CaseContainer() is not { } card)
                            {
                                list.ScrollIntoView(CaseRow());
                                return false;
                            }
                            var button = Opener(card);
                            var y = button.TranslatePoint(new Point(), listScroll).Y;
                            if (y < 0 || y + button.ActualHeight > listScroll.ViewportHeight + 1)
                            {
                                // An expanded card can be taller than the viewport. Bring the action
                                // rather than the bottom of its update history onto the screen.
                                button.BringIntoView();
                                return false;
                            }
                            opener = button;
                            return true;
                        }, "The card's whole-event action did not enter the viewport.");
                        return opener!;
                    }

                    ListBoxItem RealizeCard(object row)
                    {
                        ListBoxItem? container = null;
                        WaitFor(() =>
                        {
                            var currentEntry = row switch
                            {
                                AcademicDrawer.AcademicDrawerRow item => list.Items.OfType<AcademicDrawer.AcademicDrawerRow>()
                                    .FirstOrDefault(entry => entry.PersistedItemId == item.PersistedItemId),
                                AcademicDrawer.AcademicCardVersionRow version => list.Items.OfType<AcademicDrawer.AcademicCardVersionRow>()
                                    .FirstOrDefault(entry => entry.Key == version.Key),
                                _ => row
                            };
                            if (currentEntry is null || !list.IsVisible) return false;
                            list.ScrollIntoView(currentEntry);
                            Layout(drawer, 1060, 680);
                            container = list.ItemContainerGenerator.ContainerFromItem(currentEntry) as ListBoxItem;
                            return container is not null;
                        }, $"The list did not realize its card ({row.GetType().Name}).");
                        return container!;
                    }
                }
                finally { drawer.Detach(); window.Close(); }
            });
        }
        finally { if (Directory.Exists(directory)) Directory.Delete(directory, true); }

        static IEnumerable<string> VisibleTexts(DependencyObject scope) =>
            Descendants(scope).OfType<TextBlock>().Where(text => text.IsVisible).Select(text => text.Text);

        static AcademicCardUpdateHistory CardHistory(DependencyObject scope) =>
            Assert.Single(Descendants(scope).OfType<AcademicCardUpdateHistory>(), timeline => timeline.IsVisible);
    });
}
