using System.Collections.Concurrent;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Channels;
using System.Windows;
using QqAiAssistant.App.Models;
using QqAiAssistant.App.Presentation;
using QqAiAssistant.App.Services;
using QqAiAssistant.App.Services.AcademicWorkflow;
using QqAiAssistant.App.Services.LocalAi;
using QqAiAssistant.App.ViewModels;
using QqAiAssistant.Contracts.Messages;
using QqAiAssistant.Platform.Windows.Storage;
using QqAiAssistant.Search.Authorization;
using QqAiAssistant.Search.Catalog;
using QqAiAssistant.Search.Query;

namespace QqAiAssistant.App.Tests.ViewModels;

/// <summary>Two real view-model request paths sharing synthetic services; no QQ, network, credentials or disk history.</summary>
public sealed class IndependentChatWindowTests
{
    private static readonly DateTimeOffset Start = new(2026, 11, 16, 0, 0, 0, TimeSpan.Zero);
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SealedOfficialBatchAndMainChatCompleteIndependentlyInEitherStartOrder(bool chatStartsFirst)
    {
        const string account = "10001";
        const string group = "10002";
        const string sourceText = "课程资料放在教学平台的资料区。";
        const string chatAnswer = "这是主对话的合成回答。";
        var now = DateTimeOffset.UtcNow;
        var sent = now.AddMinutes(-12);
        var message = new CanonicalMessage(MessageIdentity.CreateStableNative(group, "official-overlap"),
            group, "合成课程群", "10008", "合成同学", sent, sent, sent,
            [new MessageElement(0, MessageElementKind.Text, sourceText)], new(account, ConversationKind.Group, group));
        await using var fixture = new Fixture(client: new HoldingClient(LocalAiDefaults.PreferredModelId, honorCancellation: true));
        await fixture.PrepareAsync();
        var owner = fixture.First;
        var app = (App)RuntimeHelpers.GetUninitializedObject(typeof(App));
        const BindingFlags instancePrivate = BindingFlags.Instance | BindingFlags.NonPublic;
        typeof(App).GetField("_chatQuestionOwners", instancePrivate)!.SetValue(app, new[] { owner });
        var waitForChat = typeof(App).GetMethod("WaitForAllChatQuestionsAsync", instancePrivate)!
            .CreateDelegate<Func<CancellationToken, Task>>(app);

        var path = Path.Combine(@"D:\QQ-AI-Assistant\Temp", $"academic-chat-overlap-{Guid.NewGuid():N}.db");
        var key = RandomNumberGenerator.GetBytes(32);
        try
        {
            using var archive = EncryptedMessageArchive.OpenForTests(path, key);
            archive.BindAccount(account);
            var payloadHash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(sourceText)));
            archive.Ingest([new(message, new MessageObservation("overlap-observation", message.MessageId,
                MessageSourceType.NapCatRealtime, "overlap-test", message.MessageId, payloadHash, "test/v1", "test/1",
                new(sent.ToString("O", CultureInfo.InvariantCulture), SourceTimestampKind.Iso8601,
                    SourceTimeZoneStatus.ExplicitOffset, originalUtcOffsetMinutes: 0, fractionalSecondDigits: 7), [], sent))]);
            var store = new AcademicWorkflowStore(archive, account);
            store.Enable([group], now.AddHours(-1));
            store.SeedPreview([], store.Snapshot(includeTimetableItems: false).AuthorizationVersion);
            store.ConfirmPreview();
            store.SaveLearningSettings(store.ReadLearningSnapshot().Settings with { Enabled = false });
            store.EnqueueBatch([new(message.MessageId, group, message.GroupDisplayName, sent)], receivedAtUtc: sent);

            // Use only the archive-facing portion of the QQ session and suppress catalog publication.
            var session = (LiveDesktopSession)RuntimeHelpers.GetUninitializedObject(typeof(LiveDesktopSession));
            typeof(LiveDesktopSession).GetField("_archive", instancePrivate)!.SetValue(session, archive);
            using var sessionLifetime = new CancellationTokenSource();
            sessionLifetime.Cancel();
            typeof(LiveDesktopSession).GetField("_lifetime", instancePrivate)!.SetValue(session, sessionLifetime);
            var backgroundModel = new BackgroundLocalAiClient(fixture.Client, waitForChat);
            await using var controller = new AcademicWorkflowController(session, backgroundModel, _ => Task.CompletedTask,
                deferBackgroundWorkers: true);
            controller.SetContext(account, [new(group, message.GroupDisplayName)]);
            Assert.Equal(1, controller.GetScheduleSnapshot().Workflow!.Pending);
            Assert.Empty(controller.GetScheduleSnapshot().ProcessingLedger);

            var finished = new TaskCompletionSource<AcademicDrawerSnapshot>(TaskCreationOptions.RunContinuationsAsynchronously);
            controller.Changed += ObserveBatch;
            using var timeout = new CancellationTokenSource(Timeout);
            var chat = chatStartsFirst ? await StartChatAsync() : null;
            controller.StartBackgroundWorkers();
            var batch = await fixture.Client.NextRequestAsync();
            Assert.Contains(batch.Request.Evidence, evidence => evidence.Text.Contains(sourceText, StringComparison.Ordinal));
            Assert.True(controller.GetScheduleSnapshot().ProcessingLiveState!.IsActive);
            if (chat is null) chat = await StartChatAsync();
            Assert.True(owner.HasAnyActiveChatQuestion);
            Assert.False(batch.Token.IsCancellationRequested);
            Assert.False(chat.Token.IsCancellationRequested);
            var waitUntilChatFinishes = waitForChat(timeout.Token);
            Assert.False(waitUntilChatFinishes.IsCompleted);

            batch.Complete("""[{"source":"m1","disposition":"background","decision_reason":"仅说明资料放置位置。","items":[]}]""");
            var completed = await finished.Task.WaitAsync(timeout.Token);
            Assert.True(owner.HasAnyActiveChatQuestion);
            Assert.False(chat.Response.Task.IsCompleted);
            Assert.Equal(0, completed.Workflow!.Pending);
            Assert.Equal(0, completed.Workflow.Failed);
            var run = Assert.Single(completed.ProcessingLedger);
            Assert.Equal(AcademicProcessingRunStatus.Succeeded, run.Status);
            Assert.Equal("新消息静默封批", run.TriggerReason);
            Assert.Equal(message.MessageId, Assert.Single(run.Entries).MessageId);
            Assert.DoesNotContain(message.MessageId, completed.ProcessingLiveState!.QueuedMessageIds);

            chat.Complete(chatAnswer);
            await FinishQuestionAsync(owner);
            await waitUntilChatFinishes;
            Assert.False(batch.Token.IsCancellationRequested);
            Assert.Equal(chatAnswer, Assert.Single(owner.ChatTurns).Answer);
            Assert.Equal(2, fixture.Client.RequestCount);
            Assert.Single(controller.GetScheduleSnapshot().ProcessingLedger);

            async Task<HeldRequest> StartChatAsync()
            {
                StartQuestion(owner, "解释一个公开概念", publicWeb: true);
                var request = await fixture.Client.NextRequestAsync();
                Assert.Contains("解释一个公开概念", request.Request.Question, StringComparison.Ordinal);
                return request;
            }

            void ObserveBatch()
            {
                var snapshot = controller.GetScheduleSnapshot();
                if (snapshot.ProcessingLedger.Any(run => run.Mode == AcademicProcessingRunMode.Official))
                    finished.TrySetResult(snapshot);
            }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
            foreach (var suffix in new[] { "", "-wal", "-shm", "-journal" }) File.Delete(path + suffix);
        }
    }

    [Theory]
    [InlineData("总结内容", true)]
    [InlineData("最近有什么猎奇消息", false)]
    public async Task OneQuickClickSubmitsTheVisibleCaptionThroughTheSameRouteAsTypingIt(string caption, bool summary)
    {
        var message = Message("quick-question", "新生拍到猎奇的校园展演，展览内容已经贴在门口。", Start.AddHours(1), "10001");
        await using var fixture = new Fixture([message]);
        await fixture.PrepareAsync();
        var quick = fixture.First;
        var typed = fixture.Second;
        var command = summary ? quick.SendSummaryQuestionCommand : quick.SendUnusualQuestionCommand;
        Assert.False(command.CanExecute(null));
        foreach (var viewModel in new[] { quick, typed })
        {
            viewModel.TimeRange.SetRange(Start, Start.AddDays(1));
            viewModel.Groups[0].IsSelected = true;
        }
        quick.AiQuestion = "我自己输入的草稿";
        Assert.False(command.CanExecute(null));
        command.Execute(null);
        Assert.Equal("我自己输入的草稿", quick.AiQuestion);
        Assert.Empty(quick.HistorySessions);
        quick.AiQuestion = string.Empty;
        quick.PublicWebEnabled = true;
        Assert.False(command.CanExecute(null));
        quick.PublicWebEnabled = false;
        Assert.True(command.CanExecute(null));

        command.Execute(null);
        var shortcutRequest = await fixture.Client.NextRequestAsync();
        Assert.Equal(caption, quick.AiPendingQuestion);
        Assert.Equal(caption, shortcutRequest.Request.Question.Split('\n', 2)[0]);
        Assert.False(command.CanExecute(null));
        Assert.Equal(message.MessageId, Assert.Single(shortcutRequest.Request.Evidence).MessageId);
        shortcutRequest.Complete("合成回答");
        await FinishQuestionAsync(quick);
        Assert.Equal(caption, Assert.Single(quick.ChatTurns).Question);
        Assert.True(command.CanExecute(null));

        StartQuestion(typed, caption, publicWeb: false);
        var typedRequest = await fixture.Client.NextRequestAsync();
        Assert.Equal(shortcutRequest.Request.Question, typedRequest.Request.Question);
        typedRequest.Complete("合成回答");
        await FinishQuestionAsync(typed);
    }

    [Fact]
    public async Task SharedAvailabilityRefreshDoesNotRepublishAnUnchangedAnswerState()
    {
        await using var fixture = new Fixture();
        await fixture.PrepareAsync();
        var viewModel = fixture.First;
        var answerStates = new List<bool>();
        viewModel.PropertyChanged += ObserveAnswerState;
        try
        {
            // The host refreshes peer availability at registration and on answer-state changes.
            viewModel.NotifyOtherChatWindowsChanged();
            Assert.Empty(answerStates);

            StartQuestion(viewModel, "会话状态测试", publicWeb: true);
            var request = await fixture.Client.NextRequestAsync();
            Assert.Equal([true], answerStates);
            request.Complete("会话状态已更新");
            await FinishQuestionAsync(viewModel);
            Assert.Equal([true, false], answerStates);
        }
        finally { viewModel.PropertyChanged -= ObserveAnswerState; }

        void ObserveAnswerState(object? sender, PropertyChangedEventArgs args)
        {
            if (args.PropertyName != nameof(MainWindowViewModel.IsAiBusy)) return;
            answerStates.Add(viewModel.IsAiBusy);
            // Cap feedback in the test so a regression reports an assertion instead of killing the test runner.
            if (answerStates.Count <= 2) viewModel.NotifyOtherChatWindowsChanged();
        }
    }

    [Fact]
    public async Task SingleWindowOnlyCreatesAnotherThreadAfterSubmissionAndSwitchesThroughHistoryWhileBusy()
    {
        await using var fixture = new Fixture();
        await fixture.PrepareAsync();
        var active = fixture.First;
        var other = fixture.Second;

        Assert.False(active.NewChatCommand.CanExecute(null));
        active.AiQuestion = "尚未提交的草稿";
        Assert.False(active.NewChatCommand.CanExecute(null));
        active.NewChatCommand.Execute(null);
        Assert.Equal("尚未提交的草稿", active.AiQuestion);
        Assert.Null(active.CurrentChatSessionId);
        Assert.Empty(active.HistorySessions);
        Assert.Empty(fixture.History.ListSessions());
        Assert.Equal(0, fixture.OpenWindowCalls);

        var newChatEnabled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        EventHandler enableNewChat = (_, _) =>
        {
            if (active.NewChatCommand.CanExecute(null)) newChatEnabled.TrySetResult();
        };
        active.NewChatCommand.CanExecuteChanged += enableNewChat;
        HeldRequest request;
        try
        {
            StartQuestion(active, "忙碌对话的已提交问题", publicWeb: true);
            request = await fixture.Client.NextRequestAsync();
            await newChatEnabled.Task.WaitAsync(Timeout);
        }
        finally { active.NewChatCommand.CanExecuteChanged -= enableNewChat; }

        var currentSession = Assert.IsType<string>(active.CurrentChatSessionId);
        active.NewChatCommand.Execute(null);
        Assert.Equal(1, fixture.OpenWindowCalls);
        Assert.False(request.Token.IsCancellationRequested);
        Assert.True(active.HasActiveQuestion);
        Assert.False(other.NewChatCommand.CanExecute(null));
        Assert.Equal(currentSession, Assert.Single(fixture.History.ListSessions()).SessionId);

        other.ConfigureActiveChatGuard(() => active.HasActiveQuestion);
        StartQuestion(other, "另一个对话的问题", publicWeb: true);
        var otherRequest = await fixture.Client.NextRequestAsync();
        otherRequest.Complete("另一个对话的回答");
        await FinishQuestionAsync(other);
        Assert.True(other.HasAnyActiveChatQuestion);

        ChatHistorySession? opened = null;
        active.ConfigureHistoryThreadNavigation(session =>
        {
            opened = session;
            return Task.CompletedTask;
        });
        active.OpenHistoryCommand.Execute(null);
        await active.HistoryRefreshTask.WaitAsync(Timeout);
        var selected = Assert.Single(active.HistorySessions, session => session.SessionId == other.CurrentChatSessionId);
        active.SelectedHistorySession = selected;
        Assert.True(active.OpenSelectedHistoryCommand.CanExecute(null));
        active.OpenSelectedHistoryCommand.Execute(null);
        await active.HistoryRefreshTask.WaitAsync(Timeout);
        Assert.Same(selected, opened);
        Assert.Equal(currentSession, active.CurrentChatSessionId);
        Assert.True(active.HasActiveQuestion);
        Assert.False(request.Token.IsCancellationRequested);
        Assert.Equal(ChatHistoryTurnStatus.Pending, Assert.Single(fixture.History.Turns(currentSession)).Status);

        request.Complete("切换后原对话继续生成的回答");
        await FinishQuestionAsync(active);
        Assert.False(other.HasAnyActiveChatQuestion);
        AssertSavedTurn(fixture.History, currentSession, "忙碌对话的已提交问题", "切换后原对话继续生成的回答");
    }

    [Fact]
    public async Task RunningHistoryMarkerTracksTheExactSessionAndClearsWhenIdle()
    {
        await using var fixture = new Fixture();
        var viewModel = fixture.First;
        var marker = new RunningChatMarkerConverter();
        var changes = 0;
        viewModel.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(MainWindowViewModel.RunningChatSessionIds)) changes++;
        };
        Visibility MarkerFor(string sessionId) => Assert.IsType<Visibility>(marker.Convert(
            [sessionId, viewModel.RunningChatSessionIds], typeof(Visibility), null!, CultureInfo.InvariantCulture));

        Assert.Equal(Visibility.Collapsed, MarkerFor("running"));
        viewModel.SetRunningChatSessions(new HashSet<string>(StringComparer.Ordinal) { "running" });
        Assert.Equal(1, changes);
        Assert.Equal(Visibility.Visible, MarkerFor("running"));
        Assert.Equal(Visibility.Collapsed, MarkerFor("different"));
        viewModel.SetRunningChatSessions(new HashSet<string>(StringComparer.Ordinal) { "running" });
        Assert.Equal(1, changes);

        viewModel.SetRunningChatSessions(new HashSet<string>(StringComparer.Ordinal));
        Assert.Equal(2, changes);
        Assert.Equal(Visibility.Collapsed, MarkerFor("running"));
    }

    [Fact]
    public async Task ConcurrentQuestionsKeepProgressAnswersAndHistorySeparateAndNewChatDoesNotDrainTheOriginal()
    {
        await using var fixture = new Fixture();
        await fixture.PrepareAsync();
        StartQuestion(fixture.First, "甲窗口公开问题", publicWeb: true);
        var first = await fixture.Client.NextRequestAsync();
        var firstSession = Assert.IsType<string>(fixture.First.CurrentChatSessionId);
        var firstPending = Assert.Single(fixture.History.Turns(firstSession));
        Assert.Equal(ChatHistoryTurnStatus.Pending, firstPending.Status);
        await ShowPreviewAsync(fixture.First, first, "甲窗口独立进度");
        fixture.First.AiQuestion = "甲窗口尚未发送的草稿";
        var firstDrain = fixture.First.WaitForActiveQuestionAsync(CancellationToken.None);

        Assert.True(fixture.First.NewChatCommand.CanExecute(null));
        fixture.First.NewChatCommand.Execute(null);

        Assert.Equal(1, fixture.OpenWindowCalls);
        Assert.False(firstDrain.IsCompleted);
        Assert.False(first.Token.IsCancellationRequested);
        Assert.True(fixture.First.IsAiBusy);
        Assert.Equal("甲窗口公开问题", fixture.First.AiPendingQuestion);
        Assert.Equal("甲窗口尚未发送的草稿", fixture.First.AiQuestion);
        Assert.Equal("甲窗口独立进度", fixture.First.AiStreamingText);
        Assert.Equal(firstSession, fixture.First.CurrentChatSessionId);
        Assert.Equal(firstPending.TurnId, Assert.Single(fixture.History.Turns(firstSession)).TurnId);
        Assert.Equal(ChatHistoryTurnStatus.Pending, Assert.Single(fixture.History.Turns(firstSession)).Status);

        StartQuestion(fixture.Second, "乙窗口公开问题", publicWeb: true);
        var second = await fixture.Client.NextRequestAsync();
        var secondSession = Assert.IsType<string>(fixture.Second.CurrentChatSessionId);
        Assert.NotEqual(firstSession, secondSession);
        Assert.NotEqual(firstPending.TurnId, Assert.Single(fixture.History.Turns(secondSession)).TurnId);
        Assert.NotEqual(first.Token, second.Token);
        Assert.Equal(2, fixture.History.ListSessions().Count);
        Assert.True(fixture.First.IsAiBusy);
        Assert.True(fixture.Second.IsAiBusy);
        Assert.Equal("甲窗口公开问题", first.Request.Question);
        Assert.Equal("乙窗口公开问题", second.Request.Question);
        Assert.True(AiRequestPolicy.IsIsolatedPublicWebRequest(first.Request));
        Assert.True(AiRequestPolicy.IsIsolatedPublicWebRequest(second.Request));
        await ShowPreviewAsync(fixture.Second, second, "乙窗口独立进度");
        Assert.Equal("甲窗口独立进度", fixture.First.AiStreamingText);
        Assert.Equal("乙窗口公开问题", fixture.Second.AiPendingQuestion);
        Assert.True(fixture.Second.NewChatCommand.CanExecute(null));

        // The second window finishes first; its completion must not finish or replace the first request.
        second.Complete("乙窗口完成回答");
        await FinishQuestionAsync(fixture.Second);
        Assert.True(fixture.First.IsAiBusy);
        Assert.False(firstDrain.IsCompleted);
        Assert.Empty(fixture.First.ChatTurns);
        Assert.Empty(fixture.First.AiAnswer);
        Assert.Equal("甲窗口独立进度", fixture.First.AiStreamingText);
        Assert.Equal("乙窗口完成回答", Assert.Single(fixture.Second.ChatTurns).Answer);
        Assert.Equal(ChatHistoryTurnStatus.Pending, Assert.Single(fixture.History.Turns(firstSession)).Status);

        first.Complete("甲窗口完成回答");
        await FinishQuestionAsync(fixture.First);
        await firstDrain.WaitAsync(Timeout);
        Assert.Equal("甲窗口公开问题", Assert.Single(fixture.First.ChatTurns).Question);
        Assert.Equal("甲窗口完成回答", Assert.Single(fixture.First.ChatTurns).Answer);
        Assert.Equal("乙窗口公开问题", Assert.Single(fixture.Second.ChatTurns).Question);
        Assert.Equal("乙窗口完成回答", Assert.Single(fixture.Second.ChatTurns).Answer);
        Assert.Equal("甲窗口尚未发送的草稿", fixture.First.AiQuestion);
        AssertSavedTurn(fixture.History, firstSession, "甲窗口公开问题", "甲窗口完成回答");
        AssertSavedTurn(fixture.History, secondSession, "乙窗口公开问题", "乙窗口完成回答");
        Assert.Empty(fixture.Archive.ReadScopes);
        Assert.Equal(0, fixture.Archive.UnscopedReads);
        Assert.Equal(0, fixture.Live.ConnectCalls);
        Assert.Equal(0, fixture.Live.SynchronizeCalls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CancellingOrClosingAnAdditionalWindowLeavesTheOtherRequestAndSharedReceptionRunning(bool closeWindow)
    {
        await using var fixture = new Fixture();
        await fixture.PrepareAsync();
        fixture.First.Groups[0].IsSelected = true;
        fixture.Second.Groups[1].IsSelected = true;
        var firstScope = Assert.IsType<ActiveQueryScope>(fixture.FirstScope.GetCurrent());
        var sharedScope = fixture.Live.ScopeManager.GetCurrent();
        StartQuestion(fixture.First, "仍需继续的公开问题", publicWeb: true);
        var first = await fixture.Client.NextRequestAsync();
        StartQuestion(fixture.Second, "将被停止的公开问题", publicWeb: true);
        var second = await fixture.Client.NextRequestAsync();
        var firstSession = Assert.IsType<string>(fixture.First.CurrentChatSessionId);
        var secondSession = Assert.IsType<string>(fixture.Second.CurrentChatSessionId);
        await ShowPreviewAsync(fixture.Second, second, "停止前的乙窗口进度");

        if (closeWindow)
        {
            // These are the close lifecycle hooks, not cancellation of the shared live service.
            await fixture.Second.DrainChatHistoryAsync();
            fixture.Second.Dispose();
            Assert.Null(fixture.SecondScope.GetCurrent());
        }
        else
        {
            Assert.True(fixture.Second.CancelAiCommand.CanExecute(null));
            fixture.Second.CancelAiCommand.Execute(null);
        }

        Assert.True(second.Token.IsCancellationRequested);
        Assert.False(first.Token.IsCancellationRequested);
        Assert.True(fixture.First.IsAiBusy);
        Assert.Same(firstScope, fixture.FirstScope.GetCurrent());
        Assert.Same(sharedScope, fixture.Live.ScopeManager.GetCurrent());
        Assert.Equal(0, fixture.Live.StopCollectionCalls);
        Assert.Equal(ChatHistoryTurnStatus.Pending, Assert.Single(fixture.History.Turns(firstSession)).Status);

        // The provider deliberately ignores cancellation, so a late successful response is also exercised.
        second.Report("停止后禁止显示的进度");
        await ShowPreviewAsync(fixture.First, first, "甲窗口仍能继续更新");
        second.Complete("停止后禁止显示的回答");
        await FinishQuestionAsync(fixture.Second);
        Assert.Empty(fixture.Second.ChatTurns);
        Assert.Empty(fixture.Second.AiAnswer);
        Assert.Empty(fixture.Second.AiStreamingText);
        Assert.Equal(ChatHistoryTurnStatus.Interrupted, Assert.Single(fixture.History.Turns(secondSession)).Status);
        Assert.True(fixture.First.IsAiBusy);
        Assert.Equal("甲窗口仍能继续更新", fixture.First.AiStreamingText);

        first.Complete("未被另一窗口中断的回答");
        await FinishQuestionAsync(fixture.First);
        AssertSavedTurn(fixture.History, firstSession, "仍需继续的公开问题", "未被另一窗口中断的回答");
        Assert.Equal("未被另一窗口中断的回答", Assert.Single(fixture.First.ChatTurns).Answer);
        Assert.Equal(0, fixture.Live.StopCollectionCalls);
        Assert.Same(sharedScope, fixture.Live.ScopeManager.GetCurrent());
    }

    [Fact]
    public async Task SharedArchiveRequestsUseEachWindowsGroupAndTimeScopeAndRevocationIsLocal()
    {
        var firstMessage = Message("first-start", "课程甲范围内", Start, "10001");
        var secondMessage = Message("second-start", "课程乙范围内", Start.AddHours(12), "10002");
        await using var fixture = new Fixture([
            firstMessage, secondMessage,
            Message("first-before", "课程甲开始前不得发送", Start.AddTicks(-1), "10001"),
            Message("first-end", "课程甲结束边界不得发送", Start.AddHours(6), "10001"),
            Message("second-before", "课程乙开始前不得发送", Start.AddHours(12).AddTicks(-1), "10002"),
            Message("second-end", "课程乙结束边界不得发送", Start.AddDays(1), "10002"),
            Message("foreign", "课程其他群不得发送", Start.AddHours(13), "10003")
        ]);
        await fixture.PrepareAsync();
        fixture.First.TimeRange.SetRange(Start, Start.AddHours(6));
        fixture.Second.TimeRange.SetRange(Start.AddHours(12), Start.AddDays(1));
        fixture.First.Groups[0].IsSelected = true;
        fixture.Second.Groups[1].IsSelected = true;
        var firstScope = Assert.IsType<ActiveQueryScope>(fixture.FirstScope.GetCurrent());
        var secondScope = Assert.IsType<ActiveQueryScope>(fixture.SecondScope.GetCurrent());
        var sharedScope = fixture.Live.ScopeManager.GetCurrent();
        Assert.NotEqual(firstScope.Generation, secondScope.Generation);
        Assert.Equal("10001", Assert.Single(firstScope.Scope.GroupIds));
        Assert.Equal("10002", Assert.Single(secondScope.Scope.GroupIds));
        Assert.NotSame(fixture.First.Groups[0], fixture.Second.Groups[0]);

        StartQuestion(fixture.First, "课程", publicWeb: false);
        var first = await fixture.Client.NextRequestAsync();
        StartQuestion(fixture.Second, "课程", publicWeb: false);
        var second = await fixture.Client.NextRequestAsync();
        Assert.Equal(firstMessage.MessageId, Assert.Single(first.Request.Evidence).MessageId);
        Assert.Equal(firstMessage.VisibleText, Assert.Single(first.Request.Evidence).Text);
        Assert.Equal(secondMessage.MessageId, Assert.Single(second.Request.Evidence).MessageId);
        Assert.Equal(secondMessage.VisibleText, Assert.Single(second.Request.Evidence).Text);
        Assert.DoesNotContain("不得发送", string.Join("", first.Request.Evidence.Concat(second.Request.Evidence).Select(item => item.Text)));
        Assert.Empty(first.Request.ConversationTurns);
        Assert.Empty(second.Request.ConversationTurns);
        Assert.Contains(fixture.Archive.ReadScopes, scope => ReferenceEquals(scope, firstScope.Scope));
        Assert.Contains(fixture.Archive.ReadScopes, scope => ReferenceEquals(scope, secondScope.Scope));
        Assert.Equal(0, fixture.Archive.UnscopedReads);
        var firstSession = Assert.IsType<string>(fixture.First.CurrentChatSessionId);
        var secondSession = Assert.IsType<string>(fixture.Second.CurrentChatSessionId);
        Assert.NotEqual(firstSession, secondSession);

        fixture.Second.RevokeCommand.Execute(null);

        Assert.Null(fixture.SecondScope.GetCurrent());
        Assert.Same(firstScope, fixture.FirstScope.GetCurrent());
        Assert.Same(sharedScope, fixture.Live.ScopeManager.GetCurrent());
        Assert.True(second.Token.IsCancellationRequested);
        Assert.False(first.Token.IsCancellationRequested);
        second.Complete("撤销范围后禁止显示的回答");
        await FinishQuestionAsync(fixture.Second);
        Assert.Empty(fixture.Second.ChatTurns);
        Assert.Empty(fixture.Second.AiAnswer);
        Assert.True(fixture.First.IsAiBusy);
        first.Complete("仅依据甲窗口授权原文的回答");
        await FinishQuestionAsync(fixture.First);

        var savedFirst = Assert.Single(fixture.History.Turns(firstSession));
        var savedSecond = Assert.Single(fixture.History.Turns(secondSession));
        Assert.Equal(ChatHistoryTurnStatus.Completed, savedFirst.Status);
        Assert.Equal(ChatHistoryTurnStatus.Interrupted, savedSecond.Status);
        Assert.Equal("10001", Assert.Single(savedFirst.Scope!.ConversationIds));
        Assert.Equal(Start, savedFirst.Scope.StartUtcInclusive);
        Assert.Equal(Start.AddHours(6), savedFirst.Scope.EndUtcExclusive);
        Assert.Equal("10002", Assert.Single(savedSecond.Scope!.ConversationIds));
        Assert.Equal(Start.AddHours(12), savedSecond.Scope.StartUtcInclusive);
        Assert.Equal(Start.AddDays(1), savedSecond.Scope.EndUtcExclusive);
        Assert.Equal("仅依据甲窗口授权原文的回答", Assert.Single(fixture.First.ChatTurns).Answer);
        Assert.Equal(0, fixture.Live.ConnectCalls);
        Assert.Equal(0, fixture.Live.SynchronizeCalls);
        Assert.Equal(0, fixture.Live.StopCollectionCalls);
    }

    private static void StartQuestion(MainWindowViewModel viewModel, string question, bool publicWeb)
    {
        viewModel.PublicWebEnabled = publicWeb;
        viewModel.AiQuestion = question;
        Assert.True(viewModel.AskAiCommand.CanExecute(null));
        viewModel.AskAiCommand.Execute(null);
        Assert.True(viewModel.IsAiBusy);
    }

    private static async Task ShowPreviewAsync(MainWindowViewModel viewModel, HeldRequest request, string text)
    {
        var observed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        PropertyChangedEventHandler handler = (_, args) =>
        {
            if (args.PropertyName == nameof(MainWindowViewModel.AiStreamingText) && viewModel.AiStreamingText == text)
                observed.TrySetResult();
        };
        viewModel.PropertyChanged += handler;
        try
        {
            request.Report(text);
            await observed.Task.WaitAsync(Timeout);
        }
        finally { viewModel.PropertyChanged -= handler; }
    }

    private static async Task FinishQuestionAsync(MainWindowViewModel viewModel)
    {
        await viewModel.WaitForActiveQuestionAsync(CancellationToken.None).WaitAsync(Timeout);
        await viewModel.ChatHistorySaveTask.WaitAsync(Timeout);
        var stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        EventHandler handler = (_, _) =>
        {
            if (!viewModel.AskAiCommand.IsRunning) stopped.TrySetResult();
        };
        viewModel.AskAiCommand.CanExecuteChanged += handler;
        try
        {
            if (!viewModel.AskAiCommand.IsRunning) stopped.TrySetResult();
            await stopped.Task.WaitAsync(Timeout);
        }
        finally { viewModel.AskAiCommand.CanExecuteChanged -= handler; }
        Assert.False(viewModel.IsAiBusy);
    }

    private static void AssertSavedTurn(SharedHistoryStore history, string sessionId, string question, string answer)
    {
        var saved = Assert.Single(history.Turns(sessionId));
        Assert.Equal(ChatHistoryTurnStatus.Completed, saved.Status);
        Assert.Equal(question, saved.Question);
        Assert.Equal(answer, saved.Answer);
        Assert.Null(saved.Scope);
        Assert.Empty(saved.Sources);
    }

    private static CanonicalMessage Message(string id, string text, DateTimeOffset at, string groupId) =>
        new(MessageIdentity.CreateStableNative(groupId, id), groupId, "合成课程群", "synthetic-sender", "合成同学",
            at, at, at, [new MessageElement(0, MessageElementKind.Text, text)]);

    private sealed class Fixture : IAsyncDisposable
    {
        internal Fixture(IReadOnlyList<CanonicalMessage>? messages = null, HoldingClient? client = null)
        {
            Archive = new SyntheticArchive(messages ?? []);
            Client = client ?? new();
            var proposal = Live.ScopeManager.Propose(new(["shared-service-scope"], Start, Start.AddDays(1)));
            Live.ScopeManager.Apply(proposal, Live.ScopeManager.Confirm(proposal));
            First = Create(FirstScope);
            Second = Create(SecondScope);
            First.ConfigureChatWindows(OpenWindow);
            Second.ConfigureChatWindows(OpenWindow, isAdditionalChatWindow: true);
            First.ConfigureChatHistory(History);
            Second.ConfigureChatHistory(History);
        }

        internal FakeLiveSession Live { get; } = new();
        internal HoldingClient Client { get; }
        internal SharedHistoryStore History { get; } = new();
        internal ActiveQueryScopeManager FirstScope { get; } = new();
        internal ActiveQueryScopeManager SecondScope { get; } = new();
        internal SyntheticArchive Archive { get; }
        internal MainWindowViewModel First { get; }
        internal MainWindowViewModel Second { get; }
        internal int OpenWindowCalls { get; private set; }

        private bool OpenWindow() { OpenWindowCalls++; return true; }

        private MainWindowViewModel Create(ActiveQueryScopeManager scope) => new(new LocalMessageQueryService(Archive),
            [new GroupOptionViewModel("10001", "合成甲群"), new GroupOptionViewModel("10002", "合成乙群")],
            new TimeRangeViewModel(Start, Start.AddDays(1), TimeZoneInfo.Utc, allowSampleFallback: false),
            liveSession: Live, confirmAiScope: _ => true, autoAuthorizeSelectedScope: true,
            aiClient: Client, aiEvidenceBuilder: new LocalAiEvidenceBuilder(scope, Archive),
            ensureAiRuntime: _ => Task.CompletedTask, chatScopeManager: scope);

        internal async Task PrepareAsync()
        {
            await Task.WhenAll(First.HistoryRefreshTask, Second.HistoryRefreshTask).WaitAsync(Timeout);
            await ModelCatalogTestSupport.RefreshAsync(First);
            await ModelCatalogTestSupport.RefreshAsync(Second);
            Assert.Same(FirstScope, First.ChatScopeManager);
            Assert.Same(SecondScope, Second.ChatScopeManager);
            Assert.NotSame(FirstScope, SecondScope);
            Assert.NotSame(Live.ScopeManager, FirstScope);
            Assert.NotSame(Live.ScopeManager, SecondScope);
        }

        public async ValueTask DisposeAsync()
        {
            Second.Dispose();
            First.Dispose();
            Client.ReleaseAll();
            await Task.WhenAll(First.WaitForActiveQuestionAsync(CancellationToken.None),
                Second.WaitForActiveQuestionAsync(CancellationToken.None)).WaitAsync(Timeout);
            await Task.WhenAll(First.ChatHistorySaveTask, Second.ChatHistorySaveTask).WaitAsync(Timeout);
        }
    }

    private sealed record HeldRequest(AiRequest Request, CancellationToken Token, IProgress<AiStreamingProgress>? Progress)
    {
        internal TaskCompletionSource<AiCompletion> Response { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal void Report(string text)
        {
            Assert.IsAssignableFrom<IProgress<AiStreamingProgress>>(Progress).Report(new(text.Length, text));
        }
        internal void Complete(string answer) => Response.TrySetResult(new(answer, AiCompletionStatus.Completed, "stop")
        { Usage = new(10, 5, 15) });
    }

    private sealed class HoldingClient(string modelId = "synthetic-chat-model", bool honorCancellation = false) : IStreamingLocalAiClient
    {
        private readonly Channel<HeldRequest> _started = Channel.CreateUnbounded<HeldRequest>();
        private readonly ConcurrentQueue<HeldRequest> _requests = new();
        private int _releaseOnArrival;
        internal int RequestCount => _requests.Count;
        public Task<IReadOnlyList<AiModel>> GetModelsAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<AiModel>>([new(modelId)]);
        public Task<AiCompletion> CompleteAsync(AiRequest request, CancellationToken cancellationToken = default) =>
            Hold(request, null, cancellationToken);
        public Task<AiCompletion> CompleteStreamingAsync(AiRequest request, IProgress<AiStreamingProgress>? progress = null,
            CancellationToken cancellationToken = default) => Hold(request, progress, cancellationToken);
        private Task<AiCompletion> Hold(AiRequest request, IProgress<AiStreamingProgress>? progress, CancellationToken token)
        {
            var held = new HeldRequest(request, token, progress);
            _requests.Enqueue(held);
            Assert.True(_started.Writer.TryWrite(held));
            if (Volatile.Read(ref _releaseOnArrival) != 0) held.Complete("合成测试清理");
            // Most tests hold late responses to exercise the host's cancellation guard.
            return honorCancellation ? held.Response.Task.WaitAsync(token) : held.Response.Task;
        }
        internal Task<HeldRequest> NextRequestAsync() => _started.Reader.ReadAsync().AsTask().WaitAsync(Timeout);
        internal void ReleaseAll()
        {
            Volatile.Write(ref _releaseOnArrival, 1);
            foreach (var request in _requests) request.Complete("合成测试清理");
        }
    }

    private sealed class SyntheticArchive(IReadOnlyList<CanonicalMessage> messages) : IBoundedMessageQueryStore
    {
        internal ConcurrentQueue<QueryScope> ReadScopes { get; } = new();
        internal int UnscopedReads;
        public IReadOnlyList<CanonicalMessage> ReadMessages(QueryScope scope, int maximumResults)
        {
            ReadScopes.Enqueue(scope);
            // Return all groups and dates so the real evidence builder must enforce each window's authorization.
            return messages.Take(maximumResults).ToArray();
        }
        public IReadOnlyList<CanonicalMessage> SnapshotMessages(QueryScope scope)
        {
            ReadScopes.Enqueue(scope);
            return messages;
        }
        public IReadOnlyList<CanonicalMessage> SnapshotMessages()
        {
            Interlocked.Increment(ref UnscopedReads);
            throw new InvalidOperationException("An unscoped archive read is forbidden in this fixture.");
        }
    }

    private sealed class FakeLiveSession : ILiveDesktopSession
    {
        public ActiveQueryScopeManager ScopeManager { get; } = new();
        public event Action<DesktopSessionStatus>? StatusChanged { add { } remove { } }
        internal int ConnectCalls;
        internal int SynchronizeCalls;
        internal int StopCollectionCalls;
        public Task<IReadOnlyList<DesktopGroup>> ConnectAsync(CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref ConnectCalls);
            return Task.FromResult<IReadOnlyList<DesktopGroup>>([]);
        }
        public Task SynchronizeAsync(IReadOnlyList<DesktopCollectionChoice> groups, DateTimeOffset startUtcInclusive,
            DateTimeOffset endUtcExclusive, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref SynchronizeCalls);
            return Task.CompletedTask;
        }
        public void StopCollection() => Interlocked.Increment(ref StopCollectionCalls);
    }

    private sealed class SharedHistoryStore : IChatHistoryStore
    {
        private readonly Lock _sync = new();
        private readonly Dictionary<string, (ChatHistorySession Session, List<ChatHistoryTurn> Turns)> _sessions = [];
        public string AccountId => "10001";
        public IReadOnlyList<ChatHistorySession> ListSessions(int offset = 0, int count = 50)
        {
            lock (_sync) return _sessions.Values.Select(entry => entry.Session).OrderByDescending(session => session.UpdatedAtUtc)
                .Skip(offset).Take(count).ToArray();
        }
        internal IReadOnlyList<ChatHistoryTurn> Turns(string sessionId)
        {
            lock (_sync) return _sessions[sessionId].Turns.ToArray();
        }
        public ChatHistoryPage ReadTurns(string sessionId, long? beforeSequence = null, int count = 50)
        {
            lock (_sync)
            {
                var turns = _sessions[sessionId].Turns;
                var end = beforeSequence.HasValue ? (int)beforeSequence.Value - 1 : turns.Count;
                var start = Math.Max(0, end - count);
                return new(turns.Skip(start).Take(end - start).ToArray(), start > 0 ? start + 1 : null);
            }
        }
        public void SaveTurn(ChatHistorySession session, ChatHistoryTurn turn)
        {
            lock (_sync)
            {
                if (!_sessions.TryGetValue(session.SessionId, out var existing)) existing = (session, []);
                var index = existing.Turns.FindIndex(saved => saved.TurnId == turn.TurnId);
                if (index < 0) existing.Turns.Add(turn); else existing.Turns[index] = turn;
                _sessions[session.SessionId] = (session with { TurnCount = existing.Turns.Count }, existing.Turns);
            }
        }
    }
}
