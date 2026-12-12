using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using QqAiAssistant.App.Presentation;
using QqAiAssistant.App.Services;
using QqAiAssistant.App.Services.Attachments;
using QqAiAssistant.App.Services.Harness;
using QqAiAssistant.App.Services.LocalAi;
using QqAiAssistant.App.ViewModels;
using QqAiAssistant.Contracts.Messages;
using QqAiAssistant.Platform.Windows.Storage;
using QqAiAssistant.Search.Authorization;
using QqAiAssistant.Search.Catalog;
using QqAiAssistant.Search.Query;

namespace QqAiAssistant.App.Tests.Presentation;

public sealed partial class GroupMemoryManagementRenderTests
{
    [Fact]
    public void Reading_lanes_keep_their_names_across_handoffs_and_only_display_current_call_materials()
    {
        var hub = new ModelActivityHub();
        using var reader = hub.BeginCall(TokenAuditProvider.CodexCli, new AiRequest("test", "读取", []),
            "test", null, 100, 0, 0, null, false, false, CancellationToken.None, out _);
        var first = Assert.Single(hub.GetSnapshot().ActiveCalls);
        var second = first with { CallId = "replacement" };
        var unrelated = first with { CallId = "other-chat" };

        var before = Project(first);
        var gap = Project(null);
        var after = Project(second);
        Assert.Equal(before.Select(p => p.NodeKey), after.Select(p => p.NodeKey));
        Assert.Equal(before.Select(p => p.Name), gap.Select(p => p.Name));
        Assert.Equal("主对话 2", before[1].Name);
        Assert.Equal(first.CallId, before[1].CallId);
        Assert.True(before[1].IsActive);
        Assert.False(gap[1].IsActive);
        Assert.False(gap[1].IsEnabled);
        Assert.Null(gap[1].CallId);
        Assert.Empty(gap[1].Materials);
        Assert.Equal("等待下一批", gap[1].SubLabel);
        Assert.Equal(second.CallId, after[1].CallId);
        Assert.Same(second.Materials, after[1].Materials);
        Assert.All(after.Take(3), node => Assert.True(node.IsReadingLane));
        Assert.False(after[3].IsReadingLane);
        Assert.Equal(unrelated.CallId, after[3].CallId);

        List<MonitorPlanetVisualState> Project(ModelActivityCallSnapshot? occupant)
        {
            ModelActivityCallSnapshot[] active = occupant is null ? [unrelated] : [unrelated, occupant];
            var snapshot = hub.GetSnapshot() with
            {
                ActiveCalls = active,
                ReadLanes = [new("run:1", 1, null), new("run:2", 2, occupant?.CallId), new("run:3", 3, null)]
            };
            var result = new List<MonitorPlanetVisualState>();
            ModelMonitorView.AppendReadingLaneVisuals(result, snapshot, active);
            return result;
        }
    }

    [Fact]
    public void ModelMonitorLiveChat_reopens_during_a_provider_call_a_reading_gap_and_arrangement() => host.Run(() =>
    {
        const string groupId = "10001";
        var start = DateTimeOffset.Parse("2026-10-12T00:00:00Z");
        var messages = Enumerable.Range(0, 8).Select(index =>
        {
            var time = start.AddMinutes(index + 1);
            return new CanonicalMessage(MessageIdentity.CreateStableNative(groupId, $"monitor-{index}"),
                groupId, "合成课程群", "synthetic-student", "合成同学", time, time, time,
                [new MessageElement(0, MessageElementKind.Text, new string((char)('a' + index), 2_000))]);
        }).ToArray();
        var store = new MonitorChatStore(messages);
        var session = new MonitorChatSession();
        var hub = new ModelActivityHub();
        var client = new MonitorChatClient(hub);
        var betweenSegments = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var continueReading = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var requestNumber = 0;
        var fullRead = new FullReadAiService(client, new FullReadPlanner(session.ScopeManager, store, inputByteBudget: 32_000),
            async token =>
            {
                if (Interlocked.Increment(ref requestNumber) != 2) return;
                betweenSegments.TrySetResult();
                await continueReading.Task.WaitAsync(token);
            });
        using var viewModel = new MainWindowViewModel(new LocalMessageQueryService(store),
            [new GroupOptionViewModel(groupId, "合成课程群")],
            new TimeRangeViewModel(start, start.AddDays(1), TimeZoneInfo.Utc, allowSampleFallback: false),
            liveSession: session, confirmAiScope: _ => true, autoAuthorizeSelectedScope: true,
            aiClient: client, aiEvidenceBuilder: new LocalAiEvidenceBuilder(session.ScopeManager, store), fullReadAiService: fullRead);
        var window = new MainWindow
        {
            DataContext = viewModel,
            WindowStartupLocation = WindowStartupLocation.Manual,
            Left = -10000,
            Top = -10000,
            Width = 1280,
            Height = 800,
            ShowInTaskbar = false,
            ShowActivated = false
        };

        try
        {
            window.ConfigureModelMonitor(hub);
            window.Show();
            viewModel.Groups[0].IsSelected = true;
            viewModel.AiQuestion = "课程的具体要求是什么？";
            AsInApplication(() => viewModel.ConnectAiModelCommand.Execute(null));
            Assert.True(PumpMonitorMotionUntil(() => viewModel.CanAskAi, 10_000), viewModel.AiRuntimeStatus);

            var capsule = Assert.IsType<Button>(window.FindName("ModelMonitorCapsuleButton"));
            var surface = Assert.IsType<Grid>(window.FindName("ModelMonitorHost"));
            var monitor = Assert.IsType<ModelMonitorView>(window.FindName("ModelMonitorPanel"));
            var close = Assert.IsType<Button>(monitor.FindName("HeaderCloseButton"));
            var canvas = Assert.IsType<ModelMonitorCanvas>(monitor.FindName("OrbitCanvas"));
            var header = Assert.IsType<TextBlock>(monitor.FindName("HeaderSummaryText"));
            var chat = Assert.IsType<TextBlock>(monitor.FindName("ChatStatusSummary"));

            AsInApplication(() => viewModel.AskAiCommand.Execute(null));
            Assert.True(PumpMonitorMotionUntil(() => client.FirstRequest.Task.IsCompleted, 10_000), viewModel.AiRuntimeStatus);
            var providerCallId = client.FirstRequest.Task.GetAwaiter().GetResult();
            Assert.Contains(hub.GetSnapshot().ActiveCalls, call => call.CallId == providerCallId && call.Planet == ModelPlanetKind.Chat);
            Click(capsule);
            AssertWorking("首段模型调用");
            Click(close);
            Assert.True(PumpMonitorMotionUntil(() => surface.Visibility == Visibility.Collapsed));

            client.ContinueFirstRequest.TrySetResult();
            Assert.True(PumpMonitorMotionUntil(() => betweenSegments.Task.IsCompleted, 10_000), viewModel.AiRuntimeStatus);
            Assert.True(PumpMonitorMotionUntil(() => viewModel.AiStageLabel.Contains("连接模型", StringComparison.Ordinal)));
            Assert.True(viewModel.ShowFullReadProgress);
            Assert.Equal("已发送至第 1 批", viewModel.FullReadDispatchedBatchText);
            Assert.Equal("已解析附件 0 个", viewModel.FullReadParsedAttachmentText);
            Assert.DoesNotContain(hub.GetSnapshot().ActiveCalls, call => call.CallId == providerCallId);
            Click(capsule);
            AssertWorking("分段之间");
            Assert.Contains("连接", chat.Text, StringComparison.Ordinal);

            continueReading.TrySetResult();
            Assert.True(PumpMonitorMotionUntil(() => client.Arranging.Task.IsCompleted, 10_000), viewModel.AiRuntimeStatus);
            Assert.True(PumpMonitorMotionUntil(() => viewModel.AiStageLabel.Contains("整理主题", StringComparison.Ordinal)));
            AssertWorking("整理主题");
            Assert.True(PumpMonitorMotionUntil(() => chat.Text.Contains("整理", StringComparison.Ordinal)), chat.Text);
            Click(close);
            Assert.True(PumpMonitorMotionUntil(() => surface.Visibility == Visibility.Collapsed));
            Click(capsule);
            AssertWorking("整理主题时再次进入");
            Assert.Contains("整理", chat.Text, StringComparison.Ordinal);

            client.ContinueArrangement.TrySetResult();
            Assert.True(PumpMonitorMotionUntil(() => !viewModel.AskAiCommand.IsRunning && !viewModel.HasActiveQuestion &&
                canvas.ActivePlanetNodeCount == 0, 10_000), viewModel.AiRuntimeStatus);
            Assert.Single(viewModel.ChatTurns);
            Assert.Empty(hub.GetSnapshot().ActiveCalls);
            Assert.DoesNotContain("进行中", header.Text, StringComparison.Ordinal);

            void AssertWorking(string phase)
            {
                Assert.True(viewModel.HasActiveQuestion, phase);
                Assert.True(window.IsModelMonitorOpen, phase);
                Assert.True(PumpMonitorMotionUntil(() => canvas.ActivePlanetNodeCount == 1 &&
                    header.Text.Contains("进行中 1", StringComparison.Ordinal)), $"{phase} | {header.Text} | {chat.Text}");
            }
        }
        finally
        {
            client.ContinueFirstRequest.TrySetResult();
            continueReading.TrySetResult();
            client.ContinueArrangement.TrySetResult();
            if (viewModel.HasActiveQuestion) AsInApplication(() => viewModel.CancelAiCommand.Execute(null));
            PumpMonitorMotionUntil(() => !viewModel.HasActiveQuestion, 10_000);
            window.Close();
        }

        static void Click(Button button) => AsInApplication(() => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent, button)));
    });

    [Fact]
    public void ModelMonitorLiveChat_docks_local_materials_only_during_their_current_preparation() => host.Run(() =>
    {
        const string groupId = "10001";
        var start = DateTimeOffset.Parse("2026-10-12T00:00:00Z");
        var time = start.AddMinutes(1);
        var store = new MonitorChatStore(
        [
            new CanonicalMessage(MessageIdentity.CreateStableNative(groupId, "monitor-local-stage"),
                groupId, "合成课程群", "synthetic-student", "合成同学", time, time, time,
                [new MessageElement(0, MessageElementKind.Text, "Synthetic archive message")])
        ]);
        var firstCheck = new TaskCompletionSource<ArchiveRangeReadiness>(TaskCreationOptions.RunContinuationsAsynchronously);
        var retryCheck = new TaskCompletionSource<ArchiveRangeReadiness>(TaskCreationOptions.RunContinuationsAsynchronously);
        var checkCount = 0;
        var session = new MonitorChatSession(token =>
            (Interlocked.Increment(ref checkCount) == 1 ? firstCheck : retryCheck).Task.WaitAsync(token));
        var hub = new ModelActivityHub();
        var client = new MonitorPictureChatClient(hub);
        var preparingImage = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var viewModel = new MainWindowViewModel(new LocalMessageQueryService(store),
            [new GroupOptionViewModel(groupId, "合成课程群")],
            new TimeRangeViewModel(start, start.AddDays(1), TimeZoneInfo.Utc, allowSampleFallback: false),
            liveSession: session, confirmAiScope: _ => true, autoAuthorizeSelectedScope: true,
            aiClient: client, aiEvidenceBuilder: new LocalAiEvidenceBuilder(session.ScopeManager, store),
            fullReadAiService: new FullReadAiService(client, new FullReadPlanner(session.ScopeManager, store)));
        viewModel.ConfigureAttachmentWorkspace(new MonitorAttachmentWorkspace());
        viewModel.ConfigureHarnessImagePreparation(async (_, token) =>
        {
            preparingImage.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            return [];
        });
        var window = new MainWindow
        {
            DataContext = viewModel,
            WindowStartupLocation = WindowStartupLocation.Manual,
            Left = -10000,
            Top = -10000,
            Width = 1280,
            Height = 800,
            ShowInTaskbar = false,
            ShowActivated = false
        };

        try
        {
            window.ConfigureModelMonitor(hub);
            window.Show();
            viewModel.Groups[0].IsSelected = true;
            Assert.True(viewModel.AddPreparedAttachment(new AttachmentDocumentInfo(new string('B', 64),
                "合成图.png", "png", 1, 0, true, "文字识别待完成", IsStatusOnly: true)));
            viewModel.AiQuestion = "结合群里记录和附图，回答课程要求是什么。";
            AsInApplication(() => viewModel.ConnectAiModelCommand.Execute(null));
            Assert.True(PumpMonitorMotionUntil(() => viewModel.CanAskAi, 10_000), viewModel.AiRuntimeStatus);

            var capsule = Assert.IsType<Button>(window.FindName("ModelMonitorCapsuleButton"));
            var surface = Assert.IsType<Grid>(window.FindName("ModelMonitorHost"));
            var monitor = Assert.IsType<ModelMonitorView>(window.FindName("ModelMonitorPanel"));
            var close = Assert.IsType<Button>(monitor.FindName("HeaderCloseButton"));
            var canvas = Assert.IsType<ModelMonitorCanvas>(monitor.FindName("OrbitCanvas"));
            var chat = Assert.IsType<TextBlock>(monitor.FindName("ChatStatusSummary"));

            Click(capsule);
            Assert.True(PumpMonitorMotionUntil(() => canvas.ActualWidth > 300 && canvas.IsVisible));
            canvas.SettleLayoutForTest();
            var qqHome = Positions(ModelMaterialKind.QqMessages).Material;
            var imageHome = Positions(ModelMaterialKind.Images).Material;
            Click(close);
            Assert.True(PumpMonitorMotionUntil(() => surface.Visibility == Visibility.Collapsed));

            using var otherChat = hub.BeginCall(TokenAuditProvider.CodexCli, new AiRequest("test", "另一条合成提问", []),
                "test", null, 100, 0, 0, null, false, false, CancellationToken.None, out _);
            AsInApplication(() => viewModel.AskAiCommand.Execute(null));
            Assert.True(PumpMonitorMotionUntil(() => Volatile.Read(ref checkCount) == 1, 10_000));
            Click(capsule);
            AssertLocalStage("发送前补查", ModelMaterialKind.QqMessages, imageHome, ModelMaterialKind.Images);

            firstCheck.TrySetResult(new ArchiveRangeReadiness(false, []));
            Assert.True(PumpMonitorMotionUntil(() => viewModel.CanContinueWithArchived && chat.Text == "等待补查选择", 10_000));
            canvas.SettleLayoutForTest();
            Assert.Equal(qqHome, Positions(ModelMaterialKind.QqMessages).Material);
            Assert.Equal(imageHome, Positions(ModelMaterialKind.Images).Material);

            AsInApplication(() => viewModel.RetrySyncFromNoticeCommand.Execute(null));
            Assert.True(PumpMonitorMotionUntil(() => Volatile.Read(ref checkCount) == 2, 10_000));
            AssertLocalStage("发送前补查", ModelMaterialKind.QqMessages, imageHome, ModelMaterialKind.Images);
            Click(close);
            Assert.True(PumpMonitorMotionUntil(() => surface.Visibility == Visibility.Collapsed));

            retryCheck.TrySetResult(ArchiveRangeReadiness.Ready);
            Assert.True(PumpMonitorMotionUntil(() => preparingImage.Task.IsCompleted, 10_000), viewModel.AiRuntimeStatus);
            Click(capsule);
            AssertLocalStage("准备附加图片", ModelMaterialKind.Images, qqHome, ModelMaterialKind.QqMessages);
            Assert.Single(hub.GetSnapshot().ActiveCalls, call => call.CallId == otherChat.CallId);
            Assert.False(client.FirstRequest.Task.IsCompleted);

            AsInApplication(() => viewModel.CancelAiCommand.Execute(null));
            Assert.True(PumpMonitorMotionUntil(() => !viewModel.HasActiveQuestion && canvas.ActivePlanetNodeCount == 1, 10_000));
            canvas.SettleLayoutForTest();
            Assert.Equal(qqHome, Positions(ModelMaterialKind.QqMessages).Material);
            Assert.Equal(imageHome, Positions(ModelMaterialKind.Images).Material);

            (Point Planet, Point Material) Positions(ModelMaterialKind kind) =>
                canvas.GetNodePositions(ModelPlanetKind.Chat, kind);

            void AssertLocalStage(string label, ModelMaterialKind docked, Point otherHome, ModelMaterialKind other)
            {
                Assert.True(PumpMonitorMotionUntil(() => chat.Text == label && canvas.ActivePlanetNodeCount == 2), chat.Text);
                canvas.SettleLayoutForTest();
                var orbit = canvas.GetMaterialDock(docked)?.Orbit;
                Assert.NotNull(orbit);
                Assert.Equal(2, orbit.HostCount);
                var (_, material) = Positions(docked);
                Assert.Contains(orbit.Samples, point => (point - material).Length <= orbit.SampleError);
                Assert.Null(canvas.GetMaterialDock(other));
                Assert.Equal(otherHome, Positions(other).Material);
            }
        }
        finally
        {
            if (viewModel.HasActiveQuestion) AsInApplication(() => viewModel.CancelAiCommand.Execute(null));
            PumpMonitorMotionUntil(() => !viewModel.HasActiveQuestion, 10_000);
            window.Close();
        }

        static void Click(Button button) => AsInApplication(() => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent, button)));
    });

    private sealed class MonitorChatStore(IReadOnlyList<CanonicalMessage> messages) : IMessageQueryStore
    {
        public IReadOnlyList<CanonicalMessage> SnapshotMessages() => messages;
    }

    private sealed class MonitorAttachmentWorkspace : IAttachmentWorkspace
    {
        public Task<AttachmentDocumentInfo> ImportLocalAsync(string path, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public IReadOnlyList<AiEvidence> ReadEvidence(IReadOnlyList<string> ids, CancellationToken cancellationToken = default) =>
            ids.Select(id => new AiEvidence($"attachment_{id}_1", "附件画面待发送", "合成图.png")
            {
                LocalAttachment = new(id, "合成图.png", IsImage: true),
                LocalAttachmentHasText = false
            }).ToArray();
        public AttachmentTextUnit ReadUnit(string id, int unit) => throw new NotSupportedException();
    }

    private sealed class MonitorChatSession(Func<CancellationToken, Task<ArchiveRangeReadiness>>? ensure = null)
        : ILiveDesktopSession, IArchiveReadinessSession
    {
        public ActiveQueryScopeManager ScopeManager { get; } = new();
        public event Action<DesktopSessionStatus>? StatusChanged { add { } remove { } }
        public Task<IReadOnlyList<DesktopGroup>> ConnectAsync(CancellationToken cancellationToken) => Task.FromResult<IReadOnlyList<DesktopGroup>>([]);
        public Task SynchronizeAsync(IReadOnlyList<DesktopCollectionChoice> groups, DateTimeOffset startUtcInclusive,
            DateTimeOffset endUtcExclusive, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task<ArchiveRangeReadiness> EnsureArchiveRangeAsync(IReadOnlyList<DesktopCollectionChoice> groups,
            DateTimeOffset startUtcInclusive, DateTimeOffset endUtcExclusive, CancellationToken cancellationToken) =>
            ensure?.Invoke(cancellationToken) ?? Task.FromResult(ArchiveRangeReadiness.Ready);
        public void StopCollection() { }
    }

    private sealed class MonitorPictureChatClient(ModelActivityHub hub) : MonitorChatClient(hub), IHarnessQuestionLifecycle
    {
        public Task<IHarnessQuestionSession> BeginQuestionAsync(HarnessQuestionOptions options, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("The question is cancelled during image preparation.");
    }

    private class MonitorChatClient(ModelActivityHub hub) : ILocalAiClient
    {
        private int _extractions;
        public TaskCompletionSource<string> FirstRequest { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ContinueFirstRequest { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Arranging { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ContinueArrangement { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<IReadOnlyList<AiModel>> GetModelsAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<AiModel>>([new(LocalAiDefaults.PreferredModelId)]);

        public async Task<AiCompletion> CompleteAsync(AiRequest request, CancellationToken cancellationToken = default)
        {
            if (request.FullReadResponse == FullReadResponseKind.Arrangement)
            {
                Arranging.TrySetResult();
                await ContinueArrangement.Task.WaitAsync(cancellationToken);
                var ids = request.Evidence.Select(item =>
                {
                    using var document = JsonDocument.Parse(item.Text);
                    return document.RootElement.GetProperty("finding_id").GetString();
                }).ToArray();
                return Completed(new { sections = new[] { new { title = "合成主题", finding_ids = ids } } });
            }

            var extraction = Interlocked.Increment(ref _extractions);
            var source = request.Evidence.First(item => !item.IsReadOnlyOverlapContext);
            var completion = Completed(new
            {
                findings = new[] { new { text = $"合成发现 {extraction}", sources = new[]
                {
                    new { message_id = source.MessageId, quote = source.Text[..Math.Min(source.Text.Length, 80)] }
                } } },
                sections = Array.Empty<object>()
            });
            if (extraction == 1)
            {
                using var activity = hub.BeginCall(TokenAuditProvider.CodexCli, request, request.ModelId, null,
                    3200, 1600, 600, null, false, false, cancellationToken, out var releaseToken);
                FirstRequest.TrySetResult(activity.CallId);
                await ContinueFirstRequest.Task.WaitAsync(releaseToken);
                activity.CompleteSucceeded(completion);
            }
            return completion;
        }

        private static AiCompletion Completed(object value) => new(JsonSerializer.Serialize(value), AiCompletionStatus.Completed, "stop");
    }
}
