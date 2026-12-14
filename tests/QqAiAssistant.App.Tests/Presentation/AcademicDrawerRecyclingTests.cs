using System.Collections.Specialized;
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
    public void Academic_optional_sections_and_summary_follow_the_recycled_row_and_width() => host.Run(() =>
    {
        var now = DateTimeOffset.UtcNow;
        var source = new AcademicSource("message", "synthetic-0", GroupName, now);
        var plain = new AcademicDrawer.AcademicDrawerRow(new("plain",
            new("课程通知", AcademicItemKind.Notice, "合成原文", Details: new string('课', 70)),
            AcademicItemStatus.Active, [source]), null);
        var review = new AcademicDrawer.AcademicDrawerRow(new("review",
            new("报名事项", AcademicItemKind.Task, "合成原文", Location: "实验室", Date: new DateOnly(2026, 12, 1),
                Details: $"请填写[报名表](https://example.com/?q={new string('x', 450)})。")
                { ReviewReason = "请核对报名日期" },
            AcademicItemStatus.Review, [source]), null);
        var drawer = new AcademicDrawer(new SyntheticSource());
        var card = new ContentPresenter { ContentTemplate = drawer.HistoricalVersionCardTemplate, Content = plain, Width = 1200 };
        card.Resources.MergedDictionaries.Add(drawer.Resources);
        var window = new Window
        {
            Content = card, Width = 1250, Height = 650, Left = -10000, Top = -10000,
            WindowStyle = WindowStyle.None, ShowInTaskbar = false, ShowActivated = false
        };
        try
        {
            window.Show();
            window.UpdateLayout();
            var summary = Assert.Single(Descendants(card).OfType<TextBlock>(), block => block.Name == "CardSummaryText");
            Assert.Empty(Descendants(card).OfType<ItemsControl>());
            Assert.False(plain.CardDetailsCanExpand);
            card.Width = 570;
            window.UpdateLayout();
            Assert.True(plain.CardDetailsCanExpand);

            card.Content = review;
            window.UpdateLayout();
            Assert.Same(review, summary.DataContext);
            Assert.False(review.CardDetailsCanExpand);
            Assert.Single(summary.Inlines.OfType<System.Windows.Documents.Hyperlink>());
            Assert.Contains("地点 · 实验室", VisibleLines());
            Assert.Contains(review.ReviewReason, VisibleLines());
            Assert.Contains(Assert.Single(review.StatusChips).Text, VisibleLines());

            card.Content = plain;
            window.UpdateLayout();
            Assert.Same(plain, summary.DataContext);
            Assert.True(plain.CardDetailsCanExpand);
            Assert.Equal(plain.CardDetails, summary.Text);
            Assert.DoesNotContain(Descendants(card).OfType<ItemsControl>(), element => element.IsVisible);
            card.Width = 1200;
            window.UpdateLayout();
            Assert.False(plain.CardDetailsCanExpand);

            string[] VisibleLines() => Descendants(card).OfType<TextBlock>().Where(block => block.IsVisible)
                .Select(block => LinkText.GetText(block) ?? block.Text).ToArray();
        }
        finally { window.Close(); drawer.Detach(); }
    });

    [Fact]
    public void Academic_open_refreshes_once_and_keeps_hidden_changes_and_reopens_current() => host.Run(() =>
    {
        var now = DateTimeOffset.UtcNow;
        var item = new AcademicItem("notice", new("通知", AcademicItemKind.Notice, "合成内容"),
            AcademicItemStatus.Active, [new("source", "synthetic-0", GroupName, now)]);
        var workflow = new AcademicWorkflowSnapshot(true, now, [], [item], 0, 0, true, true, null, 1);
        var source = new SyntheticSource(workflow, []) { BeforeDisposition = _ => Task.CompletedTask };
        var drawer = new AcademicDrawer(source, readInitialSnapshotInBackground: true);
        var surface = new ContentControl { Content = drawer, Visibility = Visibility.Hidden };
        var workspace = new Border { Child = surface };
        var window = new Window
        {
            Content = workspace, Width = 1000, Height = 650, Left = -10000, Top = -10000,
            WindowStyle = WindowStyle.None, ShowInTaskbar = false, ShowActivated = false
        };
        try
        {
            window.Show();
            Drain(drawer.SnapshotRefreshTask);
            Layout(workspace);
            var list = Assert.IsType<ListBox>(drawer.FindName("ItemList"));
            Assert.False(drawer.IsVisible);
            Assert.Single(list.Items);
            var reads = source.SnapshotReads;

            Drain(source.SetItemDispositionAsync(item.Id, AcademicItemDisposition.Read));
            source.NotifyChanged();
            Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.ContextIdle);
            Assert.Equal(reads, source.SnapshotReads);
            ShowAndCheckRead();
            Assert.True(drawer.IsVisible);
            Assert.Empty(list.Items);

            // Opening during a close animation leaves the host visible throughout.
            Drain(source.SetItemDispositionAsync(item.Id, AcademicItemDisposition.Pending));
            ShowAndCheckRead();
            Assert.Single(list.Items);

            // Preparing behind a hidden workspace still fetches the latest data.
            workspace.Visibility = Visibility.Hidden;
            surface.Visibility = Visibility.Hidden;
            Drain(source.SetItemDispositionAsync(item.Id, AcademicItemDisposition.Read));
            ShowAndCheckRead();
            Assert.False(drawer.IsVisible);
            Assert.Empty(list.Items);
            workspace.Visibility = Visibility.Visible;
            Drain(drawer.SnapshotRefreshTask);
            Assert.True(drawer.IsVisible);
            Assert.Equal(++reads, source.SnapshotReads);

            void ShowAndCheckRead()
            {
                MainWindow.ShowAcademicDrawerContent(surface);
                Layout(workspace);
                Drain(drawer.SnapshotRefreshTask);
                Assert.Equal(++reads, source.SnapshotReads);
            }
        }
        finally { window.Close(); drawer.Detach(); }
    });

    [Fact]
    public void Academic_recycling_keeps_card_controls_but_updates_their_data() => host.Run(() =>
    {
        var now = DateTimeOffset.UtcNow;
        var items = Enumerable.Range(0, 90).Select(index => new AcademicItem($"notice-{index}",
            new($"通知第 {index} 项", AcademicItemKind.Notice, "合成原文",
                Details: index == 0 ? "展开的第一行\n第二行\n第三行\n第四行" : $"合成摘要第 {index} 条"),
            AcademicItemStatus.Active, [new($"source-{index}", "synthetic-0", GroupName, now.AddMinutes(-index))])
        {
            Disposition = index < 70 ? AcademicItemDisposition.Pending : AcademicItemDisposition.Read
        }).ToArray();
        var workflow = new AcademicWorkflowSnapshot(true, now, [], items, 0, 0, true, true, null, 1);
        var drawer = new AcademicDrawer(new SyntheticSource(workflow, []));
        var window = new Window
        {
            Content = drawer, Width = 1000, Height = 650, Left = -10000, Top = -10000,
            WindowStyle = WindowStyle.None, ShowInTaskbar = false, ShowActivated = false
        };
        try
        {
            window.Show();
            var list = Assert.IsType<ListBox>(drawer.FindName("ItemList"));
            Settle();
            var expandedRow = Assert.IsType<AcademicDrawer.AcademicDrawerRow>(list.Items[0]);
            var toggle = Assert.Single(Descendants(list).OfType<ToggleButton>(), button =>
                button.Name == "CardSummaryToggle" && ReferenceEquals(button.DataContext, expandedRow));
            Assert.True(toggle.IsVisible);
            toggle.SetCurrentValue(ToggleButton.IsCheckedProperty, true);
            Assert.True(expandedRow.IsDetailsTextExpanded);
            var observed = new Dictionary<Border, string>();
            var reused = false;
            foreach (var index in new[] { 0, 14, 28, 42, 56, 69, 0 })
            {
                Assert.Equal(70, list.Items.Count);
                list.ScrollIntoView(list.Items[index]);
                Settle();
                Assert.IsType<ListBoxItem>(list.ItemContainerGenerator.ContainerFromIndex(index));
                var realized = Descendants(list).OfType<Border>().Where(border =>
                    border.Name == "ChecklistRowSurface" && border.DataContext is AcademicDrawer.AcademicDrawerRow).ToArray();
                Assert.InRange(realized.Length, 1, list.Items.Count - 1);
                foreach (var surface in realized)
                {
                    var row = Assert.IsType<AcademicDrawer.AcademicDrawerRow>(surface.DataContext);
                    if (observed.TryGetValue(surface, out var previous) && previous != row.Item.Id) reused = true;
                    observed[surface] = row.Item.Id;
                    var children = Descendants(surface).OfType<FrameworkElement>().ToArray();
                    Assert.DoesNotContain(children, element => element is AcademicCardUpdateHistory ||
                        element.Name is "RegistrationDecisionRow" or "InlineClarifications");
                    var summary = Assert.Single(children.OfType<TextBlock>(), element => element.Name == "CardSummaryText");
                    Assert.Equal(row.Item.Value.Details, LinkText.GetText(summary));
                    var fold = Assert.Single(children.OfType<ToggleButton>(), element => element.Name == "CardSummaryToggle");
                    Assert.Equal(ReferenceEquals(row, expandedRow), fold.IsChecked);
                    var evidence = Assert.Single(children.OfType<Button>(), element => element.Name == "CardEvidenceButton");
                    Assert.True(evidence.IsVisible);
                    Assert.Same(row, evidence.DataContext);
                    var button = Assert.Single(children.OfType<Button>(), element => Equals(element.Tag, "Read"));
                    Assert.Same(row, button.DataContext);
                }
            }
            Assert.True(reused, "A recycled container must keep the card tree while binding a different notice.");
            Assert.Contains(expandedRow.RelatedEvidenceBadge!.Excerpts,
                excerpt => excerpt.Source == items[0].Sources[0] && excerpt.Quote == items[0].Value.Evidence);

            var changes = new List<NotifyCollectionChangedAction>();
            ((INotifyCollectionChanged)list.Items).CollectionChanged += (_, args) => changes.Add(args.Action);
            var read = Assert.IsType<ToggleButton>(drawer.FindName("ReadTab"));
            read.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent, read));
            Settle();
            Assert.Equal(20, list.Items.Count);
            Assert.All(list.Items.Cast<AcademicDrawer.AcademicDrawerRow>(),
                row => Assert.Equal(AcademicItemDisposition.Read, row.Folder));
            Assert.DoesNotContain(NotifyCollectionChangedAction.Add, changes);
            Assert.DoesNotContain(NotifyCollectionChangedAction.Remove, changes);
            var first = list.Items[0];
            changes.Clear();
            read.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent, read));
            Settle();
            Assert.Same(first, list.Items[0]);
            Assert.Empty(changes);
        }
        finally { window.Close(); drawer.Detach(); }

        void Settle()
        {
            Layout(drawer);
            Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.ContextIdle);
            Layout(drawer);
        }
    });
}
