using System.Text.Json;
using QqAiAssistant.App.Models;
using QqAiAssistant.App.Services;
using QqAiAssistant.App.Services.LocalAi;
using QqAiAssistant.App.ViewModels;
using QqAiAssistant.Contracts.Messages;
using QqAiAssistant.Search.Authorization;
using QqAiAssistant.Search.Catalog;
using QqAiAssistant.Search.Query;

namespace QqAiAssistant.App.Tests.ViewModels;

/// <summary>Entirely synthetic orchestration tests: no configuration, credentials, QQ or model service.</summary>
public sealed class LocalAiMainWindowViewModelTests
{
    private static readonly DateTimeOffset Start = DateTimeOffset.Parse("2026-10-12T00:00:00Z");

    [Fact]
    public async Task AcceptedQuestionImmediatelyConsumesDraftWithoutCancellingItsOwnRequest()
    {
        using var test = new Fixture();
        await PrepareAsync(test);
        var response = new TaskCompletionSource<AiCompletion>(TaskCreationOptions.RunContinuationsAsynchronously);
        var requested = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        test.Client.CompletionHandler = (request, token) =>
        {
            Assert.Empty(test.ViewModel.AiQuestion);
            Assert.Equal("课程", test.ViewModel.AiPendingQuestion);
            Assert.False(token.IsCancellationRequested);
            requested.TrySetResult();
            return response.Task;
        };
        var operation = RunAsync(test.ViewModel, test.ViewModel.AskAiCommand);
        await requested.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Empty(test.ViewModel.AiQuestion);
        response.SetResult(new("合成回答", AiCompletionStatus.Completed, "stop"));
        await operation;
        Assert.Empty(test.ViewModel.AiQuestion);
        Assert.False(test.ViewModel.HasRecoverableAiDraft);
        Assert.Equal("课程", Assert.Single(test.ViewModel.ChatTurns).Question);
    }

    [Fact]
    public async Task FullReadFollowUpKeepsItsSessionAcrossDraftEditsAndMovingEndUntilContentChanges()
    {
        var clock = new TestTimeProvider(Start.AddHours(12));
        using var test = new Fixture(fullRead: true, timeProvider: clock);
        test.ViewModel.TimeRange.FollowNow = true;
        await PrepareAsync(test);
        test.Client.CompletionHandler = CompleteSingleBatch;

        await RunAsync(test.ViewModel, test.ViewModel.AskAiCommand);
        var originalScope = Assert.IsType<ActiveQueryScope>(test.Session.ScopeManager.GetCurrent());
        var session = Assert.IsType<AiAppendSession>(Assert.Single(test.Client.Requests).AppendSession);
        Assert.StartsWith("scope:", session.SessionKey, StringComparison.Ordinal);
        Assert.True(session.HasPriorTurns);

        test.ViewModel.AiQuestion = "教";
        Assert.True(session.HasPriorTurns);
        test.ViewModel.AiQuestion = "教室在哪里";
        clock.Now = clock.Now.AddMinutes(1);
        await RunAsync(test.ViewModel, test.ViewModel.AskAiCommand);
        var refreshedScope = Assert.IsType<ActiveQueryScope>(test.Session.ScopeManager.GetCurrent());
        Assert.NotEqual(originalScope.Generation, refreshedScope.Generation);
        Assert.Equal(clock.Now, refreshedScope.Scope.EndUtcExclusive);
        Assert.Same(session, test.Client.Requests[1].AppendSession);
        Assert.Empty(test.ViewModel.AiQuestion);

        // Same message count and identity, but the archive returned corrected visible text.
        test.Store.Messages = [Message("default", "课程安排在另一间合成教室", Start.AddHours(1))];
        test.ViewModel.AiQuestion = "更具体的地点";
        await RunAsync(test.ViewModel, test.ViewModel.AskAiCommand);
        var updated = Assert.IsType<AiAppendSession>(test.Client.Requests[2].AppendSession);
        Assert.NotEqual(session.SessionKey, updated.SessionKey);
        Assert.False(session.HasPriorTurns);
        Assert.Equal(3, test.ViewModel.ChatTurns.Count);
    }

    [Theory]
    [InlineData("group")]
    [InlineData("time")]
    [InlineData("follow-now")]
    [InlineData("model")]
    [InlineData("effort")]
    [InlineData("provider")]
    [InlineData("media")]
    [InlineData("attachment")]
    [InlineData("new-chat")]
    public async Task ChangingScopeOrChatSettingsClosesThePreviousFullReadSession(string setting)
    {
        using var test = new Fixture(fullRead: true);
        if (setting == "follow-now") test.ViewModel.TimeRange.FollowNow = true;
        if (setting == "effort")
            test.Client.ModelsHandler = _ => Task.FromResult<IReadOnlyList<AiModel>>([new(LocalAiDefaults.PreferredModelId)]);
        if (setting == "provider")
        {
            var qwen = new FakeClient();
            test.ViewModel.ConfigureQwenProvider(qwen, new FullReadAiService(qwen,
                new FullReadPlanner(test.Session.ScopeManager, test.Store)), _ => Task.FromResult(false));
        }
        await PrepareAsync(test);
        test.Client.CompletionHandler = CompleteSingleBatch;
        await RunAsync(test.ViewModel, test.ViewModel.AskAiCommand);
        var session = Assert.IsType<AiAppendSession>(Assert.Single(test.Client.Requests).AppendSession);
        Assert.True(session.HasPriorTurns);

        switch (setting)
        {
            case "group": test.ViewModel.Groups[1].IsSelected = true; break;
            case "time": test.ViewModel.TimeRange.SetRange(Start, Start.AddHours(12)); break;
            case "follow-now": test.ViewModel.TimeRange.FollowNow = false; break;
            case "model": test.ViewModel.SelectedAiModel = "synthetic-b"; break;
            case "effort": test.ViewModel.SelectedAiReasoningOption =
                test.ViewModel.AiReasoningOptions.First(option => option.Value != test.ViewModel.SelectedAiReasoningOption?.Value); break;
            case "provider": test.ViewModel.ApplyGlobalAiProvider(MainWindowViewModel.QwenProvider, loadModels: false); break;
            case "media": test.ViewModel.Groups[0].MediaMode = ConversationMediaMode.OnDemand; break;
            case "attachment": Assert.True(test.ViewModel.AddPreparedAttachment(new("test-file", "合成附件", "docx",
                UnitCount: 1, TextCharacters: 10, HasUnreadVisuals: false, Notice: string.Empty))); break;
            case "new-chat": test.ViewModel.NewChatCommand.Execute(null); break;
        }

        Assert.False(session.HasPriorTurns);
    }

    private static Task<AiCompletion> CompleteSingleBatch(AiRequest request, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var source = Assert.Single(request.Evidence);
        var session = Assert.IsType<AiAppendSession>(request.AppendSession);
        var answer = JsonSerializer.Serialize(new
        {
            findings = new[] { new { text = source.Text, sources = new[] { new { message_id = source.MessageId, quote = source.Text } } } },
            sections = Array.Empty<object>()
        });
        session.RecordCompletedTurn("合成系统提示", request.Question, answer, citations: null);
        return Task.FromResult(new AiCompletion(answer, AiCompletionStatus.Completed, "stop")
        {
            Usage = new AiTokenUsage(100, 20, 120)
        });
    }

    [Theory]
    [InlineData(0L, false, true)]
    [InlineData(0L, true, false)]
    [InlineData(500_000L, false, false)]
    public async Task OnlyCompletedQuestionWithAnOmittedUsageReceiptAndNoCumulativeLimitIsDisplayed(
        long limit, bool invalidUsage, bool displayed)
    {
        using var test = new Fixture();
        test.ViewModel.ConfigureAiBudgetPreferences(limit, null);
        await PrepareAsync(test);
        test.Client.CompletionHandler = (_, _) => Task.FromResult(new AiCompletion("合成回答", AiCompletionStatus.Completed, "stop")
        {
            HasInvalidTokenUsage = invalidUsage
        });

        await RunAsync(test.ViewModel, test.ViewModel.AskAiCommand);

        Assert.Equal(1, test.Client.CompletionCalls);
        if (displayed)
        {
            var turn = Assert.Single(test.ViewModel.ChatTurns);
            Assert.Equal("合成回答", turn.Answer);
            Assert.Equal(1, turn.ModelRequests);
            Assert.Equal(0, turn.UsageReportedRequests);
            Assert.Contains("用量未知", turn.CompletionSummary, StringComparison.Ordinal);
        }
        else
        {
            Assert.Empty(test.ViewModel.ChatTurns);
            Assert.True(test.ViewModel.HasRecoverableAiDraft);
        }
    }

    [Fact]
    public async Task FailedQuestionIsRecoverableButNeverOverwritesANewerDraft()
    {
        using var test = new Fixture();
        await PrepareAsync(test);
        var response = new TaskCompletionSource<AiCompletion>(TaskCreationOptions.RunContinuationsAsynchronously);
        var requested = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        test.Client.CompletionHandler = (_, _) => { requested.TrySetResult(); return response.Task; };
        var operation = RunAsync(test.ViewModel, test.ViewModel.AskAiCommand);
        await requested.Task.WaitAsync(TimeSpan.FromSeconds(5));
        test.ViewModel.AiQuestion = "稍后发送的新问题";
        response.SetException(new InvalidOperationException("Synthetic unsafe provider body"));
        await operation;
        Assert.Equal("稍后发送的新问题", test.ViewModel.AiQuestion);
        Assert.True(test.ViewModel.HasRecoverableAiDraft);
        Assert.False(test.ViewModel.RestoreAiDraftCommand.CanExecute(null));
        test.ViewModel.RestoreAiDraftCommand.Execute(null);
        Assert.Equal("稍后发送的新问题", test.ViewModel.AiQuestion);
        test.ViewModel.AiQuestion = string.Empty;
        Assert.True(test.ViewModel.RestoreAiDraftCommand.CanExecute(null));
        test.ViewModel.RestoreAiDraftCommand.Execute(null);
        Assert.Equal("课程", test.ViewModel.AiQuestion);
        Assert.False(test.ViewModel.HasRecoverableAiDraft);
    }

    [Fact]
    public async Task ProviderSwitchSeparatesClientsRuntimeAndDisclosuresWithoutAutomaticFallback()
    {
        using var test = new Fixture();
        var qwen = new FakeClient
        {
            ModelsHandler = _ => Task.FromResult<IReadOnlyList<AiModel>>([new(QwenAiDefaults.ModelId)]),
            CompletionHandler = (_, _) => Task.FromException<AiCompletion>(new LocalAiException("rate_limited", "合成免费额度已停止"))
        };
        test.ViewModel.ConfigureQwenProvider(qwen, new FullReadAiService(qwen,
            new FullReadPlanner(test.Session.ScopeManager, test.Store, QwenAiDefaults.InputByteBudget, "阿里云千问")), _ => Task.FromResult(false));
        test.ViewModel.SelectedAiProvider = MainWindowViewModel.QwenProvider;
        Assert.Equal("dashscope.aliyuncs.com", test.ViewModel.AiRecipient);
        Assert.Contains("dashscope.aliyuncs.com", test.ViewModel.AiDataDisclosure, StringComparison.Ordinal);
        Assert.DoesNotContain("OpenAI", test.ViewModel.HelpPrivacyText, StringComparison.Ordinal);
        Assert.False(test.ViewModel.LoginAiSubscriptionCommand.CanExecute(null));
        await PrepareAsync(test);
        Assert.Equal(0, test.RuntimeCalls);
        Assert.Equal(0, test.Client.ModelCalls);
        await RunAsync(test.ViewModel, test.ViewModel.AskAiCommand);
        Assert.Equal(1, qwen.CompletionCalls);
        Assert.Equal(0, test.Client.CompletionCalls);
        Assert.Equal(0, test.RuntimeCalls);
        Assert.True(test.ViewModel.HasRecoverableAiDraft);
        test.ViewModel.SelectedAiProvider = MainWindowViewModel.CodexProvider;
        await test.ViewModel.AiModelCatalogTask;
        Assert.Equal(new[] { "synthetic-a", "synthetic-b" }, test.ViewModel.AiModels);
        Assert.Equal("synthetic-a", test.ViewModel.SelectedAiModel);
        Assert.Equal("OpenAI", test.ViewModel.AiRecipient);
        Assert.Equal("低", test.ViewModel.AiEffortLabel);
    }

    [Fact]
    public void StartupSelectionTimeAndQuestionChangesNeverStartModelOrReadSourceMessages()
    {
        using var test = new Fixture();

        Assert.True(test.ViewModel.IsAiAvailable);
        Assert.False(test.ViewModel.CanAskAi);
        test.ViewModel.Groups[0].IsSelected = true;
        test.ViewModel.TimeRange.SetRange(Start.AddHours(1), Start.AddHours(12));
        test.ViewModel.AiQuestion = "课程安排";

        Assert.NotNull(test.Session.ScopeManager.GetCurrent());
        Assert.Equal(0, test.RuntimeCalls);
        Assert.Equal(0, test.LoginCalls);
        Assert.Equal(0, test.Client.ModelCalls);
        Assert.Equal(0, test.Client.CompletionCalls);
        Assert.Equal(0, test.Store.BoundedReads);
        Assert.Equal(0, test.Store.ScopedReads);
        Assert.Equal(0, test.Session.ConnectCalls);
        Assert.Equal(0, test.Session.SynchronizeCalls);
    }

    [Fact]
    public async Task ExplicitModelConnectionOnlyListsModelsAndDoesNotReadArchiveOrLoginQq()
    {
        using var test = new Fixture();
        test.ViewModel.Groups[0].IsSelected = true;
        test.ViewModel.AiQuestion = "课程";
        test.Client.ModelsHandler = token =>
        {
            Assert.Equal(1, test.RuntimeCalls);
            Assert.False(token.IsCancellationRequested);
            return Task.FromResult<IReadOnlyList<AiModel>>([new("synthetic-a"), new("synthetic-b")]);
        };

        await RunAsync(test.ViewModel, test.ViewModel.ConnectAiModelCommand);

        Assert.Equal(1, test.RuntimeCalls);
        Assert.Equal(1, test.Client.ModelCalls);
        Assert.Equal(0, test.Client.CompletionCalls);
        Assert.Equal(0, test.LoginCalls);
        Assert.Equal(0, test.Store.BoundedReads);
        Assert.Equal(0, test.Store.ScopedReads);
        Assert.Equal(0, test.Session.ConnectCalls);
        Assert.Equal(0, test.Session.SynchronizeCalls);
        Assert.Equal(new[] { "synthetic-a", "synthetic-b" }, test.ViewModel.AiModels);
        Assert.Equal("synthetic-a", test.ViewModel.SelectedAiModel);
        Assert.True(test.ViewModel.CanAskAi);
    }

    [Fact]
    public async Task RefreshingModelsPreservesCompletedAnswerAndConversationEvenWhenTheModelChanges()
    {
        using var test = new Fixture();
        await PrepareAsync(test);
        await RunAsync(test.ViewModel, test.ViewModel.AskAiCommand);
        var answer = test.ViewModel.AiAnswer;
        var turns = test.ViewModel.ChatTurns.ToArray();
        var completions = test.Client.CompletionCalls;
        var reads = test.Store.BoundedReads + test.Store.ScopedReads;
        Assert.NotEmpty(answer);
        test.Client.ModelsHandler = _ => Task.FromResult<IReadOnlyList<AiModel>>([new("new-listed-model")]);

        await ModelCatalogTestSupport.RefreshAsync(test.ViewModel);

        Assert.Equal("new-listed-model", test.ViewModel.SelectedAiModel);
        Assert.Equal(answer, test.ViewModel.AiAnswer);
        Assert.Equal(turns, test.ViewModel.ChatTurns);
        Assert.Equal(completions, test.Client.CompletionCalls);
        Assert.Equal(reads, test.Store.BoundedReads + test.Store.ScopedReads);
        Assert.False(test.ViewModel.IsAiBusy);
    }

    [Fact]
    public async Task AskingRequiresAnAuthorizedRangeEvenWhenModelsAndQuestionAreReady()
    {
        using var test = new Fixture(autoAuthorize: false);
        await RunAsync(test.ViewModel, test.ViewModel.ConnectAiModelCommand);
        test.ViewModel.AiQuestion = "课程";
        test.ViewModel.Groups[0].IsSelected = true;

        Assert.Null(test.Session.ScopeManager.GetCurrent());
        Assert.False(test.ViewModel.AskAiCommand.CanExecute(null));
        test.ViewModel.AskAiCommand.Execute(null);
        Assert.Equal(0, test.Client.CompletionCalls);
        Assert.Equal(0, test.Store.BoundedReads);

        test.ViewModel.AuthorizeCommand.Execute(null);
        Assert.NotNull(test.Session.ScopeManager.GetCurrent());
        Assert.True(test.ViewModel.CanAskAi);
        test.ViewModel.RevokeCommand.Execute(null);
        Assert.False(test.ViewModel.CanAskAi);
        Assert.Equal(0, test.Client.CompletionCalls);
    }

    [Fact]
    public async Task PublicWebModeWorksWithoutQqAuthorizationAndKeepsOnlyToolLinks()
    {
        using var test = new Fixture(autoAuthorize: false);
        var memoryReads = 0;
        test.ViewModel.ConfigureWorkspaceMemory(() => { memoryReads++; return "不得发送的合成资料"; });
        await RunAsync(test.ViewModel, test.ViewModel.ConnectAiModelCommand);
        test.ViewModel.Groups[0].IsSelected = true;
        test.ViewModel.AiQuestion = "公开机构如何说明这件事？";
        Assert.False(test.ViewModel.CanAskAi);
        Assert.Equal("问问这段聊天…", test.ViewModel.AiQuestionHint);
        test.ViewModel.PublicWebEnabled = true;
        Assert.True(test.ViewModel.CanAskAi);
        Assert.Equal("提问或粘贴公开网页链接…", test.ViewModel.AiQuestionHint);
        test.Client.CompletionHandler = (_, _) => Task.FromResult(new AiCompletion(
            "[查阅出处](https://www.iana.org/help/example-domains) 和 [模型写的链接](https://example.org/other)",
            AiCompletionStatus.Completed, "stop")
        {
            Usage = new(10, 5, 15),
            PublicWebSources =
            [
                new("https://www.iana.org/help/example-domains?utm_source=public-test", "IANA") { WasOpened = true },
                new("http://127.0.0.1/synthetic", "本机")
            ]
        });

        await RunAsync(test.ViewModel, test.ViewModel.AskAiCommand);

        var request = Assert.Single(test.Client.Requests);
        Assert.Equal("公开机构如何说明这件事？", request.Question);
        Assert.True(request.EnablePublicWeb);
        Assert.True(AiRequestPolicy.IsIsolatedPublicWebRequest(request));
        Assert.Equal(0, memoryReads);
        Assert.Equal(0, test.Store.BoundedReads + test.Store.ScopedReads + test.Store.UnscopedReads);
        Assert.Equal(0, test.Session.SynchronizeCalls);
        Assert.Null(test.Session.ScopeManager.GetCurrent());
        var turn = Assert.Single(test.ViewModel.ChatTurns);
        Assert.Null(turn.ScopeSnapshot);
        Assert.True(turn.IsPublicWebAnswer);
        Assert.Equal("IANA", Assert.Single(turn.Presentation.Sections.SelectMany(section => section.Resources)).Title);
        Assert.Equal("https://www.iana.org/help/example-domains", Assert.Single(turn.Presentation.Sections.SelectMany(
            section => section.Blocks).SelectMany(block => block.Inlines), inline => inline.Url is not null).Url);
    }

    [Fact]
    public async Task ExplicitQuestionSendsOnlyMatchingEvidenceInCurrentGroupAndInclusiveExclusiveTime()
    {
        var atStart = Message("at-start", "课程从起点开始", Start);
        var inside = Message("inside", "课程安排：请核对教室", Start.AddHours(1));
        using var test = new Fixture(messages:
        [
            atStart, inside,
            Message("before", "课程-范围之前不得发送", Start.AddTicks(-1)),
            Message("end", "课程-结束边界不得发送", Start.AddDays(1)),
            Message("other-group", "课程-其他群不得发送", Start.AddHours(1), "10002"),
            Message("unrelated", "闲聊天气与此无关", Start.AddHours(2))
        ]);
        await PrepareAsync(test);
        var authorized = test.Session.ScopeManager.GetCurrent()!;

        await RunAsync(test.ViewModel, test.ViewModel.AskAiCommand);

        var request = Assert.Single(test.Client.Requests);
        Assert.Equal("synthetic-a", request.ModelId);
        Assert.Equal(new[] { atStart.MessageId, inside.MessageId }, request.Evidence.Select(item => item.MessageId));
        Assert.Equal(new[] { atStart.VisibleText, inside.VisibleText }, request.Evidence.Select(item => item.Text));
        Assert.All(request.Evidence, item => Assert.Contains(item.MessageId, item.SourceLabel!, StringComparison.Ordinal));
        Assert.DoesNotContain("不得发送", request.Question + string.Join("", request.Evidence.Select(item => item.Text)));
        Assert.Contains("不保证完整", request.Question, StringComparison.Ordinal);
        Assert.Same(authorized.Scope, test.Store.LastScope);
        Assert.Equal(1, test.Store.BoundedReads);
        Assert.Equal(0, test.Store.ScopedReads);
        Assert.Equal(0, test.Store.UnscopedReads);
        Assert.Equal("合成模型回答", test.ViewModel.AiAnswer);
        Assert.Contains(inside.MessageId, test.ViewModel.AiCitations, StringComparison.Ordinal);
        Assert.Contains("回答已返回", test.ViewModel.AiRuntimeStatus, StringComparison.Ordinal);
        Assert.Equal(0, test.Session.ConnectCalls);
        Assert.Equal(0, test.Session.SynchronizeCalls);
    }

    [Fact]
    public async Task NoMatchingEvidenceSkipsTheModelAndExplainsThatAbsenceIsNotProof()
    {
        using var test = new Fixture(messages: [Message("weather", "今天天气晴朗", Start.AddHours(1))]);
        await PrepareAsync(test);
        test.ViewModel.AiQuestion = "押金退款";

        await RunAsync(test.ViewModel, test.ViewModel.AskAiCommand);

        Assert.Equal(1, test.Store.BoundedReads);
        Assert.Equal(0, test.Client.CompletionCalls);
        Assert.Empty(test.Client.Requests);
        Assert.Contains("没有找到", test.ViewModel.AiAnswer, StringComparison.Ordinal);
        Assert.Contains("不代表", test.ViewModel.AiAnswer, StringComparison.Ordinal);
        Assert.Contains("未调用模型", test.ViewModel.AiRuntimeStatus, StringComparison.Ordinal);
        Assert.Empty(test.ViewModel.AiCitations);
    }

    [Theory]
    [InlineData("revoke")]
    [InlineData("group")]
    [InlineData("time")]
    [InlineData("question")]
    [InlineData("model")]
    public async Task ChangingScopeQuestionOrModelImmediatelyClearsAnAlreadyDisplayedAnswer(string mutation)
    {
        using var test = new Fixture();
        await PrepareAsync(test);
        await RunAsync(test.ViewModel, test.ViewModel.AskAiCommand);
        Assert.NotEmpty(test.ViewModel.AiAnswer);
        Assert.NotEmpty(test.ViewModel.AiCitations);

        Mutate(test.ViewModel, mutation);

        Assert.Empty(test.ViewModel.AiAnswer);
        Assert.Empty(test.ViewModel.AiCitations);
        Assert.Empty(test.ViewModel.AiEvidenceNotice);
        Assert.Equal(1, test.Client.CompletionCalls);
    }

    [Fact]
    public async Task ExplicitRevocationCancelsAndRejectsLateResponseEvenIfProviderIgnoresCancellation()
    {
        using var test = new Fixture();
        await PrepareAsync(test);
        var response = new TaskCompletionSource<AiCompletion>(TaskCreationOptions.RunContinuationsAsynchronously);
        var requested = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        test.Client.CompletionHandler = (_, _) =>
        {
            requested.TrySetResult();
            return response.Task; // Deliberately ignores the supplied cancellation token.
        };
        var operation = RunAsync(test.ViewModel, test.ViewModel.AskAiCommand);
        await requested.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Mutate(test.ViewModel, "revoke");

        Assert.True(test.Client.LastCompletionToken.IsCancellationRequested);
        Assert.Empty(test.ViewModel.AiAnswer);
        Assert.Empty(test.ViewModel.AiCitations);
        Assert.Empty(test.ViewModel.AiEvidenceNotice);
        response.SetResult(new("禁止展示的旧问题回答", AiCompletionStatus.Completed, "stop"));
        await operation;
        Assert.Empty(test.ViewModel.AiAnswer);
        Assert.Empty(test.ViewModel.AiCitations);
        Assert.DoesNotContain("回答已返回", test.ViewModel.AiRuntimeStatus, StringComparison.Ordinal);
        Assert.Equal(1, test.Client.CompletionCalls);
        await AssertLocalSearchStillWorksAsync(test);
    }

    [Theory]
    [InlineData("group")]
    [InlineData("time")]
    [InlineData("model")]
    public async Task ActiveQuestionFinishesBeforeScopeChangesAndBackgroundModelWork(string mutation)
    {
        using var test = new Fixture();
        await PrepareAsync(test);
        var original = test.Session.ScopeManager.GetCurrent()!;
        var response = new TaskCompletionSource<AiCompletion>(TaskCreationOptions.RunContinuationsAsynchronously);
        var requested = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        test.Client.CompletionHandler = (_, _) => { requested.TrySetResult(); return response.Task; };
        var operation = RunAsync(test.ViewModel, test.ViewModel.AskAiCommand);
        await requested.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var background = test.ViewModel.WaitForActiveQuestionAsync(CancellationToken.None);
        Mutate(test.ViewModel, mutation);

        Assert.False(test.Client.LastCompletionToken.IsCancellationRequested);
        Assert.False(background.IsCompleted);
        Assert.Equal(original.Generation, test.Session.ScopeManager.GetCurrent()!.Generation);
        response.SetResult(new("本轮已完成", AiCompletionStatus.Completed, "stop"));
        await operation;
        await background.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal("本轮已完成", Assert.Single(test.ViewModel.ChatTurns).Answer);
        Assert.Equal("本轮已完成", test.ViewModel.AiAnswer);
        if (mutation != "model") Assert.NotEqual(original.Generation, test.Session.ScopeManager.GetCurrent()!.Generation);
    }

    [Fact]
    public async Task TypingANextDraftDoesNotCancelTheAlreadyAcceptedQuestion()
    {
        using var test = new Fixture();
        await PrepareAsync(test);
        var requested = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var response = new TaskCompletionSource<AiCompletion>(TaskCreationOptions.RunContinuationsAsynchronously);
        test.Client.CompletionHandler = (_, _) => { requested.TrySetResult(); return response.Task; };
        var operation = RunAsync(test.ViewModel, test.ViewModel.AskAiCommand);
        await requested.Task.WaitAsync(TimeSpan.FromSeconds(5));
        test.ViewModel.AiQuestion = "下一条问题草稿";
        Assert.False(test.Client.LastCompletionToken.IsCancellationRequested);
        response.SetResult(new("当前问题的合成回答", AiCompletionStatus.Completed, "stop"));
        await operation;
        Assert.Equal("下一条问题草稿", test.ViewModel.AiQuestion);
        Assert.Equal("课程", Assert.Single(test.ViewModel.ChatTurns).Question);
        Assert.Equal("当前问题的合成回答", test.ViewModel.AiAnswer);
    }

    [Theory]
    [InlineData(AiCompletionStatus.Incomplete, "length")]
    [InlineData(AiCompletionStatus.Refused, "refusal")]
    public async Task AnUnfinishedOrRefusedResponseIsNotReportedAsSuccessful(AiCompletionStatus status, string reason)
    {
        using var test = new Fixture();
        await PrepareAsync(test);
        test.Client.CompletionHandler = (_, _) => Task.FromResult(new AiCompletion("合成未完成文本", status, reason));

        await RunAsync(test.ViewModel, test.ViewModel.AskAiCommand);

        Assert.DoesNotContain("回答已返回", test.ViewModel.AiRuntimeStatus, StringComparison.Ordinal);
        Assert.Contains("未", test.ViewModel.AiRuntimeStatus, StringComparison.Ordinal);
        await AssertLocalSearchStillWorksAsync(test);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CancellationOrModelFailureKeepsLocalSearchAvailable(bool cancel)
    {
        using var test = new Fixture();
        await PrepareAsync(test);
        if (cancel)
        {
            var response = new TaskCompletionSource<AiCompletion>(TaskCreationOptions.RunContinuationsAsynchronously);
            var requested = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            test.Client.CompletionHandler = (_, _) => { requested.TrySetResult(); return response.Task; };
            var operation = RunAsync(test.ViewModel, test.ViewModel.AskAiCommand);
            await requested.Task.WaitAsync(TimeSpan.FromSeconds(5));
            test.ViewModel.CancelAiCommand.Execute(null);
            Assert.True(test.Client.LastCompletionToken.IsCancellationRequested);
            response.SetResult(new("取消后不得展示", AiCompletionStatus.Completed, "stop"));
            await operation;
        }
        else
        {
            test.Client.CompletionHandler = (_, _) => Task.FromException<AiCompletion>(
                new InvalidOperationException("Synthetic unsafe provider body must not be displayed."));
            await RunAsync(test.ViewModel, test.ViewModel.AskAiCommand);
        }

        Assert.Empty(test.ViewModel.AiAnswer);
        Assert.Empty(test.ViewModel.AiCitations);
        Assert.DoesNotContain("unsafe provider body", test.ViewModel.AiRuntimeStatus, StringComparison.Ordinal);
        Assert.DoesNotContain("回答已返回", test.ViewModel.AiRuntimeStatus, StringComparison.Ordinal);
        await AssertLocalSearchStillWorksAsync(test);
    }

    [Fact]
    public async Task CancellingSubscriptionLoginDoesNotConnectEvenIfItsCallbackReturnsSuccessLate()
    {
        var login = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var test = new Fixture(loginSubscription: _ => login.Task);
        var operation = RunAsync(test.ViewModel, test.ViewModel.LoginAiSubscriptionCommand);

        test.ViewModel.CancelAiCommand.Execute(null);
        login.SetResult(true); // A provider that ignored cancellation cannot authorize the next operation.
        await operation;

        Assert.Equal(1, test.LoginCalls);
        Assert.Equal(0, test.RuntimeCalls);
        Assert.Equal(0, test.Client.ModelCalls);
        Assert.Equal(0, test.Client.CompletionCalls);
        Assert.Empty(test.ViewModel.AiModels);
        Assert.Contains("取消", test.ViewModel.AiRuntimeStatus, StringComparison.Ordinal);
    }

    [Fact]
    public async Task FailedQuestionShowsVisibleFailureCardAndCanRetryOrDismiss()
    {
        using var test = new Fixture();
        await PrepareAsync(test);
        test.Client.CompletionHandler = (_, _) =>
            Task.FromException<AiCompletion>(new LocalAiException("citation_unknown", "模型引用了本次允许来源以外的编号。"));

        await RunAsync(test.ViewModel, test.ViewModel.AskAiCommand);

        Assert.True(test.ViewModel.HasLastAiFailure);
        Assert.False(test.ViewModel.IsChatEmpty);
        Assert.Equal("本次提问未完成", test.ViewModel.LastAiFailureHeading);
        Assert.Equal("课程", test.ViewModel.LastAiFailureQuestion);
        Assert.Contains("允许来源以外", test.ViewModel.LastAiFailureMessage, StringComparison.Ordinal);
        Assert.True(test.ViewModel.RetryLastAiFailureCommand.CanExecute(null));
        Assert.True(test.ViewModel.DismissLastAiFailureCommand.CanExecute(null));

        // Dismissing clears the failure card and returns an empty chat to its welcome state.
        test.ViewModel.DismissLastAiFailureCommand.Execute(null);
        Assert.False(test.ViewModel.HasLastAiFailure);
        Assert.True(test.ViewModel.IsChatEmpty);

        // Run again and verify 1-click retry succeeds and clears the failure card.
        test.ViewModel.RestoreAiDraftCommand.Execute(null);
        Assert.Equal("课程", test.ViewModel.AiQuestion);
        await RunAsync(test.ViewModel, test.ViewModel.AskAiCommand);
        Assert.True(test.ViewModel.HasLastAiFailure);

        test.Client.CompletionHandler = (_, _) =>
            Task.FromResult(new AiCompletion("重试后成功回答", AiCompletionStatus.Completed, "stop"));
        test.ViewModel.RetryLastAiFailureCommand.Execute(null);
        await test.ViewModel.WaitForActiveQuestionAsync(CancellationToken.None);
        await test.ViewModel.ChatHistorySaveTask;

        Assert.False(test.ViewModel.HasLastAiFailure);
        Assert.False(test.ViewModel.HasRecoverableAiDraft);
        Assert.Equal("重试后成功回答", Assert.Single(test.ViewModel.ChatTurns).Answer);
    }

    private static async Task PrepareAsync(Fixture test)
    {
        test.ViewModel.Groups[0].IsSelected = true;
        test.ViewModel.AiQuestion = "课程";
        await RunAsync(test.ViewModel, test.ViewModel.ConnectAiModelCommand);
        Assert.True(test.ViewModel.CanAskAi);
    }

    private static void Mutate(MainWindowViewModel viewModel, string mutation)
    {
        switch (mutation)
        {
            case "revoke": viewModel.RevokeCommand.Execute(null); break;
            case "group": viewModel.Groups[1].IsSelected = true; break;
            case "time": viewModel.TimeRange.SetRange(Start, Start.AddHours(12)); break;
            case "question": viewModel.AiQuestion = "考试安排"; break;
            case "model": viewModel.SelectedAiModel = "synthetic-b"; break;
            default: throw new ArgumentOutOfRangeException(nameof(mutation));
        }
    }

    private static async Task AssertLocalSearchStillWorksAsync(Fixture test)
    {
        test.ViewModel.SearchText = "课程";
        Assert.True(test.ViewModel.SearchCommand.CanExecute(null));
        test.ViewModel.SearchCommand.Execute(null);
        await test.ViewModel.SearchTask;
        Assert.NotEmpty(test.ViewModel.Results);
        Assert.True(test.Store.ScopedReads > 0);
        Assert.Equal(0, test.Store.UnscopedReads);
        Assert.Equal(0, test.Session.ConnectCalls);
        Assert.Equal(0, test.Session.SynchronizeCalls);
    }

    private static async Task RunAsync(MainWindowViewModel viewModel, AsyncRelayCommand command)
    {
        if (ReferenceEquals(command, viewModel.ConnectAiModelCommand))
        {
            await ModelCatalogTestSupport.RefreshAsync(viewModel);
            return;
        }
        Assert.True(command.CanExecute(null));
        var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = false;
        EventHandler observer = (_, _) =>
        {
            if (viewModel.CancelAiCommand.CanExecute(null)) started = true;
            else if (started) completed.TrySetResult();
        };
        viewModel.CancelAiCommand.CanExecuteChanged += observer;
        try
        {
            command.Execute(null);
            await completed.Task.WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally { viewModel.CancelAiCommand.CanExecuteChanged -= observer; }
    }

    private static CanonicalMessage Message(string nativeId, string text, DateTimeOffset time, string groupId = "10001") =>
        new(MessageIdentity.CreateStableNative(groupId, nativeId), groupId, "合成课程群", "synthetic-student",
            "合成同学", time, time, time, [new MessageElement(0, MessageElementKind.Text, text)]);

    private sealed class Fixture : IDisposable
    {
        public Fixture(bool autoAuthorize = true, IReadOnlyList<CanonicalMessage>? messages = null,
            Func<CancellationToken, Task<bool>>? loginSubscription = null, bool fullRead = false,
            TimeProvider? timeProvider = null)
        {
            Store = new SyntheticStore(messages ?? [Message("default", "课程安排在合成教室", Start.AddHours(1))]);
            ViewModel = new MainWindowViewModel(new LocalMessageQueryService(Store),
                [new GroupOptionViewModel("10001", "合成甲群"), new GroupOptionViewModel("10002", "合成乙群")],
                new TimeRangeViewModel(Start, Start.AddDays(1), TimeZoneInfo.Utc, timeProvider, allowSampleFallback: false),
                liveSession: Session, confirmAiScope: _ => true, autoAuthorizeSelectedScope: autoAuthorize,
                aiClient: Client, aiEvidenceBuilder: new LocalAiEvidenceBuilder(Session.ScopeManager, Store),
                ensureAiRuntime: _ => { RuntimeCalls++; return Task.CompletedTask; },
                loginAiSubscription: token => { LoginCalls++; return loginSubscription?.Invoke(token) ?? Task.FromResult(false); },
                fullReadAiService: fullRead ? new FullReadAiService(Client, new FullReadPlanner(Session.ScopeManager, Store)) : null);
        }

        public FakeSession Session { get; } = new();
        public FakeClient Client { get; } = new();
        public SyntheticStore Store { get; }
        public MainWindowViewModel ViewModel { get; }
        public int RuntimeCalls { get; private set; }
        public int LoginCalls { get; private set; }
        public void Dispose() => ViewModel.Dispose();
    }

    private sealed class FakeClient : ILocalAiClient
    {
        public int ModelCalls { get; private set; }
        public int CompletionCalls { get; private set; }
        public List<AiRequest> Requests { get; } = [];
        public CancellationToken LastCompletionToken { get; private set; }
        public Func<CancellationToken, Task<IReadOnlyList<AiModel>>>? ModelsHandler { get; set; }
        public Func<AiRequest, CancellationToken, Task<AiCompletion>>? CompletionHandler { get; set; }
        public Task<IReadOnlyList<AiModel>> GetModelsAsync(CancellationToken cancellationToken = default)
        {
            ModelCalls++;
            return ModelsHandler?.Invoke(cancellationToken) ??
                Task.FromResult<IReadOnlyList<AiModel>>([new("synthetic-a"), new("synthetic-b")]);
        }
        public Task<AiCompletion> CompleteAsync(AiRequest request, CancellationToken cancellationToken = default)
        {
            CompletionCalls++;
            LastCompletionToken = cancellationToken;
            Requests.Add(request);
            return CompletionHandler?.Invoke(request, cancellationToken) ??
                Task.FromResult(new AiCompletion("合成模型回答", AiCompletionStatus.Completed, "stop"));
        }
    }

    private sealed class SyntheticStore(IReadOnlyList<CanonicalMessage> messages) : IBoundedMessageQueryStore
    {
        public IReadOnlyList<CanonicalMessage> Messages { get; set; } = messages;
        public int BoundedReads { get; private set; }
        public int ScopedReads { get; private set; }
        public int UnscopedReads { get; private set; }
        public QueryScope? LastScope { get; private set; }
        public IReadOnlyList<CanonicalMessage> ReadMessages(QueryScope scope, int maximumResults)
        {
            BoundedReads++;
            LastScope = scope;
            // Return out-of-scope fixtures too, verifying defense-in-depth in the evidence builder.
            return Messages.Take(maximumResults).ToArray();
        }
        public IReadOnlyList<CanonicalMessage> SnapshotMessages(QueryScope scope)
        {
            ScopedReads++;
            return Messages;
        }
        public IReadOnlyList<CanonicalMessage> SnapshotMessages()
        {
            UnscopedReads++;
            throw new InvalidOperationException("An entire-archive read is forbidden in synthetic UI tests.");
        }
    }

    private sealed class TestTimeProvider(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class FakeSession : ILiveDesktopSession
    {
        public ActiveQueryScopeManager ScopeManager { get; } = new();
        public event Action<DesktopSessionStatus>? StatusChanged { add { } remove { } }
        public int ConnectCalls { get; private set; }
        public int SynchronizeCalls { get; private set; }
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
        public void StopCollection() { }
    }
}
