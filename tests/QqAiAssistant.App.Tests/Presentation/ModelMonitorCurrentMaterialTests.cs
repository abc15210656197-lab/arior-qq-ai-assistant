using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using QqAiAssistant.App.Presentation;
using QqAiAssistant.App.Services;
using QqAiAssistant.App.Services.Harness;
using QqAiAssistant.App.Services.LocalAi;
using QqAiAssistant.Platform.Windows.Storage;

namespace QqAiAssistant.App.Tests.Presentation;

public sealed partial class GroupMemoryManagementRenderTests
{
    [Fact]
    public void MonitorQqSources_follow_active_calls_across_parallel_calls_idle_and_new_arrangement() => host.Run(() =>
    {
        var hub = new ModelActivityHub();
        var monitor = new ModelMonitorView();
        (string GroupId, string[] MessageIds)? openedSource = null;
        monitor.Configure(hub, null, null, openInboxBatch: (id, messages) => openedSource = (id, messages.ToArray()));
        WithCurrentMaterialWindow(monitor, () =>
        {
            using var first = BeginCurrentMaterialCall(hub, "group-a", "测试甲群", "a1");
            var detail = monitor.OpenDetail(new MonitorSelection(MonitorSelectionKind.Material, Material: ModelMaterialKind.QqMessages));
            var rows = DetailPart<StackPanel>(detail, "MaterialQqGroupsHost");
            var history = DetailPart<Button>(detail, "CallHistoryButton");
            var subtitle = DetailPart<TextBlock>(detail, "FocusSubtitleText");
            Assert.True(PumpMonitorMotionUntil(() => rows.Children.Count == 1));
            ExpectQqGroups(rows, "group-a");
            Assert.Contains("当前各任务", subtitle.Text);

            using var second = BeginCurrentMaterialCall(hub, "group-b", "测试乙群", "b1", "b2");
            Assert.True(PumpMonitorMotionUntil(() => rows.Children.Count == 2));
            var secondGroup = Assert.Single(rows.Children.OfType<Button>(),
                row => row.Tag is ModelActivityQqMessageGroup group && group.GroupId == "group-b");
            ClickCurrentMaterialButton(secondGroup);
            var opened = Assert.IsType<(string GroupId, string[] MessageIds)>(openedSource);
            Assert.Equal("group-b", opened.GroupId);
            Assert.Equal(new[] { "b1", "b2" }, opened.MessageIds);

            FinishCurrentMaterialCall(first);
            Assert.True(PumpMonitorMotionUntil(() => rows.Children.Count == 1));
            ExpectQqGroups(rows, "group-b");
            Assert.Equal(Visibility.Collapsed, history.Visibility);
            FinishCurrentMaterialCall(second);
            Assert.True(PumpMonitorMotionUntil(() => rows.Children.Count == 0 && history.Visibility == Visibility.Visible));
            Assert.Equal("查看上次调用", history.Content);
            ClickCurrentMaterialButton(history);
            ExpectQqGroups(rows, "group-b");
            Assert.Contains("已结束", subtitle.Text);

            monitor.Visibility = Visibility.Collapsed;
            var arrangementRequest = new AiRequest("test", "编排当前发现",
                [new("finding", "当前派生发现")], AiEvidenceKind.DerivedSummary)
                { FullReadResponse = FullReadResponseKind.Arrangement };
            using var arrangement = BeginCurrentMaterialCall(hub, arrangementRequest);
            monitor.Visibility = Visibility.Visible;
            Assert.True(PumpMonitorMotionUntil(() => rows.Children.Count == 0 && history.Visibility == Visibility.Collapsed));
            Assert.Contains("主对话", subtitle.Text);

            using var third = BeginCurrentMaterialCall(hub, "group-c", "测试丙群", "c1");
            Assert.True(PumpMonitorMotionUntil(() => rows.Children.Count == 1));
            ExpectQqGroups(rows, "group-c");
        });
    });

    [Theory]
    [InlineData(ModelMaterialKind.QqMessages)]
    [InlineData(ModelMaterialKind.Images)]
    public void Monitor_fixed_call_and_aggregate_attachment_panels_do_not_resurface_completed_inputs(ModelMaterialKind kind) => host.Run(() =>
    {
        var hub = new ModelActivityHub();
        var monitor = new ModelMonitorView();
        monitor.Configure(hub, null, null);
        WithCurrentMaterialWindow(monitor, () =>
        {
            const string oldGroup = "old-group";
            var source = new AiSourceMetadata("上一轮测试群", "测试同学", DateTimeOffset.UnixEpoch,
                [new("测试附件", null, "image", 0)]) { GroupId = oldGroup };
            using var image = CreateCurrentMaterialImage(new(oldGroup, source.GroupDisplayName, "old-message"));
            using var previous = BeginCurrentMaterialCall(hub,
                new AiRequest("test", "上一轮测试调用", [new("old-message", "测试消息", Metadata: source)]), [image]);
            var call = Assert.Single(hub.GetSnapshot().ActiveCalls);
            var material = Assert.Single(call.Materials, material => material.Kind == kind);
            var isPinned = kind == ModelMaterialKind.QqMessages;
            var sources = isPinned ? material.QqMessageGroups : material.ImageSourceGroups;
            Assert.Equal(oldGroup, Assert.Single(sources).GroupId);

            // Each case uses a single pane so the responsive orbit layout cannot retire the panel under test.
            var detail = monitor.OpenDetail(new MonitorSelection(MonitorSelectionKind.Material, Material: kind,
                CallId: isPinned ? previous.CallId : null));
            var rows = DetailPart<StackPanel>(detail, "MaterialQqGroupsHost");
            var history = DetailPart<Button>(detail, "CallHistoryButton");
            var subtitle = DetailPart<TextBlock>(detail, "FocusSubtitleText");
            var meta = DetailPart<TextBlock>(detail, "FocusMetaText");
            Assert.True(PumpMonitorMotionUntil(() => rows.Children.Count == 1));
            ExpectQqGroups(rows, oldGroup);
            if (!isPinned) Assert.Contains("占本轮输入", meta.Text);

            FinishCurrentMaterialCall(previous);
            Assert.True(PumpMonitorMotionUntil(() => rows.Children.Count == 0 && history.Visibility == Visibility.Visible));
            Assert.Equal(isPinned ? "查看已结束调用" : "查看上次调用", history.Content);
            Assert.Empty(meta.Text);

            ClickCurrentMaterialButton(history);
            ExpectQqGroups(rows, oldGroup);
            Assert.Contains("已结束", subtitle.Text);
            using var current = BeginCurrentMaterialCall(hub, "new-group", "本轮测试群", "new-message");
            Assert.True(PumpMonitorMotionUntil(() => rows.Children.Count == 0 && history.Visibility == Visibility.Collapsed));
            Assert.Empty(meta.Text);
            if (isPinned) Assert.Equal("所选调用已结束", subtitle.Text);
        });
    });

    [Fact]
    public void Monitor_inline_image_source_reuses_disclosure_but_rebinds_exact_message_and_removes_local_image_link() => host.Run(() =>
    {
        var hub = new ModelActivityHub();
        var monitor = new ModelMonitorView();
        (string GroupId, string[] MessageIds)? openedSource = null;
        monitor.Configure(hub, null, null, openInboxBatch: (id, messages) => openedSource = (id, messages.ToArray()));
        WithCurrentMaterialWindow(monitor, () =>
        {
            var request = new AiRequest("test", "总结材料",
                [new("text", "始终相同的文字材料") { QqMessageSources = [new("text-group", "测试文字群", "msg-text")] }]);
            using var oldImage = CreateCurrentMaterialImage(new("image-group", "测试图片群", "old-image"));
            using var oldCall = BeginCurrentMaterialCall(hub, request, [oldImage]);
            var planet = monitor.OpenDetail(new MonitorSelection(MonitorSelectionKind.Planet, Planet: ModelPlanetKind.Chat));
            var materials = DetailPart<StackPanel>(planet, "MaterialsListHost");
            Assert.True(PumpMonitorMotionUntil(() => FindInlineImageCard(materials) is not null));
            var imageCard = Assert.IsType<StackPanel>(FindInlineImageCard(materials));
            var detailBox = Assert.IsType<StackPanel>(imageCard.Children.OfType<Border>().Single().Child);
            var sourceRows = Assert.Single(detailBox.Children.OfType<StackPanel>());
            var toggle = Assert.Single(imageCard.Children.OfType<DockPanel>());
            toggle.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Left)
                { RoutedEvent = UIElement.MouseLeftButtonUpEvent });
            var sourceRow = Assert.Single(sourceRows.Children.OfType<Button>());
            ClickCurrentMaterialButton(sourceRow);
            Assert.Equal(new[] { "old-image" }, Assert.IsType<(string GroupId, string[] MessageIds)>(openedSource).MessageIds);

            // The same image can be posted again. Keep the submitted image bytes and display text constant
            // so the monitor takes the path that preserves the currently expanded card.
            monitor.Visibility = Visibility.Collapsed;
            FinishCurrentMaterialCall(oldCall);
            using var newImage = CreateCurrentMaterialImage(new("image-group", "测试图片群", "new-image"));
            using var next = BeginCurrentMaterialCall(hub, request, [newImage]);
            monitor.Visibility = Visibility.Visible;
            Assert.True(PumpMonitorMotionUntil(() =>
                sourceRow.Tag is ModelActivityQqMessageGroup group && group.MessageIds.Contains("new-image")));
            Assert.Same(imageCard, FindInlineImageCard(materials));
            Assert.Same(sourceRow, Assert.Single(sourceRows.Children.OfType<Button>()));
            ClickCurrentMaterialButton(sourceRow);
            var opened = Assert.IsType<(string GroupId, string[] MessageIds)>(openedSource);
            Assert.Equal("image-group", opened.GroupId);
            Assert.Equal(new[] { "new-image" }, opened.MessageIds);

            monitor.Visibility = Visibility.Collapsed;
            FinishCurrentMaterialCall(next);
            using var localImage = CreateCurrentMaterialImage(null);
            using var local = BeginCurrentMaterialCall(hub, request, [localImage]);
            monitor.Visibility = Visibility.Visible;
            Assert.True(PumpMonitorMotionUntil(() => sourceRows.Visibility == Visibility.Collapsed));
            Assert.Same(imageCard, FindInlineImageCard(materials));
            Assert.Empty(sourceRows.Children);
        });
    });

    private static StackPanel? FindInlineImageCard(StackPanel materials) =>
        materials.Children.OfType<Border>().Select(card => card.Child).OfType<StackPanel>()
            .FirstOrDefault(card => card.Children.OfType<DockPanel>().Any(row => row.Children.OfType<StackPanel>()
                .SelectMany(stack => stack.Children.OfType<TextBlock>()).Any(label => label.Text == "图片附件")));

    private static HarnessImageAsset CreateCurrentMaterialImage(AiQqMessageSource? source)
    {
        var id = new string('a', 64);
        return new HarnessImageAsset(id, $"attachment_{id}_1", "image/png", new byte[16], 30) { QqSource = source };
    }

    private static void WithCurrentMaterialWindow(ModelMonitorView monitor, Action scenario)
    {
        var window = new Window
        {
            Content = monitor,
            Width = 1300,
            Height = 850,
            Left = -10000,
            Top = -10000,
            WindowStartupLocation = WindowStartupLocation.Manual,
            ShowInTaskbar = false,
            ShowActivated = false
        };
        try
        {
            window.Show();
            scenario();
        }
        finally
        {
            window.Close();
            monitor.Detach();
        }
    }

    private static T DetailPart<T>(ModelMonitorDetails detail, string name) where T : class =>
        Assert.IsType<T>(detail.FindName(name));

    private static void ClickCurrentMaterialButton(Button button) =>
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent, button));

    private static void ExpectQqGroups(StackPanel rows, params string[] ids) =>
        Assert.Equal(ids, rows.Children.OfType<Button>()
            .Select(row => Assert.IsType<ModelActivityQqMessageGroup>(row.Tag).GroupId));

    private static ModelActivityLease BeginCurrentMaterialCall(ModelActivityHub hub, string groupId, string groupName,
        params string[] messageIds) =>
        BeginCurrentMaterialCall(hub, new AiRequest("test", "总结当前材料", messageIds.Select(id =>
            new AiEvidence(id, "测试原消息") { QqMessageSources = [new(groupId, groupName, id)] }).ToArray()));

    private static ModelActivityLease BeginCurrentMaterialCall(ModelActivityHub hub, AiRequest request,
        IReadOnlyList<HarnessImageAsset>? images = null) =>
        hub.BeginCall(TokenAuditProvider.CodexCli, request, request.ModelId, null, 3000, 300, 200, images,
            false, false, default, out _);

    private static void FinishCurrentMaterialCall(ModelActivityLease lease) =>
        lease.CompleteSucceeded(new AiCompletion("完成", AiCompletionStatus.Completed, "stop"));
}
