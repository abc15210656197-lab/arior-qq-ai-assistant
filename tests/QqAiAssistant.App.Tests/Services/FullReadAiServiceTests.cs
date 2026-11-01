using System.Text.RegularExpressions;
using QqAiAssistant.App.Services;
using QqAiAssistant.App.Services.LocalAi;
using QqAiAssistant.Contracts.Messages;
using QqAiAssistant.Search.Authorization;
using QqAiAssistant.Search.Catalog;

namespace QqAiAssistant.App.Tests.Services;

public sealed class FullReadAiServiceTests
{
    private static readonly DateTimeOffset Start = DateTimeOffset.Parse("2026-10-12T00:00:00Z");
    private const string Model = "gpt-6.1-sol";

    [Fact]
    public async Task MoreThan1000MessagesAndNonmatchingWordsAreAllSentInOneRequestWhenTheyFit()
    {
        var messages = Enumerable.Range(0, 1005).Select(index => Message(index.ToString(), $"闲聊 {index}", index)).ToArray();
        var fixture = Create(messages);
        var client = new RecordingClient(request => Completed(Cite(request.Evidence[0].MessageId) +
            Cite(request.Evidence[^1].MessageId)));
        var progress = new List<FullReadProgress>();

        var result = await new FullReadAiService(client, fixture.Planner).AnswerAsync(
            fixture.Active.Generation, Model, "押金退款的截止日期是什么？", new InlineProgress(progress.Add));

        var request = Assert.Single(client.Requests);
        Assert.Equal(1005, request.Evidence.Count);
        Assert.Equal(messages.Select(message => message.MessageId), request.Evidence.Select(item => item.MessageId));
        Assert.All(request.Evidence, item => Assert.StartsWith("闲聊", item.Text, StringComparison.Ordinal));
        Assert.Equal(AiEvidenceKind.Original, request.EvidenceKind);
        Assert.Null(request.SourceMessageIds);
        Assert.Contains("押金退款", request.Question, StringComparison.Ordinal);
        Assert.Equal(1005, result.ProcessedMessages);
        Assert.Equal(result.TotalMessages, result.ProcessedMessages);
        Assert.Equal(1, result.RequestCount);
        Assert.Equal("complete", progress[^1].Stage);
        Assert.Equal(1, fixture.Store.ScopedReads);
        Assert.Equal(0, fixture.Store.UnscopedReads);
        Assert.Contains(messages[0].MessageId, result.Citations, StringComparison.Ordinal);
        Assert.Contains(messages[^1].MessageId, result.Citations, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ManyBatchesAreReadCompletelyThenRecursivelyMergedWithinBudget()
    {
        const int budget = 26_000;
        var messages = Enumerable.Range(0, 40).Select(index => Message(index.ToString(),
            $"第{index}条：" + new string('a', 1800), index)).ToArray();
        var fixture = Create(messages, budget);
        var client = new RecordingClient(request => request.EvidenceKind == AiEvidenceKind.Original
            ? Completed(new string('x', 6000) + string.Concat(request.Evidence.Select(item => Cite(item.MessageId))))
            : Completed((request.Question.Contains("递归合并阶段", StringComparison.Ordinal) ? new string('y', 800) : "完整汇总") +
                string.Concat(request.SourceMessageIds!.Select(Cite))));
        var progress = new List<FullReadProgress>();

        var result = await new FullReadAiService(client, fixture.Planner).AnswerAsync(
            fixture.Active.Generation, Model, "总结全部通知", new InlineProgress(progress.Add));

        var originals = client.Requests.Where(request => request.EvidenceKind == AiEvidenceKind.Original).ToArray();
        var reductions = client.Requests.Where(request => request.EvidenceKind == AiEvidenceKind.DerivedSummary).ToArray();
        Assert.True(originals.Length > 2);
        Assert.True(reductions.Length > 1);
        Assert.Equal(messages.Select(message => message.MessageId), originals.SelectMany(request => request.Evidence)
            .Select(item => item.MessageId));
        Assert.All(client.Requests, request => Assert.InRange(
            LocalAiRequestSizer.GetInputUtf8ByteUpperBound(request), 1, budget));
        Assert.All(reductions, request =>
        {
            Assert.NotNull(request.SourceMessageIds);
            Assert.All(request.SourceMessageIds!, id => Assert.Contains(id, messages.Select(message => message.MessageId)));
            Assert.All(request.Evidence, item => Assert.StartsWith("full_read_summary_", item.MessageId, StringComparison.Ordinal));
            Assert.DoesNotContain(request.Evidence.Select(item => item.MessageId), id => request.SourceMessageIds!.Contains(id));
        });
        Assert.Equal(40, result.TotalMessages);
        Assert.Equal(40, result.ProcessedMessages);
        Assert.Equal(client.Requests.Count, result.RequestCount);
        Assert.All(messages, message => Assert.Contains(message.MessageId, result.Completion.Answer, StringComparison.Ordinal));
        Assert.Contains(progress, item => item.Stage == "reducing");
        Assert.Equal("complete", progress[^1].Stage);
        Assert.All(progress.Where(item => item.TotalMessages > 0), item =>
            Assert.InRange(item.ProcessedMessages, 0, item.TotalMessages));
    }

    [Fact]
    public async Task SplitOriginalIsNotCountedCompleteUntilItsLastFragmentWasRead()
    {
        var original = Message("long", string.Concat(Enumerable.Repeat("甲😀乙", 8000)));
        var fixture = Create([original], 26_000);
        var client = new RecordingClient(request => Completed(Cite(request.EvidenceKind == AiEvidenceKind.Original
            ? request.Evidence[0].MessageId : request.SourceMessageIds![0])));
        var progress = new List<FullReadProgress>();

        var result = await new FullReadAiService(client, fixture.Planner).AnswerAsync(
            fixture.Active.Generation, Model, "总结", new InlineProgress(progress.Add));

        var originals = client.Requests.Where(request => request.EvidenceKind == AiEvidenceKind.Original).ToArray();
        Assert.True(originals.Length > 1);
        Assert.Equal(original.VisibleText, string.Concat(originals.SelectMany(request => request.Evidence).Select(item => item.Text)));
        Assert.All(originals, request =>
        {
            var evidence = Assert.Single(request.Evidence);
            Assert.Equal(original.MessageId, evidence.MessageId);
            Assert.False(char.IsLowSurrogate(evidence.Text[0]));
            Assert.False(char.IsHighSurrogate(evidence.Text[^1]));
        });
        Assert.All(progress.Where(item => item.Stage == "reading" && item.BatchIndex < originals.Length),
            item => Assert.Equal(0, item.ProcessedMessages));
        Assert.Equal(1, result.ProcessedMessages);
    }

    [Fact]
    public async Task EmptyScopeDoesNotStartRuntimeOrCallModel()
    {
        var fixture = Create([]);
        var client = new RecordingClient(_ => throw new InvalidOperationException("Should not call model."));
        var starts = 0;

        var result = await new FullReadAiService(client, fixture.Planner, _ =>
        {
            starts++;
            return Task.CompletedTask;
        }).AnswerAsync(fixture.Active.Generation, Model, "总结全部消息");

        Assert.Empty(client.Requests);
        Assert.Equal(0, starts);
        Assert.Equal(0, result.RequestCount);
        Assert.Equal(0, result.ProcessedMessages);
        Assert.Equal("local_empty_scope", result.Completion.FinishReason);
        Assert.Contains("没有已归档消息", result.Completion.Answer, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ImageAndFileOnlyScopeExplainsUnparsedContentsWithoutModelCall()
    {
        var fixture = Create([Message("image", "[图片]", kind: MessageElementKind.Image),
            Message("file", "[群文件]", kind: MessageElementKind.File)]);
        var client = new RecordingClient(_ => throw new InvalidOperationException("Must stay local."));

        var result = await new FullReadAiService(client, fixture.Planner).AnswerAsync(
            fixture.Active.Generation, Model, "总结里面的内容");

        Assert.Empty(client.Requests);
        Assert.Equal(2, result.TotalMessages);
        Assert.Equal(2, result.ProcessedMessages);
        Assert.Equal("local_no_text", result.Completion.FinishReason);
        Assert.Contains("本题没有可读取的QQ图片或文件", result.Completion.Answer, StringComparison.Ordinal);
        Assert.Empty(result.Citations);
    }

    [Fact]
    public async Task EmptyFindingsMergeWithExplicitEmptyOriginalIdAllowlist()
    {
        var fixture = Create(Enumerable.Range(0, 30).Select(index => Message(index.ToString(), new string('a', 1800), index)).ToArray(), 26_000);
        var client = new RecordingClient(_ => Completed("【本段无相关发现】"));

        var result = await new FullReadAiService(client, fixture.Planner).AnswerAsync(
            fixture.Active.Generation, Model, "课程截止日期");

        Assert.Contains(client.Requests, request => request.EvidenceKind == AiEvidenceKind.DerivedSummary);
        Assert.All(client.Requests.Where(request => request.EvidenceKind == AiEvidenceKind.DerivedSummary),
            request => Assert.Empty(request.SourceMessageIds!));
        Assert.Equal(30, result.ProcessedMessages);
        Assert.Empty(result.Citations);
        Assert.Contains("未找到与问题相关", result.Completion.Answer, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(AiCompletionStatus.Incomplete, "length", "full_read_output_limit")]
    [InlineData(AiCompletionStatus.Completed, "length", "full_read_output_limit")]
    [InlineData(AiCompletionStatus.Refused, "content_filter", "full_read_refused")]
    public async Task PartialOrRefusedBatchStopsBeforeClaimingCompletion(AiCompletionStatus status,
        string finishReason, string expectedCode)
    {
        var fixture = Create(Enumerable.Range(0, 30).Select(index => Message(index.ToString(), new string('a', 1800), index)).ToArray(), 26_000);
        var calls = 0;
        var client = new RecordingClient(request => ++calls == 1 ? Completed(Cite(request.Evidence[0].MessageId)) :
            new AiCompletion("部分输出", status, finishReason));
        var progress = new List<FullReadProgress>();

        var error = await Assert.ThrowsAsync<LocalAiException>(() => new FullReadAiService(client, fixture.Planner)
            .AnswerAsync(fixture.Active.Generation, Model, "总结", new InlineProgress(progress.Add)));

        Assert.Equal(expectedCode, error.Code);
        Assert.Equal(2, client.Requests.Count);
        Assert.DoesNotContain(progress, item => item.Stage == "complete");
        Assert.Contains("全量阅读未完成", error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(AiCompletionStatus.Incomplete, "length", "full_read_output_limit")]
    [InlineData(AiCompletionStatus.Completed, "length", "full_read_output_limit")]
    [InlineData(AiCompletionStatus.Refused, "length", "full_read_refused")]
    [InlineData(AiCompletionStatus.Refused, "content_filter", "full_read_refused")]
    [InlineData(AiCompletionStatus.Incomplete, "stop", "full_read_incomplete")]
    [InlineData(AiCompletionStatus.Completed, "stop", "full_read_invalid_response")]
    public async Task AnEmptyBodyKeepsItsFinishClassificationAndReportedUsageWithoutRetrying(
        AiCompletionStatus status, string finishReason, string expectedCode)
    {
        var fixture = Create(Enumerable.Range(0, 30).Select(index =>
            Message(index.ToString(), new string('a', 1800), index)).ToArray(), 26_000);
        var reported = new AiTokenUsage(139_570, 8_192, 147_762);
        var client = new RecordingClient(_ => new AiCompletion(string.Empty, status, finishReason) { Usage = reported });
        var service = new FullReadAiService(client, fixture.Planner);
        var prepared = await service.PrepareAsync(fixture.Active.Generation, Model, "合成问题",
            budgetSettings: new AiQuestionBudgetSettings());
        Assert.True(prepared.Preview.OriginalBatchCount > 1);
        var progress = new List<FullReadProgress>();

        var error = await Assert.ThrowsAsync<AiQuestionBudgetException>(() =>
            service.ExecutePreparedAsync(prepared, new InlineProgress(progress.Add)));

        Assert.Equal(expectedCode, error.Code);
        Assert.Equal(reported, error.BudgetStatus.ActualUsage);
        Assert.Equal(147_762, error.BudgetStatus.ActualTotalTokens);
        Assert.Equal(1, error.BudgetStatus.StartedRequests);
        Assert.Equal(1, error.BudgetStatus.UsageReportedRequests);
        Assert.False(error.BudgetStatus.HasUncertainUsage);
        Assert.Equal(0, error.BudgetStatus.PendingReservationTokens);
        Assert.Single(client.Requests);
        Assert.DoesNotContain(progress, update => update.Stage == "complete");
        Assert.All(progress, update => Assert.Equal(0, update.ProcessedMessages));
        if (expectedCode == "full_read_output_limit")
        {
            Assert.Contains("本次输出空间不足（含思考）", error.Message, StringComparison.Ordinal);
            Assert.Contains("不等同于上下文超限", error.Message, StringComparison.Ordinal);
            Assert.Contains("没有自动重试", error.Message, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task FailedBatchIsSanitizedAndDoesNotPublishPartialSummary()
    {
        var fixture = Create([Message("one", "课程")]);
        var client = new RecordingClient(_ => throw new InvalidOperationException("secret provider detail"));
        var progress = new List<FullReadProgress>();

        var error = await Assert.ThrowsAsync<LocalAiException>(() => new FullReadAiService(client, fixture.Planner)
            .AnswerAsync(fixture.Active.Generation, Model, "总结", new InlineProgress(progress.Add)));

        Assert.Equal("full_read_request_failed", error.Code);
        Assert.DoesNotContain("secret", error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(progress, item => item.Stage == "complete");
    }

    [Theory]
    [InlineData("rate_limited", "请求频率")]
    [InlineData("authentication_failed", "授权凭据")]
    [InlineData("model_not_listed", "模型列表")]
    [InlineData("timeout", "超时")]
    [InlineData("connection_failed", "无法连接")]
    [InlineData("citation_unknown", "允许来源以外")]
    [InlineData("citation_format_invalid", "编号格式无效")]
    [InlineData("citation_input_invalid", "来源白名单")]
    public async Task ClosedProviderErrorCodesKeepFixedActionableWordingWithoutEchoingTheirMessages(
        string code, string expectedWording)
    {
        var fixture = Create([Message("one", "课程")]);
        var client = new RecordingClient(_ => throw new LocalAiException(code, "secret provider payload"));
        var progress = new List<FullReadProgress>();

        var error = await Assert.ThrowsAsync<LocalAiException>(() => new FullReadAiService(client, fixture.Planner)
            .AnswerAsync(fixture.Active.Generation, Model, "总结", new InlineProgress(progress.Add)));

        Assert.Equal("full_read_" + code, error.Code);
        Assert.Contains(expectedWording, error.Message, StringComparison.Ordinal);
        Assert.Contains("全量阅读未完成", error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("secret", error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("payload", error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(progress, item => item.Stage == "complete");
    }

    [Fact]
    public async Task UnknownProviderErrorCodeAndBodyRemainGeneric()
    {
        var fixture = Create([Message("one", "课程")]);
        var client = new RecordingClient(_ => throw new LocalAiException("secret-code", "secret provider payload"));

        var error = await Assert.ThrowsAsync<LocalAiException>(() => new FullReadAiService(client, fixture.Planner)
            .AnswerAsync(fixture.Active.Generation, Model, "总结"));

        Assert.Equal("full_read_request_failed", error.Code);
        Assert.DoesNotContain("secret", error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("payload", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task CancellationTakesPriorityOverAProviderQuotaFailure()
    {
        var fixture = Create([Message("one", "课程")]);
        using var cancellation = new CancellationTokenSource();
        var client = new RecordingClient(_ =>
        {
            cancellation.Cancel();
            throw new LocalAiException("rate_limited", "secret provider payload");
        });

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => new FullReadAiService(client, fixture.Planner)
            .AnswerAsync(fixture.Active.Generation, Model, "总结", cancellationToken: cancellation.Token));
    }

    [Fact]
    public async Task ScopeRevocationTakesPriorityOverAProviderQuotaFailure()
    {
        var fixture = Create([Message("one", "课程")]);
        var client = new RecordingClient(_ =>
        {
            fixture.Manager.Revoke();
            throw new LocalAiException("rate_limited", "secret provider payload");
        });

        await Assert.ThrowsAsync<NoActiveScopeException>(() => new FullReadAiService(client, fixture.Planner)
            .AnswerAsync(fixture.Active.Generation, Model, "总结"));
    }

    [Theory]
    [InlineData("[message_id:invented]")]
    [InlineData("[message_id: full_read_summary_000001]")]
    [InlineData("[message_id:full_read_summary_000001]")]
    public async Task InventedStandardCitationIsRejected(string answer)
    {
        var fixture = Create([Message("one", "课程")]);
        var client = new RecordingClient(_ => Completed(answer));

        var error = await Assert.ThrowsAsync<LocalAiException>(() => new FullReadAiService(client, fixture.Planner)
            .AnswerAsync(fixture.Active.Generation, Model, "总结"));

        Assert.Equal("full_read_unknown_citation", error.Code);
    }

    [Fact]
    public async Task UnbracketedTextIsNotMisidentifiedAsAStandardCitation()
    {
        var fixture = Create([Message("one", "课程")]);
        var client = new RecordingClient(request => Completed("原文提到 message_id:invented，不是引用。" + Cite(request.Evidence[0].MessageId)));

        var result = await new FullReadAiService(client, fixture.Planner).AnswerAsync(
            fixture.Active.Generation, Model, "总结");

        Assert.Contains("message_id:invented", result.Completion.Answer, StringComparison.Ordinal);
        Assert.Equal(1, result.ProcessedMessages);
    }

    [Fact]
    public async Task ARealIdFromAnotherUnreadBatchIsStillRejected()
    {
        var messages = Enumerable.Range(0, 30).Select(index => Message(index.ToString(), new string('a', 1800), index)).ToArray();
        var fixture = Create(messages, 26_000);
        var client = new RecordingClient(_ => Completed(Cite(messages[^1].MessageId)));

        var error = await Assert.ThrowsAsync<LocalAiException>(() => new FullReadAiService(client, fixture.Planner)
            .AnswerAsync(fixture.Active.Generation, Model, "总结"));

        Assert.Equal("full_read_unknown_citation", error.Code);
        Assert.Single(client.Requests);
    }

    [Fact]
    public async Task MergeAllowlistContainsOnlyRealIdsActuallyCitedByItsInputs()
    {
        var messages = Enumerable.Range(0, 30).Select(index => Message(index.ToString(), new string('a', 1800), index)).ToArray();
        var fixture = Create(messages, 26_000);
        var client = new RecordingClient(request => request.EvidenceKind == AiEvidenceKind.Original
            ? Completed(Cite(request.Evidence[0].MessageId))
            : Completed(string.Concat(request.SourceMessageIds!.Select(Cite))));

        await new FullReadAiService(client, fixture.Planner).AnswerAsync(fixture.Active.Generation, Model, "总结");

        var citedOriginals = client.Requests.Where(request => request.EvidenceKind == AiEvidenceKind.Original)
            .Select(request => request.Evidence[0].MessageId).ToHashSet(StringComparer.Ordinal);
        Assert.True(citedOriginals.Count < messages.Length);
        Assert.All(client.Requests.Where(request => request.EvidenceKind == AiEvidenceKind.DerivedSummary), request =>
        {
            Assert.All(request.SourceMessageIds!, id => Assert.Contains(id, citedOriginals));
            var actualInputCitations = request.Evidence.SelectMany(item => Regex.Matches(item.Text,
                    @"\[message_id:([^\]]+)\]").Select(match => match.Groups[1].Value))
                .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
            Assert.Equal(actualInputCitations, request.SourceMessageIds);
        });
    }

    [Fact]
    public async Task MergeCannotReintroduceARealButUncitedSourceId()
    {
        var messages = Enumerable.Range(0, 30).Select(index => Message(index.ToString(), new string('a', 1800), index)).ToArray();
        var fixture = Create(messages, 26_000);
        var client = new RecordingClient(request => request.EvidenceKind == AiEvidenceKind.Original
            ? Completed(Cite(request.Evidence[0].MessageId))
            : Completed(Cite(messages.First(message => !request.SourceMessageIds!.Contains(message.MessageId)).MessageId)));

        var error = await Assert.ThrowsAsync<LocalAiException>(() => new FullReadAiService(client, fixture.Planner)
            .AnswerAsync(fixture.Active.Generation, Model, "总结"));

        Assert.Equal("full_read_unknown_citation", error.Code);
    }

    [Fact]
    public async Task OversizedDerivedSummaryFailsExplicitlyInsteadOfDroppingAnyOriginalBatch()
    {
        var messages = Enumerable.Range(0, 30).Select(index => Message(index.ToString(), new string('a', 1800), index)).ToArray();
        var fixture = Create(messages, 26_000);
        var client = new RecordingClient(request => Completed(new string('x', 30_000) + Cite(request.Evidence[0].MessageId)));

        var error = await Assert.ThrowsAsync<LocalAiException>(() => new FullReadAiService(client, fixture.Planner)
            .AnswerAsync(fixture.Active.Generation, Model, "总结"));

        Assert.Equal("full_read_merge_too_large", error.Code);
        Assert.All(client.Requests, request => Assert.Equal(AiEvidenceKind.Original, request.EvidenceKind));
        Assert.Equal(messages.Select(message => message.MessageId), client.Requests.SelectMany(request => request.Evidence)
            .Select(item => item.MessageId));
    }

    [Fact]
    public async Task NonconvergingSummariesFailExplicitly()
    {
        var fixture = Create(Enumerable.Range(0, 30).Select(index => Message(index.ToString(), new string('a', 1800), index)).ToArray(), 24_000);
        var client = new RecordingClient(request => Completed(new string('x', 12_000) + Cite(
            request.EvidenceKind == AiEvidenceKind.Original ? request.Evidence[0].MessageId : request.SourceMessageIds![0])));

        var error = await Assert.ThrowsAsync<LocalAiException>(() => new FullReadAiService(client, fixture.Planner)
            .AnswerAsync(fixture.Active.Generation, Model, "总结"));

        Assert.Equal("full_read_no_progress", error.Code);
        Assert.Contains(client.Requests, request => request.EvidenceKind == AiEvidenceKind.DerivedSummary);
    }

    [Fact]
    public async Task AlreadyCancelledRequestDoesNotReadArchiveOrStartRuntime()
    {
        var fixture = Create([Message("one", "课程")]);
        var client = new RecordingClient(_ => Completed("不应到达"));
        var starts = 0;

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => new FullReadAiService(client, fixture.Planner, _ =>
        {
            starts++;
            return Task.CompletedTask;
        }).AnswerAsync(fixture.Active.Generation, Model, "总结", cancellationToken: new CancellationToken(true)));

        Assert.Equal(0, fixture.Store.ScopedReads);
        Assert.Empty(client.Requests);
        Assert.Equal(0, starts);
    }

    [Fact]
    public async Task RevocationDuringRuntimeCallbackPreventsSending()
    {
        var fixture = Create([Message("one", "课程")]);
        var client = new RecordingClient(_ => Completed("不应到达"));

        await Assert.ThrowsAsync<NoActiveScopeException>(() => new FullReadAiService(client, fixture.Planner, _ =>
        {
            fixture.Manager.Revoke();
            return Task.CompletedTask;
        }).AnswerAsync(fixture.Active.Generation, Model, "总结"));

        Assert.Empty(client.Requests);
    }

    [Fact]
    public async Task ReadingProgressRevocationPreventsTheNextModelRequest()
    {
        var fixture = Create([Message("one", "课程")]);
        var client = new RecordingClient(_ => Completed("不应到达"));
        var progress = new InlineProgress(item =>
        {
            if (item.Stage == "reading") fixture.Manager.Revoke();
        });

        await Assert.ThrowsAsync<NoActiveScopeException>(() => new FullReadAiService(client, fixture.Planner)
            .AnswerAsync(fixture.Active.Generation, Model, "总结", progress));

        Assert.Empty(client.Requests);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LateResponseFromProviderIgnoringCancellationCannotComplete(bool replaceScope)
    {
        var fixture = Create([Message("one", "课程")]);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<AiCompletion>(TaskCreationOptions.RunContinuationsAsynchronously);
        var client = new RecordingClient(async (_, _) =>
        {
            started.SetResult();
            return await release.Task;
        });
        using var cancellation = new CancellationTokenSource();
        var progress = new List<FullReadProgress>();
        var task = new FullReadAiService(client, fixture.Planner).AnswerAsync(fixture.Active.Generation,
            Model, "总结", new InlineProgress(progress.Add), cancellation.Token);
        await started.Task;
        if (replaceScope)
        {
            var proposal = fixture.Manager.Propose(new QueryScope(["group-a"], Start, Start.AddHours(12)));
            fixture.Manager.Apply(proposal, null);
        }
        else cancellation.Cancel();
        release.SetResult(Completed(Cite(Message("one", "课程").MessageId)));

        if (replaceScope) await Assert.ThrowsAsync<StaleScopeException>(() => task);
        else await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task);
        Assert.DoesNotContain(progress, item => item.Stage == "complete");
    }

    [Fact]
    public async Task RevocationTriggeredByCompleteProgressStillPreventsPublishing()
    {
        var fixture = Create([Message("one", "课程")]);
        var client = new RecordingClient(request => Completed(Cite(request.Evidence[0].MessageId)));
        var progress = new InlineProgress(item =>
        {
            if (item.Stage == "complete") fixture.Manager.Revoke();
        });

        await Assert.ThrowsAsync<NoActiveScopeException>(() => new FullReadAiService(client, fixture.Planner)
            .AnswerAsync(fixture.Active.Generation, Model, "总结", progress));
    }

    private static string Cite(string id) => $"[message_id:{id}]";

    [Fact]
    public async Task StreamingSingleSegmentPublishesDraftWithoutCallingLegacyCompletion()
    {
        var fixture = Create([Message("one", "合成课程")]);
        var client = new StreamingClient();
        var updates = new List<FullReadProgress>();
        var result = await new FullReadAiService(client, fixture.Planner).AnswerAsync(
            fixture.Active.Generation, Model, "总结", new InlineProgress(updates.Add));
        Assert.Equal(1, client.StreamingCalls);
        Assert.Contains(updates, item => item.Stage == "streaming" && item.ReceivedCharacters > 0 && item.PreviewText.Contains("生成中"));
        Assert.Equal(1, result.ProcessedMessages);
        var count = updates.Count;
        client.LastProgress!.Report(new(4, "迟到草稿"));
        Assert.Equal(count, updates.Count);
    }

    [Fact]
    public async Task MultipleSegmentsExposeOnlyFinalAnswerDraftNotIntermediateDiscoveries()
    {
        var fixture = Create(Enumerable.Range(0, 30).Select(i => Message(i.ToString(), new string('x', 2000), i)).ToArray(), 26000);
        var client = new StreamingClient();
        var updates = new List<FullReadProgress>();
        await new FullReadAiService(client, fixture.Planner).AnswerAsync(fixture.Active.Generation, Model,
            "总结", new InlineProgress(updates.Add));
        Assert.True(client.StreamingCalls > 1);
        Assert.Contains(updates, update => update.Stage == "streaming" && string.IsNullOrEmpty(update.PreviewText));
        Assert.Single(updates, update => update.Stage == "streaming" && !string.IsNullOrEmpty(update.PreviewText));
    }

    [Fact]
    public async Task RevokingDuringStreamRejectsDraftAndNeverPublishesComplete()
    {
        var fixture = Create([Message("one", "课程")]);
        var updates = new List<FullReadProgress>();
        var progress = new InlineProgress(update =>
        {
            updates.Add(update);
            if (update.Stage == "streaming") fixture.Manager.Revoke();
        });
        await Assert.ThrowsAsync<NoActiveScopeException>(() => new FullReadAiService(new StreamingClient(), fixture.Planner)
            .AnswerAsync(fixture.Active.Generation, Model, "总结", progress));
        Assert.DoesNotContain(updates, update => update.Stage == "complete");
    }

    [Fact]
    public async Task ProviderReportedUsageIsSummedAcrossOriginalAndMergeRequests()
    {
        var fixture = Create(Enumerable.Range(0, 30).Select(i => Message(i.ToString(), new string('x', 2000), i)).ToArray(), 26000);
        var client = new RecordingClient(request => Completed(Cite(request.EvidenceKind == AiEvidenceKind.Original
            ? request.Evidence[0].MessageId : request.SourceMessageIds![0])) with { Usage = new(100, 20, 120) });
        var result = await new FullReadAiService(client, fixture.Planner).AnswerAsync(fixture.Active.Generation, Model, "总结");
        Assert.True(result.RequestCount > 1);
        Assert.Equal(result.RequestCount, result.UsageReportedRequests);
        Assert.Equal(result.RequestCount * 120L, result.TokenUsage!.TotalTokens);
    }

    [Fact]
    public async Task WaitingStageDoesNotPretendMessagesAreCompletedAndRevocationPreventsSend()
    {
        var fixture = Create([Message("one", "通知")]);
        var client = new RecordingClient(request => Completed(Cite(request.Evidence[0].MessageId)));
        var progress = new InlineProgress(update =>
        {
            if (update.Stage != "waiting_model") return;
            Assert.Equal(0, update.ProcessedMessages);
            fixture.Manager.Revoke();
        });
        await Assert.ThrowsAsync<NoActiveScopeException>(() => new FullReadAiService(client, fixture.Planner)
            .AnswerAsync(fixture.Active.Generation, Model, "总结", progress));
        Assert.Empty(client.Requests);
    }
    private static AiCompletion Completed(string answer) => new(answer, AiCompletionStatus.Completed, "stop");

    [Fact]
    public async Task PreparedReasoningIsCapturedForEveryBatchAndFinalMerge()
    {
        var fixture = Create(Enumerable.Range(0, 30).Select(i => Message(i.ToString(), new string('x', 2000), i)).ToArray(), 26000);
        var client = new RecordingClient(request => Completed(Cite(request.EvidenceKind == AiEvidenceKind.Original
            ? request.Evidence[0].MessageId : request.SourceMessageIds![0])));
        var service = new FullReadAiService(client, fixture.Planner);
        var effort = "high";
        var prepared = await service.PrepareAsync(fixture.Active.Generation, Model, "总结", reasoningEffort: effort);
        effort = "low";
        var result = await service.ExecutePreparedAsync(prepared);
        Assert.Equal("high", prepared.ReasoningEffort);
        Assert.True(result.RequestCount > 1);
        Assert.Contains(client.Requests, item => item.EvidenceKind == AiEvidenceKind.DerivedSummary);
        Assert.All(client.Requests, item => Assert.Equal("high", item.ReasoningEffort));
        Assert.Equal("low", effort);
    }

    private static Fixture Create(IReadOnlyList<CanonicalMessage> messages, int budget = 760_000)
    {
        var manager = new ActiveQueryScopeManager();
        var proposal = manager.Propose(new QueryScope(["group-a"], Start, Start.AddDays(1)));
        var active = manager.Apply(proposal, manager.Confirm(proposal));
        var store = new SyntheticStore(messages);
        return new Fixture(manager, active, new FullReadPlanner(manager, store, budget), store);
    }

    private static CanonicalMessage Message(string id, string text, int minute = 1,
        MessageElementKind kind = MessageElementKind.Text)
    {
        var time = Start.AddMinutes(minute);
        return new CanonicalMessage(MessageIdentity.CreateStableNative("group-a", id), "group-a", "合成课程群",
            "synthetic-student", "合成同学", time, time, time, [new MessageElement(0, kind, text)]);
    }

    private sealed record Fixture(ActiveQueryScopeManager Manager, ActiveQueryScope Active,
        FullReadPlanner Planner, SyntheticStore Store);

    private sealed class SyntheticStore(IReadOnlyList<CanonicalMessage> messages) : IMessageQueryStore
    {
        public int ScopedReads { get; private set; }
        public int UnscopedReads { get; private set; }
        public IReadOnlyList<CanonicalMessage> SnapshotMessages()
        {
            UnscopedReads++;
            throw new InvalidOperationException("Unscoped reads are forbidden.");
        }
        public IReadOnlyList<CanonicalMessage> SnapshotMessages(QueryScope scope)
        {
            ScopedReads++;
            return messages;
        }
    }

    private sealed class InlineProgress(Action<FullReadProgress> report) : IProgress<FullReadProgress>
    {
        public void Report(FullReadProgress value) => report(value);
    }

    private sealed class StreamingClient : IStreamingLocalAiClient
    {
        public int StreamingCalls { get; private set; }
        public IProgress<AiStreamingProgress>? LastProgress { get; private set; }
        public Task<IReadOnlyList<AiModel>> GetModelsAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<AiModel>>([new(Model)]);
        public Task<AiCompletion> CompleteAsync(AiRequest request, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("Legacy completion must not be retried.");
        public Task<AiCompletion> CompleteStreamingAsync(AiRequest request, IProgress<AiStreamingProgress>? progress = null,
            CancellationToken cancellationToken = default)
        {
            StreamingCalls++;
            LastProgress = progress;
            var id = request.EvidenceKind == AiEvidenceKind.Original ? request.Evidence[0].MessageId : request.SourceMessageIds![0];
            var answer = "生成中的合成发现 " + Cite(id);
            progress?.Report(new(answer.Length, answer));
            return Task.FromResult(Completed(answer));
        }
    }

    private sealed class RecordingClient : ILocalAiClient
    {
        private readonly Func<AiRequest, CancellationToken, Task<AiCompletion>> _complete;
        public RecordingClient(Func<AiRequest, AiCompletion> complete) : this((request, _) => Task.FromResult(complete(request))) { }
        public RecordingClient(Func<AiRequest, CancellationToken, Task<AiCompletion>> complete) => _complete = complete;
        public List<AiRequest> Requests { get; } = [];
        public Task<IReadOnlyList<AiModel>> GetModelsAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<AiModel>>([new AiModel(Model)]);
        public Task<AiCompletion> CompleteAsync(AiRequest request, CancellationToken cancellationToken = default)
        {
            Requests.Add(request);
            return _complete(request, cancellationToken);
        }
    }
}
