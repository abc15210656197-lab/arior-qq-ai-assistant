using System.ComponentModel;
using QqAiAssistant.App.Services;
using QqAiAssistant.App.Services.LocalAi;
using QqAiAssistant.Search.Authorization;
using QqAiAssistant.Search.Catalog;

namespace QqAiAssistant.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    private Func<SelectionCostEstimateRequest, CancellationToken, Task<SelectionCostEstimate>>? _readSelectionCost;
    private CancellationTokenSource? _selectionCostDebounce;
    private CancellationTokenSource? _selectionCostRead;
    private long _selectionCostVersion;
    private bool _selectionCostDirty;
    private bool _selectionCostInputsChanged;
    private bool _selectionCostReading;
    private bool _selectionCostObservedAiBusy;
    private DateTimeOffset _selectionCostLastRead;
    private QueryScope? _selectionCostObservedScope;
    private long? _selectionCostObservedRevision;
    private string _selectionCostText = "选择会话和时段，查看消息数与预计输入费用";
    private string _selectionCostDetails = "仅在本机估算，不会调用模型。";

    public string SelectionCostText { get => _selectionCostText; private set => SetProperty(ref _selectionCostText, value); }
    public string SelectionCostDetails { get => _selectionCostDetails; private set => SetProperty(ref _selectionCostDetails, value); }
    public Task SelectionCostRefreshTask { get; private set; } = Task.CompletedTask;

    private void InitializeSelectionCost()
    {
        TimeRange.RangeChanged += SelectionCostRangeChanged;
        TimeRange.PropertyChanged += SelectionCostTimeRangeChanged;
        PropertyChanged += SelectionCostInputsChanged;
        ChatTurns.CollectionChanged += SelectionCostChatChanged;
        var timeline = _liveSession as ICoverageTimelineSource;
        if (timeline is not null) timeline.CoverageTimelineChanged += SelectionCostSourceChanged;
        _lifetime.Token.Register(() =>
        {
            TimeRange.RangeChanged -= SelectionCostRangeChanged;
            TimeRange.PropertyChanged -= SelectionCostTimeRangeChanged;
            PropertyChanged -= SelectionCostInputsChanged;
            ChatTurns.CollectionChanged -= SelectionCostChatChanged;
            if (timeline is not null) timeline.CoverageTimelineChanged -= SelectionCostSourceChanged;
            _selectionCostDebounce?.Cancel();
            _selectionCostRead?.Cancel();
        });
        if (_liveSession is ILocalSelectionEstimateSource source)
            ConfigureSelectionCostEstimates(source.ReadSelectionCostEstimateAsync);
    }

    public void ConfigureSelectionCostEstimates(
        Func<SelectionCostEstimateRequest, CancellationToken, Task<SelectionCostEstimate>> read)
    {
        ArgumentNullException.ThrowIfNull(read);
        if (_disposed) return;
        _readSelectionCost = read;
        QueueSelectionCostRefresh(inputsChanged: true);
    }

    private void SelectionCostRangeChanged(object? sender, EventArgs args) => QueueSelectionCostRefresh(true);
    private void SelectionCostSourceChanged()
    {
        if (_liveSession is ISelectionMaterialRevisionSource revisions)
        {
            if (_selectionCostObservedScope is not { } scope ||
                _selectionCostObservedRevision == revisions.ReadKnownSelectionMaterialRevision(scope)) return;
        }
        QueueSelectionCostRefresh(false);
    }
    private void SelectionCostChatChanged(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs args) =>
        QueueSelectionCostRefresh(true);
    private void SelectionCostTimeRangeChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName == nameof(TimeRangeViewModel.IsTimelineInteracting)) QueueSelectionCostRefresh(true);
    }
    private void SelectionCostInputsChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName == nameof(IsAiBusy))
        {
            // IsAiBusy is re-announced for every status and catalog event; only an answer
            // actually starting or finishing changes the estimate inputs.
            if (_aiBusy == _selectionCostObservedAiBusy) return;
            _selectionCostObservedAiBusy = _aiBusy;
            QueueSelectionCostRefresh(true);
            return;
        }
        if (args.PropertyName == nameof(AiQuestion))
            QueueSelectionCostRefresh(inputsChanged: true, keepCurrentText: true);
        else if (args.PropertyName is nameof(SelectedCount) or nameof(SelectedAiProvider) or nameof(SelectedAiModel)
            or nameof(CurrentChatSessionId))
            QueueSelectionCostRefresh(true);
    }

    private void QueueSelectionCostRefresh(bool inputsChanged, bool keepCurrentText = false)
    {
        if (_disposed || _readSelectionCost is null) return;
        _selectionCostDirty = true;
        if (inputsChanged)
        {
            _selectionCostInputsChanged = true;
            _selectionCostVersion++;
            _selectionCostDebounce?.Cancel();
            _selectionCostRead?.Cancel();
            if (!keepCurrentText)
            {
                SelectionCostText = TimeRange.IsTimelineInteracting ? "松手后更新消息数与预计输入费用" :
                    _aiBusy ? "回答处理中，结束后更新选区费用预估" : "正在估算所选消息与输入费用…";
                SelectionCostDetails = "仅在本机估算；尚未发送给模型。";
            }
        }
        if (TimeRange.IsTimelineInteracting || _aiBusy || _selectionCostReading) return;
        SelectionCostRefreshTask = RefreshSelectionCostLoopAsync();
    }

    private async Task RefreshSelectionCostLoopAsync()
    {
        _selectionCostReading = true;
        try
        {
            while (_selectionCostDirty && !_disposed && !TimeRange.IsTimelineInteracting && !_aiBusy)
            {
                using (var debounce = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token))
                {
                    _selectionCostDebounce = debounce;
                    var remaining = TimeSpan.FromSeconds(5) - (DateTimeOffset.UtcNow - _selectionCostLastRead);
                    var delay = _selectionCostInputsChanged || remaining < TimeSpan.FromMilliseconds(650)
                        ? TimeSpan.FromMilliseconds(650) : remaining;
                    try { await Task.Delay(delay, debounce.Token); }
                    catch (OperationCanceledException) when (!_lifetime.IsCancellationRequested) { continue; }
                    finally { if (ReferenceEquals(_selectionCostDebounce, debounce)) _selectionCostDebounce = null; }
                }
                if (_disposed || TimeRange.IsTimelineInteracting || _aiBusy) break;
                _selectionCostDirty = false;
                _selectionCostInputsChanged = false;
                var scope = CaptureSelectedLocalScope();
                if (scope is null)
                {
                    SelectionCostText = "选择会话和有效时段，查看消息数与预计输入费用";
                    SelectionCostDetails = "尚未估算，不代表消息数为零。";
                    continue;
                }
                var version = _selectionCostVersion;
                var revisions = _liveSession as ISelectionMaterialRevisionSource;
                _selectionCostObservedScope = scope;
                _selectionCostObservedRevision = revisions?.ReadKnownSelectionMaterialRevision(scope);
                var request = new SelectionCostEstimateRequest(scope, SelectedAiProvider,
                    SelectedAiModel ?? string.Empty, AiQuestion, GetConversationContext(scope));
                using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
                _selectionCostRead = cancellation;
                _selectionCostLastRead = DateTimeOffset.UtcNow;
                try
                {
                    if (_readWorkspaceMemory is not null || _academicFeedback is not null)
                    {
                        var memory = await Task.Run(ReadWorkspaceMemoryForQuestion, cancellation.Token);
                        var dynamicMemory = await Task.Run(
                            () => _academicFeedback?.ReadDynamicMemoryPrompt(scope, request.Question), cancellation.Token);
                        request = request with { WorkspaceMemory = memory, DynamicContextMemory = dynamicMemory };
                    }
                    if (HasAttachments)
                    {
                        if (_attachmentWorkspace is null) throw new InvalidOperationException("Attachment workspace unavailable.");
                        var attachmentIds = AttachedDocuments.Select(item => item.Info.Id).ToArray();
                        var attached = await Task.Run(() => _attachmentWorkspace.ReadEvidence(attachmentIds, cancellation.Token), cancellation.Token);
                        request = request with { AttachmentEvidence = attached };
                    }
                    var result = await _readSelectionCost!(request, cancellation.Token);
                    cancellation.Token.ThrowIfCancellationRequested();
                    if (_disposed || version != _selectionCostVersion || TimeRange.IsTimelineInteracting || _aiBusy) continue;
                    if (revisions?.ReadKnownSelectionMaterialRevision(scope) != _selectionCostObservedRevision)
                    {
                        QueueSelectionCostRefresh(false);
                        continue;
                    }
                    var tokens = result.InputTokenEstimateLower == result.InputTokenEstimateUpper
                        ? $"{result.InputTokenEstimateLower:N0}" : $"{result.InputTokenEstimateLower:N0}–{result.InputTokenEstimateUpper:N0}";
                    var tokenSummary = result.UsesLocalTextTokenizer
                        ? $"预计输入文字约 {tokens} token" : $"首轮预计输入 {tokens} token";
                    var cost = result.InputPriceLowerCny is { } lower && result.InputPriceUpperCny is { } upper
                        ? lower == upper ? $"原价输入 ¥{lower:0.0000}" : $"原价输入约 ¥{lower:0.0000}–{upper:0.0000}"
                        : request.Provider == CodexProvider ? "订阅额度，暂无按量价格" : "输入价格待确认";
                    SelectionCostText = $"已选 {result.MessageCount:N0} 条归档消息" +
                        (result.AttachmentUnitCount > 0 ? $"、{result.AttachmentUnitCount:N0} 个附件分段" : "") +
                        $" · {tokenSummary} · {cost}";
                    SelectionCostDetails = result.Details;
                }
                catch (OperationCanceledException) { }
                catch (LocalAiException exception) when (exception.Code == "workspace_memory_unreadable")
                {
                    if (!_disposed && version == _selectionCostVersion)
                    {
                        SelectionCostText = "记忆文档暂未读取，输入费用待估算";
                        SelectionCostDetails = exception.Message;
                    }
                }
                catch (FullScopeReadLimitException)
                {
                    if (!_disposed && version == _selectionCostVersion)
                    {
                        SelectionCostText = "所选范围过大，暂无法完整估算消息数与费用";
                        SelectionCostDetails = "请缩小范围后再估算；没有用部分消息冒充完整计数，也没有调用模型。";
                    }
                }
                catch (Exception)
                {
                    if (!_disposed && version == _selectionCostVersion)
                    {
                        SelectionCostText = "消息数与输入费用暂未算出";
                        SelectionCostDetails = "本地归档暂未读取成功，可重新选择时段后重试；未调用模型，未把失败显示成零条或零元。";
                    }
                }
                finally { if (ReferenceEquals(_selectionCostRead, cancellation)) _selectionCostRead = null; }
            }
        }
        catch (OperationCanceledException) { }
        finally { _selectionCostReading = false; }
    }
}
