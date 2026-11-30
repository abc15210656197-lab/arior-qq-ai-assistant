using QqAiAssistant.App.Services;
using QqAiAssistant.App.ViewModels;
using QqAiAssistant.Contracts.Messages;
using QqAiAssistant.Core.Storage;
using QqAiAssistant.Search.Authorization;
using QqAiAssistant.Search.Catalog;
using QqAiAssistant.Search.Query;

namespace QqAiAssistant.App.Tests.ViewModels;

public sealed class HistoryStatusViewModelTests
{
    [Theory]
    [InlineData(DesktopHistoryPhase.Reading)]
    [InlineData(DesktopHistoryPhase.Failed)]
    [InlineData(DesktopHistoryPhase.Paused)]
    [InlineData(DesktopHistoryPhase.Completed)]
    public void RealtimeStatusNeverOverwritesIndependentHistoryStatus(DesktopHistoryPhase phase)
    {
        var session = new Session();
        using var vm = Create(session);
        var history = new DesktopHistoryProgress(phase, 13, 42, 1, HistoryFailureCode.InvalidData);
        session.Emit(new(true, "历史任务状态", "收件继续", history));
        var visible = vm.HistoryStatus;

        session.Emit(new(true, "已收到并归档新消息", "全部会话收件中"));

        Assert.Same(history, vm.HistoryProgress);
        Assert.Equal(visible, vm.HistoryStatus);
        Assert.Equal("已收到并归档新消息", vm.StatusMessage);
        Assert.Contains("13 页", vm.HistoryStatus);
        Assert.Contains("42 条", vm.HistoryStatus);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void IncompleteHistoryKeepsItsProgressAndStartupAndQuestionControlTheirOwnNotices(bool questionPreflight, bool startup)
    {
        var session = new Session();
        using var vm = Create(session);
        var history = new DesktopHistoryProgress(DesktopHistoryPhase.Failed, 19, 599, 1, HistoryFailureCode.Incomplete)
        {
            IsQuestionPreflight = questionPreflight, IsStartupBackfill = startup
        };

        session.Emit(new(true, "历史任务状态", "收件继续", history));

        Assert.Same(history, vm.HistoryProgress);
        Assert.Contains("历史补查未完成", vm.HistoryStatus);
        Assert.Contains("19 页 / 已处理 599 条", vm.HistoryStatus);
        Assert.Contains("Incomplete", vm.HistoryStatus);
        if (questionPreflight || startup) Assert.Empty(vm.WorkspaceNoticeMessage);
        else
        {
            Assert.Contains("可继续补查", vm.WorkspaceNoticeMessage);
            Assert.DoesNotContain("检查 QQ 连接", vm.WorkspaceNoticeMessage);
        }
    }

    [Fact]
    public void BackgroundTimeoutBelongsToTheStartupSummaryWhileManualTimeoutStillOffersRetry()
    {
        var session = new Session();
        using var vm = Create(session);
        var timeout = new DesktopHistoryProgress(DesktopHistoryPhase.Failed, 0, 0, 1, HistoryFailureCode.SourceTimeout);
        session.Emit(new(true, "启动补查", "收件继续", timeout with { IsStartupBackfill = true }));
        Assert.Equal(HistoryFailureCode.SourceTimeout, vm.HistoryProgress.ErrorCode);
        Assert.Empty(vm.WorkspaceNoticeMessage);

        session.Emit(new(true, "手动补查", "收件继续", timeout));
        Assert.Contains("SourceTimeout", vm.WorkspaceNoticeMessage);
        Assert.True(vm.WorkspaceNoticeIsError);
    }

    [Fact]
    public void FailureBeforeSessionProgressIsVisibleAndSurvivesRealtimeStatus()
    {
        var session = new Session { Failure = new ArgumentException("sensitive argument details") };
        using var vm = Create(session);
        vm.ConnectCommand.Execute(null);
        vm.Groups[0].IsSelected = true;

        vm.SynchronizeCommand.Execute(null);
        session.Emit(new(true, "实时消息到达", "收件中"));

        Assert.Equal(DesktopHistoryPhase.Failed, vm.HistoryProgress.Phase);
        Assert.Equal(HistoryFailureCode.InvalidRequest, vm.HistoryProgress.ErrorCode);
        Assert.Contains("InvalidRequest", vm.HistoryStatus);
        Assert.DoesNotContain("sensitive", vm.HistoryStatus);
    }

    [Fact]
    public void OuterCheckpointFailureRetainsLastPageCountsAndShowsOnlySafeInnerCode()
    {
        var session = new Session
        {
            Failure = new InvalidOperationException("sensitive outer details", new InvalidDataException("sensitive checkpoint details")),
            BeforeFailure = new(DesktopHistoryPhase.Reading, 7, 230)
        };
        using var vm = Create(session);
        vm.ConnectCommand.Execute(null);
        vm.Groups[0].IsSelected = true;

        vm.SynchronizeCommand.Execute(null);

        Assert.Equal(new(DesktopHistoryPhase.Failed, 7, 230, ErrorCode: HistoryFailureCode.InvalidData), vm.HistoryProgress);
        Assert.DoesNotContain("sensitive", vm.StatusMessage);
        Assert.DoesNotContain("sensitive", vm.HistoryStatus);
    }

    [Theory]
    [InlineData(HistoryFailureCode.MessageIdentityConflict)]
    [InlineData(HistoryFailureCode.StorageWriteDenied)]
    [InlineData(HistoryFailureCode.InvalidData)]
    [InlineData(HistoryFailureCode.AccessDenied)]
    [InlineData(HistoryFailureCode.StorageIo)]
    public void WrappedFailureIsClassifiedWithoutLeakingExceptionText(HistoryFailureCode expected)
    {
        Exception cause = expected switch
        {
            HistoryFailureCode.MessageIdentityConflict => new MessageIdentityConflictException("sensitive conflict"),
            HistoryFailureCode.StorageWriteDenied => new StorageWriteDeniedException(
                new(false, StorageOperatingMode.ReadOnly, 0, "sensitive storage reason")),
            HistoryFailureCode.InvalidData => new InvalidDataException("sensitive format"),
            HistoryFailureCode.AccessDenied => new UnauthorizedAccessException("sensitive path"),
            _ => new IOException("sensitive storage path")
        };
        var code = HistoryFailureClassifier.Classify(new InvalidOperationException("sensitive wrapper", cause));

        Assert.Equal(expected, code);
        Assert.DoesNotContain("sensitive", new DesktopHistoryProgress(DesktopHistoryPhase.Failed, ErrorCode: code).DisplayText);
    }

    private static MainWindowViewModel Create(Session session) => new(new LocalMessageQueryService(new EmptyStore()),
        [new GroupOptionViewModel("10001", "合成会话")],
        new TimeRangeViewModel(DateTimeOffset.Parse("2026-10-12T00:00:00Z"), DateTimeOffset.Parse("2026-10-14T00:00:00Z"),
            TimeZoneInfo.Utc, allowSampleFallback: false), liveSession: session);

    private sealed class EmptyStore : IMessageQueryStore
    {
        public IReadOnlyList<CanonicalMessage> SnapshotMessages() => [];
    }

    private sealed class Session : ILiveDesktopSession
    {
        public ActiveQueryScopeManager ScopeManager { get; } = new();
        public event Action<DesktopSessionStatus>? StatusChanged;
        public Exception? Failure { get; init; }
        public DesktopHistoryProgress? BeforeFailure { get; init; }
        public void Emit(DesktopSessionStatus status) => StatusChanged?.Invoke(status);
        public Task<IReadOnlyList<DesktopGroup>> ConnectAsync(CancellationToken cancellationToken)
        {
            Emit(new(true, "连接已核验", "收件中"));
            return Task.FromResult<IReadOnlyList<DesktopGroup>>([new("10001", "合成会话")]);
        }
        public Task SynchronizeAsync(IReadOnlyList<DesktopCollectionChoice> groups, DateTimeOffset startUtcInclusive,
            DateTimeOffset endUtcExclusive, CancellationToken cancellationToken)
        {
            if (BeforeFailure is not null) Emit(new(true, "历史进度", "收件中", BeforeFailure));
            if (Failure is not null) throw Failure;
            return Task.CompletedTask;
        }
        public void StopCollection() { }
    }
}
