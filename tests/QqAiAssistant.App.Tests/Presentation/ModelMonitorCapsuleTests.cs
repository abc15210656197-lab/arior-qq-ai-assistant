using System.Windows;
using System.Windows.Controls;
using QqAiAssistant.App.Services;
using QqAiAssistant.App.Services.LocalAi;
using QqAiAssistant.App.ViewModels;
using QqAiAssistant.Platform.Windows.Storage;
using QqAiAssistant.Search.Authorization;
using QqAiAssistant.Search.Query;

namespace QqAiAssistant.App.Tests.Presentation;

public sealed partial class GroupMemoryManagementRenderTests
{
    [Fact]
    public void ModelMonitorCapsule_shows_local_question_work_below_model_activity_and_limits() => host.Run(() =>
    {
        const string groupId = "10001";
        var start = DateTimeOffset.Parse("2026-10-12T00:00:00Z");
        var session = new MonitorCapsuleArchiveSession();
        var store = new MonitorChatStore([]);
        var hub = new ModelActivityHub();
        var client = new MonitorChatClient(hub);
        using var viewModel = new MainWindowViewModel(new LocalMessageQueryService(store),
            [new GroupOptionViewModel(groupId, "合成课程群")],
            new TimeRangeViewModel(start, start.AddDays(1), TimeZoneInfo.Utc, allowSampleFallback: false),
            liveSession: session, confirmAiScope: _ => true, autoAuthorizeSelectedScope: true,
            aiClient: client, aiEvidenceBuilder: new LocalAiEvidenceBuilder(session.ScopeManager, store));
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
            var capsule = Assert.IsType<TextBlock>(window.FindName("ModelMonitorCapsuleText"));
            Assert.Equal("监控", capsule.Text);
            Assert.False(window.IsModelMonitorOpen);

            viewModel.Groups[0].IsSelected = true;
            viewModel.AiQuestion = "课程的具体要求是什么？";
            AsInApplication(() => viewModel.ConnectAiModelCommand.Execute(null));
            Assert.True(PumpMonitorMotionUntil(() => viewModel.CanAskAi, 10_000), viewModel.AiRuntimeStatus);
            AsInApplication(() => viewModel.AskAiCommand.Execute(null));
            Assert.True(PumpMonitorMotionUntil(() => session.QuestionReadStarted.Task.IsCompleted, 10_000), viewModel.AiRuntimeStatus);
            Assert.Equal("发送前补查", viewModel.AiStageLabel);
            Assert.Equal(0, hub.GetStatus().ActiveCallCount);
            AssertCapsule("监控 · 处理中");

            hub.ObserveProviderCooldown(DateTimeOffset.UtcNow.AddMinutes(2));
            AssertCapsule("监控 · 受限");
            using (hub.BeginCall(TokenAuditProvider.CodexCli,
                new AiRequest(LocalAiDefaults.PreferredModelId, "整理合成群聊记忆", []) { IsAcademicGroupBackground = true },
                LocalAiDefaults.PreferredModelId, null, 100, 0, 0, null, false, false, CancellationToken.None, out _))
            {
                AssertCapsule("监控 · 1");
            }
            AssertCapsule("监控 · 受限");
            hub.ClearRateLimitNotice();
            AssertCapsule("监控 · 处理中");

            AsInApplication(() => viewModel.CancelAiCommand.Execute(null));
            Assert.True(PumpMonitorMotionUntil(() => !viewModel.AskAiCommand.IsRunning));
            AssertCapsule("监控");
            Assert.False(window.IsModelMonitorOpen);

            void AssertCapsule(string expected) =>
                Assert.True(PumpMonitorMotionUntil(() => capsule.Text == expected), capsule.Text);
        }
        finally
        {
            if (viewModel.HasActiveQuestion) AsInApplication(() => viewModel.CancelAiCommand.Execute(null));
            PumpMonitorMotionUntil(() => !viewModel.HasActiveQuestion);
            window.Close();
        }
    });

    private sealed class MonitorCapsuleArchiveSession : ILiveDesktopSession, IQuestionArchiveReadinessSession
    {
        public ActiveQueryScopeManager ScopeManager { get; } = new();
        public TaskCompletionSource QuestionReadStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public event Action<DesktopSessionStatus>? StatusChanged { add { } remove { } }
        public Task<IReadOnlyList<DesktopGroup>> ConnectAsync(CancellationToken cancellationToken) => Task.FromResult<IReadOnlyList<DesktopGroup>>([]);
        public Task SynchronizeAsync(IReadOnlyList<DesktopCollectionChoice> groups, DateTimeOffset startUtcInclusive,
            DateTimeOffset endUtcExclusive, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task<ArchiveRangeReadiness> EnsureArchiveRangeAsync(IReadOnlyList<DesktopCollectionChoice> groups,
            DateTimeOffset startUtcInclusive, DateTimeOffset endUtcExclusive, CancellationToken cancellationToken) =>
            Task.FromResult(ArchiveRangeReadiness.Ready);
        public Task<ArchiveRangeReadiness> EnsureQuestionArchiveRangeAsync(IReadOnlyList<DesktopCollectionChoice> groups,
            DateTimeOffset startUtcInclusive, DateTimeOffset endUtcExclusive, CancellationToken cancellationToken,
            bool retryFromCheckpoint = false)
        {
            QuestionReadStarted.TrySetResult();
            return new TaskCompletionSource<ArchiveRangeReadiness>().Task.WaitAsync(cancellationToken);
        }

        public void StopCollection() { }
    }
}
