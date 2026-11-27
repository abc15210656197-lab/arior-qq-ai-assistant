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
        await ledger.FlushAsync();

        using var vm = CreateViewModel();
        vm.ConfigureModelUsageLedger(ledger);
        await vm.RefreshModelUsageAsync(nowUtc);

        Assert.True(vm.HasModelUsageData);
        Assert.Equal("10.5K", vm.ModelUsageEffectiveTokensText);
        Assert.Equal("未上报", vm.ModelUsageCacheRateText);
        Assert.Equal("1", vm.ModelUsageCallsHeadlineText);
        Assert.Single(vm.ModelUsageCategories);
        Assert.Equal("学业首次提取", vm.ModelUsageCategories[0].Name);
        Assert.Equal(4, vm.ModelUsageCompositionRows.Count);
        Assert.Single(vm.ModelUsageModels);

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
            }
            catch (Exception ex) { failure = ex; }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(15)));
        Assert.Null(failure);
    }

    private static void RenderVisual(UIElement element, double width, double height)
    {
        element.Measure(new Size(width, height));
        element.Arrange(new Rect(0, 0, width, height));
        element.UpdateLayout();
        var visual = new DrawingVisual();
        using var dc = visual.RenderOpen();
        // Force Measure/Arrange + OnRender via RenderTargetBitmap
        var rtb = new System.Windows.Media.Imaging.RenderTargetBitmap((int)width, (int)height, 96, 96, PixelFormats.Pbgra32);
        rtb.Render(element);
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
