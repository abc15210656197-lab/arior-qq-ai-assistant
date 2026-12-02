using QqAiAssistant.App.Models;
using QqAiAssistant.App.Services;
using QqAiAssistant.App.ViewModels;
using QqAiAssistant.Contracts.Messages;
using QqAiAssistant.Core.Storage;
using QqAiAssistant.Search.Authorization;
using QqAiAssistant.Search.Catalog;
using QqAiAssistant.Search.Query;

namespace QqAiAssistant.App.Tests.ViewModels;

public sealed class QqReconnectTests
{
    [Fact]
    public async Task ClickingReconnectImmediatelyReplacesTheFailureAndCannotStartTwice()
    {
        var session = new Session();
        var login = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var vm = Create(session, _ => login.Task);
        session.FailReception();
        Assert.True(vm.CanConnectFromNotice);
        var actionChanges = new List<bool>();
        vm.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(vm.CanConnectFromNotice)) actionChanges.Add(vm.CanConnectFromNotice);
        };

        vm.ConnectCommand.Execute(null);
        Assert.True(vm.ConnectCommand.IsRunning);
        Assert.False(vm.CanConnectFromNotice);
        Assert.False(vm.WorkspaceNoticeIsError);
        Assert.Contains("正在准备 QQ 登录", vm.WorkspaceNoticeMessage);
        Assert.Contains("正在连接", vm.ConnectButtonLabel);
        vm.ConnectCommand.Execute(null);
        Assert.Equal(0, session.ConnectCalls);

        login.SetResult();
        await WaitForCompletion(vm.ConnectCommand);
        Assert.Equal(1, session.ConnectCalls);
        Assert.Equal(1, session.StartCalls);
        Assert.False(vm.HasWorkspaceNotice);
        Assert.Contains(false, actionChanges);
        Assert.DoesNotContain("正在连接", vm.ConnectButtonLabel);
    }

    [Fact]
    public async Task AReadOnlyArchiveExplainsWhyAnotherLoginCannotRecoverReception()
    {
        var session = new Session { ConnectFailure = StorageDenied() };
        using var vm = Create(session);
        vm.ConnectCommand.Execute(null);
        await WaitForCompletion(vm.ConnectCommand);

        Assert.Equal(1, session.ConnectCalls);
        Assert.Equal(0, session.StartCalls);
        Assert.True(vm.WorkspaceNoticeIsError);
        Assert.Contains("只读保护", vm.WorkspaceNoticeMessage);
        Assert.Contains("重启 Arior", vm.WorkspaceNoticeMessage);
        Assert.DoesNotContain("private-storage-detail", vm.WorkspaceNoticeMessage);
        Assert.True(vm.CanConnectFromNotice);
        Assert.True(vm.AutoReceiveEnabled);
    }

    [Fact]
    public async Task ReceptionWriteFailureSurvivesSuccessfulCatalogReconnect()
    {
        var session = new Session { StartFailure = StorageDenied() };
        using var vm = Create(session);
        vm.ConnectCommand.Execute(null);
        await WaitForCompletion(vm.ConnectCommand);

        Assert.Equal(1, session.StartCalls);
        Assert.Equal(ReceptionHealthState.Failed, vm.ReceptionHealth.State);
        Assert.Contains("只读保护", vm.WorkspaceNoticeMessage);
        Assert.Contains("尚未启动", vm.StatusMessage);
        Assert.True(vm.CanConnectFromNotice);
        Assert.True(vm.WorkspaceNoticeIsError);
    }

    [Fact]
    public async Task CancelledReceptionStartIsVisibleAndNeverReportsSuccessfulIntake()
    {
        var session = new Session { StartFailure = new OperationCanceledException() };
        using var vm = Create(session);
        vm.ConnectCommand.Execute(null);
        await WaitForCompletion(vm.ConnectCommand);

        Assert.Equal(ReceptionHealthState.Paused, vm.ReceptionHealth.State);
        Assert.Contains("已取消", vm.WorkspaceNoticeMessage);
        Assert.Contains("尚未启动", vm.StatusMessage);
        Assert.True(vm.CanConnectFromNotice);
        Assert.False(vm.WorkspaceNoticeIsError);
    }

    [Fact]
    public async Task ClosingLoginReportsCancellationInTheSameNotice()
    {
        var session = new Session();
        using var vm = Create(session, _ => Task.FromException(new OperationCanceledException()));
        session.FailReception();
        vm.ConnectCommand.Execute(null);
        await WaitForCompletion(vm.ConnectCommand);

        Assert.Contains("QQ 连接已取消", vm.WorkspaceNoticeMessage);
        Assert.False(vm.WorkspaceNoticeIsError);
        Assert.True(vm.CanConnectFromNotice);
        Assert.Equal(0, session.ConnectCalls);
    }

    [Fact]
    public void ASecondaryWindowCannotShowAReconnectActionThatItsCommandRefuses()
    {
        var session = new Session();
        using var vm = Create(session);
        vm.ConfigureChatWindows(() => true, isAdditionalChatWindow: true);
        session.FailReception();

        Assert.False(vm.ConnectCommand.CanExecute(null));
        Assert.False(vm.CanConnectFromNotice);
        vm.ConnectCommand.Execute(null);
        Assert.Equal(0, session.ConnectCalls);
    }

    private static StorageWriteDeniedException StorageDenied() => new(new(false, StorageOperatingMode.ReadOnly, 0,
        "private-storage-detail"));

    private static MainWindowViewModel Create(Session session, Func<CancellationToken, Task>? login = null) =>
        new(new LocalMessageQueryService(new Store()), [new GroupOptionViewModel("10001", "合成群")],
            new TimeRangeViewModel(DateTimeOffset.Parse("2026-11-01T00:00:00Z"), DateTimeOffset.Parse("2026-11-10T00:00:00Z"),
                TimeZoneInfo.Utc, allowSampleFallback: false), liveSession: session, ensureQqLogin: login);

    private static async Task WaitForCompletion(AsyncRelayCommand command)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        while (command.IsRunning) await Task.Delay(1, timeout.Token);
    }

    private sealed class Store : IMessageQueryStore
    {
        public IReadOnlyList<CanonicalMessage> SnapshotMessages() => [];
    }

    private sealed class Session : IConversationDesktopSession
    {
        public ActiveQueryScopeManager ScopeManager { get; } = new();
        public event Action<DesktopSessionStatus>? StatusChanged;
        public event Action<IReadOnlyList<DesktopGroup>>? CatalogChanged { add { } remove { } }
        public Exception? ConnectFailure { get; init; }
        public Exception? StartFailure { get; init; }
        public int ConnectCalls { get; private set; }
        public int StartCalls { get; private set; }
        public void FailReception() => StatusChanged?.Invoke(new(false, "QQ 收件归档失败，已停止。", "○ 收件已停止",
            ReceptionHealth: new(ReceptionHealthState.Failed, HasPotentialGap: true)));
        public IReadOnlyList<DesktopGroup> GetCachedConversations() => [new("10001", "合成群")];
        public Task<IReadOnlyList<DesktopGroup>> ConnectAsync(CancellationToken token)
        {
            ConnectCalls++;
            if (ConnectFailure is { } failure) return Task.FromException<IReadOnlyList<DesktopGroup>>(failure);
            StatusChanged?.Invoke(new(true, "QQ 已连接", "○ 等待启动收件"));
            return Task.FromResult(GetCachedConversations());
        }
        public Task StartAllCollectionAsync(CancellationToken token)
        {
            StartCalls++;
            return StartFailure is { } failure ? Task.FromException(failure) : Task.CompletedTask;
        }
        public void StopCollection() { }
        public Task SynchronizeAsync(IReadOnlyList<DesktopCollectionChoice> groups, DateTimeOffset start,
            DateTimeOffset end, CancellationToken token) => Task.CompletedTask;
        public Task<DesktopInboxPage> ReadInboxPageAsync(string key, string? cursor, CancellationToken token) =>
            Task.FromResult(new DesktopInboxPage([], null));
    }
}
