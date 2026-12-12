using QqAiAssistant.App.Services;
using QqAiAssistant.App.ViewModels;
using QqAiAssistant.Search.Catalog;
using QqAiAssistant.Search.Query;

namespace QqAiAssistant.App.Tests.ViewModels;

public sealed class ChatHistoryRefreshRaceTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(15);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LateListSnapshotCannotEraseOrRewindOwnSavedSession(bool existingSession)
    {
        using var store = new DelayedHistoryStore();
        var start = DateTimeOffset.UnixEpoch;
        using var vm = new MainWindowViewModel(new LocalMessageQueryService(new InMemoryMessageCatalog()), [],
            new TimeRangeViewModel(start, start.AddDays(1), TimeZoneInfo.Utc));
        vm.ConfigureChatHistory(store);
        await vm.HistoryRefreshTask;
        if (existingSession)
        {
            Assert.True(await vm.BeginPendingChatTurnAsync("合成旧问题"));
            await vm.MarkPendingChatTurnInterruptedAsync();
            vm.SelectedHistorySession = Assert.Single(vm.HistorySessions);
        }

        store.AllowSave.Reset();
        store.AllowList.Reset();
        var save = vm.BeginPendingChatTurnAsync("合成新问题");
        try
        {
            vm.OpenHistoryCommand.Execute(null);
            await store.SnapshotTaken.Task.WaitAsync(Timeout);
            store.AllowSave.Set();
            Assert.True(await save.WaitAsync(Timeout));
            await vm.MarkPendingChatTurnInterruptedAsync();
            Assert.True(vm.ChatHistoryLastSaveSucceeded);
        }
        finally
        {
            store.AllowSave.Set();
            store.AllowList.Set();
            await vm.HistoryRefreshTask.WaitAsync(Timeout);
        }

        var row = Assert.Single(vm.HistorySessions);
        Assert.Equal(vm.CurrentChatSessionId, row.SessionId);
        Assert.Equal(existingSession ? 2 : 1, row.TurnCount);
        Assert.Equal(row, vm.SelectedHistorySession);
    }

    private sealed class DelayedHistoryStore : IChatHistoryStore, IDisposable
    {
        private ChatHistorySession? _saved;
        public string AccountId => "10001";
        public ManualResetEventSlim AllowSave { get; } = new(true);
        public ManualResetEventSlim AllowList { get; } = new(true);
        public TaskCompletionSource SnapshotTaken { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public IReadOnlyList<ChatHistorySession> ListSessions(int offset = 0, int count = 50)
        {
            var snapshot = _saved;
            if (!AllowList.IsSet)
            {
                SnapshotTaken.TrySetResult();
                if (!AllowList.Wait(Timeout)) throw new TimeoutException();
            }
            return snapshot is null ? [] : [snapshot];
        }

        public ChatHistoryPage ReadTurns(string sessionId, long? beforeSequence = null, int count = 50) =>
            throw new InvalidOperationException("Listing sessions must not open a conversation.");

        public void SaveTurn(ChatHistorySession session, ChatHistoryTurn turn)
        {
            if (!AllowSave.Wait(Timeout)) throw new TimeoutException();
            _saved = session;
        }

        public void Dispose()
        {
            AllowSave.Dispose();
            AllowList.Dispose();
        }
    }
}
