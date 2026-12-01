using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using QqAiAssistant.App.Presentation;
using QqAiAssistant.App.Services;
using QqAiAssistant.App.Services.AcademicWorkflow;
using QqAiAssistant.App.Services.LocalAi;
using QqAiAssistant.App.ViewModels;
using QqAiAssistant.Platform.Windows.Storage;
using QqAiAssistant.Search.Catalog;
using QqAiAssistant.Search.Query;

namespace QqAiAssistant.App.Tests.Presentation;

public sealed partial class GroupMemoryManagementRenderTests
{
    private static void AssertMonitorGroupBackgroundRoundTrips()
    {
        const string expectedId = "synthetic-0";
        const string otherId = "synthetic-1";
        const string sameName = "两个群显示相同的名字";
        const string unavailable = "已离开的合成群";
        const string expectedCard = "只应出现在目标群的知识卡。";
        const string otherCard = "另一个同名群的知识卡。";
        var now = DateTimeOffset.UtcNow;
        var source = new SyntheticSource
        {
            ActiveGroupCount = 0,
            KnowledgeCards =
            [
                new("expected", AcademicKnowledgeKind.Overview, expectedCard, expectedId, AcademicKnowledgeOrigin.Manual,
                    AcademicKnowledgeStatus.UserWritten, now, now),
                new("other", AcademicKnowledgeKind.Overview, otherCard, otherId, AcademicKnowledgeOrigin.Manual,
                    AcademicKnowledgeStatus.UserWritten, now, now)
            ]
        };
        using var vm = new MainWindowViewModel(new LocalMessageQueryService(new InMemoryMessageCatalog()),
            [new(otherId, sameName), new(expectedId, sameName)],
            new(now.AddDays(-7), now, TimeZoneInfo.Utc));
        var hub = new ModelActivityHub();
        var scope = Enumerable.Range(1, 8).ToDictionary(index => $"extra-{index}", index => $"派生测试群 {index}");
        scope.Add(otherId, sameName);
        scope.Add(expectedId, sameName);
        scope.Add("missing-group", unavailable);
        var request = new AiRequest("gpt-6.1-terra", "测试群资料定位", [])
        {
            GroupBackgroundScope = scope,
            DynamicContextMemory = string.Join("\n", scope.Select(group =>
                JsonSerializer.Serialize(new { group_id = group.Key, group_name = group.Value, derived_group_background = "模型输入中的背景快照。" })))
        };
        using var call = hub.BeginCall(TokenAuditProvider.CodexCli, request, request.ModelId, "medium",
            1200, 430, 200, null, false, true, CancellationToken.None, out _);
        var window = new MainWindow
        {
            DataContext = vm,
            Width = 1280,
            Height = 820,
            WindowStartupLocation = WindowStartupLocation.Manual,
            Left = -10000,
            Top = -10000,
            ShowInTaskbar = false,
            ShowActivated = false
        };

        try
        {
            window.ConfigureAcademicDrawer(source);
            window.ConfigureModelMonitor(hub);
            window.Show();
            var memory = Assert.IsType<GroupMemoryManagementView>(window.FindName("GroupMemoryManagement"));
            Drain(memory.RefreshTask);
            window.OpenModelMonitor();
            FinishMonitorTransition();

            var monitor = Assert.IsType<ModelMonitorView>(window.FindName("ModelMonitorPanel"));
            var selection = new MonitorSelection(MonitorSelectionKind.Material, Material: ModelMaterialKind.GroupBackground);
            var detail = monitor.OpenDetail(selection);
            FinishMonitorTransition();
            var list = Assert.IsType<StackPanel>(detail.FindName("MaterialGroupBackgroundHost"));
            var inspector = Assert.IsType<ScrollViewer>(detail.FindName("MonitorInspectorScroll"));
            var missing = FindButton(list, "missing-group");
            missing.BringIntoView();
            Update();
            ModelMonitorSourceRowsTests.ActivateAtLabel(window, missing, unavailable);
            Update();
            Assert.True(window.IsModelMonitorOpen);
            Assert.False(vm.IsMemoryManagementVisible);
            Assert.Contains(unavailable, Assert.IsType<TextBlock>(monitor.FindName("ActionNoticeText")).Text, StringComparison.Ordinal);

            var target = FindButton(list, expectedId);
            var raw = Assert.IsType<Expander>(detail.FindName("MaterialRawExpander"));
            raw.IsExpanded = true;
            target.BringIntoView();
            Update();
            var originalOffset = inspector.VerticalOffset;
            Assert.True(originalOffset > 0);
            ModelMonitorSourceRowsTests.ActivateAtLabel(window, target, sameName);
            Update();
            Assert.False(window.IsModelMonitorOpen);
            Assert.True(vm.IsMemoryManagementVisible);
            Assert.Equal(expectedId, vm.SelectedMemoryGroupId);
            Assert.Equal(1, Assert.IsType<TabControl>(window.FindName("MemoryManagementTabs")).SelectedIndex);
            var state = Assert.IsType<GroupMemoryManagementState>(Assert.IsType<Grid>(memory.FindName("MemoryRoot")).DataContext);
            Assert.Equal(expectedId, state.SelectedGroup?.GroupId);
            Assert.Contains("合成事项 1", state.SelectedBackground?.Draft ?? "", StringComparison.Ordinal);
            var cards = Assert.IsType<KnowledgeCardsView>(memory.FindName("GroupKnowledge"));
            Assert.Contains(Descendants(cards).OfType<TextBlock>(), block => LinkText.GetText(block) == expectedCard);
            Assert.DoesNotContain(Descendants(cards).OfType<TextBlock>(), block => LinkText.GetText(block) == otherCard);

            vm.Groups.Single(group => group.GroupId == expectedId).IsBulkSelectionIgnored = true;
            Update();
            Assert.Null(vm.SelectedMemoryGroupId);
            Assert.Null(state.SelectedGroup);
            var hint = Assert.IsType<TextBlock>(memory.FindName("GroupSelectionHint"));
            Assert.True(hint.IsVisible);
            Assert.Contains(sameName, hint.Text, StringComparison.Ordinal);

            var returnButton = Assert.IsType<Button>(window.FindName("MemoryMonitorReturnButton"));
            Assert.True(returnButton.IsVisible);
            returnButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent, returnButton));
            FinishMonitorTransition();
            Assert.True(window.IsModelMonitorOpen);
            Assert.False(vm.IsMemoryManagementVisible);
            Assert.True(detail.IsVisible);
            Assert.True(raw.IsExpanded);
            Assert.Same(target, FindButton(list, expectedId));
            Assert.Equal(originalOffset, inspector.VerticalOffset, 2);

            VerifyDemo("dual", "健雄自习室=新教202/204", "智c=智能计算C语言");
            VerifyDemo("split3", "健雄自习室=新教202/204");

            void VerifyDemo(string scenario, params string[] expectedCards)
            {
                monitor.SelectDemoScenario(scenario);
                var demoDetail = monitor.OpenDetail(selection);
                FinishMonitorTransition();
                var demoList = Assert.IsType<StackPanel>(demoDetail.FindName("MaterialGroupBackgroundHost"));
                var demoTarget = FindButton(demoList, "demo-jx");
                var demoGroup = Assert.IsType<ModelMonitorGroupBackgroundTarget>(demoTarget.Tag);
                demoTarget.BringIntoView();
                Update();
                ModelMonitorSourceRowsTests.ActivateAtLabel(window, demoTarget, demoGroup.GroupName);
                FinishMonitorTransition();
                var preview = Assert.IsType<ModelMonitorDemoGroupBackground>(window.FindName("ModelMonitorDemoGroupBackgroundPanel"));
                Assert.True(preview.IsVisible);
                Assert.False(demoDetail.IsVisible);
                Assert.False(vm.IsMemoryManagementVisible);
                Assert.Equal("测试模式 · 模拟群记忆", Assert.IsType<TextBlock>(preview.FindName("DemoGroupBackgroundModeLabel")).Text);
                Assert.Equal(demoGroup.GroupName, Assert.IsType<TextBlock>(preview.FindName("DemoGroupBackgroundGroupName")).Text);
                Assert.Equal("2026级健雄书院官方通知群", Assert.IsType<TextBlock>(preview.FindName("DemoGroupBackgroundText")).Text);
                Assert.Equal(expectedCards.Order(StringComparer.Ordinal),
                    Assert.IsType<ItemsControl>(preview.FindName("DemoGroupKnowledgeCards")).Items.Cast<string>().Order(StringComparer.Ordinal));

                var demoReturn = Assert.IsType<Button>(preview.FindName("DemoGroupBackgroundReturnButton"));
                demoReturn.RaiseEvent(new RoutedEventArgs(Button.ClickEvent, demoReturn));
                FinishMonitorTransition();
                Assert.True(monitor.IsDemoMode);
                Assert.True(demoDetail.IsVisible);
                Assert.False(preview.IsVisible);
                Assert.Same(demoTarget, FindButton(demoList, "demo-jx"));
            }
        }
        finally { window.Close(); }

        static Button FindButton(Panel host, string groupId) =>
            Assert.Single(Descendants(host).OfType<Button>(),
                button => button.Tag is ModelMonitorGroupBackgroundTarget target && target.GroupId == groupId);

        void Update()
        {
            window.UpdateLayout();
            window.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
        }

        void FinishMonitorTransition()
        {
            if (SystemParameters.ClientAreaAnimation)
            {
                var frame = new DispatcherFrame();
                var timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(460) };
                timer.Tick += (_, _) => frame.Continue = false;
                timer.Start();
                try { Dispatcher.PushFrame(frame); }
                finally { timer.Stop(); }
            }
            Update();
        }
    }
}
