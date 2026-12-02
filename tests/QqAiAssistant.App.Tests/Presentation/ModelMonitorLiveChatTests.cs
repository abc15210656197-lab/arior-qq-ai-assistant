using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using QqAiAssistant.App.Presentation;
using QqAiAssistant.App.Services;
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
            viewModel.EvidenceReviewEnabled = false;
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

    private sealed class MonitorChatStore(IReadOnlyList<CanonicalMessage> messages) : IMessageQueryStore
    {
        public IReadOnlyList<CanonicalMessage> SnapshotMessages() => messages;
    }

    private sealed class MonitorChatSession : ILiveDesktopSession, IArchiveReadinessSession
    {
        public ActiveQueryScopeManager ScopeManager { get; } = new();
        public event Action<DesktopSessionStatus>? StatusChanged { add { } remove { } }
        public Task<IReadOnlyList<DesktopGroup>> ConnectAsync(CancellationToken cancellationToken) => Task.FromResult<IReadOnlyList<DesktopGroup>>([]);
        public Task SynchronizeAsync(IReadOnlyList<DesktopCollectionChoice> groups, DateTimeOffset startUtcInclusive,
            DateTimeOffset endUtcExclusive, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task<ArchiveRangeReadiness> EnsureArchiveRangeAsync(IReadOnlyList<DesktopCollectionChoice> groups,
            DateTimeOffset startUtcInclusive, DateTimeOffset endUtcExclusive, CancellationToken cancellationToken) =>
            Task.FromResult(ArchiveRangeReadiness.Ready);
        public void StopCollection() { }
    }

    private sealed class MonitorChatClient(ModelActivityHub hub) : ILocalAiClient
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
            var source = request.Evidence[0];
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
