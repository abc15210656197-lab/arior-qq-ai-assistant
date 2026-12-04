using QqAiAssistant.App.Services;
using QqAiAssistant.App.Tests.Services;
using QqAiAssistant.App.ViewModels;
using QqAiAssistant.App.Services.LocalAi;
using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace QqAiAssistant.App.Tests.ViewModels;

public sealed class FullReadTimelineTests
{
    [Fact]
    public void LocalDetailUsesArchiveReceiptsAndOnlyShowsPositiveAttachmentCounts()
    {
        var timeline = new FullReadProgressTimeline();
        var changes = new List<string?>();
        timeline.PropertyChanged += (_, e) => changes.Add(e.PropertyName);
        var oldTimestamp = Stopwatch.GetTimestamp() - 1;
        timeline.SetLocalStage("发送前补查", AiLoadingStepKind.Sync);
        timeline.ReportParsedAttachments(0);
        Assert.Empty(timeline.FullReadLocalDetailText);
        var archive = new DesktopHistoryProgress(DesktopHistoryPhase.Reading, Pages: 2)
        {
            HistoryRunId = Guid.NewGuid(),
            ProgressTimestamp = Stopwatch.GetTimestamp()
        };
        timeline.ReportArchiveRead(archive);
        timeline.ReportArchiveRead(archive with { IsQuestionPreflight = true, ProgressTimestamp = oldTimestamp });
        Assert.Empty(timeline.FullReadLocalDetailText);
        changes.Clear();
        timeline.ReportArchiveRead(archive with { IsQuestionPreflight = true });
        Assert.Equal("当前补查已读取 2 页", timeline.FullReadLocalDetailText);
        Assert.Contains(nameof(timeline.FullReadLocalDetailText), changes);

        timeline.SetLocalStage("准备阅读材料", AiLoadingStepKind.Plan);
        Assert.Empty(timeline.FullReadLocalDetailText);
        timeline.Apply(Update(FullReadProgressKind.BatchSent, 1));
        Assert.Empty(timeline.FullReadLocalDetailText);
        timeline.ReportParsedAttachments(3);
        timeline.Apply(Update(FullReadProgressKind.ProducerCompleted));
        timeline.End(ChatHistoryFullReadEnd.Completed);
        Assert.Equal("已解析附件 3 个", timeline.FullReadLocalDetailText);
        var restored = RoundTrip(ChatHistoryCodecTests.Turn() with { FullReadProgress = timeline.Capture() });
        Assert.Equal("已解析附件 3 个", restored.FullReadLocalDetailText);
    }

    [Fact]
    public void ReadingAppearsOnDispatchAndBranchesOnlyWhenASecondBatchExists()
    {
        var timeline = new FullReadProgressTimeline();
        var changes = new List<string?>();
        timeline.PropertyChanged += (_, e) => changes.Add(e.PropertyName);
        timeline.Apply(Update(FullReadProgressKind.ScopeKnown) with { OriginalMessageTotal = 4000 });
        timeline.ReportParsedAttachments(380);
        timeline.Apply(Update(FullReadProgressKind.BatchPrepared, 1, 560000));
        Assert.False(timeline.ShowFullReadReading);
        Assert.Null(timeline.FullReadSingleBatch);

        timeline.Apply(Update(FullReadProgressKind.BatchSent, 1));
        Assert.True(timeline.ShowFullReadReading);
        Assert.False(timeline.IsFullReadMultiBatch);
        Assert.Equal("模型阅读", timeline.FullReadReadingTitle);
        Assert.Equal("预计输入 560,000 token", timeline.FullReadSingleBatch!.InputTokensText);
        Assert.Contains(nameof(timeline.ShowFullReadReading), changes);
        Assert.Contains(nameof(timeline.FullReadSingleBatch), changes);
        timeline.Apply(Update(FullReadProgressKind.BatchCompleted, 1) with { ReportedInputTokens = 421700 });
        timeline.Apply(Update(FullReadProgressKind.BatchSent, 1));
        Assert.False(timeline.IsFullReadMultiBatch);
        Assert.Equal("已读完", timeline.FullReadSingleBatch.StatusText);

        changes.Clear();
        timeline.Apply(Update(FullReadProgressKind.BatchPrepared, 2));
        Assert.True(timeline.IsFullReadMultiBatch);
        Assert.Null(timeline.FullReadSingleBatch);
        Assert.Equal("分批阅读", timeline.FullReadReadingTitle);
        Assert.Equal("待发送", timeline.FullReadBatchRows[1].StatusText);
        Assert.Contains(nameof(timeline.IsFullReadMultiBatch), changes);
        Assert.Contains(nameof(timeline.FullReadReadingTitle), changes);
        Assert.False(timeline.HasFullReadFinalBatchTotal);
    }

    [Fact]
    public void LocalOnlyCancellationAndSingleReadHistoryRestoreTheirObservedStage()
    {
        var local = new FullReadProgressTimeline();
        local.Apply(Update(FullReadProgressKind.BatchPrepared, 1));
        local.Apply(Update(FullReadProgressKind.BatchPrepared, 2));
        local.End(ChatHistoryFullReadEnd.Cancelled);
        var cancelled = RoundTrip(ChatHistoryCodecTests.Turn() with { FullReadProgress = local.Capture() });
        Assert.False(cancelled.ShowFullReadReading);
        Assert.False(cancelled.IsFullReadMultiBatch);

        var single = new FullReadProgressTimeline();
        single.Apply(Update(FullReadProgressKind.BatchSent, 1));
        single.Apply(Update(FullReadProgressKind.BatchCompleted, 1) with { ReportedInputTokens = 1050 });
        single.Apply(Update(FullReadProgressKind.ProducerCompleted));
        single.End(ChatHistoryFullReadEnd.Completed);
        var restored = RoundTrip(ChatHistoryCodecTests.Turn() with { FullReadProgress = single.Capture() });
        Assert.True(restored.ShowFullReadReading);
        Assert.False(restored.IsFullReadMultiBatch);
        Assert.Equal("模型阅读", restored.FullReadReadingTitle);
        Assert.Equal("输入 1,050 token（实测）", restored.FullReadSingleBatch!.InputTokensText);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void CachedResultsRemainVisibleAndLocalSkipsDoNotImplyModelReading(bool reused)
    {
        var timeline = new FullReadProgressTimeline();
        timeline.Apply(Update(FullReadProgressKind.BatchCompleted, 1) with { Reused = reused, SkippedLocally = !reused });
        timeline.Apply(Update(FullReadProgressKind.ProducerCompleted));
        timeline.End(ChatHistoryFullReadEnd.Completed);
        var restored = RoundTrip(ChatHistoryCodecTests.Turn() with { FullReadProgress = timeline.Capture() });
        foreach (var item in new[] { timeline, restored })
        {
            Assert.Equal(reused, item.ShowFullReadReading);
            Assert.False(item.IsFullReadMultiBatch);
            Assert.Equal(0, item.LastDispatchedBatch);
            if (reused) Assert.Equal("已复用", item.FullReadSingleBatch!.StatusText);
        }
    }

    [Fact]
    public void TracksOnlyActualDispatchAndWaitsForEofAndVerifiedBatchesBeforeArrangement()
    {
        var timeline = new FullReadProgressTimeline();
        timeline.SetLocalStage("正在核对归档", AiLoadingStepKind.Sync);
        Assert.True(timeline.IsFullReadLocalActive);
        Assert.Equal("正在核对归档", timeline.FullReadStageText);
        Assert.False(timeline.HasFullReadMessageTotal);
        Assert.Equal("已发送消息 0 条 · 总数待确认", timeline.FullReadOriginalMessagesText);
        timeline.ReportParsedAttachments(3);
        timeline.ReportParsedAttachments(2);
        timeline.Apply(Update(FullReadProgressKind.ScopeKnown) with { OriginalMessageTotal = 5 });
        timeline.Apply(Update(FullReadProgressKind.BatchPrepared, 2, 920));
        timeline.Apply(Update(FullReadProgressKind.BatchPrepared, 1, 510));

        Assert.Equal("已解析附件 3 个", timeline.FullReadParsedAttachmentText);
        Assert.Equal("已发送 0 批", timeline.FullReadSentBatchesText);
        Assert.Equal("已发送消息 0 / 5 条", timeline.FullReadOriginalMessagesText);
        Assert.Equal(new[] { 1, 2 }, timeline.FullReadBatchRows.Select(row => row.BatchIndex));
        Assert.False(timeline.HasFullReadFinalBatchTotal);
        Assert.Empty(timeline.FullReadFinalBatchTotalText);
        Assert.All(timeline.FullReadBatchRows, row => Assert.Equal("待发送", row.StatusText));

        timeline.Apply(Update(FullReadProgressKind.BatchSent, 2, 300) with { SentOriginalMessageCount = 3 });
        timeline.Apply(Update(FullReadProgressKind.BatchSent, 1, 510) with { SentOriginalMessageCount = 4 });
        timeline.Apply(Update(FullReadProgressKind.BatchCompleted, 2, 920) with { ReportedInputTokens = 912 });
        timeline.Apply(Update(FullReadProgressKind.BatchSent, 2, 300) with { SentOriginalMessageCount = 4 });
        Assert.Equal("已发送至第 2 批", timeline.FullReadSentBatchesText);
        Assert.Equal("已发送消息 4 / 5 条", timeline.FullReadOriginalMessagesText);
        Assert.Equal("80%", timeline.FullReadMessagePercentText);
        Assert.Equal("预计输入 510 token", timeline.FullReadBatchRows[0].InputTokensText);
        Assert.Equal("输入 912 token（实测）", timeline.FullReadBatchRows[1].InputTokensText);
        Assert.Equal("已读完", timeline.FullReadBatchRows[1].StatusText);
        Assert.True(timeline.IsFullReadLocalActive);

        timeline.Apply(Update(FullReadProgressKind.ArrangementStarted));
        Assert.False(timeline.ShowFullReadArrangement);
        timeline.Apply(Update(FullReadProgressKind.ProducerCompleted));
        Assert.False(timeline.IsFullReadLocalActive);
        Assert.True(timeline.HasFullReadFinalBatchTotal);
        Assert.Equal("共 2 批", timeline.FullReadFinalBatchTotalText);
        timeline.Apply(Update(FullReadProgressKind.ArrangementStarted));
        Assert.False(timeline.ShowFullReadArrangement);
        timeline.Apply(Update(FullReadProgressKind.BatchSent, 1, 460) with { SentOriginalMessageCount = 5 });
        timeline.Apply(Update(FullReadProgressKind.BatchCompleted, 1, 510));
        Assert.False(timeline.ShowFullReadArrangement);
        timeline.Apply(Update(FullReadProgressKind.ArrangementStarted));
        Assert.True(timeline.IsFullReadArrangementActive);
        Assert.Equal("100%", timeline.FullReadMessagePercentText);
        Assert.Equal(2, timeline.FullReadBatchRows.Count);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ReuseAndInterruptedHistoryPreserveWhatWasActuallyObserved(bool cancelled)
    {
        var timeline = new FullReadProgressTimeline();
        timeline.Apply(Update(FullReadProgressKind.ScopeKnown) with { OriginalMessageTotal = 12 });
        timeline.Apply(Update(FullReadProgressKind.BatchCompleted, 1, 120) with { Reused = true });
        timeline.Apply(Update(FullReadProgressKind.BatchSent, 2, 392) with { SentOriginalMessageCount = 4 });
        if (!cancelled) timeline.Apply(Update(FullReadProgressKind.BatchFailed, 2));
        timeline.Apply(Update(FullReadProgressKind.BatchPrepared, 3, 400));
        timeline.End(cancelled ? ChatHistoryFullReadEnd.Cancelled : ChatHistoryFullReadEnd.Failed);
        timeline.Apply(Update(FullReadProgressKind.BatchCompleted, 2) with { ReportedInputTokens = 45 });
        timeline.Apply(Update(FullReadProgressKind.ProducerCompleted));
        timeline.Apply(Update(FullReadProgressKind.ArrangementStarted));

        var saved = ChatHistoryCodecTests.Turn() with
        {
            Status = ChatHistoryTurnStatus.Interrupted,
            FullReadProgress = timeline.Capture()
        };
        var restored = RoundTrip(saved);
        Assert.False(restored.IsFullReadLocalActive);
        Assert.Equal(cancelled ? "本机准备已取消" : "本机准备未完成", restored.FullReadStageText);
        Assert.False(restored.ShowFullReadArrangement);
        Assert.Equal("已发送至第 2 批", restored.FullReadSentBatchesText);
        Assert.Equal("已发送消息 4 / 12 条", restored.FullReadOriginalMessagesText);
        Assert.Equal(new[] { "已复用", cancelled ? "已取消" : "读取失败", cancelled ? "已取消" : "未完成" },
            restored.FullReadBatchRows.Select(row => row.StatusText));
        Assert.Equal("预计输入 392 token", restored.FullReadBatchRows[1].InputTokensText);
    }

    [Fact]
    public void MessagePercentageRoundsToTheNearestTenth()
    {
        var timeline = new FullReadProgressTimeline();
        timeline.Apply(Update(FullReadProgressKind.ScopeKnown) with { OriginalMessageTotal = 3180 });
        timeline.Apply(Update(FullReadProgressKind.BatchSent, 1) with { SentOriginalMessageCount = 1280 });
        Assert.Equal("40.3%", timeline.FullReadMessagePercentText);
        timeline.Apply(Update(FullReadProgressKind.BatchSent, 2) with { SentOriginalMessageCount = 2540 });
        Assert.Equal("79.9%", timeline.FullReadMessagePercentText);
    }

    [Fact]
    public void LocalSkipDoesNotSimulateSendingTokensOrArrangingAnAnswer()
    {
        var timeline = new FullReadProgressTimeline();
        timeline.Apply(Update(FullReadProgressKind.ScopeKnown) with { OriginalMessageTotal = 23400 });
        timeline.Apply(Update(FullReadProgressKind.BatchSent, 1) with { SentOriginalMessageCount = 23399 });
        timeline.Apply(Update(FullReadProgressKind.BatchCompleted, 1) with { ReportedInputTokens = 60 });
        timeline.Apply(Update(FullReadProgressKind.BatchCompleted, 2) with { SkippedLocally = true });
        timeline.Apply(Update(FullReadProgressKind.ProducerCompleted));
        timeline.End(ChatHistoryFullReadEnd.Completed);

        Assert.False(timeline.ShowFullReadArrangement);
        Assert.Equal("已发送至第 1 批", timeline.FullReadSentBatchesText);
        Assert.InRange(timeline.FullReadMessageProgressValue, 99.9, 99.999);
        Assert.Equal("99.9%", timeline.FullReadMessagePercentText);
        Assert.Equal("本机跳过", timeline.FullReadBatchRows[1].StatusText);
        Assert.Empty(timeline.FullReadBatchRows[1].InputTokensText);
    }

    [Fact]
    public void ReopenedCompletedTimelineShowsActualArrangementAndDisclosesHistoryCap()
    {
        var timeline = new FullReadProgressTimeline();
        var knownBatches = ChatHistoryFullReadProgress.MaximumBatches + 2;
        timeline.Apply(Update(FullReadProgressKind.ScopeKnown) with { OriginalMessageTotal = knownBatches });
        for (var i = 1; i <= knownBatches; i++)
        {
            timeline.Apply(Update(FullReadProgressKind.BatchSent, i, 68) with { SentOriginalMessageCount = i });
            timeline.Apply(Update(FullReadProgressKind.BatchCompleted, i) with { ReportedInputTokens = 51 });
        }
        timeline.Apply(Update(FullReadProgressKind.ProducerCompleted));
        timeline.Apply(Update(FullReadProgressKind.ArrangementStarted));
        timeline.End(ChatHistoryFullReadEnd.Completed);
        Assert.Equal(knownBatches, timeline.FullReadBatchRows.Count);
        var restored = RoundTrip(ChatHistoryCodecTests.Turn() with { FullReadProgress = timeline.Capture() });

        Assert.Equal(ChatHistoryFullReadProgress.MaximumBatches, restored.FullReadBatchRows.Count);
        Assert.Equal("另有 2 批明细未保存", restored.FullReadOmittedBatchesText);
        Assert.Equal($"共 {knownBatches:N0} 批", restored.FullReadFinalBatchTotalText);
        Assert.Equal("100%", restored.FullReadMessagePercentText);
        Assert.Equal("输入 51 token（实测）", restored.FullReadBatchRows[0].InputTokensText);
        Assert.True(restored.ShowFullReadArrangement);
        Assert.False(restored.IsFullReadArrangementActive);
        Assert.Equal("已完成", restored.FullReadArrangementStatusText);
    }

    [Fact]
    public void NewTimelineWritesTheUnchangedV1TurnShapeAndLoadsItsSeparateSnapshot()
    {
        var original = ChatHistoryCodecTests.Turn();
        var timeline = new FullReadProgressTimeline();
        timeline.Apply(Update(FullReadProgressKind.BatchSent, 1, 31));
        timeline.Apply(Update(FullReadProgressKind.BatchCompleted, 1) with { ReportedInputTokens = 28 });
        timeline.Apply(Update(FullReadProgressKind.ProducerCompleted));
        timeline.End(ChatHistoryFullReadEnd.Completed);

        var (payload, progress) = ChatHistoryCodec.EncodeWithProgress(original with { FullReadProgress = timeline.Capture() }, "10001");
        Assert.Equal(ChatHistoryCodec.Encode(original, "10001"), payload);
        var oldReader = new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
            MaxDepth = 32
        };
        var legacy = Assert.IsType<LegacyV1Envelope>(JsonSerializer.Deserialize<LegacyV1Envelope>(payload, oldReader));
        Assert.Equal(1, legacy.SchemaVersion);
        Assert.Equal(original.TurnId, legacy.Turn.TurnId);
        Assert.Equal(original.Answer, legacy.Turn.Answer);
        Assert.Null(ChatHistoryCodec.Decode(payload, "10001").FullReadProgress);
        Assert.NotNull(progress);
        var reopened = ChatHistoryCodec.Decode(payload, "10001", progress);
        Assert.Equal(28L, Assert.Single(reopened.FullReadProgress!.Batches).ReportedInputTokens);
        Assert.Null(ChatHistoryCodec.Decode(payload, "10001", "{\"unknown\":true}").FullReadProgress);

        var invalid = timeline.Capture() with { SentOriginalMessages = -1 };
        var (safeAnswer, omitted) = ChatHistoryCodec.EncodeWithProgress(original with { FullReadProgress = invalid }, "10001");
        Assert.Equal(payload, safeAnswer);
        Assert.Null(omitted);
    }

    private static FullReadProgress Update(FullReadProgressKind kind, int batch = 0, long? estimate = null) =>
        new(0, 0, batch, 0, string.Empty) { Kind = kind, EstimatedInputTokens = estimate };

    private static FullReadProgressTimeline RoundTrip(ChatHistoryTurn turn)
    {
        var (payload, progress) = ChatHistoryCodec.EncodeWithProgress(turn, "10001");
        var reopened = ChatHistoryCodec.Decode(payload, "10001", progress);
        return FullReadProgressTimeline.Restore(Assert.IsType<ChatHistoryFullReadProgress>(reopened.FullReadProgress));
    }

    private sealed record LegacyV1Envelope(int SchemaVersion, LegacyV1Turn Turn);

    private sealed record LegacyV1Turn(string TurnId, string Question, string Answer, string Citations,
        string EvidenceNotice, string ModelLabel, AiEvidence[] Sources, ChatHistoryScope? Scope,
        DateTimeOffset StartedAtUtc, DateTimeOffset? CompletedAtUtc, long ElapsedTicks, AiTokenUsage? TokenUsage,
        int ModelRequests, int UsageReportedRequests, ChatHistoryTurnStatus Status);
}
