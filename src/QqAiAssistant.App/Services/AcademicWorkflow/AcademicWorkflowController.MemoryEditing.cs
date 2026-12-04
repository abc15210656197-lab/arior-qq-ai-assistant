using QqAiAssistant.App.Services.LocalAi;

namespace QqAiAssistant.App.Services.AcademicWorkflow;

internal sealed partial class AcademicWorkflowController
{
    public Task SaveGroupBackgroundSummaryAsync(string groupId, string text, string? expectedVersion) =>
        SaveGroupBackgroundSummaryAsync(groupId, text, expectedVersion, includedAnswers: null);

    public Task SaveGroupBackgroundSummaryAsync(string groupId, string text, string? expectedVersion,
        IReadOnlyDictionary<string, DateTimeOffset>? includedAnswers)
    {
        var capturedAnswers = includedAnswers is null ? null :
            new Dictionary<string, DateTimeOffset>(includedAnswers, StringComparer.Ordinal);
        return ChangeAsync(store =>
        {
            store.SaveGroupMemoryRevision(groupId, text, expectedVersion,
                VisibleBackgroundGroups(), DateTimeOffset.UtcNow, capturedAnswers);
        });
    }

    public async Task<MemoryEditProposal> ProposeMemoryEditAsync(string target, string text, string instruction,
        CancellationToken cancellationToken)
    {
        AcademicGroupBackgroundModelSelection selection;
        AcademicWorkflowStore expected;
        string account;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            expected = _store ?? throw new InvalidOperationException("请先连接本机归档。");
            account = _account ?? throw new InvalidOperationException("请先连接本机归档。");
            selection = CaptureProviderOverride() ?? _captureBackgroundModel?.Invoke() ??
                AcademicGroupBackgroundModelSelection.InitialMemory(_client);
        }
        using var monitorTrigger = ModelActivityHub.PushTriggerReason(ModelPlanetKind.Memory, "记忆管理 · AI 帮改");
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetime.Token);
        var proposal = await MemoryEditService.ProposeAsync(selection.Client, selection.ModelId, selection.ReasoningEffort,
            target, text, instruction, linked.Token).ConfigureAwait(false);
        lock (_gate)
        {
            linked.Token.ThrowIfCancellationRequested();
            if (_disposed || !ReferenceEquals(expected, _store) || account != _account)
                throw new InvalidOperationException("账号已变化，未应用修改。");
        }
        return proposal;
    }
}
