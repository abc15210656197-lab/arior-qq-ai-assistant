using System.Collections.ObjectModel;
using System.Globalization;
using QqAiAssistant.Platform.Windows.Storage;

namespace QqAiAssistant.App.ViewModels;

public enum ModelUsageRangePreset
{
    Last5Hours,
    Today,
    Last7Days,
    Last30Days,
    AllTime
}

public sealed record ModelUsageProviderFilterOption(TokenAuditProvider? Provider, string Label);

public sealed record ModelUsageChartBucket(
    string Key,
    string Label,
    long Calls,
    long FailedCalls,
    long CancelledCalls,
    long InputTokens,
    long CachedInputTokens,
    long UncachedInputTokens,
    long OutputTokens,
    long TotalTokens,
    double? CacheHitRatePercent,
    string TooltipText);

public sealed record ModelUsageCategoryRow(
    string Name,
    string Detail,
    string AccentColor,
    long Calls,
    long Tokens,
    double SharePercent,
    string TokensText,
    string ShareText,
    string CallsText,
    string TooltipText);

public sealed record ModelUsageCompositionRow(
    string Name,
    string AccentColor,
    long Bytes,
    double SharePercent,
    string ShareText,
    string SizeText);

public sealed record ModelUsageModelSummaryRow(
    string ProviderLabel,
    string ModelId,
    string EffortLabel,
    string CallsText,
    string UncachedText,
    string CachedText,
    string OutputText,
    string AverageLatencyText);

public sealed record ModelUsageIncidentSummaryRow(
    string TimeText,
    string ProviderAndModel,
    string CallKindLabel,
    string StatusLabel,
    bool IsFailure,
    string LatencyText);

public sealed partial class MainWindowViewModel
{
    private static readonly TimeSpan BeijingOffset = TimeSpan.FromHours(8);

    private LocalModelUsageLedger? _modelUsageLedger;
    private ModelUsageSnapshot? _modelUsageSnapshot;
    private ModelUsageRangePreset _modelUsageRange = ModelUsageRangePreset.Last7Days;
    private ModelUsageProviderFilterOption _selectedModelUsageProvider = new(null, "全部通道");
    private bool _isModelUsageCallsMode;
    private bool _isModelUsageBusy;
    private bool _showModelUsageIncidents;
    private bool _isConfirmingClearModelUsage;
    private string _modelUsageStatus = "";
    private int _modelUsageRefreshVersion;
    private Task _modelUsageRefreshTask = Task.CompletedTask;
    private RelayCommand? _refreshModelUsageCommand;
    private RelayCommand? _requestClearModelUsageCommand;
    private RelayCommand? _confirmClearModelUsageCommand;
    private RelayCommand? _cancelClearModelUsageCommand;
    private RelayCommand? _toggleModelUsageIncidentsCommand;
    private RelayCommand? _openModelUsageCommand;

    public ObservableCollection<ModelUsageProviderFilterOption> ModelUsageProviderFilters { get; } =
    [
        new(null, "全部通道"),
        new(TokenAuditProvider.CodexCli, "Codex"),
        new(TokenAuditProvider.QwenApi, "API Key"),
        new(TokenAuditProvider.Harness, "引擎 Harness"),
        new(TokenAuditProvider.LocalProxy, "本地代理")
    ];

    public ObservableCollection<ModelUsageChartBucket> ModelUsageSeries { get; } = [];
    public ObservableCollection<ModelUsageCategoryRow> ModelUsageCategories { get; } = [];
    public ObservableCollection<ModelUsageCompositionRow> ModelUsageCompositionRows { get; } = [];
    public ObservableCollection<ModelUsageModelSummaryRow> ModelUsageModels { get; } = [];
    public ObservableCollection<ModelUsageIncidentSummaryRow> ModelUsageIncidents { get; } = [];

    public Task ModelUsageRefreshTask => _modelUsageRefreshTask;
    public bool HasModelUsageLedger => _modelUsageLedger is not null;
    public bool HasModelUsageData => _modelUsageSnapshot is { TotalCalls: > 0 };
    public bool IsModelUsageBusy { get => _isModelUsageBusy; private set => SetProperty(ref _isModelUsageBusy, value); }
    public string ModelUsageStatus { get => _modelUsageStatus; private set => SetProperty(ref _modelUsageStatus, value); }

    public bool IsModelUsageRange5Hours
    {
        get => _modelUsageRange == ModelUsageRangePreset.Last5Hours;
        set { if (value) SetModelUsageRange(ModelUsageRangePreset.Last5Hours); }
    }
    public bool IsModelUsageRangeToday
    {
        get => _modelUsageRange == ModelUsageRangePreset.Today;
        set { if (value) SetModelUsageRange(ModelUsageRangePreset.Today); }
    }
    public bool IsModelUsageRange7Days
    {
        get => _modelUsageRange == ModelUsageRangePreset.Last7Days;
        set { if (value) SetModelUsageRange(ModelUsageRangePreset.Last7Days); }
    }
    public bool IsModelUsageRange30Days
    {
        get => _modelUsageRange == ModelUsageRangePreset.Last30Days;
        set { if (value) SetModelUsageRange(ModelUsageRangePreset.Last30Days); }
    }
    public bool IsModelUsageRangeAll
    {
        get => _modelUsageRange == ModelUsageRangePreset.AllTime;
        set { if (value) SetModelUsageRange(ModelUsageRangePreset.AllTime); }
    }

    public ModelUsageProviderFilterOption SelectedModelUsageProvider
    {
        get => _selectedModelUsageProvider;
        set
        {
            if (value is null || Equals(_selectedModelUsageProvider, value)) return;
            _selectedModelUsageProvider = value;
            OnPropertyChanged();
            QueueModelUsageRefresh();
        }
    }

    public bool IsModelUsageCallsMode
    {
        get => _isModelUsageCallsMode;
        set
        {
            if (!SetProperty(ref _isModelUsageCallsMode, value)) return;
            OnPropertyChanged(nameof(IsModelUsageTokensMode));
        }
    }

    public bool IsModelUsageTokensMode
    {
        get => !_isModelUsageCallsMode;
        set { if (value) IsModelUsageCallsMode = false; }
    }

    public bool ShowModelUsageIncidents
    {
        get => _showModelUsageIncidents;
        set
        {
            if (!SetProperty(ref _showModelUsageIncidents, value)) return;
            OnPropertyChanged(nameof(ModelUsageIncidentsToggleLabel));
        }
    }

    public bool HasModelUsageIncidents => ModelUsageIncidents.Count > 0;

    public string ModelUsageIncidentsToggleLabel =>
        ModelUsageIncidents.Count == 0
            ? "近期无异常或取消记录"
            : ShowModelUsageIncidents
                ? "收起异常/取消记录 ▲"
                : $"查看最近异常/取消（{ModelUsageIncidents.Count}）▾";

    public bool IsConfirmingClearModelUsage
    {
        get => _isConfirmingClearModelUsage;
        private set
        {
            if (!SetProperty(ref _isConfirmingClearModelUsage, value)) return;
            _requestClearModelUsageCommand?.NotifyCanExecuteChanged();
            _confirmClearModelUsageCommand?.NotifyCanExecuteChanged();
        }
    }

    // KPI readouts
    public string ModelUsageEffectiveTokensText => _modelUsageSnapshot is { TotalCalls: > 0 } s
        ? s.UsageReportedCalls > 0 ? FormatCompactTokens(s.UncachedInputTokens + s.OutputTokens) : "用量未知"
        : "0";
    public string ModelUsageTotalTokensCaption => _modelUsageSnapshot switch
    {
        not { TotalCalls: > 0 } => "暂无 token 记录",
        { UsageReportedCalls: 0 } => "所有调用均未报告用量",
        { } s when s.UsageReportedCalls < s.TotalCalls =>
            $"部分用量未知 · {s.UsageReportedCalls:N0}/{s.TotalCalls:N0} 次已报告 · {FormatCompactTokens(s.TotalTokens)} token（含缓存）",
        { } s => $"总计 {FormatCompactTokens(s.TotalTokens)} token（含缓存）"
    };

    public string ModelUsageCacheRateText => _modelUsageSnapshot is { TotalCalls: > 0 } s
        ? s.CachedReportedCalls > 0 && s.CachedReportedInputTokens > 0
            ? (s.CachedInputTokens * 100.0 / s.CachedReportedInputTokens).ToString("0.0", CultureInfo.InvariantCulture) + "%"
            : "未上报"
        : "—";
    public string ModelUsageCacheSavedCaption => _modelUsageSnapshot is { TotalCalls: > 0 } s
        ? s.CachedReportedCalls == 0
            ? "当前通道未返回缓存命中字段"
            : s.CachedReportedCalls < s.UsageReportedCalls
                ? $"已省 {FormatCompactTokens(s.CachedInputTokens)}（{s.CachedReportedCalls}/{s.UsageReportedCalls} 次上报）"
                : $"已省 {FormatCompactTokens(s.CachedInputTokens)} 重复输入"
        : "等待调用统计";

    public string ModelUsageCallsHeadlineText => _modelUsageSnapshot is { TotalCalls: > 0 } s
        ? $"{s.TotalCalls:N0}" : "0";
    public string ModelUsageSuccessRateText => _modelUsageSnapshot is { TotalCalls: > 0 } s
        ? "(" + (s.SucceededCalls * 100.0 / s.TotalCalls).ToString("0.0", CultureInfo.InvariantCulture) + "%)" : "";
    public string ModelUsageCallsOutcomeCaption => _modelUsageSnapshot is { TotalCalls: > 0 } s
        ? $"成功 {s.SucceededCalls:N0} · 失败 {s.FailedCalls:N0} · 取消 {s.CancelledCalls:N0}"
        : "尚未记录模型调用";
    public bool HasModelUsageFailures => _modelUsageSnapshot is { FailedCalls: > 0 };

    public string ModelUsageAvgLatencyText => _modelUsageSnapshot is { TotalCalls: > 0 } s
        ? (s.TotalElapsedMs / 1000.0 / s.TotalCalls).ToString("0.0", CultureInfo.InvariantCulture) + "s" : "—";
    public string ModelUsageLatencyAndIncidentCaption => _modelUsageSnapshot is { TotalCalls: > 0 } s
        ? $"累计 {FormatElapsedSeconds(s.TotalElapsedMs / 1000.0)}" +
          (s.LastIncidentUtc is { } last ? $" · 最近异常 {last.ToOffset(BeijingOffset):MM-dd HH:mm}" : " · 期间无异常")
        : "累计耗时 0秒";

    public string ModelUsageCoverageCaption
    {
        get
        {
            if (_modelUsageLedger is null) return "持久用量账本仅在正式本地模式下启用。";
            if (_modelUsageSnapshot is not { TotalCalls: > 0 } s)
                return $"{RangePresetLabel(_modelUsageRange)}暂无模型调用记录（独立 SQLite 持久账本，不随诊断日志滚动清除）。";
            var span = s.EarliestObservedUtc is { } first && s.LatestObservedUtc is { } last
                ? $"{first.ToOffset(BeijingOffset):MM-dd HH:mm} 至 {last.ToOffset(BeijingOffset):MM-dd HH:mm}"
                : RangePresetLabel(_modelUsageRange);
            return $"持久账本 · {span} · 共 {s.TotalCalls:N0} 次调用（独立留存，不受 7 天诊断日志滚动限制）";
        }
    }

    public string ModelUsageImagesCaption => _modelUsageSnapshot is { } s
        ? $"附带图片 {s.Composition.ImagesCount:N0} 张" +
          (s.Composition.ImagesTokenUpperBound > 0 ? $"（上界估算 {FormatCompactTokens(s.Composition.ImagesTokenUpperBound)}）" : "")
        : "附带图片 0 张";

    public RelayCommand RefreshModelUsageCommand => _refreshModelUsageCommand ??= new(
        () => QueueModelUsageRefresh(),
        () => _modelUsageLedger is not null && !IsModelUsageBusy);

    public RelayCommand ToggleModelUsageIncidentsCommand => _toggleModelUsageIncidentsCommand ??= new(
        () => { if (ModelUsageIncidents.Count > 0) ShowModelUsageIncidents = !ShowModelUsageIncidents; });

    public RelayCommand RequestClearModelUsageCommand => _requestClearModelUsageCommand ??= new(
        () => IsConfirmingClearModelUsage = true,
        () => _modelUsageLedger is not null && !IsModelUsageBusy && !IsConfirmingClearModelUsage && HasModelUsageData);

    public RelayCommand CancelClearModelUsageCommand => _cancelClearModelUsageCommand ??= new(
        () => IsConfirmingClearModelUsage = false);

    public RelayCommand ConfirmClearModelUsageCommand => _confirmClearModelUsageCommand ??= new(
        () => _ = ClearModelUsageAsync(),
        () => _modelUsageLedger is not null && !IsModelUsageBusy && IsConfirmingClearModelUsage);

    public RelayCommand OpenModelUsageCommand => _openModelUsageCommand ??= new(() =>
    {
        SettingsPageIndex = SettingsModelUsagePage;
        IsSettingsVisible = true;
    });

    private bool _modelUsageVisibilityHooked;

    public void ConfigureModelUsageLedger(LocalModelUsageLedger? ledger)
    {
        _modelUsageLedger = ledger;
        if (!_modelUsageVisibilityHooked)
        {
            _modelUsageVisibilityHooked = true;
            PropertyChanged += (_, change) =>
            {
                if (change.PropertyName is nameof(IsSettingsVisible) or nameof(SettingsPageIndex))
                    NotifyModelUsagePageVisibilityChanged();
            };
        }
        OnPropertyChanged(nameof(HasModelUsageLedger));
        OnPropertyChanged(nameof(ModelUsageCoverageCaption));
        _refreshModelUsageCommand?.NotifyCanExecuteChanged();
        _requestClearModelUsageCommand?.NotifyCanExecuteChanged();
        if (ledger is not null && IsSettingsVisible && SettingsPageIndex == SettingsModelUsagePage)
            QueueModelUsageRefresh();
    }

    internal void NotifyModelUsagePageVisibilityChanged()
    {
        if (IsSettingsVisible && SettingsPageIndex == SettingsModelUsagePage && _modelUsageLedger is not null)
            QueueModelUsageRefresh();
    }

    private void SetModelUsageRange(ModelUsageRangePreset range)
    {
        if (_modelUsageRange == range) return;
        _modelUsageRange = range;
        OnPropertyChanged(nameof(IsModelUsageRange5Hours));
        OnPropertyChanged(nameof(IsModelUsageRangeToday));
        OnPropertyChanged(nameof(IsModelUsageRange7Days));
        OnPropertyChanged(nameof(IsModelUsageRange30Days));
        OnPropertyChanged(nameof(IsModelUsageRangeAll));
        QueueModelUsageRefresh();
    }

    public Task RefreshModelUsageAsync(DateTimeOffset? nowUtcOverride = null)
    {
        var task = RefreshModelUsageCoreAsync(nowUtcOverride);
        _modelUsageRefreshTask = task;
        return task;
    }

    private void QueueModelUsageRefresh()
    {
        if (_disposed || _modelUsageLedger is null) return;
        _modelUsageRefreshTask = RefreshModelUsageCoreAsync(nowUtcOverride: null);
    }

    private async Task RefreshModelUsageCoreAsync(DateTimeOffset? nowUtcOverride)
    {
        if (_disposed || _modelUsageLedger is not { } ledger) return;
        var version = ++_modelUsageRefreshVersion;
        IsModelUsageBusy = true;
        IsConfirmingClearModelUsage = false;
        ModelUsageStatus = "正在读取本机用量账本…";
        NotifyModelUsageCommands();

        var query = BuildModelUsageQuery(_modelUsageRange, _selectedModelUsageProvider.Provider, nowUtcOverride ?? DateTimeOffset.UtcNow);
        try
        {
            var snapshot = await Task.Run(() => ledger.ReadSnapshot(query));
            if (_disposed || version != _modelUsageRefreshVersion) return;
            ApplyModelUsageSnapshot(snapshot);
            ModelUsageStatus = "";
        }
        catch (Exception)
        {
            if (_disposed || version != _modelUsageRefreshVersion) return;
            ModelUsageStatus = "读取模型用量账本失败，请稍后重试。";
        }
        finally
        {
            if (!_disposed && version == _modelUsageRefreshVersion)
            {
                IsModelUsageBusy = false;
                NotifyModelUsageCommands();
            }
        }
    }

    private async Task ClearModelUsageAsync()
    {
        if (_disposed || _modelUsageLedger is not { } ledger) return;
        IsConfirmingClearModelUsage = false;
        IsModelUsageBusy = true;
        ModelUsageStatus = "正在清空本机用量账本…";
        NotifyModelUsageCommands();
        try
        {
            await Task.Run(ledger.ClearAll);
            if (_disposed) return;
            await RefreshModelUsageCoreAsync(nowUtcOverride: null);
            ModelUsageStatus = "已清空本机模型用量账本。";
        }
        catch (Exception)
        {
            if (!_disposed) ModelUsageStatus = "清空用量账本失败，请稍后重试。";
        }
        finally
        {
            if (!_disposed)
            {
                IsModelUsageBusy = false;
                NotifyModelUsageCommands();
            }
        }
    }

    private void NotifyModelUsageCommands()
    {
        _refreshModelUsageCommand?.NotifyCanExecuteChanged();
        _requestClearModelUsageCommand?.NotifyCanExecuteChanged();
        _confirmClearModelUsageCommand?.NotifyCanExecuteChanged();
    }

    internal static ModelUsageQuery BuildModelUsageQuery(
        ModelUsageRangePreset range,
        TokenAuditProvider? provider,
        DateTimeOffset nowUtc)
    {
        var localNow = nowUtc.ToOffset(BeijingOffset);
        return range switch
        {
            ModelUsageRangePreset.Last5Hours => new ModelUsageQuery(
                StartUtcInclusive: nowUtc.AddHours(-5),
                EndUtcExclusive: nowUtc.AddMinutes(1),
                ProviderFilter: provider,
                DisplayOffset: BeijingOffset,
                BucketKind: ModelUsageBucketKind.Hour),
            ModelUsageRangePreset.Today => new ModelUsageQuery(
                StartUtcInclusive: new DateTimeOffset(localNow.Year, localNow.Month, localNow.Day, 0, 0, 0, BeijingOffset).ToUniversalTime(),
                EndUtcExclusive: nowUtc.AddMinutes(1),
                ProviderFilter: provider,
                DisplayOffset: BeijingOffset,
                BucketKind: ModelUsageBucketKind.Hour),
            ModelUsageRangePreset.Last7Days => new ModelUsageQuery(
                StartUtcInclusive: new DateTimeOffset(localNow.Year, localNow.Month, localNow.Day, 0, 0, 0, BeijingOffset).AddDays(-6).ToUniversalTime(),
                EndUtcExclusive: nowUtc.AddMinutes(1),
                ProviderFilter: provider,
                DisplayOffset: BeijingOffset,
                BucketKind: ModelUsageBucketKind.Day),
            ModelUsageRangePreset.Last30Days => new ModelUsageQuery(
                StartUtcInclusive: new DateTimeOffset(localNow.Year, localNow.Month, localNow.Day, 0, 0, 0, BeijingOffset).AddDays(-29).ToUniversalTime(),
                EndUtcExclusive: nowUtc.AddMinutes(1),
                ProviderFilter: provider,
                DisplayOffset: BeijingOffset,
                BucketKind: ModelUsageBucketKind.Day),
            _ => new ModelUsageQuery(
                StartUtcInclusive: null,
                EndUtcExclusive: null,
                ProviderFilter: provider,
                DisplayOffset: BeijingOffset,
                BucketKind: ModelUsageBucketKind.Day)
        };
    }

    private void ApplyModelUsageSnapshot(ModelUsageSnapshot snapshot)
    {
        _modelUsageSnapshot = snapshot;

        // 1. Series
        ModelUsageSeries.Clear();
        foreach (var b in snapshot.Series)
        {
            var total = b.UncachedInputTokens + b.CachedInputTokens + b.OutputTokens;
            double? cacheRate = b.CachedReportedCalls > 0 && b.CachedReportedInputTokens > 0
                ? b.CachedInputTokens * 100.0 / b.CachedReportedInputTokens
                : null;
            var failSuffix = (b.FailedCalls + b.CancelledCalls) > 0
                ? $"（失败 {b.FailedCalls} · 取消 {b.CancelledCalls}）" : "";
            var cacheLine = cacheRate is { } r
                ? $"缓存命中：{b.CachedInputTokens:N0}（{r.ToString("0.0", CultureInfo.InvariantCulture)}%）"
                : "缓存命中：服务商未上报";
            var inputLine = cacheRate is not null
                ? $"未命中输入：{b.UncachedInputTokens:N0}"
                : $"模型输入：{b.InputTokens:N0}（未区分缓存）";
            var tip = $"{b.Label} · {b.Calls:N0} 次调用{failSuffix}\n" +
                      "按调用结果记录时间统计（北京时间）\n" +
                      $"{inputLine}\n" +
                      $"{cacheLine}\n" +
                      $"模型输出：{b.OutputTokens:N0}\n" +
                      $"总计：{total:N0} token";
            ModelUsageSeries.Add(new ModelUsageChartBucket(
                b.Key, b.Label, b.Calls, b.FailedCalls, b.CancelledCalls,
                b.InputTokens, b.CachedInputTokens, b.UncachedInputTokens, b.OutputTokens, total, cacheRate, tip));
        }

        // 2. Aggregated Feature Categories (5 clear buckets)
        ModelUsageCategories.Clear();
        var grouped = AggregateCategories(snapshot.CallKinds);
        var catTotalTokens = Math.Max(1, grouped.Sum(g => g.Tokens));
        foreach (var g in grouped)
        {
            var pct = g.Tokens * 100.0 / catTotalTokens;
            var pctText = pct.ToString("0.0", CultureInfo.InvariantCulture) + "%";
            var tip = $"{g.Name}\n{g.Tokens:N0} token（{pctText}）\n{g.Calls:N0} 次调用 · {g.Detail}";
            ModelUsageCategories.Add(new ModelUsageCategoryRow(
                g.Name, g.Detail, g.Color, g.Calls, g.Tokens, pct,
                FormatCompactTokens(g.Tokens), pctText, $"{g.Calls:N0} 次", tip));
        }

        // 3. Prompt Byte Composition (4 bars)
        ModelUsageCompositionRows.Clear();
        var c = snapshot.Composition;
        var byteTotal = c.EvidenceBytes + c.InstructionBytes + c.MemoryBytes + c.ComparisonBytes;
        var denom = Math.Max(1, byteTotal);
        var parts = new (string Name, string Color, long Bytes)[]
        {
            ("消息原文与资料", "#3F6EA8", c.EvidenceBytes),
            ("整理与任务指令", "#6A005E", c.InstructionBytes),
            ("背景与记忆", "#3D8C6D", c.MemoryBytes),
            ("查重清单", "#A8834A", c.ComparisonBytes)
        };
        foreach (var p in parts.OrderByDescending(x => x.Bytes))
        {
            var pct = byteTotal > 0 ? p.Bytes * 100.0 / denom : 0;
            ModelUsageCompositionRows.Add(new ModelUsageCompositionRow(
                p.Name, p.Color, p.Bytes, pct, pct.ToString("0.0", CultureInfo.InvariantCulture) + "%", FormatBytesCompact(p.Bytes)));
        }

        // 4. Models + Reasoning Effort table
        ModelUsageModels.Clear();
        foreach (var m in snapshot.Models)
        {
            var modelName = string.IsNullOrWhiteSpace(m.ModelId) ? "（未上报模型）" : m.ModelId;
            var effort = string.IsNullOrWhiteSpace(m.ReasoningEffort) ? "default" : m.ReasoningEffort;
            var cacheText = m.CachedReportedCalls > 0 && m.CachedReportedInputTokens > 0
                ? $"{FormatCompactTokens(m.CachedInputTokens)} ({(m.CachedInputTokens * 100.0 / m.CachedReportedInputTokens).ToString("0.0", CultureInfo.InvariantCulture)}%)"
                : "未上报";
            var avgLatency = m.Calls > 0 ? (m.TotalElapsedMs / 1000.0 / m.Calls).ToString("0.0", CultureInfo.InvariantCulture) + "s" : "—";
            ModelUsageModels.Add(new ModelUsageModelSummaryRow(
                ProviderDisplayName(m.Provider),
                modelName,
                effort,
                $"{m.Calls:N0}",
                FormatCompactTokens(m.UncachedInputTokens),
                cacheText,
                FormatCompactTokens(m.OutputTokens),
                avgLatency));
        }

        // 5. Recent Incidents
        ModelUsageIncidents.Clear();
        foreach (var inc in snapshot.RecentIncidents)
        {
            var model = string.IsNullOrWhiteSpace(inc.ModelId) ? ProviderDisplayName(inc.Provider) : inc.ModelId;
            var isFailure = inc.Outcome == DiagnosticOutcome.Failed;
            ModelUsageIncidents.Add(new ModelUsageIncidentSummaryRow(
                inc.ObservedAtUtc.ToOffset(BeijingOffset).ToString("MM-dd HH:mm", CultureInfo.InvariantCulture),
                $"{ProviderDisplayName(inc.Provider)} · {model}",
                CallKindDisplayName(inc.CallKind),
                IncidentStatusLabel(inc.Outcome, inc.Failure),
                isFailure,
                (inc.ElapsedMilliseconds / 1000.0).ToString("0.0", CultureInfo.InvariantCulture) + "s"));
        }
        if (ModelUsageIncidents.Count == 0) _showModelUsageIncidents = false;

        OnPropertyChanged(nameof(HasModelUsageData));
        OnPropertyChanged(nameof(ModelUsageEffectiveTokensText));
        OnPropertyChanged(nameof(ModelUsageTotalTokensCaption));
        OnPropertyChanged(nameof(ModelUsageCacheRateText));
        OnPropertyChanged(nameof(ModelUsageCacheSavedCaption));
        OnPropertyChanged(nameof(ModelUsageCallsHeadlineText));
        OnPropertyChanged(nameof(ModelUsageSuccessRateText));
        OnPropertyChanged(nameof(ModelUsageCallsOutcomeCaption));
        OnPropertyChanged(nameof(HasModelUsageFailures));
        OnPropertyChanged(nameof(ModelUsageAvgLatencyText));
        OnPropertyChanged(nameof(ModelUsageLatencyAndIncidentCaption));
        OnPropertyChanged(nameof(ModelUsageCoverageCaption));
        OnPropertyChanged(nameof(ModelUsageImagesCaption));
        OnPropertyChanged(nameof(HasModelUsageIncidents));
        OnPropertyChanged(nameof(ShowModelUsageIncidents));
        OnPropertyChanged(nameof(ModelUsageIncidentsToggleLabel));
        NotifyModelUsageCommands();
    }

    private sealed record CategoryAggregate(string Name, string Color, long Calls, long Tokens, string Detail);

    private static IReadOnlyList<CategoryAggregate> AggregateCategories(IReadOnlyList<ModelUsageCallKindRow> rows)
    {
        var buckets = new Dictionary<string, (string Color, long Calls, long Tokens, List<(string Label, long Calls)> Sub)>(StringComparer.Ordinal);
        foreach (var r in rows)
        {
            var (group, color) = CategorizeCallKind(r.CallKind);
            if (!buckets.TryGetValue(group, out var acc))
                acc = (color, 0, 0, []);
            acc.Calls += r.Calls;
            acc.Tokens += r.TotalTokens;
            acc.Sub.Add((CallKindShortName(r.CallKind), r.Calls));
            buckets[group] = acc;
        }
        return buckets
            .OrderByDescending(kv => kv.Value.Tokens)
            .ThenByDescending(kv => kv.Value.Calls)
            .Select(kv => new CategoryAggregate(
                kv.Key,
                kv.Value.Color,
                kv.Value.Calls,
                kv.Value.Tokens,
                string.Join(" · ", kv.Value.Sub.OrderByDescending(s => s.Calls).Take(3).Select(s => $"{s.Label} {s.Calls}"))))
            .ToArray();
    }

    private static (string Name, string Color) CategorizeCallKind(TokenAuditCallKind kind) => kind switch
    {
        TokenAuditCallKind.ChatFullReadExtraction or TokenAuditCallKind.ChatFullReadReview
            or TokenAuditCallKind.ChatFullReadQuoteRepair or TokenAuditCallKind.ChatFullReadArrangement
            => ("全量阅读与深度问答", "#3F6EA8"),
        TokenAuditCallKind.AcademicOfficial or TokenAuditCallKind.AcademicCommunity
            or TokenAuditCallKind.AcademicCommunityChronological
            => ("学业首次提取", "#6A005E"),
        TokenAuditCallKind.AcademicOfficialLookup or TokenAuditCallKind.AcademicOfficialRepair
            or TokenAuditCallKind.AcademicOfficialRecheck or TokenAuditCallKind.AcademicCommunityLookup
            or TokenAuditCallKind.AcademicCommunityRepair or TokenAuditCallKind.AcademicScheduleReview
            or TokenAuditCallKind.AcademicCardMigration
            => ("学业补查与复核", "#C57B2B"),
        TokenAuditCallKind.AcademicKnowledgeReview or TokenAuditCallKind.AcademicKnowledgeMigration
            or TokenAuditCallKind.AcademicGroupBackground or TokenAuditCallKind.AcademicMemoryLearning
            or TokenAuditCallKind.MemoryEdit
            => ("记忆与背景学习", "#8A7E91"),
        _ => ("普通对话 / 联网 / 路由", "#3D8C6D")
    };

    private static string CallKindShortName(TokenAuditCallKind kind) => kind switch
    {
        TokenAuditCallKind.AcademicOfficial => "官方群提取",
        TokenAuditCallKind.AcademicOfficialLookup => "官方群查重展开",
        TokenAuditCallKind.AcademicOfficialRepair => "官方群修复",
        TokenAuditCallKind.AcademicOfficialRecheck => "原卡复核",
        TokenAuditCallKind.AcademicCommunity => "社区群提取",
        TokenAuditCallKind.AcademicCommunityLookup => "社区群查重展开",
        TokenAuditCallKind.AcademicCommunityRepair => "社区群修复",
        TokenAuditCallKind.AcademicCommunityChronological => "社区群按序读",
        TokenAuditCallKind.AcademicScheduleReview => "日程复核",
        TokenAuditCallKind.AcademicCardMigration => "旧卡片整理",
        TokenAuditCallKind.AcademicKnowledgeReview => "知识卡复核",
        TokenAuditCallKind.AcademicKnowledgeMigration => "知识迁移",
        TokenAuditCallKind.AcademicGroupBackground => "群背景学习",
        TokenAuditCallKind.AcademicMemoryLearning => "记忆学习",
        TokenAuditCallKind.ChatRouting => "路由",
        TokenAuditCallKind.ChatFullReadExtraction => "提取",
        TokenAuditCallKind.ChatFullReadReview => "复核",
        TokenAuditCallKind.ChatFullReadQuoteRepair => "引用修复",
        TokenAuditCallKind.ChatFullReadArrangement => "整理",
        TokenAuditCallKind.ChatPublicWeb => "联网",
        TokenAuditCallKind.ChatAcademicImport => "学业导入",
        TokenAuditCallKind.ChatDirect => "直接对话",
        TokenAuditCallKind.MemoryEdit => "编辑记忆",
        _ => "其他"
    };

    private static string CallKindDisplayName(TokenAuditCallKind kind) => kind switch
    {
        TokenAuditCallKind.AcademicOfficial => "学业官方提取",
        TokenAuditCallKind.AcademicOfficialLookup => "学业查重展开",
        TokenAuditCallKind.AcademicOfficialRepair => "学业格式修复",
        TokenAuditCallKind.AcademicOfficialRecheck => "学业原卡复核",
        TokenAuditCallKind.AcademicCommunity => "社区群提取",
        TokenAuditCallKind.AcademicCommunityLookup => "社区群查重展开",
        TokenAuditCallKind.AcademicCommunityRepair => "社区群修复",
        TokenAuditCallKind.AcademicCommunityChronological => "社区群按序提取",
        TokenAuditCallKind.AcademicScheduleReview => "学业日程复核",
        TokenAuditCallKind.AcademicCardMigration => "学业旧卡片整理",
        TokenAuditCallKind.AcademicKnowledgeReview => "知识卡复核",
        TokenAuditCallKind.AcademicKnowledgeMigration => "知识卡迁移",
        TokenAuditCallKind.AcademicGroupBackground => "群背景学习",
        TokenAuditCallKind.AcademicMemoryLearning => "学业记忆学习",
        TokenAuditCallKind.ChatRouting => "对话路由",
        TokenAuditCallKind.ChatFullReadExtraction => "全量阅读提取",
        TokenAuditCallKind.ChatFullReadReview => "全量阅读复核",
        TokenAuditCallKind.ChatFullReadQuoteRepair => "全量阅读引用修复",
        TokenAuditCallKind.ChatFullReadArrangement => "全量阅读整理",
        TokenAuditCallKind.ChatPublicWeb => "联网搜索问答",
        TokenAuditCallKind.ChatAcademicImport => "对话导入学业事项",
        TokenAuditCallKind.ChatDirect => "直接对话",
        TokenAuditCallKind.MemoryEdit => "记忆编辑",
        _ => "模型调用"
    };

    private static string ProviderDisplayName(TokenAuditProvider provider) => provider switch
    {
        TokenAuditProvider.CodexCli => "Codex",
        TokenAuditProvider.QwenApi => "API Key",
        TokenAuditProvider.Harness => "引擎",
        TokenAuditProvider.LocalProxy => "代理",
        _ => "未知"
    };

    private static string IncidentStatusLabel(DiagnosticOutcome outcome, DiagnosticFailure failure)
    {
        if (outcome == DiagnosticOutcome.Cancelled) return "已取消";
        return failure switch
        {
            DiagnosticFailure.ModelRateLimited => "限流 · 额度/频率受限",
            DiagnosticFailure.ModelProviderError => "失败 · 服务商报错",
            DiagnosticFailure.ModelTimeout => "失败 · 请求超时",
            DiagnosticFailure.ModelResourceLimit or DiagnosticFailure.ModelOutputLimit => "失败 · 超出模型限额",
            DiagnosticFailure.ModelConnection or DiagnosticFailure.ModelUnavailable => "失败 · 连接不可用",
            DiagnosticFailure.Authentication => "失败 · 授权失效",
            DiagnosticFailure.ScheduleReviewUnavailable => "失败 · 日程复核未完成",
            _ => "失败"
        };
    }

    private static string RangePresetLabel(ModelUsageRangePreset range) => range switch
    {
        ModelUsageRangePreset.Last5Hours => "近 5 小时",
        ModelUsageRangePreset.Today => "今天",
        ModelUsageRangePreset.Last7Days => "近 7 天",
        ModelUsageRangePreset.Last30Days => "近 30 天",
        _ => "全部历史"
    };

    internal static string FormatCompactTokens(long tokens)
    {
        if (tokens >= 1_000_000) return (tokens / 1_000_000.0).ToString("0.00", CultureInfo.InvariantCulture) + "M";
        if (tokens >= 10_000) return (tokens / 1_000.0).ToString("0.0", CultureInfo.InvariantCulture) + "K";
        return tokens.ToString("N0", CultureInfo.InvariantCulture);
    }

    private static string FormatBytesCompact(long bytes)
    {
        if (bytes >= 1024L * 1024 * 1024) return (bytes / (1024.0 * 1024 * 1024)).ToString("0.00", CultureInfo.InvariantCulture) + " GB";
        if (bytes >= 1024L * 1024) return (bytes / (1024.0 * 1024)).ToString("0.00", CultureInfo.InvariantCulture) + " MB";
        if (bytes >= 1024L) return (bytes / 1024.0).ToString("0.0", CultureInfo.InvariantCulture) + " KB";
        return $"{bytes} B";
    }

    private static string FormatElapsedSeconds(double seconds)
    {
        var total = Math.Max(0, (long)Math.Round(seconds));
        var h = total / 3600;
        var m = (total % 3600) / 60;
        var s = total % 60;
        if (h > 0) return $"{h}小时{m}分";
        if (m > 0) return $"{m}分{s}秒";
        return $"{s}秒";
    }
}
