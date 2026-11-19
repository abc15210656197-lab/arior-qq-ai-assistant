using QqAiAssistant.App.Models;
using QqAiAssistant.App.Services;
using QqAiAssistant.App.ViewModels;
using QqAiAssistant.Contracts.Messages;
using QqAiAssistant.Search.Authorization;
using QqAiAssistant.Search.Catalog;
using QqAiAssistant.Search.Query;

namespace QqAiAssistant.App.Tests.ViewModels;

public sealed class LiveMainWindowViewModelTests
{
    [Fact]
    public async Task ArchivedSearchAndSavedScopeDoNotRequestQqLogin()
    {
        var session = new FakeSession();
        var store = new ObservedEmptyStore();
        var loginCalls = 0;
        using var viewModel = Create(session, null, autoAuthorize: true, store: store,
            login: _ => { loginCalls++; return Task.CompletedTask; });

        viewModel.Groups[0].IsSelected = true;
        viewModel.SearchText = "课程";
        viewModel.SearchCommand.Execute(null);
        await viewModel.SearchTask;

        Assert.Equal(0, loginCalls);
        Assert.Equal(0, session.ConnectCalls);
        Assert.Equal(0, session.SynchronizeCalls);
        Assert.Equal(1, store.SnapshotCalls);
        Assert.NotNull(session.ScopeManager.GetCurrent());
        Assert.False(viewModel.CanSynchronize);
    }

    [Fact]
    public void ExplicitConnectionRequestsLoginBeforeReadingQqGroups()
    {
        var session = new FakeSession();
        var loginCalls = 0;
        using var viewModel = Create(session, null, login: token =>
        {
            Assert.False(token.IsCancellationRequested);
            Assert.Equal(0, session.ConnectCalls);
            loginCalls++;
            return Task.CompletedTask;
        });

        Assert.Equal(0, loginCalls);
        viewModel.ConnectCommand.Execute(null);

        Assert.Equal(1, loginCalls);
        Assert.Equal(1, session.ConnectCalls);
        Assert.Equal(0, session.SynchronizeCalls);
        Assert.Null(session.ScopeManager.GetCurrent());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FailedOrCancelledLoginKeepsOfflineSearchAndSelectedScopeAvailable(bool cancelled)
    {
        var session = new FakeSession();
        var store = new ObservedEmptyStore();
        using var viewModel = Create(session, null, autoAuthorize: true, store: store,
            login: _ => Task.FromException(cancelled ? new OperationCanceledException()
                : new InvalidOperationException("Synthetic unavailable login.")));
        viewModel.Groups[0].IsSelected = true;
        var old = session.ScopeManager.GetCurrent()!;

        viewModel.ConnectCommand.Execute(null);

        Assert.Equal(0, session.ConnectCalls);
        Assert.Equal(0, session.SynchronizeCalls);
        Assert.True(viewModel.Groups[0].IsSelected);
        Assert.False(viewModel.CanSynchronize);
        Assert.Contains("已有归档", viewModel.StatusMessage, StringComparison.Ordinal);
        // A failed refresh did not alter the account-qualified selected identities or time scope.
        Assert.Equal(old.Generation, session.ScopeManager.GetCurrent()!.Generation);
        viewModel.SearchText = "课程";
        viewModel.SearchCommand.Execute(null);
        await viewModel.SearchTask;
        Assert.Equal(1, store.SnapshotCalls);
    }

    [Fact]
    public async Task ScopeSelectedDuringPendingLoginIsRevokedBeforeReplacingGroups()
    {
        var session = new FakeSession();
        var login = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var viewModel = Create(session, null, autoAuthorize: true, login: _ => login.Task);
        var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        viewModel.ConnectCommand.CanExecuteChanged += (_, _) =>
        {
            if (viewModel.ConnectCommand.CanExecute(null)) completed.TrySetResult();
        };

        viewModel.ConnectCommand.Execute(null);
        viewModel.Groups[0].IsSelected = true;
        Assert.NotNull(session.ScopeManager.GetCurrent());
        login.SetResult();
        await completed.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(1, session.ConnectCalls);
        Assert.Equal(0, viewModel.SelectedCount);
        Assert.Null(session.ScopeManager.GetCurrent());
    }

    [Fact]
    public async Task ClosingWhileLoginIsPendingNeverConnectsOrRearmsScope()
    {
        var session = new FakeSession();
        var login = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var viewModel = Create(session, null, autoAuthorize: true, login: _ => login.Task);
        var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        // A disposed window can never connect again, so the command never re-enables: wait for it to finish.
        viewModel.ConnectCommand.CanExecuteChanged += (_, _) =>
        {
            if (!viewModel.ConnectCommand.IsRunning) completed.TrySetResult();
        };
        viewModel.ConnectCommand.Execute(null);
        Assert.True(viewModel.ConnectCommand.IsRunning);
        viewModel.Groups[0].IsSelected = true;
        viewModel.Dispose();
        login.SetResult();
        await completed.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(0, session.ConnectCalls);
        Assert.Null(session.ScopeManager.GetCurrent());
        Assert.False(viewModel.ConnectCommand.CanExecute(null));
    }

    [Fact]
    public void AuthorizationRequiresExplicitConsentAndRevokeInvalidatesGeneration()
    {
        var session = new FakeSession();
        var confirmations = 0;
        using var viewModel = Create(session, _ => { confirmations++; return true; });
        viewModel.Groups[0].IsSelected = true;
        viewModel.AuthorizeCommand.Execute(null);
        var active = session.ScopeManager.GetCurrent();
        Assert.NotNull(active);
        Assert.Equal(1, confirmations);
        Assert.False(active.Scope.AllowContext);
        Assert.Contains("已授权", viewModel.AiStatus, StringComparison.Ordinal);
        viewModel.RevokeCommand.Execute(null);
        Assert.Null(session.ScopeManager.GetCurrent());
        Assert.Throws<NoActiveScopeException>(() => session.ScopeManager.GetActive(active.Generation));
    }

    [Fact]
    public void RefusalNeverAuthorizesAndDemoNeverAsksForConsent()
    {
        var session = new FakeSession();
        using var viewModel = Create(session, _ => false);
        viewModel.Groups[0].IsSelected = true;
        viewModel.AuthorizeCommand.Execute(null);
        Assert.Null(session.ScopeManager.GetCurrent());
        Assert.Contains("拒绝", viewModel.AuthorizationStatus, StringComparison.Ordinal);
        using var demo = new MainWindowViewModel(new LocalMessageQueryService(new EmptyStore()),
            [new GroupOptionViewModel("10001", "A 群")], Range());
        demo.Groups[0].IsSelected = true;
        Assert.False(demo.AuthorizeCommand.CanExecute(null));
        Assert.False(demo.ConnectCommand.CanExecute(null));
    }

    [Fact]
    public void GroupModeTimeAndContextChangesRevokePreviouslyAuthorizedScope()
    {
        var session = new FakeSession();
        using var viewModel = Create(session, _ => true);
        viewModel.Groups[0].IsSelected = true;
        viewModel.AuthorizeCommand.Execute(null);
        viewModel.Groups[0].CollectionMode = GroupCollectionMode.Continuous;
        Assert.Null(session.ScopeManager.GetCurrent());
        Assert.Equal(0, session.StopCalls);
        viewModel.AuthorizeCommand.Execute(null);
        viewModel.TimeRange.StartSliderValue += 30;
        Assert.Null(session.ScopeManager.GetCurrent());
        viewModel.AuthorizeCommand.Execute(null);
        viewModel.AllowContext = true;
        Assert.Null(session.ScopeManager.GetCurrent());
        viewModel.AuthorizeCommand.Execute(null);
        Assert.True(session.ScopeManager.GetCurrent()!.Scope.AllowContext);
        viewModel.Groups[1].IsSelected = true;
        Assert.Null(session.ScopeManager.GetCurrent());
    }

    [Fact]
    public void NoImplicitAuthorizationOnSelectionAndConnectionFailureStatusDoesNotEnableSync()
    {
        var session = new FakeSession();
        using var viewModel = Create(session, _ => true);
        viewModel.Groups[0].IsSelected = true;
        Assert.Null(session.ScopeManager.GetCurrent());
        Assert.False(viewModel.CanSynchronize);
        session.Emit(new(false, "测试连接不可用", "未连接"));
        Assert.False(viewModel.SynchronizeCommand.CanExecute(null));
        Assert.Equal("测试连接不可用", viewModel.StatusMessage);
    }

    [Fact]
    public void DisposalRevokesAndStopsCollection()
    {
        var session = new FakeSession();
        var viewModel = Create(session, _ => true);
        viewModel.Groups[0].IsSelected = true;
        viewModel.AuthorizeCommand.Execute(null);
        viewModel.Dispose();
        Assert.Null(session.ScopeManager.GetCurrent());
        Assert.True(session.StopCalls > 0);
    }

    [Fact]
    public void LiveTimePresetNeverSubstitutesOldSampleDate()
    {
        var time = new TimeRangeViewModel(DateTimeOffset.Parse("2026-08-20T00:00:00Z"),
            DateTimeOffset.Parse("2026-08-24T08:41:00Z"), TimeZoneInfo.Utc,
            new FixedClock(DateTimeOffset.Parse("2026-10-13T02:00:00Z")), allowSampleFallback: false);
        time.TodayCommand.Execute(null);
        Assert.False(time.IsValid);
        Assert.DoesNotContain("样例", time.PresetHint, StringComparison.Ordinal);
        Assert.Contains("不会替换成旧记录", time.PresetHint, StringComparison.Ordinal);
    }

    [Fact]
    public void SavedAutoAuthorizationStartsWithNoSelectedGroupsOrActiveScope()
    {
        var session = new FakeSession();
        var writes = new List<bool>();
        using var viewModel = Create(session, _ => throw new InvalidOperationException("No consent prompt expected."),
            autoAuthorize: true, persist: writes.Add);

        Assert.True(viewModel.AutoAuthorizeSelectedScope);
        Assert.All(viewModel.Groups, group => Assert.False(group.IsSelected));
        Assert.Null(session.ScopeManager.GetCurrent());
        Assert.Empty(writes);
        Assert.Equal(0, session.ConnectCalls);
        Assert.Equal(0, session.SynchronizeCalls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void EnablingAutoAuthorizationUsesOnlySelectedScopeWithoutPromptOrMessageRead(bool hasConsentCallback)
    {
        var session = new FakeSession();
        var store = new ObservedEmptyStore();
        var writes = new List<bool>();
        Func<QueryScope, bool>? confirm = hasConsentCallback
            ? _ => throw new InvalidOperationException("Automatic authorization must not show a prompt.")
            : null;
        using var viewModel = Create(session, confirm, persist: writes.Add, store: store);
        viewModel.Groups[1].IsSelected = true;
        Assert.Null(session.ScopeManager.GetCurrent());

        viewModel.AutoAuthorizeSelectedScope = true;

        Assert.True(viewModel.AutoAuthorizeSelectedScope);
        var active = session.ScopeManager.GetCurrent();
        Assert.NotNull(active);
        AssertExactScope(active.Scope, ["10002"], viewModel.TimeRange, allowContext: false);
        Assert.Equal(new[] { true }, writes);
        Assert.Equal(0, store.SnapshotCalls);
        Assert.Equal(0, session.ConnectCalls);
        Assert.Equal(0, session.SynchronizeCalls);
    }

    [Fact]
    public void AutoAuthorizationTracksExactGroupsTimeAndContextAndInvalidatesEveryOldGeneration()
    {
        var session = new FakeSession();
        var store = new ObservedEmptyStore();
        using var viewModel = Create(session, null, autoAuthorize: true, store: store);
        viewModel.Groups[0].IsSelected = true;
        var first = session.ScopeManager.GetCurrent()!;
        AssertExactScope(first.Scope, ["10001"], viewModel.TimeRange, allowContext: false);

        viewModel.Groups[1].IsSelected = true;
        var second = AssertReplacementScope(session, first);
        AssertExactScope(second.Scope, ["10001", "10002"], viewModel.TimeRange, allowContext: false);

        viewModel.Groups[0].IsSelected = false;
        var third = AssertReplacementScope(session, second);
        AssertExactScope(third.Scope, ["10002"], viewModel.TimeRange, allowContext: false);
        Assert.False(third.Scope.Contains("10001", third.Scope.StartUtcInclusive));

        viewModel.TimeRange.SetRange(DateTimeOffset.Parse("2026-10-12T06:00:00Z"),
            DateTimeOffset.Parse("2026-10-13T18:00:00Z"));
        var fourth = AssertReplacementScope(session, third);
        AssertExactScope(fourth.Scope, ["10002"], viewModel.TimeRange, allowContext: false);
        Assert.False(fourth.Scope.Contains("10002", fourth.Scope.StartUtcInclusive.AddTicks(-1)));
        Assert.False(fourth.Scope.Contains("10002", fourth.Scope.EndUtcExclusive));

        viewModel.AllowContext = true;
        var fifth = AssertReplacementScope(session, fourth);
        AssertExactScope(fifth.Scope, ["10002"], viewModel.TimeRange, allowContext: true);
        viewModel.AllowContext = false;
        var sixth = AssertReplacementScope(session, fifth);
        AssertExactScope(sixth.Scope, ["10002"], viewModel.TimeRange, allowContext: false);
        Assert.Equal(0, store.SnapshotCalls);
        Assert.Equal(0, session.ConnectCalls);
        Assert.Equal(0, session.SynchronizeCalls);
    }

    [Fact]
    public void AutoAuthorizationRevokesBeforeReplacingEvenWhenOnlyCollectionModeChanges()
    {
        var session = new FakeSession();
        using var viewModel = Create(session, null, autoAuthorize: true);
        viewModel.Groups[0].IsSelected = true;
        var previous = session.ScopeManager.GetCurrent()!;
        var oldProposal = session.ScopeManager.Propose(previous.Scope);

        viewModel.Groups[0].CollectionMode = GroupCollectionMode.Continuous;

        var current = AssertReplacementScope(session, previous);
        Assert.True(current.Scope.HasSameCoverage(previous.Scope));
        Assert.Throws<StaleScopeException>(() => session.ScopeManager.Apply(oldProposal, null));
        Assert.Equal(0, session.StopCalls);
    }

    [Theory]
    [InlineData("not a date")]
    [InlineData("2026-10-14 00:00")]
    public void InvalidTimeRevokesUntilTheDisplayedRangeIsValidAgain(string invalidStart)
    {
        var session = new FakeSession();
        using var viewModel = Create(session, null, autoAuthorize: true);
        viewModel.Groups[0].IsSelected = true;
        var old = session.ScopeManager.GetCurrent()!;

        viewModel.TimeRange.StartLocalText = invalidStart;

        Assert.False(viewModel.TimeRange.IsValid);
        Assert.True(viewModel.AutoAuthorizeSelectedScope);
        Assert.Null(session.ScopeManager.GetCurrent());
        Assert.Throws<NoActiveScopeException>(() => session.ScopeManager.GetActive(old.Generation));
        viewModel.AllowContext = true;
        Assert.Null(session.ScopeManager.GetCurrent());
        viewModel.TimeRange.StartLocalText = "2026-10-12 12:00";
        Assert.True(viewModel.TimeRange.IsValid);
        var current = session.ScopeManager.GetCurrent();
        Assert.NotNull(current);
        Assert.NotEqual(old.Generation, current.Generation);
        AssertExactScope(current.Scope, ["10001"], viewModel.TimeRange, allowContext: true);
    }

    [Fact]
    public void EmptySelectionRevokesAndSelectingAnotherGroupDoesNotRetainOldCoverage()
    {
        var session = new FakeSession();
        using var viewModel = Create(session, null, autoAuthorize: true);
        viewModel.Groups[0].IsSelected = true;
        var old = session.ScopeManager.GetCurrent()!;

        viewModel.Groups[0].IsSelected = false;

        Assert.True(viewModel.AutoAuthorizeSelectedScope);
        Assert.Null(session.ScopeManager.GetCurrent());
        Assert.Throws<NoActiveScopeException>(() => session.ScopeManager.GetActive(old.Generation));
        viewModel.TimeRange.StartSliderValue += 30;
        Assert.Null(session.ScopeManager.GetCurrent());
        viewModel.Groups[1].IsSelected = true;
        var current = session.ScopeManager.GetCurrent();
        Assert.NotNull(current);
        AssertExactScope(current.Scope, ["10002"], viewModel.TimeRange, allowContext: false);
        Assert.False(current.Scope.Contains("10001", current.Scope.StartUtcInclusive));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ExplicitDisablePersistsFalseAndLaterEditsDoNotReauthorize(bool useRevokeCommand)
    {
        var session = new FakeSession();
        var writes = new List<bool>();
        using var viewModel = Create(session, null, autoAuthorize: true, persist: writes.Add);
        viewModel.Groups[0].IsSelected = true;
        var old = session.ScopeManager.GetCurrent()!;

        if (useRevokeCommand) viewModel.RevokeCommand.Execute(null);
        else viewModel.AutoAuthorizeSelectedScope = false;

        Assert.False(viewModel.AutoAuthorizeSelectedScope);
        Assert.Equal(new[] { false }, writes);
        Assert.Null(session.ScopeManager.GetCurrent());
        Assert.Throws<NoActiveScopeException>(() => session.ScopeManager.GetActive(old.Generation));
        viewModel.Groups[1].IsSelected = true;
        viewModel.Groups[0].CollectionMode = GroupCollectionMode.Continuous;
        viewModel.TimeRange.StartSliderValue += 30;
        viewModel.AllowContext = true;
        Assert.Null(session.ScopeManager.GetCurrent());
        Assert.False(viewModel.AutoAuthorizeSelectedScope);
        Assert.Equal(new[] { false }, writes);
    }

    [Fact]
    public void DisposalRevokesActiveAutoScopeWithoutChangingTheSavedPreference()
    {
        var session = new FakeSession();
        var writes = new List<bool>();
        var viewModel = Create(session, null, autoAuthorize: true, persist: writes.Add);
        viewModel.Groups[0].IsSelected = true;
        var old = session.ScopeManager.GetCurrent()!;

        viewModel.Dispose();
        viewModel.Dispose();

        Assert.Null(session.ScopeManager.GetCurrent());
        Assert.Throws<NoActiveScopeException>(() => session.ScopeManager.GetActive(old.Generation));
        Assert.Empty(writes);
        Assert.True(session.StopCalls > 0);
    }

    [Fact]
    public void EnablePersistenceFailureKeepsAutoOffAndRevokesThePreviousManualScope()
    {
        var session = new FakeSession();
        var writes = new List<bool>();
        var confirmations = 0;
        using var viewModel = Create(session, _ => { confirmations++; return true; }, persist: enabled =>
        {
            writes.Add(enabled);
            throw new InvalidOperationException("Synthetic preference save failure.");
        });
        viewModel.Groups[0].IsSelected = true;
        viewModel.AuthorizeCommand.Execute(null);
        var old = session.ScopeManager.GetCurrent()!;

        viewModel.AutoAuthorizeSelectedScope = true;

        Assert.False(viewModel.AutoAuthorizeSelectedScope);
        Assert.Null(session.ScopeManager.GetCurrent());
        Assert.Throws<NoActiveScopeException>(() => session.ScopeManager.GetActive(old.Generation));
        Assert.Equal(new[] { true }, writes);
        Assert.Equal(1, confirmations);
        Assert.Contains("保存", viewModel.AuthorizationStatus + viewModel.StatusMessage, StringComparison.Ordinal);
        viewModel.AllowContext = true;
        Assert.Null(session.ScopeManager.GetCurrent());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void DisablePersistenceFailureStillRevokesAndDoesNotAutoAuthorizeLaterEdits(bool useRevokeCommand)
    {
        var session = new FakeSession();
        var writes = new List<bool>();
        using var viewModel = Create(session, null, autoAuthorize: true, persist: enabled =>
        {
            writes.Add(enabled);
            throw new InvalidOperationException("Synthetic preference save failure.");
        });
        viewModel.Groups[0].IsSelected = true;
        var old = session.ScopeManager.GetCurrent()!;

        if (useRevokeCommand) viewModel.RevokeCommand.Execute(null);
        else viewModel.AutoAuthorizeSelectedScope = false;

        Assert.False(viewModel.AutoAuthorizeSelectedScope);
        Assert.Null(session.ScopeManager.GetCurrent());
        Assert.Throws<NoActiveScopeException>(() => session.ScopeManager.GetActive(old.Generation));
        Assert.Equal(new[] { false }, writes);
        Assert.Contains("保存", viewModel.AuthorizationStatus + viewModel.StatusMessage, StringComparison.Ordinal);
        viewModel.Groups[1].IsSelected = true;
        viewModel.TimeRange.StartSliderValue += 30;
        viewModel.AllowContext = true;
        Assert.Null(session.ScopeManager.GetCurrent());
        Assert.False(viewModel.AutoAuthorizeSelectedScope);
        Assert.Equal(new[] { false }, writes);
    }

    private static void AssertExactScope(QueryScope scope, string[] groups, TimeRangeViewModel range, bool allowContext)
    {
        Assert.True(scope.GroupIds.SetEquals(groups));
        Assert.Equal(range.StartUtcInclusive, scope.StartUtcInclusive);
        Assert.Equal(range.EndUtcExclusive, scope.EndUtcExclusive);
        Assert.Equal(allowContext, scope.AllowContext);
    }

    private static ActiveQueryScope AssertReplacementScope(FakeSession session, ActiveQueryScope previous)
    {
        var current = session.ScopeManager.GetCurrent();
        Assert.NotNull(current);
        Assert.NotEqual(previous.Generation, current.Generation);
        Assert.Throws<StaleScopeException>(() => session.ScopeManager.GetActive(previous.Generation));
        return current;
    }

    private static MainWindowViewModel Create(FakeSession session, Func<QueryScope, bool>? confirm,
        bool autoAuthorize = false, Action<bool>? persist = null, IMessageQueryStore? store = null,
        Func<CancellationToken, Task>? login = null) =>
        new(new LocalMessageQueryService(store ?? new EmptyStore()),
            [new GroupOptionViewModel("10001", "A 群"), new GroupOptionViewModel("10002", "B 群")],
            Range(), liveSession: session, confirmAiScope: confirm,
            autoAuthorizeSelectedScope: autoAuthorize, persistAutoAuthorizeSelectedScope: persist,
            ensureQqLogin: login);
    private static TimeRangeViewModel Range() => new(DateTimeOffset.Parse("2026-10-12T00:00:00Z"),
        DateTimeOffset.Parse("2026-10-14T00:00:00Z"), TimeZoneInfo.Utc, allowSampleFallback: false);
    private sealed class EmptyStore : IMessageQueryStore
    {
        public IReadOnlyList<CanonicalMessage> SnapshotMessages() => [];
    }
    private sealed class ObservedEmptyStore : IMessageQueryStore
    {
        public int SnapshotCalls { get; private set; }
        public IReadOnlyList<CanonicalMessage> SnapshotMessages() { SnapshotCalls++; return []; }
    }
    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
    private sealed class FakeSession : ILiveDesktopSession
    {
        public ActiveQueryScopeManager ScopeManager { get; } = new();
        public event Action<DesktopSessionStatus>? StatusChanged;
        public int StopCalls { get; private set; }
        public int ConnectCalls { get; private set; }
        public int SynchronizeCalls { get; private set; }
        public void Emit(DesktopSessionStatus status) => StatusChanged?.Invoke(status);
        public Task<IReadOnlyList<DesktopGroup>> ConnectAsync(CancellationToken cancellationToken)
        {
            ConnectCalls++;
            return Task.FromResult<IReadOnlyList<DesktopGroup>>([]);
        }
        public Task SynchronizeAsync(IReadOnlyList<DesktopCollectionChoice> groups, DateTimeOffset startUtcInclusive,
            DateTimeOffset endUtcExclusive, CancellationToken cancellationToken)
        {
            SynchronizeCalls++;
            return Task.CompletedTask;
        }
        public void StopCollection() => StopCalls++;
    }
}
