using System.IO;
using System.Text.Json;
using QqAiAssistant.App.Services.AcademicWorkflow;
using QqAiAssistant.App.Services.LocalAi;

namespace QqAiAssistant.App.Tests.Services;

/// <summary>Synthetic notices and fake model replies only; no storage, network or real archive.</summary>
public sealed class AcademicRunTokenUsageTests
{
    private const string Reply = "[{\"source\":\"m1\",\"items\":[]}]";
    // Fails deep inside candidate validation (empty title), after the reply was received and paid for.
    private const string RejectedReply =
        "[{\"source\":\"m1\",\"items\":[{\"title\":\"\",\"kind\":\"task\",\"evidence\":\"请完成实验报告。\",\"change\":\"create\"}]}]";

    [Fact]
    public async Task An_accepted_reply_carries_the_provider_reported_usage_into_the_result_and_ledger()
    {
        var client = new FakeClient(Completed(Reply, new AiTokenUsage(1_200, 300, 1_500) { CachedInputTokens = 1_000, CachedInputReportedRequests = 1 }));
        var notice = Notice("m1", "请完成实验报告。");

        var result = await new AcademicNoticeExtractor(client).ExtractAsync([notice]);

        var usage = Assert.IsType<AcademicRunTokenUsage>(AcademicExtractionResult.Usage(result));
        Assert.Equal(new AcademicRunTokenUsage(1, 1_200, 300, 1, 1_000), usage);
        var run = AcademicProcessingLedgerBuilder.BuildSucceeded(AcademicProcessingRunMode.Official, DateTimeOffset.UtcNow,
            DateTimeOffset.UtcNow, "g", "合成群", "model", [notice], result);
        Assert.Equal(usage, run.TokenUsage);
    }

    [Theory]
    [InlineData(RejectedReply)]
    [InlineData("[]")]
    public async Task A_rejected_reply_still_reports_what_it_cost(string reply)
    {
        var client = new FakeClient(Completed(reply, new AiTokenUsage(900, 50, 950)));
        var notice = Notice("m1", "请完成实验报告。");

        var error = await Assert.ThrowsAsync<InvalidDataException>(() => new AcademicNoticeExtractor(client).ExtractAsync([notice]));

        Assert.NotNull(AcademicNoticeExtractor.RejectionReason(error));
        // The fake answers the repair re-read the same way, so both replies were paid for.
        var both = new AcademicRunTokenUsage(2, 1_800, 100, 0, 0);
        Assert.Equal(both, AcademicNoticeExtractor.ReplyUsage(error));
        var run = AcademicProcessingLedgerBuilder.BuildFailed(AcademicProcessingRunMode.Official, DateTimeOffset.UtcNow,
            DateTimeOffset.UtcNow, "g", "合成群", "model", [notice], error);
        Assert.Equal(AcademicProcessingRunStatus.Rejected, run.Status);
        Assert.Equal(both, run.TokenUsage);
    }

    [Fact]
    public async Task A_provider_without_usage_records_nothing_and_a_failure_before_any_reply_has_no_usage()
    {
        var result = await new AcademicNoticeExtractor(new FakeClient(Completed(Reply, null))).ExtractAsync([Notice("m1", "请完成实验报告。")]);

        Assert.Null(AcademicExtractionResult.Usage(result));
        Assert.Null(AcademicNoticeExtractor.ReplyUsage(new InvalidDataException("no reply")));
    }

    [Fact]
    public async Task Usage_does_not_leak_from_one_batch_into_a_later_rejection()
    {
        var paid = new FakeClient(Completed(Reply, new AiTokenUsage(10, 1, 11)));
        await new AcademicNoticeExtractor(paid).ExtractAsync([Notice("m1", "请完成实验报告。")]);

        // A later batch whose provider reports no usage must not inherit the earlier batch's count.
        var unreported = new FakeClient(Completed(RejectedReply, null));
        var error = await Assert.ThrowsAsync<InvalidDataException>(
            () => new AcademicNoticeExtractor(unreported).ExtractAsync([Notice("m1", "请完成实验报告。")]));
        Assert.Null(AcademicNoticeExtractor.ReplyUsage(error));
    }

    [Fact]
    public void Merging_a_re_read_sums_both_replies()
    {
        var first = new AcademicExtractionResult { TokenUsage = new(1, 100, 10, 1, 40) };
        var second = new AcademicExtractionResult { TokenUsage = new(1, 200, 20, 0, 0) };

        var merged = AcademicExtractionResult.Merge(first, second);

        Assert.Equal(new AcademicRunTokenUsage(2, 300, 30, 1, 40), merged.TokenUsage);
        Assert.Equal(new AcademicRunTokenUsage(1, 100, 10, 1, 40), AcademicExtractionResult.Merge(first, new AcademicExtractionResult()).TokenUsage);
    }

    [Fact]
    public void Description_keeps_three_numbers_apart_and_never_shows_a_missing_cache_count_as_zero()
    {
        Assert.Equal("1 次调用 · 未命中缓存的输入 200 · 缓存命中 1,000 · 输出 300",
            new AcademicRunTokenUsage(1, 1_200, 300, 1, 1_000).Describe());
        Assert.Equal("2 次调用 · 输入 1,200（服务商未提供缓存命中数）· 输出 300",
            new AcademicRunTokenUsage(2, 1_200, 300, 0, 0).Describe());
        Assert.Equal("3 次调用 · 输入 1,200（其中缓存命中至少 500，1 次调用未提供缓存命中数）· 输出 300",
            new AcademicRunTokenUsage(3, 1_200, 300, 2, 500).Describe());
    }

    [Theory]
    [InlineData(0, 10, 1, 0, 0, false)]
    [InlineData(1, 10, 1, 1, 11, false)]
    [InlineData(1, 10, 1, 0, 5, false)]
    [InlineData(1, 10, 1, 2, 5, false)]
    [InlineData(1, -1, 1, 0, 0, false)]
    [InlineData(1, 10, 1, 1, 10, true)]
    [InlineData(2, 10, 1, 0, 0, true)]
    public void Stored_usage_is_validated(int requests, long input, long output, int cachedRequests, long cached, bool valid) =>
        Assert.Equal(valid, new AcademicRunTokenUsage(requests, input, output, cachedRequests, cached).IsValid);

    [Fact]
    public void A_ledger_run_round_trips_its_usage_and_omits_it_when_absent()
    {
        var run = AcademicProcessingLedgerBuilder.BuildSucceeded(AcademicProcessingRunMode.Community, DateTimeOffset.UtcNow,
            DateTimeOffset.UtcNow, "g", "合成群", null, [], new AcademicExtractionResult()) with { TokenUsage = new(2, 300, 30, 1, 40) };

        var copy = JsonSerializer.Deserialize<AcademicProcessingRunRecord>(JsonSerializer.Serialize(run));

        Assert.Equal(run.TokenUsage, copy!.TokenUsage);
        Assert.DoesNotContain("TokenUsage", JsonSerializer.Serialize(run with { TokenUsage = null }), StringComparison.Ordinal);
    }

    [Fact]
    public void Chat_summary_and_group_memory_ledger_runs_preserve_trigger_times_and_usage()
    {
        var start = new DateTimeOffset(2026, 11, 22, 15, 56, 29, TimeSpan.Zero);
        var end = new DateTimeOffset(2026, 11, 22, 15, 59, 21, TimeSpan.Zero);
        var usage = new AiTokenUsage(95_000, 9_954, 104_954) { CachedInputTokens = 60_000, CachedInputReportedRequests = 2 };

        var chatRun = AcademicProcessingLedgerBuilder.BuildChatSummary(
            start, end, "高数群 等 3 个群", "gpt-6.1-terra", "medium", "对话全量总结",
            "帮我总结今天群里发了什么", 1_500, 4, 14, 9, 4, usage, 9,
            AcademicProcessingRunStatus.Succeeded, answerPreview: "整理了 14 项通知。", plannedBatchCount: 1);
        var chatCopy = JsonSerializer.Deserialize<AcademicProcessingRunRecord>(JsonSerializer.Serialize(chatRun))!;
        Assert.Equal(AcademicProcessingRunMode.ChatSummary, chatCopy.Mode);
        Assert.Equal("对话全量总结", chatCopy.TriggerReason);
        Assert.Equal("medium", chatCopy.ReasoningEffort);
        Assert.Equal(1_500, chatCopy.MessageCount);
        Assert.Equal(4, chatCopy.BatchCount);
        Assert.Equal(1, chatCopy.PlannedBatchCount);
        Assert.Equal(4, chatCopy.ReviewRequestCount);
        Assert.Equal(new AcademicRunTokenUsage(9, 95_000, 9_954, 2, 60_000), chatCopy.TokenUsage);
        var chatVm = new QqAiAssistant.App.Presentation.AcademicDrawer.LedgerRunViewModel(chatCopy);
        Assert.Contains("规划 1 段 → 实际拆为 4 段", chatVm.SummaryLabel, StringComparison.Ordinal);
        Assert.Contains("触发 11-22 23:56:29 → 完成 23:59:21 · 耗时 2分52秒",
            QqAiAssistant.App.Presentation.AcademicDrawer.FormatTimeRange(chatCopy.StartedAtUtc, chatCopy.FinishedAtUtc),
            StringComparison.Ordinal);

        var memoryRun = AcademicProcessingLedgerBuilder.BuildGroupMemory(
            start, end, null, "高数群 等 2 个群", "gpt-6.1-terra", "medium", "群聊记忆增量更新",
            totalGroups: 2, updatedGroups: 1, unchangedGroups: 1, totalReadMessages: 2_400,
            usageReportedRequests: 3, tokenUsage: usage, status: AcademicProcessingRunStatus.Succeeded,
            groupDetails: [("g1", "高数群", "读取 2,400 条并更新", false, false), ("g2", "物理群", "无新增", false, true)]);
        var memoryCopy = JsonSerializer.Deserialize<AcademicProcessingRunRecord>(JsonSerializer.Serialize(memoryRun))!;
        Assert.Equal(AcademicProcessingRunMode.GroupMemory, memoryCopy.Mode);
        Assert.Equal("群聊记忆增量更新", memoryCopy.TriggerReason);
        Assert.Equal(2_400, memoryCopy.MessageCount);
        Assert.Equal(2, memoryCopy.BatchCount);
        Assert.Equal(1, memoryCopy.CreatedCount);
        Assert.Equal(1, memoryCopy.SkippedCount);
        Assert.Equal(2, memoryCopy.Entries.Length);
    }

    private static AcademicNotice Notice(string id, string text) =>
        new(new(id, "synthetic-group", "合成群", new DateTimeOffset(2026, 11, 8, 9, 0, 0, TimeSpan.Zero)), text, "合成发件人");

    private static AiCompletion Completed(string text, AiTokenUsage? usage) =>
        new(text, AiCompletionStatus.Completed, "stop") { Usage = usage };

    private sealed class FakeClient(AiCompletion completion) : ILocalAiClient
    {
        public Task<IReadOnlyList<AiModel>> GetModelsAsync(CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public Task<AiCompletion> CompleteAsync(AiRequest request, CancellationToken cancellationToken = default) =>
            Task.FromResult(completion);
    }
}
