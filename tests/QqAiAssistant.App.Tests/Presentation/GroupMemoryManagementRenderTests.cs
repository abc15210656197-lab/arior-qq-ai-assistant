using System.Collections.Immutable;
using System.Diagnostics;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Documents;
using System.Windows.Interop;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;
using System.Windows.Shell;
using System.Windows.Threading;
using System.Xml.Linq;
using QqAiAssistant.App.Presentation;
using QqAiAssistant.App.Services.AcademicWorkflow;
using QqAiAssistant.App.ViewModels;
using QqAiAssistant.Search.Catalog;
using QqAiAssistant.Search.Query;

namespace QqAiAssistant.App.Tests.Presentation;

[CollectionDefinition("Memory rendering resources", DisableParallelization = true)]
public sealed class MemoryRenderingResourcesCollection { }

[Collection("Memory rendering resources")]
public sealed partial class GroupMemoryManagementRenderTests(GroupMemoryManagementRenderTests.WpfHost host) : IClassFixture<GroupMemoryManagementRenderTests.WpfHost>
{
    private const string GroupName = "A 合成课程群";
    private static readonly string Summary = "## 群聊用途\n\n" + string.Join("\n\n", Enumerable.Range(1, 10).Select(index =>
        $"合成事项 {index}：本群发布**课程安排**与学习交流。近期正在准备课程展示，已选课同学按任课教师通知准备材料，公开交流活动由本人选择参加。这里全部是测试资料。"));

    [Fact]
    public void Monitor_group_background_round_trips_through_exact_live_group_memory_and_demo() =>
        host.Run(AssertMonitorGroupBackgroundRoundTrips);

    [Fact]
    public void Monitor_window_renders_details_and_supports_live_controls() =>
        host.Run(ModelMonitorTests.AssertModelMonitorWindowRendersAndControls);

    [Fact]
    public void Monitor_queue_sidebar_renders_four_states_cleanly() =>
        host.Run(ModelMonitorTests.AssertQueueStatesRenderAndCapture);

    [Theory]
    [InlineData(420)]
    [InlineData(950)]
    public void ModelUsage_range_changes_keep_the_cards_and_filter_positions(double width) => host.Run(() =>
    {
        using var viewModel = new MainWindowViewModel(new LocalMessageQueryService(new InMemoryMessageCatalog()), [],
            new(DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch.AddDays(7), TimeZoneInfo.Utc));
        var window = new MainWindow();
        try
        {
            var page = Assert.IsType<ModelUsageView>(window.FindName("ModelUsagePage"));
            var dashboard = Assert.IsType<StackPanel>(page.Content);
            page.Content = null;
            dashboard.DataContext = viewModel;
            Layout(dashboard, width, 1100);

            var pills = Descendants(dashboard).OfType<RadioButton>()
                .Where(button => button.GroupName == "ModelUsageRange").ToArray();
            Assert.Equal(5, pills.Length);
            var refresh = Assert.Single(Descendants(dashboard).OfType<Button>(), button => Equals(button.Content, "刷新"));
            var cards = Assert.Single(Descendants(dashboard).OfType<UniformGrid>());
            var trend = Assert.Single(Descendants(dashboard).OfType<ModelUsageTrendChart>());
            var status = Assert.Single(Descendants(dashboard).OfType<TextBlock>(),
                block => AutomationProperties.GetLiveSetting(block) == AutomationLiveSetting.Polite);
            var coverage = Assert.Single(Descendants(dashboard).OfType<TextBlock>(),
                block => block.GetBindingExpression(TextBlock.TextProperty)?.ParentBinding.Path.Path == nameof(viewModel.ModelUsageCoverageCaption));

            var cardsTop = cards.TranslatePoint(new Point(), dashboard).Y;
            var trendTop = trend.TranslatePoint(new Point(), dashboard).Y;
            var refreshPosition = refresh.TranslatePoint(new Point(), dashboard);
            var pillWidths = pills.Select(button => button.ActualWidth).ToArray();

            foreach (var pill in pills)
            {
                pill.SetCurrentValue(ToggleButton.IsCheckedProperty, true);
                Assert.True(pill.IsChecked);
                foreach (var message in new[] { "正在读取本机用量账本…", "", "读取模型用量账本失败，请稍后重试。" })
                {
                    status.SetCurrentValue(TextBlock.TextProperty, message);
                    coverage.SetCurrentValue(TextBlock.TextProperty, message.Length == 0
                        ? "持久账本 · 11-23 18:11 至 11-28 17:34 · 共 358 次调用（独立留存，不受 7 天诊断日志滚动限制）"
                        : "近 5 小时暂无模型调用记录（独立 SQLite 持久账本，不随诊断日志滚动清除）。");
                    Layout(dashboard, width, 1100);
                    Assert.Equal(cardsTop, cards.TranslatePoint(new Point(), dashboard).Y);
                    Assert.Equal(trendTop, trend.TranslatePoint(new Point(), dashboard).Y);
                    Assert.Equal(refreshPosition, refresh.TranslatePoint(new Point(), dashboard));
                    Assert.Equal(pillWidths, pills.Select(button => button.ActualWidth));
                }
            }
        }
        finally { window.Close(); }
    });

    private static void AssertMemoryEditPreviewBlursOnlyDuringGeneration()
    {
        MemoryAiEditWindow? dialog = null;
        try
        {
            var response = new TaskCompletionSource<QqAiAssistant.App.Services.LocalAi.MemoryEditProposal>();
            dialog = new MemoryAiEditWindow("合成群聊背景", "原来的记忆。", (_, _, _) => response.Task, _ => { });
            Assert.Equal(WindowStyle.None, dialog.WindowStyle);
            Assert.Equal(ResizeMode.CanResize, dialog.ResizeMode);
            Assert.Equal(new Thickness(0), WindowChrome.GetWindowChrome(dialog)!.GlassFrameThickness);
            var preview = Assert.IsType<TextBox>(dialog.FindName("Preview"));
            var instruction = Assert.IsType<TextBox>(dialog.FindName("Instruction"));
            var loading = Assert.IsType<Grid>(dialog.FindName("PreviewLoading"));
            var generate = Assert.IsType<Button>(dialog.FindName("Generate"));
            var stop = Assert.IsType<Button>(dialog.FindName("Stop"));
            var previewSurface = Assert.IsType<Border>(dialog.FindName("PreviewSurface"));
            Assert.Equal(Visibility.Collapsed, loading.Visibility);
            Assert.Null(preview.Effect);
            Assert.Null(previewSurface.CacheMode);
            instruction.Text = "精简合成记忆";
            generate.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
            Assert.Equal(KernelType.Gaussian, Assert.IsType<BlurEffect>(preview.Effect).KernelType);
            // The blurred preview is cached so the loading motion above it does not re-blur it every frame.
            Assert.IsType<BitmapCache>(previewSurface.CacheMode);
            Assert.Equal(Visibility.Visible, loading.Visibility);
            var indicator = Assert.IsType<StackPanel>(Assert.Single(loading.Children.Cast<UIElement>()));
            Assert.Equal("AI 正在修改", Assert.IsType<TextBlock>(indicator.Children[0]).Text);
            Assert.IsType<BrandLoadingView>(indicator.Children[1]);
            Assert.True(preview.IsEnabled);
            Assert.True(preview.IsReadOnly);
            Assert.False(preview.IsHitTestVisible);
            Assert.True(instruction.IsEnabled);
            Assert.Equal(Visibility.Visible, stop.Visibility);
            stop.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
            response.SetResult(new("停止后不应出现。", "合成"));
            dialog.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
            Assert.Equal("原来的记忆。", preview.Text);
            Assert.Null(preview.Effect);
            Assert.Null(previewSurface.CacheMode);
            Assert.False(preview.IsReadOnly);
            Assert.Equal(Visibility.Collapsed, loading.Visibility);
        }
        finally
        {
            dialog?.Close();
        }
    }

    [Fact]
    public void Compiled_memory_view_keeps_readable_body_under_white_tab_foreground_and_scrolls_within_its_viewport() => host.Run(() =>
    {
        GroupMemoryManagementView? view = null;
        try
        {
            AssertHorizontalScrollBarIsSlimInHeldTray();
            AssertHeldTrayItemClicksIntoZoomingWeekDetailsAndSurvivesRefresh();
            AssertProposalResolutionRemovesRowImmediatelyWithoutDoubleSnapshotRead();
            AssertRestoringReadItemsLeavesTheFolderInteractive();
            AssertPendingDispositionLeavesOtherRowsInteractive();
            AssertActionsInPendingFolder();
            AssertMemoryEditPreviewBlursOnlyDuringGeneration();
            AssertReadingRulesEditorSavesCategoryAndGroup();
            AcademicReadingRulesDragTests.AssertTrashAndContextMenuReplaceTheMovePicker();
            AcademicReadingRulesOptionsTests.AssertReadingOptionsAreDraftsAndHiddenWhenSkipped();
            AssertLearningReviewDialogFitsAndTracksPendingRules();
            AssertClarificationFiltersStayAnchoredAcrossDifferentListHeights();
            AssertParticipationInChecklist(AcademicItemDisposition.Pending);
            AssertParticipationInChecklist(AcademicItemDisposition.Held);
            AssertDirectParticipationInChecklist();
            AssertKnowledgeCardsListAndActions();
            AssertMigratedGroupShowsCardsInsteadOfTheOldText();
            view = new GroupMemoryManagementView();
            var source = new SyntheticSource();
            view.Configure(source);
            Drain(view.RefreshTask);
            view.SelectGroup("synthetic-0");
            var frame = new ContentControl
            {
                Content = view, Background = Brushes.White, Foreground = Brushes.White,
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
                VerticalContentAlignment = VerticalAlignment.Stretch
            };
            Layout(frame);
            Assert.IsType<ComboBox>(view.FindName("ParallelismPicker"));
            Assert.Empty(Descendants(view).OfType<ListBox>());
            var overview = Assert.IsType<Expander>(view.FindName("RunOverview"));
            Assert.False(overview.IsExpanded);
            var overviewCard = Assert.IsType<Border>(view.FindName("OverviewCard"));
            Assert.InRange(overviewCard.ActualHeight, 25, 65);
            var details = Assert.IsType<ScrollViewer>(view.FindName("GroupDetailsScroll"));
            Assert.True(details.ActualHeight >= 500);
            var markers = Assert.IsType<ItemsControl>(view.FindName("RunMarkers"));
            Assert.Equal(3, markers.Items.Count);
            var markerBorders = Descendants(markers).OfType<Border>().Where(border => border.Width == 11).ToArray();
            Assert.Equal(3, markerBorders.Length);
            Assert.Equal(2, markerBorders.Select(border => Assert.IsType<SolidColorBrush>(border.Background).Color).Distinct().Count());
            Assert.Contains("3 个整理中", Assert.IsType<TextBlock>(view.FindName("RunHeadline")).Text);
            Assert.Empty(Descendants(overview).OfType<ProgressBar>());
            CaptureWhenRequested(frame, "memory-management-collapsed.png");
            overview.IsExpanded = true;
            Layout(frame);
            Assert.InRange(overviewCard.ActualHeight, 65, 290);
            Assert.True(details.ActualHeight >= 300);
            var text = Descendants(frame).OfType<TextBlock>().ToArray();
            var heading = Assert.Single(text, block => block.Text == GroupName && block.FontSize >= 18);
            var body = Assert.IsType<TextBox>(view.FindName("BackgroundEditor"));
            var reading = Assert.IsType<MemoryTextPreview>(view.FindName("BackgroundPreview"));
            var readingBody = Assert.IsType<RichTextBox>(reading.Content);
            var rendered = new TextRange(readingBody.Document.ContentStart, readingBody.Document.ContentEnd).Text;
            Assert.Equal(Summary, body.Text);
            Assert.False(body.IsReadOnly);
            Assert.Equal(Visibility.Collapsed, Assert.IsType<StackPanel>(body.Parent).Visibility);
            Assert.Contains("群聊用途", rendered);
            Assert.Contains("课程安排", rendered);
            Assert.DoesNotContain("##", rendered);
            Assert.DoesNotContain("**", rendered);
            var section = Assert.Single(text, block => block.Text == "群聊背景");
            var timing = Assert.IsType<TextBlock>(view.FindName("RunTiming"));
            Assert.StartsWith("用时", timing.Text);
            var activeRows = Assert.IsType<ItemsControl>(view.FindName("ActiveRunRows"));
            Assert.Equal(3, activeRows.Items.Count);
            var activeText = Descendants(activeRows).OfType<TextBlock>().ToArray();
            Assert.Contains(activeText, label => label.Text == "合成群甲" && label.FontWeight == FontWeights.SemiBold);
            Assert.Contains(activeText, label => label.Text.Contains("正在阅读本批 40 条消息"));
            Assert.Contains(activeText, label => label.Text.Contains("正在整合 1 个片段"));
            Assert.Equal("输入 120 token\n输出 32 token", Assert.IsType<TextBlock>(view.FindName("RunUsage")).Text);
            var resultPanel = Assert.IsType<Expander>(view.FindName("RunResults"));
            Assert.Equal(Visibility.Visible, resultPanel.Visibility);
            var resultCounts = Assert.IsType<ItemsControl>(view.FindName("ResultCounts"));
            Assert.Equal(["成功 1", "失败 1", "整理中 3", "排队中 34"],
                Descendants(resultCounts).OfType<TextBlock>().Select(block => block.Text));
            var results = Assert.IsType<ItemsControl>(view.FindName("ResultRows")).ItemsSource!.Cast<GroupMemoryOutcomeRow>().ToArray();
            Assert.Contains(results, row => row.Label == "失败" && row.Detail == "模型请求超时");
            Assert.Contains(results, row => row.GroupId == "synthetic-2" && row.Label == "排队中");
            foreach (var block in new Control[] { reading, body })
            {
                var brush = Assert.IsType<SolidColorBrush>(block.Foreground);
                Assert.True(brush.Opacity > .95 && brush.Color.A == 255);
                Assert.True(ContrastAgainstWhite(brush.Color) >= 4.5,
                    $"Memory content inherited unreadable foreground {brush.Color}.");
            }
            foreach (var block in new FrameworkElement[] { heading, reading, section })
            {
                Assert.True(block.ActualWidth > 0 && block.ActualHeight > 0);
                var bounds = block.TransformToAncestor(frame).TransformBounds(new Rect(block.RenderSize));
                Assert.InRange(bounds.Left, 0, frame.ActualWidth);
                Assert.InRange(bounds.Right, bounds.Left + 1, frame.ActualWidth + .5);
            }
            Assert.Equal(Colors.White, Assert.IsType<SolidColorBrush>(frame.Foreground).Color);
            Assert.InRange(view.ActualWidth, 999.5, 1000.5);
            Assert.InRange(view.ActualHeight, 649.5, 650.5);
            Assert.InRange(heading.TranslatePoint(new(), frame).Y, 0, 340);
            CaptureWhenRequested(frame, "memory-management-expanded.png");
            var toggle = Assert.IsType<Button>(view.FindName("ToggleBackgroundEditor"));
            toggle.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent, toggle));
            Layout(frame);
            Assert.Equal(Visibility.Collapsed, reading.Visibility);
            Assert.True(body.ActualHeight >= 200);
            toggle.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent, toggle));
            Layout(frame);
            Assert.Equal(Visibility.Visible, reading.Visibility);

            Assert.False(details.Focusable);
            Assert.Null(details.FocusVisualStyle);
            Assert.DoesNotContain(timing, Descendants(details));
            var overviewTop = overviewCard.TranslatePoint(new(), frame).Y;
            Assert.Equal(ScrollBarVisibility.Disabled, details.HorizontalScrollBarVisibility);
            Assert.NotEqual(Visibility.Visible, details.ComputedHorizontalScrollBarVisibility);
            Assert.True(details.ExtentHeight > details.ViewportHeight);
            var detailBounds = details.TransformToAncestor(frame).TransformBounds(new Rect(details.RenderSize));
            Assert.InRange(detailBounds.Bottom, 400, frame.ActualHeight + .5);
            var note = Assert.IsType<Expander>(view.FindName("NoteDisclosure"));
            note.IsExpanded = true;
            Layout(frame);
            var editor = Assert.Single(Descendants(details).OfType<TextBox>(), box =>
                System.Windows.Automation.AutomationProperties.GetName(box) == "逐群记忆补充与校准");
            editor.BringIntoView();
            Layout(frame);
            var editorBounds = editor.TransformToAncestor(details).TransformBounds(new Rect(editor.RenderSize));
            Assert.InRange(editorBounds.Top, 0, details.ActualHeight);
            Assert.InRange(editorBounds.Bottom, editorBounds.Top + 1, details.ActualHeight + .5);
            Assert.Equal(overviewTop, overviewCard.TranslatePoint(new(), frame).Y);
            details.ScrollToBottom();
            Layout(frame);
            var option = Assert.Single(Descendants(details).OfType<Button>(), button => Equals(button.Content, "未报名"));
            AsInApplication(() =>
            {
                option.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent, option));
                Drain(view.RefreshTask);
            });
            Assert.Equal("未报名", source.SavedAnswer);
            Assert.False(Assert.IsType<Button>(view.FindName("ContinueAllButton")).IsEnabled);
            Layout(frame);
            var backgroundCard = Assert.IsType<Border>(view.FindName("GroupBackgroundCard"));
            Assert.Contains(body, Descendants(backgroundCard));
            Assert.DoesNotContain(Descendants(backgroundCard).OfType<TextBlock>(), block => block.Text == "你补充的记忆");
            Assert.DoesNotContain("你报名了吗？", body.Text);
            Assert.Equal("未报名", source.SavedAnswer);
            Assert.StartsWith(Summary, body.Text);
            Assert.DoesNotContain("未报名", body.Text);
            Assert.Null(source.SavedSummary);

            // Applying a proposal fills only the draft and rejects overwriting later edits.
            Action<string>? applyProposal = null;
            view.AiEditRequested += (_, current, apply) => { Assert.Equal(body.Text, current); applyProposal = apply; };
            var backgroundAi = Assert.Single(Descendants(details).OfType<Button>(), button =>
                Equals(button.Content, "AI 帮改") && button.DataContext is GroupMemoryBackgroundEditor);
            backgroundAi.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent, backgroundAi));
            Assert.NotNull(applyProposal);
            applyProposal!("AI 提议的草稿");
            Layout(frame);
            Assert.Equal(Visibility.Collapsed, reading.Visibility);
            Assert.Equal("AI 提议的草稿", body.Text);
            Assert.Null(source.SavedSummary);
            body.Text = "后来填写的新草稿";
            applyProposal!("迟到的修改");
            Assert.Equal("后来填写的新草稿", body.Text);
            ((GroupMemoryBackgroundEditor)backgroundAi.DataContext).Reload();
            toggle.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent, toggle));

            view.SelectGroup("synthetic-1");
            Layout(frame);
            Assert.Contains(Descendants(details).OfType<TextBlock>(), block => block.Text == "B01 合成活动与学习交流群" && block.FontSize >= 18);
            view.SelectGroup("synthetic-0");
            overview.IsExpanded = false;
            details.ScrollToTop();
            Layout(frame);
            CaptureWhenRequested(frame);
            source.ActiveGroupCount = 1;
            view.Configure(source);
            Drain(view.RefreshTask);
            Layout(frame);
            Assert.Single(markers.Items);
            source.ActiveGroupCount = 0;
            view.Configure(source);
            Drain(view.RefreshTask);
            Layout(frame);
            Assert.Empty(markers.Items);
            Assert.DoesNotContain("整理中", Assert.IsType<TextBlock>(view.FindName("RunHeadline")).Text);
            AssertTimetableVisibilityDoesNotDimSidebarOrReloadWorkflow();
            AssertOpeningWeekDetailsKeepsCalendarInPlaceAndExposesReadAndReturn();
            AssertNewAcademicItemEditorUsesCenteredCardAndClearsBlurOnDismissal();
            AssertAcademicWheelEditorRoundTrip();
            AssertProfileSelectedWhileHiddenSurvivesFirstShow();
            // These need the view and drawer resources, which only this test's Application provides.
            AcademicSnapshotOffUiThreadTests.AssertMemoryViewReadsOffTheUiThreadAndOnlyWhileShown();
            AcademicSnapshotOffUiThreadTests.AssertDrawerRefreshReadsOffTheUiThread();
            AcademicSnapshotOffUiThreadTests.AssertLedgerSkipsOffPageRebuildsVirtualizesListAndReconcilesInPlace();
            LedgerOptimizationTests.AssertLedgerHeadingAndHeroMessages();
            InboxQqStyleTests.AssertMonitorInboxRoundTrip();
            AssertReadItemSupplementsRenderTogetherInPending();
        }
        finally
        {
            view?.Detach();
        }
    });

    private static void AssertReadingRulesEditorSavesCategoryAndGroup()
    {
        var view = new AcademicReadingRulesView { Background = Brushes.White, Foreground = Brushes.Black };
        var embeddedSettings = new TextBlock { Text = "合成整理设置" };
        view.AutomationSettings = embeddedSettings;
        var modeEvents = new List<AcademicReadingMode?>();
        view.EditingModeChanged += () => modeEvents.Add(view.EditingMode);
        var now = DateTimeOffset.UtcNow;
        using var viewModel = new MainWindowViewModel(new LocalMessageQueryService(new InMemoryMessageCatalog()),
            [new("synthetic-group", "合成兴趣社团"), new("hidden-group", "合成隐藏群")],
            new(now.AddDays(-2), now, now.AddDays(-1), now, TimeZoneInfo.Utc, allowSampleFallback: false));
        viewModel.Groups.Single(group => group.GroupId == "hidden-group").IsBulkSelectionIgnored = true;
        var snapshot = new AcademicDrawerSnapshot(null, [], string.Empty, true)
        {
            ReadingRules = AcademicReadingRule.Defaults(), ReadingRulesContext = "synthetic-rule-context",
            ReadingScopesByRule = new Dictionary<string, AcademicReadingRuleScope>
            {
                ["other"] = new(["synthetic-group"], new HashSet<string>())
            }
        };
        IReadOnlyList<AcademicReadingRule>? saved = null;
        view.SaveRequested = (rules, context) =>
        {
            Assert.Equal("synthetic-rule-context", context);
            saved = rules;
            return Task.CompletedTask;
        };
        (string ruleId, IReadOnlyList<string> groupIds)? authorized = null;
        view.AuthorizeRequested = (id, groups, context) =>
        {
            Assert.Equal("synthetic-rule-context", context);
            authorized = (id, groups);
            return Task.CompletedTask;
        };
        view.ApplySnapshot(snapshot, viewModel);
        Layout(view, 600, 620);
        var cards = Assert.IsType<Grid>(view.FindName("RuleCardsRegion"));
        var create = Assert.Single(Descendants(cards).OfType<Button>(), button => button.Name == "AddRuleButton");
        var save = Assert.IsType<Button>(view.FindName("SaveRulesButton"));
        var editor = Assert.IsType<Border>(view.FindName("RuleEditor"));
        var board = Assert.IsType<StackPanel>(view.FindName("RuleBoard"));
        Assert.Equal("新建规则组", AutomationProperties.GetName(create));
        var dropTargets = Descendants(cards).OfType<Border>().Where(border => border.Name == "RuleDropTarget").ToArray();
        Assert.Equal(2, dropTargets.Length);
        Assert.All(dropTargets, target => Assert.True(target.AllowDrop));
        Assert.Equal(dropTargets[0].ActualWidth, create.ActualWidth, 1);
        Assert.Equal(dropTargets[0].ActualHeight, create.ActualHeight, 1);
        Assert.Equal(dropTargets[0].TranslatePoint(default, cards).Y, create.TranslatePoint(default, cards).Y, 1);
        Assert.True(create.TranslatePoint(default, cards).X > dropTargets[1].TranslatePoint(default, cards).X);
        Assert.Equal(dropTargets[0].TranslatePoint(default, cards).Y, dropTargets[1].TranslatePoint(default, cards).Y, 1);
        Assert.InRange(dropTargets[0].ActualWidth, 185, 205);
        Layout(view, 410, 620);
        Assert.True(create.TranslatePoint(default, cards).Y > dropTargets[0].TranslatePoint(default, cards).Y);
        Assert.All(dropTargets.Cast<FrameworkElement>().Append(create), card =>
        {
            var bounds = card.TransformToAncestor(cards).TransformBounds(new Rect(card.RenderSize));
            Assert.InRange(bounds.Left, 0, cards.ActualWidth);
            Assert.InRange(bounds.Right, bounds.Left + 1, cards.ActualWidth + 0.5);
        });
        Layout(view, 600, 620);
        var other = Rule("其他群聊");
        Assert.False(other.IsExpanded);
        other.IsExpanded = true;
        Layout(view, 600, 620);
        Assert.Contains(Descendants(other).OfType<TextBlock>(), text => text.Text == "合成兴趣社团");
        Assert.Contains(Descendants(other).OfType<TextBlock>(), text => text.Text == "待授权");
        Assert.DoesNotContain(Descendants(board).OfType<TextBlock>(), text => text.Text == "合成隐藏群");
        var authorize = Assert.Single(Descendants(other).OfType<Button>(), button => button.Name == "AuthorizeRuleButton");
        authorize.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent, authorize));
        Assert.Equal("other", authorized?.ruleId);
        Assert.Equal("synthetic-group", Assert.Single(authorized!.Value.groupIds));
        create.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent, create));
        Layout(view, 600, 620);
        Assert.Equal(Visibility.Collapsed, board.Visibility);
        Assert.Equal(Visibility.Visible, editor.Visibility);
        Assert.Equal(AcademicReadingMode.Community, modeEvents.Last());
        Assert.Contains(embeddedSettings, Descendants(editor));
        var name = Assert.IsType<TextBox>(view.FindName("RuleName"));
        name.Text = "课程通知";
        var instructions = Assert.IsType<TextBox>(view.FindName("RuleInstructions"));
        instructions.Text = "只整理实际适用于本人的课程要求。";
        CaptureWhenRequested(view, "academic-reading-rule-editor-synthetic.png");
        var back = Assert.IsType<Button>(view.FindName("BackToRulesButton"));
        back.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent, back));
        Assert.Null(modeEvents.Last());
        Move("课程通知");
        // The old read-only shelf is hidden: the grouping cards in 群组规则 are the drag sources now.
        Assert.Equal(Visibility.Collapsed, Assert.IsType<Border>(view.FindName("ReadingSourceBoard")).Visibility);
        var clubs = AcademicReadingRulesView.ExternalCategoryToken("clubs");
        Assert.False(view.AddExternal(AcademicReadingRulesView.ExternalGroupToken("hidden-group"), "课程通知"));
        Assert.True(view.AddExternal(clubs, "课程通知")); // A grouping card's title dropped on the rule.
        Assert.True(save.IsEnabled);
        save.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent, save));
        Assert.NotNull(saved);
        var rule = Assert.Single(saved!, item => item.Name == "课程通知");
        Assert.Equal("synthetic-group", Assert.Single(rule.GroupIds));
        Assert.Equal("clubs", Assert.Single(rule.CategoryIds));
        Assert.Equal("只整理实际适用于本人的课程要求。", rule.Instructions);
        Assert.Equal("academic", Assert.Single(saved!.Single(item => item.Id == "official").CategoryIds));
        Assert.False(view.HasUnsavedChanges);
        view.ApplySnapshot(snapshot with
        {
            ReadingRules = saved!, ReadingRulesContext = "synthetic-rule-context",
            ReadingScopesByRule = new Dictionary<string, AcademicReadingRuleScope>
            {
                [rule.Id] = new(["synthetic-group"], new HashSet<string>())
            }
        }, viewModel);
        Layout(view, 600, 620);
        Assert.Equal(600d, view.ActualWidth);
        Assert.Contains(Descendants(Rule("课程通知")).OfType<TextBlock>(), text => text.Text == "合成兴趣社团");
        Assert.Contains(Descendants(Rule("课程通知")).OfType<TextBlock>(), text => text.Text == "待授权");
        Assert.DoesNotContain(Descendants(Rule("其他群聊")).OfType<TextBlock>(), text => text.Text == "合成兴趣社团");
        Rule("官方通知").IsExpanded = false;
        Rule("其他群聊").IsExpanded = false;
        Layout(view, 600, 620);
        Assert.DoesNotContain(Descendants(board).OfType<TextBlock>(), text => text.Text == "合成隐藏群");
        CaptureWhenRequested(view, "academic-reading-rules-synthetic.png");
        Assert.True(view.AddExternal(clubs, "其他群聊")); // The same category moved on to the fallback rule.
        Move("其他群聊");
        save.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent, save));
        Assert.Equal("synthetic-group", Assert.Single(saved!.Single(item => item.IsFallback).GroupIds));
        Assert.Equal("clubs", Assert.Single(saved!.Single(item => item.IsFallback).CategoryIds));

        Expander Rule(string title) => Assert.Single(Descendants(board).OfType<Expander>(),
            expander => expander.Name == "RuleDisclosure" && AutomationProperties.GetName(expander) == title);

        // The chat row's context menu (right-click, Menu or Shift+F10) replaced the destination picker and 移动 button.
        void Move(string destination) => Assert.IsType<RelayCommand>(Assert.Single(view.EntryMenuItems("synthetic-group"),
            item => AutomationProperties.GetName(item) == $"移到“{destination}”").Command).Execute(null);
    }

    private static void AssertLearningReviewDialogFitsAndTracksPendingRules()
    {
        var now = DateTimeOffset.UtcNow;
        using var viewModel = new MainWindowViewModel(new LocalMessageQueryService(new InMemoryMessageCatalog()),
            [new("synthetic-group", "合成社团群")],
            new(now.AddDays(-1), now, TimeZoneInfo.Utc, allowSampleFallback: false));
        var source = new AcademicLearningRecord("synthetic-record", "feedback", now,
            [new("synthetic-message", "synthetic-group", "合成社团群", now, IsCommunity: true)], "合成原消息。")
            { MarkedUnrelated = true };
        var proposals = Enumerable.Range(1, 8).Select(index => new AcademicLearnedMemory($"synthetic-rule-{index}",
            $"合成规则 {index}", "仅供参考的外地活动转发可移到与我无关。", "relevance_rule",
            [new("synthetic-record", "合成原消息。")], ["synthetic-group"], now)).ToArray();
        var snapshot = new AcademicLearningSnapshot(new(), [], [source], 0, null, null)
            { AccountKey = "synthetic-account", PendingProposals = proposals };
        var dialog = new AcademicLearningReviewWindow(viewModel);
        try
        {
            Assert.Equal("待确认规则", dialog.Title);
            Assert.Equal("AcademicLearningReviewWindow", AutomationProperties.GetAutomationId(dialog));
            var frame = Assert.IsType<Border>(dialog.Content);
            Assert.True(frame.ClipToBounds);
            // The owner clips the opening motion. Measure the resting layout inside that translated surface.
            var layout = Assert.IsType<Grid>(Assert.IsType<Border>(frame.Child).Child);
            var list = Assert.IsType<ListBox>(dialog.FindName("PendingRuleList"));

            viewModel.ApplyLearningSnapshot(snapshot);
            Layout(frame, 460, 380);
            Assert.Equal(8, list.Items.Count);
            Assert.Equal(Visibility.Visible, list.Visibility);
            var scroller = Assert.Single(Descendants(list).OfType<ScrollViewer>(), item => ReferenceEquals(item.TemplatedParent, list));
            Assert.True(scroller.ScrollableHeight > 0);
            var disclosure = Descendants(list).OfType<Expander>().First();
            disclosure.IsExpanded = true;
            Layout(frame, 460, 380);
            Assert.Contains(Descendants(disclosure).OfType<TextBlock>(), text => text.Text.Contains("合成原消息。", StringComparison.Ordinal));
            var buttons = Descendants(list).OfType<Button>().Where(button => (string?)button.Content is "确认生效" or "不采用").ToArray();
            Assert.NotEmpty(buttons);
            Assert.All(buttons, button =>
            {
                var bounds = button.TransformToAncestor(layout).TransformBounds(new Rect(button.RenderSize));
                Assert.InRange(bounds.Left, 0, frame.ActualWidth);
                Assert.InRange(bounds.Right, bounds.Left + 1, frame.ActualWidth + 0.1);
            });
            var group = Descendants(frame).OfType<TextBlock>().First(text => text.Text == "其他群 · 合成社团群");
            Assert.Equal(TextWrapping.Wrap, group.TextWrapping);

            viewModel.ApplyLearningSnapshot(snapshot with { PendingProposals = [] });
            Layout(frame, 460, 380);
            Assert.Equal(Visibility.Collapsed, list.Visibility);
            var empty = Assert.Single(Descendants(frame).OfType<TextBlock>(), text => AutomationProperties.GetAutomationId(text) == "LearningReviewEmpty");
            Assert.Equal(Visibility.Visible, empty.Visibility);
        }
        finally { dialog.Close(); }
    }

    private static void AssertTimetableVisibilityDoesNotDimSidebarOrReloadWorkflow()
    {
        var today = AcademicScheduleClock.BeijingNow(DateTimeOffset.UtcNow).Today;
        var course = new AcademicItem("synthetic-course",
            new("合成长期课程", AcademicItemKind.Event, "", Date: today, Time: new(8, 0), EndTime: new(9, 50)),
            AcademicItemStatus.Active, [], Timetable: new("term", "合成学期", "https://example.test", DateTimeOffset.UnixEpoch,
                new("合成长期课程", today, new(8, 0), new(9, 50))));
        var workflow = new AcademicWorkflowSnapshot(true, DateTimeOffset.UnixEpoch, [], [course], 0, 0, true, true, null, 1);
        var source = new SyntheticSource(workflow);
        var drawer = new AcademicDrawer(source); // No ClientPreferences: this fixture never writes production preferences.
        try
        {
            var weekly = Assert.IsType<System.Windows.Controls.Primitives.ToggleButton>(drawer.FindName("WeeklyViewButton"));
            weekly.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent, weekly));
            Layout(drawer);
            var button = Assert.IsType<Button>(drawer.FindName("TimetableVisibilityButton"));
            var days = Assert.IsType<ItemsControl>(drawer.FindName("WeekDays"));
            int CourseCount() => days.Items.Cast<object>().Sum(day =>
                ((Array)day.GetType().GetProperty("Items")!.GetValue(day)!).Length);
            var sidebarChanges = 0;
            foreach (var name in new[] { "AllAgendaTab", "UnrelatedTab", "ReadTab" })
            {
                var action = Assert.IsType<ToggleButton>(drawer.FindName(name));
                Assert.True(action.IsEnabled);
                action.IsEnabledChanged += (_, _) => sidebarChanges++;
            }
            var reads = source.SnapshotReads;
            var notifications = 0;
            drawer.TimetableVisibilityChanged += () => notifications++;
            Assert.Equal(1, CourseCount());

            button.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent, button));
            Layout(drawer);
            Assert.False(drawer.ShowTimetable);
            Assert.Equal("显示课表", button.Content);
            Assert.Equal(0, CourseCount());
            Assert.Equal(0, sidebarChanges);
            Assert.Equal(reads, source.SnapshotReads);

            button.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent, button));
            Layout(drawer);
            Assert.True(drawer.ShowTimetable);
            Assert.Equal("隐藏课表", button.Content);
            Assert.Equal(1, CourseCount());
            Assert.Equal(0, sidebarChanges);
            Assert.Equal(reads, source.SnapshotReads);
            Assert.Equal(2, notifications);
            Assert.Same(course, Assert.Single(workflow.Items));
        }
        finally { drawer.Detach(); }
    }

    private static void AssertNewAcademicItemEditorUsesCenteredCardAndClearsBlurOnDismissal()
    {
        var source = new SyntheticSource(new(true, DateTimeOffset.UnixEpoch, [], [], 0, 0, true, true, null, 1));
        var drawer = new AcademicDrawer(source);
        try
        {
            var add = Assert.IsType<Button>(drawer.FindName("AddItemButton"));
            var save = Assert.IsType<Button>(drawer.FindName("SaveItemButton"));
            var cancel = Assert.IsType<Button>(drawer.FindName("CancelEditorButton"));
            var modal = Assert.IsType<Grid>(drawer.FindName("DrawerDialog"));
            var backdrop = Assert.IsType<Grid>(drawer.FindName("DrawerContent"));
            var card = Assert.IsType<Border>(drawer.FindName("DrawerEditorCard"));
            var scrim = Assert.IsType<Border>(drawer.FindName("DrawerEditorScrim"));
            var title = Assert.IsType<TextBox>(drawer.FindName("TitleInput"));
            var frozen = Assert.IsType<Border>(drawer.FindName("DialogBackdrop"));
            var frozenImage = Assert.IsType<Image>(drawer.FindName("DialogBackdropImage"));
            var sidebar = Assert.IsType<Grid>(drawer.FindName("AcademicSidebarVisual"));
            var navigation = new[] { "AllAgendaTab", "UnrelatedTab", "HeldTab", "ReadTab" }
                .Select(name => Assert.IsType<ToggleButton>(drawer.FindName(name))).ToArray();
            Assert.False(scrim.IsHitTestVisible);
            Assert.False(frozen.IsHitTestVisible);
            Assert.Equal(Visibility.Collapsed, frozen.Visibility);

            // Before the first layout there is nothing to copy. The fallback live blur is static and cached,
            // and it still leaves the sidebar navigation enabled.
            add.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            Assert.Equal(Visibility.Visible, modal.Visibility);
            Assert.Equal(Visibility.Collapsed, frozen.Visibility);
            Assert.Equal(FrozenBackdrop.BlurRadius, Assert.IsType<BlurEffect>(backdrop.Effect).Radius);
            Assert.IsType<BitmapCache>(backdrop.CacheMode);
            Assert.False(sidebar.IsHitTestVisible);
            Assert.All(navigation, tab => Assert.True(tab.IsEnabled));
            cancel.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            Assert.Equal(Visibility.Collapsed, modal.Visibility);
            Assert.Null(backdrop.Effect);
            Assert.Null(backdrop.CacheMode);
            Assert.True(sidebar.IsHitTestVisible);

            Layout(drawer, 560, 620);
            add.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            Layout(drawer, 560, 620);
            Assert.Equal(Visibility.Visible, modal.Visibility);
            Assert.False(RightSlideVisibility.GetIsOpen(modal));
            // The page and sidebar stop taking input without IsEnabled, whose disabled style dims the navigation.
            Assert.False(backdrop.IsHitTestVisible);
            Assert.True(backdrop.IsEnabled);
            Assert.False(sidebar.IsHitTestVisible);
            Assert.All(navigation, tab =>
            {
                Assert.True(tab.IsEnabled);
                Assert.Equal(1d, tab.Opacity);
            });
            // The blur runs over a still copy of the page, not over the live page.
            Assert.Null(backdrop.Effect);
            Assert.Equal(Visibility.Visible, frozen.Visibility);
            Assert.IsType<BitmapCache>(frozen.CacheMode);
            var copy = Assert.IsAssignableFrom<BitmapSource>(frozenImage.Source);
            Assert.True(copy.IsFrozen);
            var plan = FrozenBackdrop.PlanCopy(backdrop.RenderSize)!.Value;
            Assert.Equal(plan.Width + 2 * plan.Padding, copy.PixelWidth);
            Assert.Equal(plan.Height + 2 * plan.Padding, copy.PixelHeight);
            // The padded copy sits 1:1 over the page: only a negative margin, no enlargement.
            Assert.Equal(plan.Margin, frozenImage.Margin);
            Assert.True(frozenImage.RenderTransform.Value.IsIdentity);
            Assert.Equal(KernelType.Gaussian, Assert.IsType<BlurEffect>(frozenImage.Effect).KernelType);
            Assert.Equal(new Point(0.5, 0.5), card.RenderTransformOrigin);
            Assert.True(card.RenderTransform.Value.IsIdentity);
            var bounds = card.TransformToAncestor(modal).TransformBounds(new Rect(card.RenderSize));
            Assert.InRange(Math.Abs(modal.ActualWidth / 2 - (bounds.Left + bounds.Width / 2)), 0, 1);
            Assert.InRange(Math.Abs(modal.ActualHeight / 2 - (bounds.Top + bounds.Height / 2)), 0, 1);

            cancel.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            Assert.Equal(Visibility.Collapsed, modal.Visibility);
            Assert.Null(backdrop.Effect);
            Assert.True(backdrop.IsEnabled);
            Assert.True(backdrop.IsHitTestVisible);
            Assert.True(sidebar.IsHitTestVisible);
            Assert.Equal(Visibility.Collapsed, frozen.Visibility);
            Assert.Null(frozenImage.Source);
            Assert.Null(source.LastSavedDraft);

            add.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            title.Text = "合成新增事项";
            AsInApplication(() =>
            {
                save.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                Drain(drawer.SnapshotRefreshTask);
            });
            Assert.Equal("合成新增事项", source.LastSavedDraft?.Title);
            Assert.Equal(Visibility.Collapsed, modal.Visibility);
            Assert.Null(backdrop.Effect);
            Assert.True(backdrop.IsEnabled);
            Assert.True(backdrop.IsHitTestVisible);
            Assert.Equal(Visibility.Collapsed, frozen.Visibility);
        }
        finally { drawer.Detach(); }
    }

    private static void AssertOpeningWeekDetailsKeepsCalendarInPlaceAndExposesReadAndReturn()
    {
        var today = AcademicScheduleClock.BeijingNow(DateTimeOffset.UtcNow).Today;
        var sunday = AcademicDrawer.StartOfWeek(today).AddDays(6);
        const string title = "合成挂起活动";
        var evidence = new AcademicSource("synthetic-source", "synthetic-group", "合成通知群", DateTimeOffset.UtcNow);
        const string body = "现场提供课后答疑，携带纸笔。";
        var item = new AcademicItem("synthetic-held",
            new(title, AcademicItemKind.Event, $"仪器实验室 14:00–15:00 开放。{body}",
                Date: sunday, Time: new(14, 0), EndTime: new(15, 0), Location: "仪器实验室",
                Details: body), AcademicItemStatus.Active, [evidence], IsAdopted: true);
        var source = new SyntheticSource(new(true, DateTimeOffset.UnixEpoch, [], [item], 0, 0, true, true, null, 1));
        var drawer = new AcademicDrawer(source);
        try
        {
            var weekly = Assert.IsType<ToggleButton>(drawer.FindName("WeeklyViewButton"));
            weekly.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            var calendar = Assert.IsType<ScrollViewer>(drawer.FindName("WeekCalendar"));
            var days = Assert.IsType<ItemsControl>(drawer.FindName("WeekDays"));
            var editDialog = Assert.IsType<Grid>(drawer.FindName("DrawerDialog"));
            var modal = Assert.IsType<Grid>(drawer.FindName("WeekDetailsDialog"));
            var background = Assert.IsType<Grid>(drawer.FindName("DrawerContent"));
            var details = Assert.IsAssignableFrom<FrameworkElement>(drawer.FindName("WeekDetailsForm"));
            var detailCard = Assert.IsType<Border>(drawer.FindName("WeekDetailsCard"));
            var close = Assert.IsType<Button>(drawer.FindName("WeekDetailsCloseButton"));
            var frozen = Assert.IsType<Border>(drawer.FindName("DialogBackdrop"));
            var frozenImage = Assert.IsType<Image>(drawer.FindName("DialogBackdropImage"));
            foreach (var width in new[] { 560, 1100 })
            {
                Layout(drawer, width, 620);
                calendar.ScrollToRightEnd();
                calendar.ScrollToVerticalOffset(120);
                Layout(drawer, width, 620);
                var card = Assert.Single(Descendants(days).OfType<Button>(), button =>
                    button.Name == "WeekTimedCard" && AutomationProperties.GetName(button).StartsWith(title, StringComparison.Ordinal));
                var sourceCard = Assert.IsType<Grid>(VisualTreeHelper.GetParent(card));
                var cardFill = Assert.Single(Descendants(sourceCard).OfType<Border>(), border => border.Name == "WeekTimedCardBackground");
                var before = Geometry();
                Assert.Equal(Visibility.Collapsed, modal.Visibility);
                Assert.Equal(1, sourceCard.Opacity);
                card.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                Layout(drawer, width, 620);
                Assert.Equal(Visibility.Visible, modal.Visibility);
                Assert.False(RightSlideVisibility.GetIsOpen(editDialog));
                Assert.True(modal.RenderTransform.Value.IsIdentity);
                Assert.Null(background.Effect);
                Assert.Equal(Visibility.Visible, frozen.Visibility);
                Assert.NotNull(frozenImage.Source);
                Assert.Equal(KernelType.Gaussian, Assert.IsType<BlurEffect>(frozenImage.Effect).KernelType);
                var plan = FrozenBackdrop.PlanCopy(background.RenderSize)!.Value;
                Assert.Equal(plan.Margin, frozenImage.Margin);
                Assert.True(frozenImage.RenderTransform.Value.IsIdentity);
                Assert.True(frozenImage.Margin.Left <= -FrozenBackdrop.BlurRadius + 1e-9);
                Assert.False(background.IsHitTestVisible);
                Assert.Equal(0, sourceCard.Opacity);
                Assert.Same(cardFill.Background, detailCard.Background);
                Assert.Same(cardFill.BorderBrush, detailCard.BorderBrush);
                Assert.Equal(Visibility.Visible, details.Visibility);
                Assert.Equal(before, Geometry());
                Assert.False(Assert.IsType<AcademicDrawer.AcademicDrawerRow>(details.DataContext).HasDistinctWeekDetails);
                Assert.Single(Descendants(details).OfType<TextBlock>(), text =>
                    text.Visibility == Visibility.Visible && text.Text.Contains(body, StringComparison.Ordinal));
                if (width == 1100) CaptureWhenRequested(drawer, "academic-week-details-synthetic.png");
                var actions = Descendants(details).OfType<Button>().ToArray();
                var returnToReview = Assert.Single(actions, action => Equals(action.Content, "移回待确认") && action.Visibility == Visibility.Visible);
                var read = Assert.Single(actions, action => Equals(action.Content, "移至已读") && action.Visibility == Visibility.Visible);
                var edit = Assert.Single(actions, action => Equals(action.Content, "编辑") && action.Visibility == Visibility.Visible);
                Assert.Same(edit.Style, read.Style);
                Assert.Same(edit.Style, returnToReview.Style);
                var openSource = Assert.Single(actions, action => action.DataContext is AcademicDrawer.AcademicDrawerEvidence);
                openSource.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                Assert.Equal(evidence, source.LastOpenedEvidence);
                read.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                Assert.Equal((item.Id, AcademicItemDisposition.Read), source.LastDisposition);
                close.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                Layout(drawer, width, 620);
                Assert.Equal(Visibility.Collapsed, modal.Visibility);
                Assert.Null(background.Effect);
                Assert.Equal(Visibility.Collapsed, frozen.Visibility);
                Assert.Null(frozenImage.Source);
                Assert.True(background.IsHitTestVisible);
                Assert.Equal(1, sourceCard.Opacity);
                Assert.Equal(before, Geometry());
            }

            (double Width, double HorizontalOffset, double VerticalOffset, double Left) Geometry() =>
                (calendar.ViewportWidth, calendar.HorizontalOffset, calendar.VerticalOffset,
                    days.TranslatePoint(new Point(), calendar).X);
        }
        finally { drawer.Detach(); }
    }

    private static void AssertClarificationFiltersStayAnchoredAcrossDifferentListHeights()
    {
        var now = DateTimeOffset.UtcNow;
        var evidence = new AcademicSource("test-clarification-message", "synthetic-0", GroupName, now);
        var question = new AcademicClarificationQuestion("test-question", "group_role", "synthetic-0", "合成群聊",
            "你负责本周的课程材料吗？", "核对任务对象", evidence, "请负责人提交课程材料。",
            AcademicClarificationStatus.Pending, null, now, now);
        var questions = Enumerable.Range(0, 8).Select(index => question with { Id = $"pending-{index}" })
            .Append(question with { Id = "processed", Status = AcademicClarificationStatus.Answered, Answer = "普通同学" })
            .ToArray();
        var item = new AcademicItem("sample-pending", new("合成待确认事项", AcademicItemKind.Task, "本周核对材料。"),
            AcademicItemStatus.Active, [evidence]);
        var workflow = new AcademicWorkflowSnapshot(true, now, [], [item], 0, 0, true, true, null, 1);
        var drawer = new AcademicDrawer(new SyntheticSource(workflow, questions));
        try
        {
            var open = Assert.IsType<ToggleButton>(drawer.FindName("AllAgendaTab"));
            open.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            var pending = Assert.IsType<ToggleButton>(drawer.FindName("PendingConfirmationsButton"));
            var processed = Assert.IsType<ToggleButton>(drawer.FindName("ClarificationHistoryButton"));
            var rows = Assert.IsType<ListBox>(drawer.FindName("ItemList"));
            foreach (var width in new[] { 630, 1110 })
            {
                pending.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                Layout(drawer, width, 620);
                var list = Assert.IsType<ScrollViewer>(rows.Template.FindName("PART_ScrollViewer", rows));
                var anchor = pending.TranslatePoint(new Point(), drawer);
                var filterBounds = processed.TranslatePoint(new Point(), drawer);
                var pendingWidth = pending.ActualWidth;
                var processedWidth = processed.ActualWidth;
                var rowLeft = rows.TranslatePoint(new Point(), drawer).X;
                var rowWidth = list.ViewportWidth;
                Assert.Equal(9, rows.Items.Count);
                Assert.Single(rows.Items.OfType<AcademicDrawer.AcademicDrawerRow>());
                Assert.Equal(8, rows.Items.OfType<AcademicDrawer.ClarificationRow>().Count());
                Assert.True(list.ScrollableHeight > 150);
                list.ScrollToVerticalOffset(150);
                Layout(drawer, width, 620);
                Assert.Equal(150d, list.VerticalOffset);
                Assert.Equal(anchor, pending.TranslatePoint(new Point(), drawer));

                processed.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                Layout(drawer, width, 620);
                Assert.IsType<AcademicDrawer.ClarificationRow>(Assert.Single(rows.Items));
                Assert.Equal(0d, list.ScrollableHeight);
                Assert.Equal(0d, list.VerticalOffset);
                Assert.Equal(anchor, pending.TranslatePoint(new Point(), drawer));
                Assert.Equal(filterBounds, processed.TranslatePoint(new Point(), drawer));
                Assert.Equal(pendingWidth, pending.ActualWidth);
                Assert.Equal(processedWidth, processed.ActualWidth);
                Assert.Equal(rowLeft, rows.TranslatePoint(new Point(), drawer).X);
                Assert.Equal(rowWidth, list.ViewportWidth);
            }
        }
        finally { drawer.Detach(); }
    }

    private static void AssertParticipationInChecklist(AcademicItemDisposition folder)
    {
        var now = DateTimeOffset.UtcNow;
        var (today, _) = AcademicScheduleClock.BeijingNow(now);
        var source = new AcademicSource("registration", "synthetic-0", GroupName, now);
        var deadlineProof = new AcademicScheduleEvidence(source, "17:00 截止报名。")
        { LinkedMaterial = new("https://example.com/signup", "活动报名页", false) };
        var sessionProof = new AcademicScheduleEvidence(source, "讲座 19:00–20:15。")
        { LinkedMaterial = new("https://example.com/lecture", "活动海报", true) };
        var secondProof = new AcademicScheduleEvidence(source, "现场交流 20:30–21:20。")
        { LinkedMaterial = new("https://example.com/discussion", "现场交流安排", true) };
        var firstSession = new AcademicRegistrationSession(today.AddDays(2), new TimeOnly(19, 0),
            new TimeOnly(20, 15), "报告厅", null, sessionProof) { Title = "公开讲座" };
        var secondSession = new AcademicRegistrationSession(today.AddDays(2), new TimeOnly(20, 30),
            new TimeOnly(21, 20), "展示区", null, secondProof) { Title = "现场交流" };
        var legacyHeld = folder == AcademicItemDisposition.Held;
        var activity = legacyHeld
            ? new AcademicRegistration("合成公开讲座与交流") { Sessions = [firstSession, secondSession] }
            : new AcademicRegistration("合成公开讲座", firstSession);
        var item = new AcademicItem("registration-test",
            new("合成公开讲座报名", AcademicItemKind.Task, "17:00 截止报名。",
                Date: today.AddDays(1), Time: new TimeOnly(17, 0), ScheduleEvidence: deadlineProof, DateRole: AcademicDateRole.Deadline)
            { Registration = legacyHeld ? null : activity },
            AcademicItemStatus.Active, [source]) { Disposition = folder };
        var workflow = new AcademicWorkflowSnapshot(true, now, [], [item], 0, 0, true, true, null, 1);
        var provider = new SyntheticSource(workflow, []) { RecheckedRegistration = activity };
        var drawer = new AcademicDrawer(provider);
        var host = new Window
        {
            Content = drawer, Width = 850, Height = 620, Left = -10000, Top = -10000,
            WindowStyle = WindowStyle.None, ShowActivated = false, ShowInTaskbar = false
        };
        try
        {
            host.Show();
            Assert.NotNull(PresentationSource.FromVisual(drawer));
            if (legacyHeld)
            {
                var held = Assert.IsType<ToggleButton>(drawer.FindName("HeldTab"));
                held.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent, held));
            }
            Layout(drawer, 850, 620);
            var rows = Assert.IsType<ListBox>(drawer.FindName("ItemList"));
            var row = Assert.IsType<AcademicDrawer.AcademicDrawerRow>(Assert.Single(rows.Items));
            if (legacyHeld)
            {
                Assert.False(row.AsksParticipation);
                Assert.True(row.CanRecheck);
                var recheck = Assert.Single(Descendants(rows).OfType<Button>(), button =>
                    button.IsVisible && button.Name == "CardRecheckButton");
                Assert.Equal("重新核对", AutomationProperties.GetName(recheck));
                CaptureWhenRequested(drawer, "academic-card-actions.png");
                AsInApplication(() =>
                {
                    recheck.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent, recheck));
                    Drain(drawer.SnapshotRefreshTask);
                });
                Layout(drawer, 850, 620);
                row = Assert.IsType<AcademicDrawer.AcademicDrawerRow>(Assert.Single(rows.Items));
                Assert.Equal((item.Id, AcademicItemDisposition.Held), (row.Item.Id, row.Folder));
            }
            Assert.True(row.AsksParticipation);
            Assert.False(row.CanHold);
            Assert.Contains("17:00", row.TimeLabel);
            Assert.Contains("19:00–20:15", row.RegistrationSessionLabel);
            if (legacyHeld)
            {
                Assert.Contains("公开讲座", row.RegistrationSessionLabel);
                Assert.Contains("报告厅", row.RegistrationSessionLabel);
                Assert.Contains("现场交流", row.RegistrationSessionLabel);
                Assert.Contains("20:30–21:20", row.RegistrationSessionLabel);
                Assert.Contains("展示区", row.RegistrationSessionLabel);
            }
            Assert.DoesNotContain(Descendants(rows).OfType<Expander>(), element => Equals(element.Header, "详情与来源"));
            Assert.DoesNotContain(Descendants(rows).OfType<AcademicEvidenceBadge>(), badge => badge.IsVisible);
            var excerpts = Assert.IsType<AcademicEvidenceBadgeEntry>(row.RelatedEvidenceBadge).Excerpts;
            AcademicScheduleEvidence[] expectedProofs = legacyHeld ? [deadlineProof, sessionProof, secondProof] : [deadlineProof, sessionProof];
            Assert.All(expectedProofs, proof => Assert.Contains(excerpts, excerpt =>
                excerpt.Quote == proof.Quote && excerpt.MaterialUri?.AbsoluteUri == proof.LinkedMaterial!.Url));
            Assert.DoesNotContain(Descendants(rows).OfType<AcademicAttachmentStrip>(), control => control.IsVisible);
            Assert.Single(Descendants(rows).OfType<Button>(), action => action.IsVisible && Equals(action.Content, "依据"));
            var button = Assert.Single(Descendants(rows).OfType<Button>(), item => Equals(item.Content, "我要报名"));
            AsInApplication(() =>
            {
                button.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent, button));
                Drain(drawer.SnapshotRefreshTask);
            });
            Layout(drawer, 850, 620);
            Assert.Equal((item.Id, true), provider.LastParticipation);
            row = Assert.IsType<AcademicDrawer.AcademicDrawerRow>(Assert.Single(rows.Items));
            Assert.Equal((item.Id, AcademicItemDisposition.Held), (row.PersistedItemId, row.Folder));
            Assert.True(row.ShowsRegistrationChoices);
            Assert.False(row.AsksParticipation);
            Assert.All(row.RegistrationChoices, choice => Assert.False(choice.IsSelected));
            Assert.Equal(new TimeOnly(17, 0), Assert.Single(AcademicDrawer.PlacedCalendarItems(provider.GetSnapshot())).Value.Time);
            ChangeSession(drawer, rows, firstSession.Time, "加入周历");
            var planned = AcademicDrawer.PlacedCalendarItems(provider.GetSnapshot()).ToArray();
            Assert.Equal(2, planned.Length);
            Assert.Equal(new TimeOnly(17, 0), planned[0].Value.Time);
            Assert.Equal(new TimeOnly(19, 0), planned[1].Value.Time);
            var session = new AcademicDrawer.AcademicDrawerRow(planned[1], null);
            Assert.Equal(item.Id, session.PersistedItemId);
            Assert.False(session.CanEdit);
            Assert.False(session.CanMarkRead);
            if (legacyHeld) ChangeSession(drawer, rows, secondSession.Time, "加入周历");
            ChangeSession(drawer, rows, firstSession.Time, "移出周历");
            planned = AcademicDrawer.PlacedCalendarItems(provider.GetSnapshot()).ToArray();
            Assert.Equal(legacyHeld ? 2 : 1, planned.Length);
            Assert.DoesNotContain(planned, entry => entry.Value.Time == firstSession.Time);
            if (legacyHeld) Assert.Contains(planned, entry => entry.Value.Time == secondSession.Time && entry.Value.Location == "展示区");
        }
        finally { drawer.Detach(); host.Close(); }
    }

    private static void AssertRestoringReadItemsLeavesTheFolderInteractive()
    {
        var now = DateTimeOffset.UtcNow;
        var placement = new AcademicCalendarPlacement(DateOnly.FromDateTime(now.UtcDateTime).AddDays(14), new(10, 0));
        var items = Enumerable.Range(0, 308).Select(index => new AcademicItem("read-" + index,
            new("合成活动 " + index, AcademicItemKind.Task, "合成通知"), AcademicItemStatus.Review,
            [new("source-" + index, "synthetic-0", GroupName, now.AddMinutes(-index))])
        {
            Disposition = AcademicItemDisposition.Read,
            CalendarPlacement = index is 0 or 2 ? placement : null
        }).ToArray();
        // Two formerly held registrations have identical date-free notices and offered sessions.
        // Only one has individual selections; the earliest offered day is deliberately unselected.
        var sessionDay = placement.Date.AddDays(14);
        var evidence = new AcademicScheduleEvidence(items[3].Sources[0], "可选场次的日期、时间和地点");
        var unselected = new AcademicRegistrationSession(sessionDay.AddDays(-7), new(9, 0), new(10, 0), "甲", null, evidence);
        var morning = new AcademicRegistrationSession(sessionDay, new(10, 0), new(11, 0), "乙", null, evidence);
        var afternoon = new AcademicRegistrationSession(sessionDay, new(14, 0), new(15, 0), "丙", null, evidence);
        var registration = new AcademicRegistration("自选活动") { Sessions = [afternoon, unselected, morning] };
        foreach (var index in new[] { 3, 4 })
        {
            var signUp = items[index] with
            {
                Value = items[index].Value with { Registration = registration },
                ReadReturnDisposition = AcademicItemDisposition.Held,
                Participation = AcademicParticipationDecision.Participating
            };
            items[index] = signUp with { ConfirmedRegistrationSessionIds = index == 3 ? [] :
                [signUp.RegistrationSessionId(morning), signUp.RegistrationSessionId(afternoon)] };
        }
        var workflow = new AcademicWorkflowSnapshot(true, now, [], items, 0, 0, true, true, null, 1);
        var firstWrite = new TaskCompletionSource();
        var retryWrite = new TaskCompletionSource();
        var submissions = new List<string>();
        var provider = new SyntheticSource(workflow, [])
        {
            BeforeRestore = id =>
            {
                submissions.Add(id);
                return id != "read-0" ? Task.CompletedTask :
                    submissions.Count == 1 ? firstWrite.Task : retryWrite.Task;
            }
        };
        var drawer = new AcademicDrawer(provider);
        try
        {
            AsInApplication(() =>
            {
                var read = Assert.IsType<ToggleButton>(drawer.FindName("ReadTab"));
                var held = Assert.IsType<ToggleButton>(drawer.FindName("HeldTab"));
                var rows = Assert.IsType<ListBox>(drawer.FindName("ItemList"));
                var week = Assert.IsType<ScrollViewer>(drawer.FindName("WeekCalendar"));
                static void Click(ButtonBase button) => button.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent, button));
                Button Restore(string id) => Assert.Single(Descendants(rows).OfType<Button>(), button =>
                    Equals(button.Content, "还原") && button.DataContext is AcademicDrawer.AcademicDrawerRow row && row.Item.Id == id);
                void Settle()
                {
                    Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.ContextIdle);
                    Drain(drawer.SnapshotRefreshTask);
                    Layout(drawer, 1000, 700);
                }

                Click(read);
                Settle();
                Assert.Equal(308, rows.Items.Count);
                var first = Restore("read-0");
                Click(first);
                Click(first);
                Assert.Equal(new[] { "read-0" }, submissions);
                var second = Restore("read-1");
                Assert.True(second.IsEnabled, "Restoring one of 308 read items disabled another item's restore button.");
                Click(second);
                Settle();
                Assert.Equal(new[] { "read-0", "read-1" }, submissions);
                Assert.Equal(307, rows.Items.Count);
                Assert.False(Restore("read-0").IsEnabled);

                firstWrite.SetException(new InvalidOperationException("模拟保存失败"));
                Settle();
                Assert.True(Restore("read-0").IsEnabled);
                Click(Restore("read-0"));
                Click(held);
                Click(read);
                retryWrite.SetResult();
                Settle();
                Assert.True(read.IsChecked);
                Assert.Equal(Visibility.Collapsed, week.Visibility);
                Assert.Equal(306, rows.Items.Count);

                // A connected but hidden HWND receives the same source-change notifications as the visible drawer.
                using var host = new HwndSource(new HwndSourceParameters("Read folder", 1000, 700)
                {
                    PositionX = -10000, PositionY = -10000, WindowStyle = unchecked((int)0x80000000)
                });
                host.RootVisual = drawer;
                Settle();
                Assert.True(drawer.IsVisible);
                var dispatcher = drawer.Dispatcher;
                var secondSnapshotStarted = new TaskCompletionSource();
                var releaseSnapshot = new TaskCompletionSource();
                var reads = 0;
                provider.DuringSnapshotRead = () =>
                {
                    provider.NotifyChanged();
                    dispatcher.Invoke(() => { }, DispatcherPriority.ContextIdle);
                    if (Interlocked.Increment(ref reads) != 2) return;
                    secondSnapshotStarted.TrySetResult();
                    releaseSnapshot.Task.Wait(TimeSpan.FromSeconds(10));
                };
                try
                {
                    Click(Restore("read-2"));
                    Drain(secondSnapshotStarted.Task);
                    Assert.Equal(Visibility.Visible, week.Visibility);
                }
                finally
                {
                    provider.DuringSnapshotRead = null;
                    releaseSnapshot.TrySetResult();
                    Settle();
                }
                Assert.Equal(new[] { "read-0", "read-1", "read-0", "read-2" }, submissions);
                var placed = AcademicDrawer.PlacedCalendarItems(provider.GetSnapshot()).OrderBy(item => item.Id).ToArray();
                Assert.Equal(new[] { "read-0", "read-2" }, placed.Select(item => item.Id));
                Assert.All(placed, item =>
                {
                    Assert.Equal(placement.Date, item.Value.Date);
                    Assert.Equal(placement.Time, item.Value.Time);
                });

                Click(read);
                Settle();
                Click(Restore("read-3"));
                Settle();
                Assert.True(read.IsChecked);
                Assert.Equal(Visibility.Collapsed, week.Visibility);
                Assert.DoesNotContain(AcademicDrawer.PlacedCalendarItems(provider.GetSnapshot()), item => item.RegistrationItemId == "read-3");

                Click(Restore("read-4"));
                Settle();
                Assert.True(week.Visibility == Visibility.Visible, "Restoring selected sessions without a deadline did not open their week.");
                var restoredWeek = Assert.IsType<AcademicDrawer.AcademicDrawerWeek>(week.DataContext);
                var day = Assert.Single(restoredWeek.Days, day => day.Date == sessionDay);
                Assert.Equal(new TimeOnly?[] { morning.Time, afternoon.Time }, day.Items
                    .Where(row => row.Item.RegistrationItemId == "read-4").Select(row => row.Item.Value.Time));
                Assert.DoesNotContain(AcademicDrawer.PlacedCalendarItems(provider.GetSnapshot()), item =>
                    item.RegistrationItemId == "read-4" && item.Value.Date == unselected.Date);
            });
        }
        finally
        {
            firstWrite.TrySetResult();
            retryWrite.TrySetResult();
            drawer.Detach();
        }
    }

    private static void AssertReadItemSupplementsRenderTogetherInPending()
    {
        var now = new DateTimeOffset(2026, 11, 29, 2, 0, 0, TimeSpan.Zero);
        var original = new AcademicSource("original", "synthetic-0", GroupName, now.AddDays(-2));
        var value = new AcademicCandidate("合成练习", AcademicItemKind.Task, "原作业");
        var updates = new[] { "第一条解题提示", "第二条解题提示" }.Select((text, index) =>
            new AcademicRevision(value, original, now)
            {
                ResultValue = value,
                FollowUp = new(null, new(original with { MessageId = "supplement-" + index, SentAtUtc = now.AddMinutes(index) },
                    text), text, null),
                ChangeDescription = text
            }).Reverse().ToArray();
        var item = new AcademicItem("read-parent", value, AcademicItemStatus.Active,
            [original, .. updates.Select(revision => revision.FollowUp!.Current.Source)], PreviousValues: updates)
            { Disposition = AcademicItemDisposition.Read };
        var workflow = new AcademicWorkflowSnapshot(true, now, [], [item], 0, 0, true, true, null, 1);
        var source = new SyntheticSource(workflow, []);
        var drawer = new AcademicDrawer(source);
        try
        {
            Layout(drawer, 1000, 700);
            var list = Assert.IsType<ListBox>(drawer.FindName("ItemList"));
            var batch = Assert.IsType<AcademicDrawer.SupplementBatchRow>(Assert.Single(list.Items.Cast<object>()));
            var surface = Assert.Single(Descendants(list).OfType<Border>(), border => border.Name == "ChecklistRowSurface");
            Assert.Same(batch.Card, surface.DataContext);
            Assert.Equal(AcademicCardTone.Official, Assert.Single(Descendants(surface).OfType<AcademicCardHaloSurface>()).Tone);
            Assert.Single(Descendants(surface).OfType<AcademicCardLightBackdrop>());
            var lines = Assert.Single(Descendants(surface).OfType<ItemsControl>(), control => control.Name == "SupplementLinesPanel");
            var text = Descendants(surface).OfType<TextBlock>().Select(block => LinkText.GetText(block) ?? block.Text).ToArray();
            Assert.Contains("合成练习 · 本次补充", text);
            Assert.Contains("第一条解题提示", text);
            Assert.Contains("第二条解题提示", text);
            Assert.Contains("知晓通知", text);
            Assert.Contains("通知", text);
            Assert.Empty(Descendants(lines).OfType<AcademicEvidenceBadge>());
            var evidence = Assert.Single(Descendants(surface).OfType<Button>(), action => Equals(action.Content, "依据"));
            Assert.Equal(Dock.Bottom, DockPanel.GetDock(evidence));
            Assert.Equal(batch.Lines.Select(line => line.Evidence.Source),
                batch.Card.RelatedEvidenceBadge!.Excerpts.Select(excerpt => excerpt.Source));
            CaptureWhenRequested(surface, "academic-supplement-card.png");

            var read = Assert.Single(Descendants(surface).OfType<Button>(), button =>
                Equals(button.Content, "已读") && button.Visibility == Visibility.Visible);
            Assert.Same(drawer.FindResource("AcademicCardHeaderAction"), read.Style);
            read.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent, read));
            Drain(drawer.SnapshotRefreshTask);
            Assert.Empty(list.Items);
            Assert.Equal(AcademicItemDisposition.Read, Assert.Single(source.GetSnapshot().Workflow!.Items).GetDisposition());
        }
        finally { drawer.Detach(); }
    }

    private static void AssertPendingDispositionLeavesOtherRowsInteractive()
    {
        var now = DateTimeOffset.UtcNow;
        var items = new[] { "first", "second" }.Select(id => new AcademicItem(id,
            new("合成事项 " + id, AcademicItemKind.Task, "合成问卷"),
            AcademicItemStatus.Review, [new(id, "synthetic-0", GroupName, now)])).ToArray();
        var workflow = new AcademicWorkflowSnapshot(true, now, [], items, 0, 0, true, true, null, 1);
        var firstWrite = new TaskCompletionSource();
        var submissions = new List<string>();
        var provider = new SyntheticSource(workflow, [])
        {
            BeforeDisposition = id =>
            {
                submissions.Add(id);
                return submissions.Count == 1 ? firstWrite.Task : Task.CompletedTask;
            }
        };
        var drawer = new AcademicDrawer(provider);
        try
        {
            AsInApplication(() =>
            {
                Layout(drawer, 1000, 700);
                var rows = Assert.IsType<ListBox>(drawer.FindName("ItemList"));
                Button Ignore(string id) => Assert.Single(Descendants(rows).OfType<Button>(), button =>
                    Equals(button.Tag, "Unrelated") && button.DataContext is AcademicDrawer.AcademicDrawerRow row && row.Item.Id == id);
                void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent, button));

                var first = Ignore("first");
                Click(first);
                Click(first); // A routed event can be raised even on a disabled control.
                Assert.Equal(new[] { "first" }, submissions);
                var second = Ignore("second");
                Assert.True(second.IsEnabled, "A pending disposition disabled an unrelated row.");
                Click(second);
                Drain(drawer.SnapshotRefreshTask);
                Assert.Equal(new[] { "first", "second" }, submissions);
                Assert.DoesNotContain(rows.Items.OfType<AcademicDrawer.AcademicDrawerRow>(), row => row.Item.Id == "second");

                firstWrite.SetException(new InvalidOperationException("模拟保存失败"));
                Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.ContextIdle);
                Drain(drawer.SnapshotRefreshTask);
                Layout(drawer, 1000, 700);
                Assert.True(Ignore("first").IsEnabled);
                Click(Ignore("first"));
                Drain(drawer.SnapshotRefreshTask);
                Assert.Equal(new[] { "first", "second", "first" }, submissions);
                Assert.Empty(rows.Items);
            });
        }
        finally
        {
            firstWrite.TrySetResult();
            drawer.Detach();
        }
    }

    private static void AssertDirectParticipationInChecklist()
    {
        var now = DateTimeOffset.UtcNow;
        var today = AcademicScheduleClock.BeijingNow(now).Today;
        var source = new AcademicSource("public-event", "synthetic-0", GroupName, now);
        var item = new AcademicItem("direct-event",
            new("合成公开展览", AcademicItemKind.Event, "上午 10:00 开始，11:30 结束。",
                Date: today.AddDays(1), Time: new TimeOnly(10, 0), EndTime: new TimeOnly(11, 30))
            { Registration = new("合成公开展览") }, AcademicItemStatus.Active, [source]);
        var workflow = new AcademicWorkflowSnapshot(true, now, [], [item], 0, 0, true, true, null, 1);
        var provider = new SyntheticSource(workflow, []);
        var drawer = new AcademicDrawer(provider);
        try
        {
            Layout(drawer, 850, 620);
            var rows = Assert.IsType<ListBox>(drawer.FindName("ItemList"));
            var row = Assert.IsType<AcademicDrawer.AcademicDrawerRow>(Assert.Single(rows.Items));
            Assert.Equal("你要参加吗？", row.ParticipationQuestion);
            Assert.Contains("10:00–11:30", row.RegistrationSessionLabel);
            Assert.DoesNotContain("报名", row.ParticipationHint);
            var button = Assert.Single(Descendants(rows).OfType<Button>(), candidate => Equals(candidate.Content, "我要参加"));
            AsInApplication(() =>
            {
                button.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent, button));
                Drain(drawer.SnapshotRefreshTask);
            });
            Layout(drawer, 850, 620);
            Assert.Empty(AcademicDrawer.PlacedCalendarItems(provider.GetSnapshot()));
            ChangeSession(drawer, rows, item.Value.Time, "加入周历");
            var planned = Assert.Single(AcademicDrawer.PlacedCalendarItems(provider.GetSnapshot()));
            Assert.Equal(item.Id, planned.Id);
            Assert.Equal(new TimeOnly(10, 0), planned.Value.Time);
            ChangeSession(drawer, rows, item.Value.Time, "移出周历");
            Assert.Empty(AcademicDrawer.PlacedCalendarItems(provider.GetSnapshot()));
        }
        finally { drawer.Detach(); }
    }

    private static void ChangeSession(AcademicDrawer drawer, ListBox rows, TimeOnly? time, string action)
    {
        var button = Assert.Single(Descendants(rows).OfType<Button>(), candidate => Equals(candidate.Content, action) &&
            candidate.DataContext is AcademicDrawer.RegistrationChoice choice && choice.Session.Time == time);
        AsInApplication(() =>
        {
            button.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent, button));
            Drain(drawer.SnapshotRefreshTask);
        });
        Layout(drawer, 850, 620);
    }

    private static void AssertProfileSelectedWhileHiddenSurvivesFirstShow()
    {
        var drawer = new AcademicDrawer(new SyntheticSource());
        var window = new Window
        {
            Content = drawer, Width = 1000, Height = 650,
            WindowStyle = WindowStyle.None, ShowInTaskbar = false, ShowActivated = false,
            Left = -10000, Top = -10000
        };
        try
        {
            Assert.False(drawer.IsVisible);
            drawer.OpenConfirmedProfile();
            var profile = Assert.IsType<ScrollViewer>(drawer.FindName("ProfilePage"));
            Assert.Equal(Visibility.Visible, profile.Visibility);

            // Exercise the actual first IsVisibleChanged callback, which reapplies the
            // snapshot and formerly replaced the explicit profile destination with Agenda.
            window.Show();
            Layout(drawer);
            drawer.ShowPreparedSnapshot();
            Layout(drawer);
            Assert.True(drawer.IsVisible);
            Assert.True(profile.IsVisible);
            Assert.True(profile.ActualHeight > 0);
            Assert.Equal("学业档案", Assert.IsType<TextBlock>(drawer.FindName("ChecklistHeading")).Text);
            Assert.Equal(Visibility.Collapsed,
                Assert.IsType<StackPanel>(drawer.FindName("AgendaViewSwitch")).Visibility);
        }
        finally
        {
            drawer.Detach();
            window.Close();
        }
    }

    private static ResourceDictionary LoadApplicationResources()
    {
        XNamespace ui = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
        XNamespace xaml = "http://schemas.microsoft.com/winfx/2006/xaml";
        var document = XDocument.Load(Path.Combine(AppContext.BaseDirectory, "Fixtures", "App.styles.xaml"));
        var dictionary = new XElement(ui + "ResourceDictionary", new XAttribute(XNamespace.Xmlns + "x", xaml),
            document.Root!.Element(ui + "Application.Resources")!.Elements().Select(element => new XElement(element)));
        WpfFixtureMarkup.LinkApplicationControls(dictionary);
        return (ResourceDictionary)XamlReader.Parse(dictionary.ToString());
    }

    private static double ContrastAgainstWhite(Color color)
    {
        static double Linear(byte channel)
        {
            var value = channel / 255d;
            return value <= .04045 ? value / 12.92 : Math.Pow((value + .055) / 1.055, 2.4);
        }
        return 1.05 / (.2126 * Linear(color.R) + .7152 * Linear(color.G) + .0722 * Linear(color.B) + .05);
    }

    private static IEnumerable<DependencyObject> Descendants(DependencyObject root)
    {
        yield return root;
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(root); index++)
            foreach (var child in Descendants(VisualTreeHelper.GetChild(root, index))) yield return child;
    }

    private static void Layout(FrameworkElement frame, double width = 1000, double height = 650)
    {
        Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.DataBind);
        for (var pass = 0; pass < 2; pass++)
        {
            frame.Measure(new(width, height));
            frame.Arrange(new Rect(0, 0, width, height));
            frame.UpdateLayout();
        }
    }

    private static void CaptureWhenRequested(FrameworkElement frame, string name = "memory-management-synthetic.png")
    {
        if (Environment.GetEnvironmentVariable("QQAI_LAYOUT_CAPTURE_DIR") is not { Length: > 0 } folder) return;
        if (!Path.GetFullPath(folder).StartsWith(@"D:\QQ-AI-Assistant\Temp\", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Synthetic capture must stay in the managed temporary directory.");
        for (var parent = new DirectoryInfo(folder); parent is not null; parent = parent.Parent)
            if (parent.Exists) Assert.False(parent.Attributes.HasFlag(FileAttributes.ReparsePoint));
        Directory.CreateDirectory(folder);
        var bitmap = new RenderTargetBitmap((int)Math.Ceiling(frame.ActualWidth), (int)Math.Ceiling(frame.ActualHeight),
            96, 96, PixelFormats.Pbgra32);
        bitmap.Render(frame);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var output = new FileStream(Path.Combine(folder, name), FileMode.Create, FileAccess.Write);
        encoder.Save(output);
        Assert.True(output.Length > 1000);
    }

    // Runs a click as the application does, inside the dispatcher's synchronization context, so what the handler
    // awaits after the off-thread snapshot read resumes on this thread and can be drained.
    private static void AsInApplication(Action action)
    {
        var previous = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
        try { action(); }
        finally { SynchronizationContext.SetSynchronizationContext(previous); }
    }

    // Snapshot reads finish on the thread pool and are applied through this dispatcher.
    private static void Drain(Task task)
    {
        var frame = new DispatcherFrame();
        var timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(5) };
        var deadline = DateTime.UtcNow.AddSeconds(10);
        timer.Tick += (_, _) => { if (task.IsCompleted || DateTime.UtcNow >= deadline) frame.Continue = false; };
        timer.Start();
        try { Dispatcher.PushFrame(frame); }
        finally { timer.Stop(); }
        Assert.True(task.IsCompleted, "The synthetic snapshot read did not settle.");
        // Also run what awaited the read, such as the rest of a click handler.
        Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.ContextIdle);
    }

    [Fact]
    public void ModelMonitor_shared_material_detail_uses_the_selected_calls_material_name() =>
        host.Run(ModelMonitorInputLabelsTests.AssertSharedMaterialDetailUsesTheSelectedCallsMaterialName);

    public sealed class WpfHost : IDisposable
    {
        // WPF permits one Application per process. Later STA tests still need its pack resources.
        private static readonly Lazy<Dispatcher> ApplicationDispatcher = new(StartApplicationDispatcher);
        private readonly Dispatcher _dispatcher = ApplicationDispatcher.Value;

        public WpfHost() => Run(() => Application.Current.Resources = LoadApplicationResources());

        private static Dispatcher StartApplicationDispatcher()
        {
            var ready = new TaskCompletionSource<Dispatcher>(TaskCreationOptions.RunContinuationsAsynchronously);
            var thread = new Thread(() =>
            {
                try
                {
                    // A plain WPF resource owner only. Do not start the live application.
                    Assert.Null(Application.Current);
                    var application = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
                    ready.SetResult(application.Dispatcher);
                    Dispatcher.Run();
                }
                catch (Exception error) { ready.TrySetException(error); }
            }) { IsBackground = true };
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
            return ready.Task.WaitAsync(TimeSpan.FromSeconds(60)).GetAwaiter().GetResult();
        }

        internal void Run(Action action) =>
            _dispatcher.InvokeAsync(action).Task.WaitAsync(TimeSpan.FromSeconds(60)).GetAwaiter().GetResult();

        public void Dispose() => Run(() => Application.Current.Resources = new ResourceDictionary());
    }

    private sealed class SyntheticSource(AcademicWorkflowSnapshot? workflow = null,
        IReadOnlyList<AcademicClarificationQuestion>? clarifications = null) : IAcademicDrawerSource
    {
        public string? SavedAnswer { get; private set; }
        public string? SavedSummary { get; private set; }
        public AcademicSource? LastOpenedEvidence { get; private set; }
        public AcademicDrawerDraft? LastSavedDraft { get; private set; }
        public (string ItemId, AcademicItemDisposition Disposition) LastDisposition { get; private set; }
        public Func<string, Task>? BeforeDisposition { get; init; }
        public Func<string, Task>? BeforeRestore { get; init; }
        public Func<string, string, bool, Task>? BeforeResolveProposal { get; init; }
        public (string ItemId, bool Participates) LastParticipation { get; private set; }
        public AcademicRegistration? RecheckedRegistration { get; init; }
        public IReadOnlyList<AcademicKnowledgeCard> KnowledgeCards { get; init; } = [];
        public int ActiveGroupCount { get; set; } = 3;
        public int SnapshotReads { get; private set; }
        public event Action? Changed;
        public Action? DuringSnapshotRead { get; set; }
        public void NotifyChanged() => Changed?.Invoke();
        public AcademicDrawerSnapshot GetSnapshot()
        {
            DuringSnapshotRead?.Invoke();
            SnapshotReads++;
            var time = new DateTimeOffset(2026, 11, 13, 0, 0, 0, TimeSpan.Zero);
            return new(workflow, [], "合成展示", false)
            {
                AllVisibleGroups = Enumerable.Range(0, 39).Select(index => new AcademicDrawerGroup("synthetic-" + index,
                    index == 0 ? GroupName : $"B{index:00} 合成活动与学习交流群")).ToArray(),
                GroupBackgrounds = [new("synthetic-0", GroupName, Summary, [], [], 100_000, 100_000,
                    time.AddMonths(-2), time, time, true) { ModelId = "gpt-6-astra", ReasoningEffort = "xhigh" }],
                GroupBackgroundNotes = new Dictionary<string, string> { ["synthetic-0"] = "合成说明：我是普通同学，开放活动自行选择。" },
                KnowledgeCards = KnowledgeCards,
                GroupMemoryEntries = SavedAnswer is null ? [] : [new("answer:question", "synthetic-0", "question", "你报名了吗？", SavedAnswer, time)],
                GroupBackgroundStatus = "合成数据 · 已读 100,000 条，支持在下方逐群校准。",
                Clarifications = clarifications ?? [new("question", "participation", "activity", "合成活动", "你报名了吗？", "核对参加状态",
                    new("message", "synthetic-0", GroupName, time), "请报名", SavedAnswer is null ? AcademicClarificationStatus.Pending :
                    AcademicClarificationStatus.Answered, SavedAnswer, time, time) { Options = ["未报名", "已报名"] }],
                GroupBackgroundOutcomes =
                [
                    new("synthetic-1", null, new("run", "模型请求超时")),
                    new("synthetic-2", new("snapshot", 12, 12, 1, true, "run"), null)
                ],
                IsBuildingGroupBackgrounds = ActiveGroupCount > 0,
                GroupBackgroundActivity = new(39, "gpt-6-astra", "xhigh", Stopwatch.GetTimestamp())
                {
                    TargetGroupIds = Enumerable.Range(0, 39).Select(index => $"synthetic-{index}").ToHashSet(StringComparer.Ordinal),
                    CompletedGroupIds = new HashSet<string>(StringComparer.Ordinal) { "synthetic-0" },
                    FailedGroupIds = new HashSet<string>(StringComparer.Ordinal) { "synthetic-1" },
                    CompletedGroups = 1,
                    ActiveGroups = new AcademicGroupBackgroundWork[] { new("synthetic-3", "合成群甲", "已保存 0 / 40 条", "阅读本批 40 条消息", Stopwatch.GetTimestamp()),
                        new("synthetic-4", "合成群乙", "12 条消息已读完", "整合 1 个片段", Stopwatch.GetTimestamp()),
                        new("synthetic-5", "合成群丙", "正在打开归档…") }.Take(ActiveGroupCount).ToArray(),
                    Requests = 2, UsageReportedRequests = 1, Usage = new(120, 32, 152)
                }
            };
        }
        public Task EnableAsync(IReadOnlyList<string> groupIds) => Task.CompletedTask;
        public Task EnableCommunityAsync(IReadOnlyList<string> groupIds) => Task.CompletedTask;
        public Task SetPausedAsync(bool paused) => Task.CompletedTask;
        public Task ImportPreviewAsync() => Task.CompletedTask;
        public Task RetryAsync() => Task.CompletedTask;
        public Task RefreshAsync() => Task.CompletedTask;
        public Task RecheckItemAsync(string itemId)
        {
            if (workflow is not null && RecheckedRegistration is { } registration)
                workflow = workflow with { Items = workflow.Items.Select(item => item.Id != itemId ? item :
                    item with { Value = item.Value with { Registration = registration } }).ToArray() };
            return Task.CompletedTask;
        }
        public Task SaveAsync(AcademicDrawerDraft draft)
        {
            LastSavedDraft = draft;
            return Task.CompletedTask;
        }
        public Task SetCompletedAsync(string itemId, bool completed) => Task.CompletedTask;
        public Task ResolveReviewAsync(string itemId, bool accept) => Task.CompletedTask;
        public async Task ResolveScheduleProposalAsync(string itemId, string proposalId, bool accept, AcademicDrawerDraft? correction = null)
        {
            if (BeforeResolveProposal is not null) await BeforeResolveProposal(itemId, proposalId, accept);
            if (workflow is not null)
                workflow = workflow with
                {
                    Items = workflow.Items.Select(item =>
                    {
                        if (item.Id != itemId) return item;
                        var remaining = (item.Value.ScheduleProposals ?? []).Where(entry => entry.Id != proposalId).ToImmutableArray();
                        var reviewed = (item.ReviewedScheduleProposalIds ?? []).Add(proposalId);
                        return item with
                        {
                            Value = item.Value with { ScheduleProposals = remaining.IsEmpty ? null : remaining },
                            ReviewedScheduleProposalIds = reviewed
                        };
                    }).ToArray()
                };
            Changed?.Invoke();
        }
        public async Task RestoreReadItemAsync(string itemId)
        {
            if (BeforeRestore is null) return;
            await BeforeRestore(itemId);
            if (workflow is not null)
                workflow = workflow with { Items = workflow.Items.Select(item => item.Id == itemId
                    ? item with { Disposition = item.ReadReturnDisposition ??
                        (item.CalendarPlacement is null ? AcademicItemDisposition.Pending : AcademicItemDisposition.Held) }
                    : item).ToArray() };
        }

        public Task AcknowledgeSupplementBatchAsync(string itemId, DateTimeOffset batchTime)
        {
            if (workflow is not null)
                workflow = workflow with { Items = workflow.Items.Select(item => item.Id == itemId
                    ? AcademicSupplementBatch.Acknowledge(item, AcademicSupplementBatch.ForItem(item)
                        .Where(batch => batch.AppliedAtUtc == batchTime))
                    : item).ToArray() };
            Changed?.Invoke();
            return Task.CompletedTask;
        }

        public async Task SetItemDispositionAsync(string itemId, AcademicItemDisposition disposition)
        {
            LastDisposition = (itemId, disposition);
            if (BeforeDisposition is null) return;
            await BeforeDisposition(itemId);
            if (workflow is not null)
                workflow = workflow with { Items = workflow.Items.Select(item => item.Id == itemId
                    ? item with { Disposition = disposition } : item).ToArray() };
        }
        public Task SetParticipationAsync(string itemId, bool participate)
        {
            LastParticipation = (itemId, participate);
            if (workflow is not null)
                workflow = workflow with { Items = workflow.Items.Select(item => item.Id != itemId ? item : item with
                {
                    Disposition = participate ? AcademicItemDisposition.Held : AcademicItemDisposition.Read,
                    Participation = participate ? AcademicParticipationDecision.Participating : AcademicParticipationDecision.Declined
                }).ToArray() };
            return Task.CompletedTask;
        }
        public Task SetRegistrationSessionAsync(string itemId, AcademicRegistrationSession session, bool selected)
        {
            if (workflow is not null)
                workflow = workflow with { Items = workflow.Items.Select(item =>
                {
                    if (item.Id != itemId) return item;
                    var id = item.RegistrationSessionId(session);
                    var current = item.ConfirmedRegistrationSessionIds ?? [];
                    return item with { ConfirmedRegistrationSessionIds = selected ? current.Add(id) : current.Remove(id) };
                }).ToArray() };
            return Task.CompletedTask;
        }
        public Task OpenEvidenceAsync(AcademicSource source)
        {
            LastOpenedEvidence = source;
            return Task.CompletedTask;
        }
        public Task<AcademicProfileDiscovery?> DiscoverProfileAsync() => Task.FromResult<AcademicProfileDiscovery?>(null);
        public Task SaveProfileAsync(AcademicProfile profile) => Task.CompletedTask;
        public Task KeepItemAsync(string itemId) => Task.CompletedTask;
        public Task SaveGroupBackgroundSummaryAsync(string groupId, string text, string? expectedVersion)
        {
            SavedSummary = text;
            return Task.CompletedTask;
        }
        public Task AnswerClarificationAsync(string id, string answer)
        {
            Assert.Equal("question", id);
            SavedAnswer = answer;
            return Task.CompletedTask;
        }
    }
}
