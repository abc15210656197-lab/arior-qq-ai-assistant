using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using QqAiAssistant.App.Presentation;
using QqAiAssistant.App.Services.AcademicWorkflow;

namespace QqAiAssistant.App.Tests.Presentation;

public sealed partial class GroupMemoryManagementRenderTests
{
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
        var distractions = Enumerable.Range(1, 14).Select(number => new AcademicItem($"different-{number}",
            new($"另一期陶艺活动 {number}", AcademicItemKind.Notice, "此活动有自己的安排。"), AcademicItemStatus.Active,
            [original with { MessageId = $"different-{number}", SentAtUtc = now.AddMinutes(number) }])
            { Disposition = AcademicItemDisposition.Held }).ToArray();
        var directory = Path.Combine(QqAiAssistant.Core.Storage.FixedRuntimeLayout.ProductionRoot,
            "Temp", "AcademicReplay", Guid.NewGuid().ToString("N"));
        try
        {
            using var replay = AcademicReplayDrawerSource.Open(directory, [item, related, .. distractions], []);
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
                    var historicalRows = list.Items.OfType<AcademicDrawer.AcademicCardVersionRow>().ToArray();
                    Assert.Equal(2, historicalRows.Length);
                    var oldTitles = new List<string>();
                    foreach (var row in historicalRows)
                    {
                        var old = RealizeCard(row);
                        Assert.Equal(AcademicCardTone.HistoryGray, Assert.Single(Descendants(old).OfType<AcademicCardHaloSurface>()).Tone);
                        oldTitles.Add(Assert.Single(VisibleTexts(old), text => text == initial.Title || text == historical.Title));
                        Assert.Single(Descendants(old).OfType<Button>(), action =>
                            action.IsVisible && action.Name == "OpenActivityThreadButton");
                        Assert.DoesNotContain(Descendants(old).OfType<Button>(), action =>
                            action.IsVisible && action.Content is string label && label is "编辑" or "完成" or "删除事项" or "移到已读");
                    }
                    Assert.Equal(new[] { initial.Title, historical.Title }.Order().ToArray(), oldTitles.Order().ToArray());
                    var normalCard = RealizeCard(normalRow);
                    Assert.NotEqual(AcademicCardTone.HistoryGray, normalRow.CardTone);
                    Assert.Equal(normalRow.CardTone, Assert.Single(Descendants(normalCard).OfType<AcademicCardHaloSurface>()).Tone);
                    var history = Find<Expander>(normalCard, "HistoryExpander");
                    var links = Find<Expander>(normalCard, "RelatedCardsExpander");
                    Assert.True(history.IsVisible && links.IsVisible);
                    Assert.False(history.IsExpanded);
                    Assert.False(links.IsExpanded);
                    Toggle(history, expanded: true);
                    normalCard = RealizeCard(normalRow);
                    var listScroll = Assert.Single(Descendants(list).OfType<ScrollViewer>(), viewer => viewer.Name == "PART_ScrollViewer");
                    var startOffset = listScroll.VerticalOffset;
                    Assert.True(startOffset > 0, "The fixture must start at a nonzero scroll position.");
                    Assert.True(heldTab.IsChecked == true);

                    var page = Assert.IsAssignableFrom<FrameworkElement>(drawer.FindName("ActivityThreadPage"));
                    for (var visit = 0; visit < 2; visit++)
                    {
                        var opener = Find<Button>(normalCard, "OpenActivityThreadButton");
                        Assert.True(opener.IsVisible && opener.IsEnabled);
                        Assert.Equal("查看整件事", opener.Content);
                        Click(opener);
                        WaitFor(() => page.IsVisible && !list.IsVisible, "Opening the case did not hide the other cards.");
                        Layout(drawer, 1060, 680);
                        Assert.Contains(VisibleTexts(page), text => text == current.Title);
                        Assert.Contains(VisibleTexts(page), text => text == related.Value.Title);
                        Assert.DoesNotContain(VisibleTexts(drawer), text => text.StartsWith("另一期陶艺活动 ", StringComparison.Ordinal));
                        var latest = Find<ContentControl>(page, "CurrentCard");
                        Assert.Equal(normalRow.CardTone, Assert.Single(Descendants(latest).OfType<AcademicCardHaloSurface>(),
                            surface => surface.IsVisible).Tone);
                        Assert.True(Find<Expander>(latest, "EvidenceExpander").IsExpanded);
                        var oldVersions = Find<ItemsControl>(page, "HistoryEntries");
                        Assert.Equal(2, oldVersions.Items.Count);
                        var oldHalos = Descendants(oldVersions).OfType<AcademicCardHaloSurface>().Where(surface => surface.IsVisible).ToArray();
                        Assert.Equal(2, oldHalos.Length);
                        Assert.All(oldHalos, surface => Assert.Equal(AcademicCardTone.HistoryGray, surface.Tone));
                        var oldEvidence = Descendants(oldVersions).OfType<Expander>()
                            .Where(expander => expander.IsVisible && expander.Name == "EvidenceExpander").ToArray();
                        Assert.Equal(2, oldEvidence.Length);
                        Assert.All(oldEvidence, expander => Assert.True(expander.IsExpanded));
                        Assert.Contains(VisibleTexts(oldVersions), text => text == initial.Title);
                        Assert.Contains(VisibleTexts(oldVersions), text => text == historical.Title);
                        Assert.DoesNotContain(VisibleTexts(oldVersions), text => text == current.Title || text == "西厅");
                        Assert.Contains(VisibleTexts(oldVersions), text => text.Contains("东厅"));
                        if (visit == 0) CaptureWhenRequested(drawer, "academic-whole-case-expanded.png");

                        var back = Find<Button>(page, "BackButton");
                        Click(back);
                        WaitFor(() => list.IsVisible && !page.IsVisible, "Returning did not restore the previous list.");
                        WaitFor(() => Math.Abs(listScroll.VerticalOffset - startOffset) <= .5, "Returning changed the scroll position.");
                        Layout(drawer, 1060, 680);
                        Assert.InRange(Math.Abs(listScroll.VerticalOffset - startOffset), 0, .5);
                        Assert.True(heldTab.IsChecked == true);
                        normalCard = Assert.IsType<ListBoxItem>(list.ItemContainerGenerator.ContainerFromItem(normalRow));
                        Assert.True(Find<Expander>(normalCard, "HistoryExpander").IsExpanded);
                        Assert.False(Find<Expander>(normalCard, "RelatedCardsExpander").IsExpanded);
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
    });
}
