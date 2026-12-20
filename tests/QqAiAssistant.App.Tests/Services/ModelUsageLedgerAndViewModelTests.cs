using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Windows;
using System.Windows.Media;
using QqAiAssistant.App.Presentation;
using QqAiAssistant.App.Services;
using QqAiAssistant.App.Services.LocalAi;
using QqAiAssistant.App.ViewModels;
using QqAiAssistant.Contracts.Messages;
using QqAiAssistant.Platform.Windows.Storage;
using QqAiAssistant.Search.Catalog;
using QqAiAssistant.Search.Query;

namespace QqAiAssistant.App.Tests.Services;

public sealed class ModelUsageLedgerAndViewModelTests : IDisposable
{
    private readonly string _tempDir;
    private readonly byte[] _key;

    public ModelUsageLedgerAndViewModelTests()
    {
        _tempDir = Path.Combine(@"D:\QQ-AI-Assistant\Temp", "model-usage-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
        _key = RandomNumberGenerator.GetBytes(32);
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_tempDir)) Directory.Delete(_tempDir, recursive: true); }
        catch { /* Best-effort temp cleanup */ }
    }

    [Fact]
    public async Task Clearing_history_survives_restart_and_still_imports_subsequent_usage()
    {
        var dbPath = Path.Combine(_tempDir, "usage.db");
        var legacyDirectory = Path.Combine(_tempDir, "legacy");
        Directory.CreateDirectory(legacyDirectory);
        var log = Path.Combine(legacyDirectory, "token-audit-00.ndjson");
        var oldStamp = DateTimeOffset.UtcNow.AddDays(-1);
        static string EventLine(DateTimeOffset stamp, int tokens) => System.Text.Json.JsonSerializer.Serialize(new
        {
            schema = "qq-ai-token-audit/v1", utc = stamp, OperationId = Guid.NewGuid(), Provider = "CodexCli",
            CallKind = "ChatFullReadExtraction", Outcome = "Succeeded", Failure = "None", ModelId = "gpt-6-luna",
            ReasoningEffort = "low", InputTokens = tokens, OutputTokens = 0, TotalTokens = tokens
        }) + "\n";
        File.WriteAllText(log, EventLine(oldStamp, 120));
        await using (var ledger = LocalModelUsageLedger.OpenForTests(dbPath, _key, legacyDirectory))
        {
            Assert.Equal(1, ledger.ImportLegacyAuditLogs());
            Assert.Equal(120, ledger.ReadSnapshot().TotalTokens);
            ledger.ClearAll();
            Assert.Equal(0, ledger.ReadSnapshot().TotalCalls);
        }

        await using var reopened = LocalModelUsageLedger.OpenForTests(dbPath, _key, legacyDirectory);
        Assert.Equal(0, reopened.ImportLegacyAuditLogs());
        var delayed = new LocalTokenAuditEvent(TokenAuditProvider.CodexCli, TokenAuditCallKind.ChatFullReadExtraction,
            DiagnosticOutcome.Succeeded, DiagnosticFailure.None, "gpt-6-luna", "low", 50) { ObservedAtUtc = oldStamp };
        Assert.True(reopened.TryRecord(delayed));
        await reopened.FlushAsync();
        Assert.Equal(0, reopened.ReadSnapshot().TotalCalls);
        File.AppendAllText(log, EventLine(DateTimeOffset.UtcNow.AddSeconds(1), 15));
        Assert.Equal(1, reopened.ImportLegacyAuditLogs());
        Assert.Equal(15, reopened.ReadSnapshot().TotalTokens);
        Assert.Equal(0, reopened.ImportLegacyAuditLogs());
    }

    [Fact]
    public async Task Ledger_persists_events_across_reopen_and_deduplicates_legacy_import()
    {
        var dbPath = Path.Combine(_tempDir, "model-usage.db");
        var legacyDir = Path.Combine(_tempDir, "legacy");
        Directory.CreateDirectory(legacyDir);

        var t1 = new DateTimeOffset(2026, 11, 25, 4, 0, 0, TimeSpan.Zero); // 12:00 Beijing
        var t2 = new DateTimeOffset(2026, 11, 26, 6, 30, 0, TimeSpan.Zero); // 14:30 Beijing
        var op1 = Guid.NewGuid();
        var op2 = Guid.NewGuid();

        var legacyJson = string.Join('\n',
            $$"""{"schema":"qq-ai-token-audit/v1","utc":"{{t1:O}}","OperationId":"{{op1}}","Provider":"CodexCli","CallKind":"ChatFullReadExtraction","Outcome":"Succeeded","Failure":"None","ModelId":"gpt-6-luna","ReasoningEffort":"low","ElapsedMilliseconds":42000,"InputTokens":120000,"CachedInputTokens":30000,"UncachedInputTokens":90000,"OutputTokens":1500,"TotalTokens":121500,"WireInputBytes":400000,"SystemInstructionBytes":2000,"QuestionBytes":10000,"WorkspaceMemoryBytes":5000,"DynamicMemoryBytes":15000,"ComparisonBytes":0,"EvidenceBytes":360000,"ImagesCount":4}""",
            $$"""{"schema":"qq-ai-token-audit/v1","utc":"{{t2:O}}","OperationId":"{{op2}}","Provider":"QwenApi","CallKind":"AcademicOfficial","Outcome":"Failed","Failure":"ModelRateLimited","ModelId":"qwen-plus","ReasoningEffort":"","ElapsedMilliseconds":3100,"WireInputBytes":20000,"QuestionBytes":9000,"ComparisonBytes":3000,"EvidenceBytes":8000,"ImagesCount":0}""",
            "not-valid-json-should-be-skipped");
        File.WriteAllText(Path.Combine(legacyDir, "token-audit-00.ndjson"), legacyJson, Encoding.UTF8);

        await using (var ledger = LocalModelUsageLedger.OpenForTests(dbPath, _key, legacyDir))
        {
            Assert.Equal(2, ledger.ImportLegacyAuditLogs());
            // Re-running import must be 100% idempotent.
            Assert.Equal(0, ledger.ImportLegacyAuditLogs());

            var liveEvent = new LocalTokenAuditEvent(
                TokenAuditProvider.CodexCli,
                TokenAuditCallKind.AcademicScheduleReview,
                DiagnosticOutcome.Succeeded,
                DiagnosticFailure.None,
                "gpt-6.1-terra",
                "medium",
                12400)
            {
                ObservedAtUtc = new DateTimeOffset(2026, 11, 27, 2, 15, 0, TimeSpan.Zero),
                InputTokens = 14000,
                CachedInputTokens = 4000,
                UncachedInputTokens = 10000,
                OutputTokens = 320,
                TotalTokens = 14320,
                WireInputBytes = 42000,
                QuestionBytes = 9200,
                EvidenceBytes = 25000,
                ImagesCount = 1
            };
            Assert.True(ledger.TryRecord(liveEvent));
            await ledger.FlushAsync();
        }

        // Reopen same encrypted DB and verify persistence + aggregations.
        await using var reopened = LocalModelUsageLedger.OpenForTests(dbPath, _key, legacyDir);
        var all = reopened.ReadSnapshot(new ModelUsageQuery(BucketKind: ModelUsageBucketKind.Day));
        Assert.Equal(3, all.TotalCalls);
        Assert.Equal(2, all.SucceededCalls);
        Assert.Equal(1, all.FailedCalls);
        Assert.Equal(2, all.UsageReportedCalls);
        Assert.Equal(2, all.CachedReportedCalls);
        Assert.Equal(134000, all.InputTokens);
        Assert.Equal(34000, all.CachedInputTokens);
        Assert.Equal(100000, all.UncachedInputTokens);
        Assert.Equal(1820, all.OutputTokens);
        Assert.Equal(135820, all.TotalTokens);
        Assert.Equal(5, all.Composition.ImagesCount);
        Assert.Equal(3, all.Series.Count);
        Assert.Single(all.RecentIncidents);
        Assert.Equal(DiagnosticFailure.ModelRateLimited, all.RecentIncidents[0].Failure);

        // Provider filter works cleanly.
        var codexOnly = reopened.ReadSnapshot(new ModelUsageQuery(ProviderFilter: TokenAuditProvider.CodexCli));
        Assert.Equal(2, codexOnly.TotalCalls);
        Assert.Equal(0, codexOnly.FailedCalls);
    }

    [Fact]
    public async Task Ledger_rolls_up_filtered_legacy_usage_without_changing_chart_token_rules()
    {
        var start = new DateTimeOffset(2026, 11, 26, 18, 15, 0, TimeSpan.Zero);
        var offset = TimeSpan.FromMinutes(345);
        var provider = TokenAuditProvider.CodexCli;
        var extraction = TokenAuditCallKind.ChatFullReadExtraction;
        var official = TokenAuditCallKind.AcademicOfficial;
        var first = new LocalTokenAuditEvent(provider, extraction, DiagnosticOutcome.Succeeded,
            ModelId: "gpt-6-luna", ReasoningEffort: "low", ElapsedMilliseconds: 10)
        {
            ObservedAtUtc = start,
            InputTokens = 100,
            CachedInputTokens = 30,
            OutputTokens = 7,
            WireInputBytes = 100,
            SystemInstructionBytes = 2,
            QuestionBytes = 3,
            WorkspaceMemoryBytes = 4,
            WorkspaceFeedbackBytes = 5,
            DynamicMemoryBytes = 6,
            ComparisonBytes = 7,
            EvidenceBytes = 8,
            OpenFragmentsBytes = 9,
            ConversationTurnsBytes = 10,
            ImagesCount = 2,
            ImagesTokenUpperBound = 40
        };
        var failed = new LocalTokenAuditEvent(provider, official, DiagnosticOutcome.Failed,
            DiagnosticFailure.ModelRateLimited, "gpt-6-luna", "low", 20)
        {
            ObservedAtUtc = start.AddHours(3).AddTicks(-1),
            CachedInputTokens = 8,
            UncachedInputTokens = 12,
            OutputTokens = 5,
            TotalTokens = 20
        };
        var cancelled = new LocalTokenAuditEvent(provider, extraction, DiagnosticOutcome.Cancelled,
            DiagnosticFailure.Cancelled, "gpt-6-luna", "medium", 30)
        {
            ObservedAtUtc = start.AddHours(3),
            InputTokens = 25,
            UncachedInputTokens = 15
        };
        var before = first with { ObservedAtUtc = start.AddTicks(-1) };
        var end = first with { ObservedAtUtc = start.AddHours(4) };
        var otherModel = first with { ModelId = "other-model" };
        var otherProvider = before with { Provider = TokenAuditProvider.QwenApi };

        var legacyDirectory = WriteAuditEvents(first, failed, cancelled, before, end, otherModel, otherProvider);
        await using var ledger = LocalModelUsageLedger.OpenForTests(Path.Combine(_tempDir, "projection.db"), _key, legacyDirectory);
        Assert.Equal(7, ledger.ImportLegacyAuditLogs());
        var filter = new ModelUsageQuery(start, end.ObservedAtUtc, provider, " gpt-6-luna ", offset, ModelUsageBucketKind.Hour);
        var snapshot = ledger.ReadSnapshot(filter);

        Assert.Equal(3, snapshot.TotalCalls);
        Assert.Equal(1, snapshot.SucceededCalls);
        Assert.Equal(1, snapshot.FailedCalls);
        Assert.Equal(1, snapshot.CancelledCalls);
        Assert.Equal(2, snapshot.UsageReportedCalls);
        Assert.Equal(1, snapshot.CachedReportedCalls);
        Assert.Equal(100, snapshot.CachedReportedInputTokens);
        Assert.Equal(125, snapshot.InputTokens);
        Assert.Equal(38, snapshot.CachedInputTokens);
        Assert.Equal(97, snapshot.UncachedInputTokens);
        Assert.Equal(12, snapshot.OutputTokens);
        Assert.Equal(152, snapshot.TotalTokens);
        Assert.Equal(60, snapshot.TotalElapsedMs);
        Assert.Equal(first.ObservedAtUtc, snapshot.EarliestObservedUtc);
        Assert.Equal(cancelled.ObservedAtUtc, snapshot.LatestObservedUtc);
        Assert.Equal(cancelled.ObservedAtUtc, snapshot.LastIncidentUtc);
        Assert.Equal(new ModelUsageComposition(100, 5, 15, 7, 27, 2, 40), snapshot.Composition);
        Assert.Equal<TokenAuditProvider>([provider, TokenAuditProvider.QwenApi], snapshot.AvailableProviders);
        Assert.Equal<ModelUsageCallKindRow>(
            [new(extraction, 2, 125, 30, 85, 7, 132, 40), new(official, 1, 0, 8, 12, 5, 20, 20)],
            snapshot.CallKinds);
        Assert.Equal<ModelUsageModelRow>(
            [
                new(provider, "gpt-6-luna", "low", 2, 1, 100, 38, 82, 12, 127, 1, 100, 30),
                new(provider, "gpt-6-luna", "medium", 1, 0, 25, 0, 15, 0, 25, 0, 0, 30)
            ],
            snapshot.Models);
        Assert.Equal<ModelUsageTimeBucket>(
            [
                new("2026-11-27 00", "00:00", 1, 0, 0, 100, 30, 70, 7, 1, 100),
                new("2026-11-27 01", "01:00", 0, 0, 0, 0, 0, 0, 0, 0, 0),
                new("2026-11-27 02", "02:00", 1, 1, 0, 0, 0, 0, 5, 0, 0),
                new("2026-11-27 03", "03:00", 1, 0, 1, 25, 0, 15, 0, 0, 0)
            ],
            snapshot.Series);

        var daily = ledger.ReadSnapshot(filter with
        {
            StartUtcInclusive = start.AddTicks(-1),
            EndUtcExclusive = start.AddDays(3),
            BucketKind = ModelUsageBucketKind.Day
        });
        Assert.Equal<string>(["2026-11-26", "2026-11-27", "2026-11-28", "2026-11-29"], daily.Series.Select(b => b.Key));
        Assert.Equal<long>([1, 4, 0, 0], daily.Series.Select(b => b.Calls));

        var absent = ledger.ReadSnapshot(filter with { ModelIdFilter = "absent" });
        Assert.Equal(0, absent.TotalCalls);
        Assert.Null(absent.EarliestObservedUtc);
        Assert.Null(absent.LastIncidentUtc);
        Assert.Empty(absent.Models);
        Assert.Empty(absent.CallKinds);
        Assert.Empty(absent.RecentIncidents);
        Assert.Equal(4, absent.Series.Count);
        Assert.All(absent.Series, bucket => Assert.Equal(0, bucket.Calls));
        Assert.Equal<TokenAuditProvider>(snapshot.AvailableProviders, absent.AvailableProviders);
    }

    [Fact]
    public async Task Ledger_keeps_twenty_most_recent_non_succeeded_calls_in_the_filtered_incident_list()
    {
        var start = new DateTimeOffset(2026, 11, 26, 0, 0, 0, TimeSpan.Zero);
        var seed = new LocalTokenAuditEvent(TokenAuditProvider.CodexCli, TokenAuditCallKind.ChatDirect,
            DiagnosticOutcome.Failed, DiagnosticFailure.ModelTimeout, "gpt-6-luna");
        var events = Enumerable.Range(0, 23)
            .Select(i => seed with { ObservedAtUtc = start.AddMinutes(i) })
            .Append(seed with { ObservedAtUtc = start.AddMinutes(23), Outcome = DiagnosticOutcome.Changed })
            .Append(seed with { ObservedAtUtc = start.AddMinutes(24), Outcome = DiagnosticOutcome.Succeeded })
            .Append(seed with { ObservedAtUtc = start.AddMinutes(25), Provider = TokenAuditProvider.QwenApi })
            .Reverse()
            .ToArray();
        var legacyDirectory = WriteAuditEvents(events);
        await using var ledger = LocalModelUsageLedger.OpenForTests(Path.Combine(_tempDir, "incidents.db"), _key, legacyDirectory);
        Assert.Equal(events.Length, ledger.ImportLegacyAuditLogs());
        var snapshot = ledger.ReadSnapshot(new ModelUsageQuery(ProviderFilter: TokenAuditProvider.CodexCli));
        Assert.Equal(25, snapshot.TotalCalls);
        Assert.Equal(23, snapshot.FailedCalls);
        Assert.Equal(start.AddMinutes(24), snapshot.LatestObservedUtc);
        Assert.Equal(start.AddMinutes(23), snapshot.LastIncidentUtc);
        Assert.Equal(20, snapshot.RecentIncidents.Count);
        Assert.Equal(DiagnosticOutcome.Changed, snapshot.RecentIncidents[0].Outcome);
        Assert.Equal(
            Enumerable.Range(4, 20).Reverse().Select(i => start.AddMinutes(i)),
            snapshot.RecentIncidents.Select(i => i.ObservedAtUtc));
    }

    [Fact]
    public async Task TokenAuditEvents_records_to_ledger_even_when_diagnostics_log_is_absent()
    {
        var dbPath = Path.Combine(_tempDir, "bridge.db");
        await using var ledger = LocalModelUsageLedger.OpenForTests(dbPath, _key);
        var previousCurrent = TokenAuditEvents.Current;
        var previousLedger = TokenAuditEvents.Ledger;
        try
        {
            TokenAuditEvents.Current = null;
            TokenAuditEvents.Ledger = ledger;

            var request = new AiRequest("gpt-6.1-terra", "测试提问", []);
            var measurement = TokenAuditEvents.Measure(request, wireInputBytes: 1200);
            TokenAuditEvents.Record(
                TokenAuditProvider.CodexCli,
                measurement,
                "gpt-6.1-terra",
                "medium",
                DiagnosticOutcome.Succeeded,
                DiagnosticFailure.None,
                elapsedMilliseconds: 5000,
                usage: new AiTokenUsage(1000, 250, 1250) { CachedInputTokens = 400 });

            await ledger.FlushAsync();
            var snap = ledger.ReadSnapshot();
            Assert.Equal(1, snap.TotalCalls);
            Assert.Equal(600, snap.UncachedInputTokens);
            Assert.Equal(400, snap.CachedInputTokens);
            Assert.Equal(250, snap.OutputTokens);
        }
        finally
        {
            TokenAuditEvents.Current = previousCurrent;
            TokenAuditEvents.Ledger = previousLedger;
        }
    }

    [Fact]
    public async Task ViewModel_loads_dashboard_metrics_honestly_handles_missing_cache_and_clears_with_confirmation()
    {
        var dbPath = Path.Combine(_tempDir, "vm.db");
        await using var ledger = LocalModelUsageLedger.OpenForTests(dbPath, _key);
        var nowUtc = new DateTimeOffset(2026, 11, 27, 6, 0, 0, TimeSpan.Zero); // 14:00 Beijing

        // Event with cache NOT reported (must show 未上报 rather than 0%)
        ledger.TryRecord(new LocalTokenAuditEvent(
            TokenAuditProvider.QwenApi,
            TokenAuditCallKind.AcademicOfficial,
            DiagnosticOutcome.Succeeded,
            DiagnosticFailure.None,
            "qwen-plus",
            "",
            8000)
        {
            ObservedAtUtc = nowUtc.AddHours(-2),
            InputTokens = 10000,
            CachedInputTokens = null,
            UncachedInputTokens = null,
            OutputTokens = 500,
            TotalTokens = 10500,
            WireInputBytes = 30000,
            QuestionBytes = 9000,
            EvidenceBytes = 21000
        });
        // Add a second & third event with non-integer ratios and cache hits so decimal formatting (:0.0 vs broken :0.1) is strictly verified.
        ledger.TryRecord(new LocalTokenAuditEvent(
            TokenAuditProvider.CodexCli,
            TokenAuditCallKind.AcademicScheduleReview,
            DiagnosticOutcome.Succeeded,
            DiagnosticFailure.None,
            "gpt-6.1-terra",
            "medium",
            5600)
        {
            ObservedAtUtc = nowUtc.AddHours(-1),
            InputTokens = 9000,
            CachedInputTokens = 2000,
            UncachedInputTokens = 7000,
            OutputTokens = 300,
            TotalTokens = 9300,
            WireInputBytes = 10000,
            QuestionBytes = 3000,
            EvidenceBytes = 7000
        });
        ledger.TryRecord(new LocalTokenAuditEvent(
            TokenAuditProvider.CodexCli,
            TokenAuditCallKind.AcademicOfficial,
            DiagnosticOutcome.Failed,
            DiagnosticFailure.ModelRateLimited,
            "gpt-6.1-terra",
            "medium",
            1700)
        {
            ObservedAtUtc = nowUtc.AddMinutes(-30),
            InputTokens = 1000,
            CachedInputTokens = 0,
            UncachedInputTokens = 1000,
            OutputTokens = 0,
            TotalTokens = 1000,
            WireInputBytes = 2000,
            QuestionBytes = 1000,
            EvidenceBytes = 1000
        });
        await ledger.FlushAsync();

        using var vm = CreateViewModel();
        vm.ConfigureModelUsageLedger(ledger);
        await vm.RefreshModelUsageAsync(nowUtc);

        Assert.True(vm.HasModelUsageData);
        // 10500 + 7300 + 1000 = 18.8K
        Assert.Equal("18.8K", vm.ModelUsageEffectiveTokensText);
        // Cache reported: 2000 / (9000 + 1000) = 20.0%
        Assert.Equal("20.0%", vm.ModelUsageCacheRateText);
        Assert.Equal("3", vm.ModelUsageCallsHeadlineText);
        // 2 / 3 = 66.7% (would be 661% with the old :0.1 format bug!)
        Assert.Equal("(66.7%)", vm.ModelUsageSuccessRateText);
        // (8000 + 5600 + 1700) / 3000 = 5.1s (would be 51s with the old :0.1 format bug!)
        Assert.Equal("5.1s", vm.ModelUsageAvgLatencyText);
        Assert.Equal(2, vm.ModelUsageCategories.Count);
        // 11500 / 19800 = 58.1%, 9300 / 19800 = 47.0% -> exact sum check: 11500/20800=55.3%, 9300/20800=44.7%
        Assert.Equal("55.3%", vm.ModelUsageCategories[0].ShareText);
        Assert.Equal("44.7%", vm.ModelUsageCategories[1].ShareText);
        Assert.Equal(4, vm.ModelUsageCompositionRows.Count);
        // 29000 / 42000 = 69.0%, 13000 / 42000 = 31.0%
        Assert.Equal("69.0%", vm.ModelUsageCompositionRows[0].ShareText);
        Assert.Equal("31.0%", vm.ModelUsageCompositionRows[1].ShareText);
        Assert.Equal(2, vm.ModelUsageModels.Count);
        Assert.Equal("未上报", vm.ModelUsageModels[0].CachedText);
        Assert.Equal("8.0s", vm.ModelUsageModels[0].AverageLatencyText);
        Assert.Equal("2,000 (20.0%)", vm.ModelUsageModels[1].CachedText);
        // (5600 + 1700) / 2000 = 3.65s -> "3.7s" under ToString("0.0") away-from-zero rounding
        Assert.Equal("3.7s", vm.ModelUsageModels[1].AverageLatencyText);
        var incident = Assert.Single(vm.ModelUsageIncidents);
        Assert.Equal("1.7s", incident.LatencyText);

        // Two-step clear flow
        Assert.False(vm.IsConfirmingClearModelUsage);
        vm.RequestClearModelUsageCommand.Execute(null);
        Assert.True(vm.IsConfirmingClearModelUsage);
        vm.CancelClearModelUsageCommand.Execute(null);
        Assert.False(vm.IsConfirmingClearModelUsage);
        Assert.True(vm.HasModelUsageData);

        vm.RequestClearModelUsageCommand.Execute(null);
        vm.ConfirmClearModelUsageCommand.Execute(null);
        // Wait for async clear + refresh
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (vm.IsModelUsageBusy && DateTime.UtcNow < deadline) await Task.Delay(25);
        await vm.ModelUsageRefreshTask;

        Assert.False(vm.HasModelUsageData);
        Assert.Equal("0", vm.ModelUsageCallsHeadlineText);
    }

    [Theory]
    [InlineData(null, false, "用量未知", "所有调用均未报告用量")]
    [InlineData(0, false, "0", "总计 0 token（含缓存）")]
    [InlineData(0, true, "0", "部分用量未知 · 1/2 次已报告 · 0 token（含缓存）")]
    [InlineData(18, true, "18", "部分用量未知 · 1/2 次已报告 · 18 token（含缓存）")]
    public async Task DashboardDistinguishesUnknownAndPartialUsageFromReportedZero(
        int? reportedTokens, bool includeAnotherUnknown, string effectiveTokens, string caption)
    {
        var dbPath = Path.Combine(_tempDir, "usage-coverage.db");
        await using var ledger = LocalModelUsageLedger.OpenForTests(dbPath, _key);
        var nowUtc = new DateTimeOffset(2026, 12, 3, 6, 0, 0, TimeSpan.Zero);
        LocalTokenAuditEvent Reply(int? tokens, int minutesAgo) => new(
            TokenAuditProvider.CodexCli, TokenAuditCallKind.ChatFullReadExtraction,
            DiagnosticOutcome.Succeeded, DiagnosticFailure.None, "gpt-6.1-terra", "medium", 500)
        {
            ObservedAtUtc = nowUtc.AddMinutes(-minutesAgo),
            OperationId = Guid.NewGuid(),
            InputTokens = tokens, OutputTokens = tokens.HasValue ? 0 : null, TotalTokens = tokens
        };
        Assert.True(ledger.TryRecord(Reply(reportedTokens, 2)));
        if (includeAnotherUnknown) Assert.True(ledger.TryRecord(Reply(null, 1)));
        await ledger.FlushAsync();

        using var vm = CreateViewModel();
        vm.ConfigureModelUsageLedger(ledger);
        await vm.RefreshModelUsageAsync(nowUtc);

        Assert.True(vm.HasModelUsageData);
        Assert.Equal(effectiveTokens, vm.ModelUsageEffectiveTokensText);
        Assert.Equal(caption, vm.ModelUsageTotalTokensCaption);
    }

    [Fact]
    public async Task TokenAuditEventsShouldMeasureRemainsActiveForAllRequestsWhenDiagnosticsDisabled()
    {
        var dbPath = Path.Combine(_tempDir, "should-measure.db");
        await using var ledger = LocalModelUsageLedger.OpenForTests(dbPath, _key);
        var previousCurrent = TokenAuditEvents.Current;
        var previousLedger = TokenAuditEvents.Ledger;
        try
        {
            TokenAuditEvents.Current = null;
            TokenAuditEvents.Ledger = ledger;
            var chatRequest = new AiRequest("gpt-6.1-terra", "这周有什么作业？", []);
            Assert.True(TokenAuditEvents.ShouldMeasure(chatRequest));

            TokenAuditEvents.Ledger = null;
            Assert.False(TokenAuditEvents.ShouldMeasure(chatRequest));
        }
        finally
        {
            TokenAuditEvents.Current = previousCurrent;
            TokenAuditEvents.Ledger = previousLedger;
        }
    }

    [Fact]
    public void Charts_render_in_STA_with_data_and_when_empty()
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                var trend = new ModelUsageTrendChart
                {
                    Width = 640,
                    Height = 195,
                    Buckets =
                    [
                        new("2026-11-26", "11-26", 12, 1, 0, 50000, 15000, 35000, 1200, 51200, 30.0, "tip1"),
                        new("2026-11-27", "11-27", 8, 0, 0, 20000, 5000, 15000, 600, 20600, 25.0, "tip2")
                    ]
                };
                RenderVisual(trend, 640, 195);
                trend.IsCallsMode = true;
                RenderVisual(trend, 640, 195);
                trend.Buckets = [];
                RenderVisual(trend, 640, 195);

                var donut = new ModelUsageDonutChart
                {
                    Width = 144,
                    Height = 144,
                    Slices =
                    [
                        new("全量阅读与深度问答", "提取 10", "#3F6EA8", 10, 80000, 80.0, "80.0K", "80.0%", "10 次", "tip"),
                        new("学业首次提取", "官方群 4", "#6A005E", 4, 20000, 20.0, "20.0K", "20.0%", "4 次", "tip")
                    ]
                };
                RenderVisual(donut, 144, 144);
                donut.Slices = [];
                RenderVisual(donut, 144, 144);

                // Verify INotifyCollectionChanged updates (Clear + Add) trigger re-render and paint colored pixels!
                var liveBuckets = new System.Collections.ObjectModel.ObservableCollection<ModelUsageChartBucket>();
                trend.Buckets = liveBuckets;
                var emptyTrendPixels = RenderVisual(trend, 640, 195);
                liveBuckets.Add(new("2026-11-27", "11-27", 8, 0, 0, 20000, 5000, 15000, 600, 20600, 25.0, "tip2"));
                var populatedTrendPixels = RenderVisual(trend, 640, 195);
                Assert.False(emptyTrendPixels.AsSpan().SequenceEqual(populatedTrendPixels));
                Assert.True(HasPixelColor(populatedTrendPixels, 0x6A, 0x00, 0x5E), "Trend bar color #6A005E must be rendered after CollectionChanged.");

                var liveSlices = new System.Collections.ObjectModel.ObservableCollection<ModelUsageCategoryRow>();
                donut.Slices = liveSlices;
                var emptyDonutPixels = RenderVisual(donut, 144, 144);
                liveSlices.Add(new("学业首次提取", "官方群 4", "#6A005E", 4, 20000, 100.0, "20.0K", "100.0%", "4 次", "tip"));
                var populatedDonutPixels = RenderVisual(donut, 144, 144);
                Assert.False(emptyDonutPixels.AsSpan().SequenceEqual(populatedDonutPixels));
                Assert.True(HasPixelColor(populatedDonutPixels, 0x6A, 0x00, 0x5E), "Donut arc color #6A005E must be rendered after CollectionChanged.");
            }
            catch (Exception ex) { failure = ex; }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(15)));
        Assert.Null(failure);
    }

    private string WriteAuditEvents(params LocalTokenAuditEvent[] events)
    {
        var legacyDirectory = Path.Combine(_tempDir, "legacy-projection");
        Directory.CreateDirectory(legacyDirectory);
        var lines = events.Select(item =>
        {
            var json = System.Text.Json.JsonSerializer.SerializeToNode(item)!.AsObject();
            json["schema"] = "qq-ai-token-audit/v1";
            json["utc"] = item.ObservedAtUtc;
            return json.ToJsonString();
        });
        File.WriteAllLines(Path.Combine(legacyDirectory, "token-audit-00.ndjson"), lines);
        return legacyDirectory;
    }

    private static byte[] RenderVisual(UIElement element, double width, double height)
    {
        element.Measure(new Size(width, height));
        element.Arrange(new Rect(0, 0, width, height));
        element.UpdateLayout();
        var rtb = new System.Windows.Media.Imaging.RenderTargetBitmap((int)width, (int)height, 96, 96, PixelFormats.Pbgra32);
        rtb.Render(element);
        var pixels = new byte[(int)width * (int)height * 4];
        rtb.CopyPixels(pixels, (int)width * 4, 0);
        return pixels;
    }

    private static bool HasPixelColor(byte[] bgraPixels, byte r, byte g, byte b)
    {
        for (var i = 0; i + 3 < bgraPixels.Length; i += 4)
        {
            if (bgraPixels[i + 3] > 200 &&
                Math.Abs(bgraPixels[i + 2] - r) <= 4 &&
                Math.Abs(bgraPixels[i + 1] - g) <= 4 &&
                Math.Abs(bgraPixels[i] - b) <= 4)
                return true;
        }
        return false;
    }

    private static MainWindowViewModel CreateViewModel()
    {
        var start = DateTimeOffset.Parse("2026-11-20T00:00:00Z");
        return new(new LocalMessageQueryService(new EmptyStore()), [new("group-a", "甲群")],
            new TimeRangeViewModel(start, start.AddDays(7), TimeZoneInfo.Utc));
    }

    private sealed class EmptyStore : IMessageQueryStore
    {
        public IReadOnlyList<CanonicalMessage> SnapshotMessages() => [];
    }
}
