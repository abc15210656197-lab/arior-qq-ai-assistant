using System.Collections.ObjectModel;
using System.Diagnostics;
using QqAiAssistant.App.Services;

namespace QqAiAssistant.App.ViewModels;

public sealed class FullReadProgressTimeline : ObservableObject
{
    private readonly ObservableCollection<FullReadBatchProgressRow> _batches = [];
    private readonly Dictionary<int, FullReadBatchProgressRow> _batchesByIndex = [];
    private string _localStage = "准备阅读材料";
    private AiLoadingStepKind _localStageKind = AiLoadingStepKind.Plan;
    private long _localStageStartedAt;
    private int _archivePages;
    private bool _producerCompleted;
    private int _parsedAttachments;
    private int _lastDispatchedBatch;
    private bool _hasReadingResult;
    private int _sentOriginalMessages;
    private int? _originalMessageTotal;
    private ChatHistoryFullReadEnd? _end;
    private bool _arrangementStarted;
    private int _omittedBatches;

    internal FullReadProgressTimeline() => FullReadBatchRows = new(_batches);

    public string FullReadStageText => _producerCompleted ? "本机材料已准备" : _end switch
    {
        ChatHistoryFullReadEnd.Completed => "本机准备已结束",
        ChatHistoryFullReadEnd.Cancelled => "本机准备已取消",
        ChatHistoryFullReadEnd.Failed => "本机准备未完成",
        _ => _localStage
    };

    public AiLoadingStepKind FullReadLocalStageKind => _localStageKind;
    public bool IsFullReadLocalActive => !_producerCompleted && _end is null;
    public string FullReadParsedAttachmentText => $"已解析附件 {_parsedAttachments:N0} 个";
    public string FullReadLocalDetailText => IsFullReadLocalActive && _localStageKind == AiLoadingStepKind.Sync
        ? _archivePages > 0 ? $"当前补查已读取 {_archivePages:N0} 页" : string.Empty
        : _parsedAttachments > 0 ? FullReadParsedAttachmentText : string.Empty;
    public string FullReadSentBatchesText => _lastDispatchedBatch == 0
        ? "已发送 0 批"
        : $"已发送至第 {_lastDispatchedBatch:N0} 批";
    public ReadOnlyObservableCollection<FullReadBatchProgressRow> FullReadBatchRows { get; }
    public bool HasFullReadBatchRows => _batches.Count != 0;
    public bool ShowFullReadReading => _lastDispatchedBatch > 0 || _hasReadingResult;
    public bool IsFullReadMultiBatch => ShowFullReadReading && (_lastDispatchedBatch > 1 ||
        _omittedBatches > 0 || (_batches.Count > 0 && _batches[^1].BatchIndex > 1));
    public string FullReadReadingTitle => IsFullReadMultiBatch ? "分批阅读" :
        _lastDispatchedBatch > 0 ? "模型阅读" : "阅读记录";
    public FullReadBatchProgressRow? FullReadSingleBatch =>
        ShowFullReadReading && !IsFullReadMultiBatch && _batches.Count == 1 ? _batches[0] : null;
    public bool HasFullReadFinalBatchTotal => _producerCompleted && (_batches.Count != 0 || _omittedBatches != 0);
    public string FullReadFinalBatchTotalText => HasFullReadFinalBatchTotal ? $"共 {_batches.Count + _omittedBatches:N0} 批" : string.Empty;
    public bool HasFullReadMessageTotal => _originalMessageTotal.HasValue;
    public string FullReadOriginalMessagesText => _originalMessageTotal is { } total
        ? $"已发送消息 {_sentOriginalMessages:N0} / {total:N0} 条"
        : $"已发送消息 {_sentOriginalMessages:N0} 条 · 总数待确认";
    public double FullReadMessageProgressValue => _originalMessageTotal is > 0 ? 100d * _sentOriginalMessages / _originalMessageTotal.Value : 0;
    public string FullReadMessagePercentText
    {
        get
        {
            var percent = Math.Round(FullReadMessageProgressValue, 1, MidpointRounding.AwayFromZero);
            if (_sentOriginalMessages < _originalMessageTotal) percent = Math.Min(99.9, percent);
            return $"{percent:0.#}%";
        }
    }
    public bool ShowFullReadArrangement => _arrangementStarted;
    public bool IsFullReadArrangementActive => _arrangementStarted && _end is null;
    public string FullReadArrangementStatusText => !_arrangementStarted ? string.Empty : _end switch
    {
        ChatHistoryFullReadEnd.Completed => "已完成",
        ChatHistoryFullReadEnd.Cancelled => "已取消",
        ChatHistoryFullReadEnd.Failed => "未完成",
        _ => "汇总中"
    };
    public bool HasFullReadOmittedBatches => _omittedBatches > 0;
    public string FullReadOmittedBatchesText => _omittedBatches > 0 ? $"另有 {_omittedBatches:N0} 批明细未保存" : string.Empty;

    internal int LastDispatchedBatch => _lastDispatchedBatch;

    internal void SetLocalStage(string stage, AiLoadingStepKind kind)
    {
        if (!IsFullReadLocalActive) return;
        if (_localStage == stage && _localStageKind == kind) return;
        _localStageStartedAt = Stopwatch.GetTimestamp();
        _archivePages = 0;
        SetProperty(ref _localStage, stage, nameof(FullReadStageText));
        SetProperty(ref _localStageKind, kind, nameof(FullReadLocalStageKind));
        OnPropertyChanged(nameof(FullReadLocalDetailText));
    }

    internal void ReportArchiveRead(DesktopHistoryProgress progress)
    {
        if (!IsFullReadLocalActive || _localStageKind != AiLoadingStepKind.Sync ||
            progress is not { Phase: DesktopHistoryPhase.Reading, IsQuestionPreflight: true } ||
            progress.HistoryRunId == Guid.Empty || progress.ProgressTimestamp < _localStageStartedAt)
            return;
        SetProperty(ref _archivePages, progress.Pages, nameof(FullReadLocalDetailText));
    }

    internal void ReportParsedAttachments(int count)
    {
        if (_end is null && count > _parsedAttachments &&
            SetProperty(ref _parsedAttachments, count, nameof(FullReadParsedAttachmentText)))
            OnPropertyChanged(nameof(FullReadLocalDetailText));
    }

    internal void Apply(FullReadProgress update)
    {
        if (_end is not null) return;
        var kind = update.Kind;
        if (update.OriginalMessageTotal is { } total &&
            SetProperty(ref _originalMessageTotal, total, nameof(HasFullReadMessageTotal)))
            NotifyMessageProgressChanged();

        switch (kind)
        {
            case FullReadProgressKind.ProducerCompleted:
                MarkProducerCompleted();
                break;
            case FullReadProgressKind.BatchPrepared:
            case FullReadProgressKind.BatchSent:
            case FullReadProgressKind.BatchCompleted:
            case FullReadProgressKind.BatchFailed:
                if (update.BatchIndex <= 0) break;
                var showedReading = ShowFullReadReading;
                var wasMultiBatch = IsFullReadMultiBatch;
                var previousTitle = FullReadReadingTitle;
                UpdateBatch(update);
                if (kind == FullReadProgressKind.BatchCompleted && !update.SkippedLocally)
                    _hasReadingResult = true;
                if (kind == FullReadProgressKind.BatchSent && update.BatchIndex > _lastDispatchedBatch)
                    SetProperty(ref _lastDispatchedBatch, update.BatchIndex, nameof(FullReadSentBatchesText));
                if (kind == FullReadProgressKind.BatchSent && update.SentOriginalMessageCount > _sentOriginalMessages)
                {
                    _sentOriginalMessages = update.SentOriginalMessageCount;
                    NotifyMessageProgressChanged();
                }
                if (showedReading != ShowFullReadReading)
                    OnPropertyChanged(nameof(ShowFullReadReading));
                if (wasMultiBatch != IsFullReadMultiBatch)
                    OnPropertyChanged(nameof(IsFullReadMultiBatch));
                if (previousTitle != FullReadReadingTitle)
                    OnPropertyChanged(nameof(FullReadReadingTitle));
                if (showedReading != ShowFullReadReading || wasMultiBatch != IsFullReadMultiBatch)
                    OnPropertyChanged(nameof(FullReadSingleBatch));
                break;
            case FullReadProgressKind.ArrangementStarted:
                if (!_producerCompleted || _batches.Any(row => !row.IsComplete)) break;
                if (SetProperty(ref _arrangementStarted, true, nameof(ShowFullReadArrangement)))
                    NotifyArrangementChanged();
                break;
        }
    }

    private void MarkProducerCompleted()
    {
        if (!SetProperty(ref _producerCompleted, true, nameof(IsFullReadLocalActive))) return;
        SetProperty(ref _localStageKind, AiLoadingStepKind.Plan, nameof(FullReadLocalStageKind));
        OnPropertyChanged(nameof(FullReadStageText));
        OnPropertyChanged(nameof(FullReadLocalDetailText));
        OnPropertyChanged(nameof(HasFullReadFinalBatchTotal));
        OnPropertyChanged(nameof(FullReadFinalBatchTotalText));
    }

    private void UpdateBatch(FullReadProgress update)
    {
        if (!_batchesByIndex.TryGetValue(update.BatchIndex, out var row))
        {
            row = new(update.BatchIndex);
            _batchesByIndex.Add(row.BatchIndex, row);
            var index = _batches.Count;
            while (index > 0 && _batches[index - 1].BatchIndex > row.BatchIndex) index--;
            row.Apply(update);
            _batches.Insert(index, row);
            if (_batches.Count == 1) OnPropertyChanged(nameof(HasFullReadBatchRows));
            return;
        }
        row.Apply(update);
    }

    internal void End(ChatHistoryFullReadEnd end)
    {
        if (_end is not null) return;
        _end = end;
        foreach (var row in _batches) row.End(end);
        OnPropertyChanged(nameof(FullReadStageText));
        OnPropertyChanged(nameof(IsFullReadLocalActive));
        OnPropertyChanged(nameof(FullReadLocalDetailText));
        NotifyArrangementChanged();
    }

    private void NotifyMessageProgressChanged()
    {
        OnPropertyChanged(nameof(FullReadOriginalMessagesText));
        OnPropertyChanged(nameof(FullReadMessageProgressValue));
        OnPropertyChanged(nameof(FullReadMessagePercentText));
    }

    private void NotifyArrangementChanged()
    {
        OnPropertyChanged(nameof(IsFullReadArrangementActive));
        OnPropertyChanged(nameof(FullReadArrangementStatusText));
    }

    internal ChatHistoryFullReadProgress Capture() => new(
        _end ?? throw new InvalidOperationException("Full-read progress must end before it can be saved."),
        _producerCompleted, _parsedAttachments, _lastDispatchedBatch, _sentOriginalMessages, _originalMessageTotal,
        _arrangementStarted, Math.Max(0, _batches.Count - ChatHistoryFullReadProgress.MaximumBatches),
        _batches.Take(ChatHistoryFullReadProgress.MaximumBatches).Select(row => row.Capture()).ToArray());

    internal static FullReadProgressTimeline Restore(ChatHistoryFullReadProgress snapshot)
    {
        var timeline = new FullReadProgressTimeline
        {
            _end = snapshot.End,
            _producerCompleted = snapshot.ProducerCompleted,
            _parsedAttachments = snapshot.ParsedAttachments,
            _lastDispatchedBatch = snapshot.LastDispatchedBatch,
            _hasReadingResult = snapshot.Batches.Any(batch =>
                batch.State is ChatHistoryFullReadBatchState.Completed or ChatHistoryFullReadBatchState.Reused),
            _sentOriginalMessages = snapshot.SentOriginalMessages,
            _originalMessageTotal = snapshot.OriginalMessageTotal,
            _arrangementStarted = snapshot.ArrangementStarted,
            _omittedBatches = snapshot.OmittedBatches
        };
        foreach (var batch in snapshot.Batches) timeline._batches.Add(new(batch));
        return timeline;
    }
}

public sealed class FullReadBatchProgressRow : ObservableObject
{
    private long? _estimate;
    private long? _reported;
    private ChatHistoryFullReadBatchState _state;

    internal FullReadBatchProgressRow(int batchIndex) => BatchIndex = batchIndex;

    internal FullReadBatchProgressRow(ChatHistoryFullReadBatch snapshot) : this(snapshot.Index)
    {
        _state = snapshot.State;
        _estimate = snapshot.EstimatedInputTokens;
        _reported = snapshot.ReportedInputTokens;
    }

    public int BatchIndex { get; }
    public string BatchText => $"第 {BatchIndex:N0} 批";
    public string StatusText => _state switch
    {
        ChatHistoryFullReadBatchState.Sent => "阅读中",
        ChatHistoryFullReadBatchState.Completed => "已读完",
        ChatHistoryFullReadBatchState.Reused => "已复用",
        ChatHistoryFullReadBatchState.Failed => "读取失败",
        ChatHistoryFullReadBatchState.Cancelled => "已取消",
        ChatHistoryFullReadBatchState.SkippedLocally => "本机跳过",
        ChatHistoryFullReadBatchState.Interrupted => "未完成",
        _ => "待发送"
    };
    public string InputTokensText => _reported is { } current
        ? $"输入 {current:N0} token（实测）"
        : _estimate is { } estimated ? $"预计输入 {estimated:N0} token" : string.Empty;
    public bool IsActive => _state == ChatHistoryFullReadBatchState.Sent;
    public bool HasModelReceipt => _state == ChatHistoryFullReadBatchState.Completed;
    public bool IsComplete => _state is ChatHistoryFullReadBatchState.Completed or ChatHistoryFullReadBatchState.Reused or
        ChatHistoryFullReadBatchState.SkippedLocally;
    public bool IsTerminal => IsComplete || _state is ChatHistoryFullReadBatchState.Cancelled or
        ChatHistoryFullReadBatchState.Failed or ChatHistoryFullReadBatchState.Interrupted;

    internal void Apply(FullReadProgress update)
    {
        if (_estimate is null && update.EstimatedInputTokens is { } estimated)
            SetProperty(ref _estimate, estimated, nameof(InputTokensText));
        if (IsTerminal) return;
        if (update.Kind == FullReadProgressKind.BatchCompleted &&
            !update.Reused && !update.SkippedLocally && update.ReportedInputTokens is { } reported)
            SetProperty(ref _reported, reported, nameof(InputTokensText));
        ChangeState(update.Kind switch
        {
            FullReadProgressKind.BatchSent => ChatHistoryFullReadBatchState.Sent,
            FullReadProgressKind.BatchCompleted when update.SkippedLocally => ChatHistoryFullReadBatchState.SkippedLocally,
            FullReadProgressKind.BatchCompleted when update.Reused => ChatHistoryFullReadBatchState.Reused,
            FullReadProgressKind.BatchCompleted => ChatHistoryFullReadBatchState.Completed,
            FullReadProgressKind.BatchFailed => ChatHistoryFullReadBatchState.Failed,
            _ => _state
        });
    }

    internal void End(ChatHistoryFullReadEnd end)
    {
        if (IsTerminal) return;
        ChangeState(end == ChatHistoryFullReadEnd.Cancelled
            ? ChatHistoryFullReadBatchState.Cancelled
            : ChatHistoryFullReadBatchState.Interrupted);
    }

    private void ChangeState(ChatHistoryFullReadBatchState state)
    {
        if (!SetProperty(ref _state, state, nameof(StatusText))) return;
        OnPropertyChanged(nameof(IsActive));
        OnPropertyChanged(nameof(HasModelReceipt));
        OnPropertyChanged(nameof(IsComplete));
        OnPropertyChanged(nameof(IsTerminal));
    }

    internal ChatHistoryFullReadBatch Capture() => new(BatchIndex, _state, _estimate, _reported);
}
