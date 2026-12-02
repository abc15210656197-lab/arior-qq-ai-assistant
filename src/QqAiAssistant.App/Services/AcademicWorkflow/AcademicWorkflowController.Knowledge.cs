using System.IO;
using System.Text.Json;
using QqAiAssistant.App.Services.LocalAi;

namespace QqAiAssistant.App.Services.AcademicWorkflow;

internal sealed partial class AcademicWorkflowController
{
    public Task SaveKnowledgeCardAsync(string? id, AcademicKnowledgeKind kind, string text, string? key, string? groupId) =>
        ChangeAsync(store => store.RecordUserChange(id is null ? "新增知识卡" : "编辑知识卡", () =>
            store.SaveUserKnowledgeCard(id, kind, text, key, groupId, VisibleBackgroundGroups(), DateTimeOffset.UtcNow)));

    /// <summary>Saves knowledge the user stated in chat as their own card.</summary>
    internal Task SaveChatKnowledgeCardAsync(AcademicKnowledgeKind kind, string text, string? key, string? groupId) =>
        ChangeAsync(store => store.RecordUserChange("保存对话知识卡", () =>
            store.SaveUserKnowledgeCard(null, kind, text, key, groupId, VisibleBackgroundGroups(),
                DateTimeOffset.UtcNow, AcademicKnowledgeOrigin.Chat)));

    public Task ConfirmKnowledgeCardAsync(string id) => ChangeAsync(store =>
    {
        RequireVisibleKnowledgeCard(store, id);
        store.RecordUserChange("确认知识卡", () => store.ConfirmKnowledgeCard(id, DateTimeOffset.UtcNow));
    });

    public Task DeleteKnowledgeCardAsync(string id) => ChangeAsync(store =>
    {
        RequireVisibleKnowledgeCard(store, id);
        store.RecordUserChange("删除知识卡", () => store.DeleteKnowledgeCard(id));
    });

    private void RequireVisibleKnowledgeCard(AcademicWorkflowStore store, string id)
    {
        if (!store.ReadKnowledgeCards(VisibleBackgroundGroups()).Any(card => card.Id == id))
            throw new InvalidOperationException("这条知识已不存在，或所在的群已隐藏，请刷新。");
    }

    private DateTimeOffset _knowledgeMigrationRetryAfter;
    private int _knowledgeMigrationFailures;
    private string? _knowledgePriorityGroup;
    private string? _knowledgeStatus;

    /// <summary>
    /// Takes a group's old memory into cards now, ahead of the others: the user asked for it, so a pause after an
    /// earlier failure does not hold it back.
    /// </summary>
    public Task MigrateKnowledgeGroupNowAsync(string groupId) => Task.Run(() =>
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (!VisibleBackgroundGroups().Contains(groupId)) throw new InvalidOperationException("此群已隐藏，不能整理它的记忆。");
            _knowledgePriorityGroup = groupId;
            _knowledgeMigrationRetryAfter = default;
            _knowledgeStatus = "已排队，马上把这个群的旧记忆整理成卡片。";
        }
        SignalLearning();
        Changed?.Invoke();
    });

    /// <summary>
    /// Takes one group's old memory into knowledge cards on a pass of the learning worker. Returns true while more
    /// groups wait. Any failure keeps the group's old text in use, is shown, and is tried again after a growing pause,
    /// so a failing model is never called in a tight loop.
    /// </summary>
    private async Task<bool> MigrateNextKnowledgeGroupAsync(CancellationToken stop)
    {
        AcademicWorkflowStore store;
        AcademicKnowledgeMigrationInput input;
        int remaining;
        string groupName;
        AcademicGroupBackgroundModelSelection? provider;
        lock (_gate)
        {
            if (_disposed || _groupBackgroundRun is not null || stop.IsCancellationRequested ||
                DateTimeOffset.UtcNow < _knowledgeMigrationRetryAfter || _store is not { } current) return false;
            var inputs = current.ReadKnowledgeMigrationInputs(LearningGroups(current));
            if (inputs.Count == 0)
            {
                _knowledgePriorityGroup = null;
                if (_knowledgeStatus is not null && _knowledgeMigrationFailures == 0) _knowledgeStatus = null;
                return false;
            }
            store = current;
            input = inputs.FirstOrDefault(candidate => candidate.GroupId == _knowledgePriorityGroup) ?? inputs[0];
            remaining = inputs.Count - 1;
            groupName = _backgroundGroups.FirstOrDefault(group => group.Id == input.GroupId)?.Name ?? input.GroupId;
            provider = CaptureProviderOverride();
            _knowledgeStatus = $"正在把“{groupName}”的旧记忆整理成卡片（还剩 {inputs.Count} 个群）。";
        }
        Changed?.Invoke();
        var cards = new List<AcademicKnowledgeCard>();
        try
        {
            if (input.Background is { Citations.Length: > 0 } background)
            {
                if (store.ReadAcademicServiceHoldUtc(DateTimeOffset.UtcNow) is { } holdUntil)
                {
                    var holdStamp = holdUntil.ToOffset(TimeSpan.FromHours(8))
                        .ToString("MM-dd HH:mm", System.Globalization.CultureInfo.InvariantCulture);
                    lock (_gate)
                    {
                        _knowledgeMigrationRetryAfter = holdUntil;
                        _knowledgeStatus = $"供应商回报额度或频次受限，“{groupName}”的旧记忆卡片整理已暂停至 {holdStamp} 后再试（以上游提示为准），旧记忆照常使用。";
                    }
                    Changed?.Invoke();
                    return false;
                }
                var model = SummaryModel(store.ReadLearningSnapshot().Settings, provider);
                if (!await PrepareModelAsync(model, stop).ConfigureAwait(false))
                    throw new InvalidOperationException($"{model.ProviderLabel} 暂时不可用或没有提供 {model.ModelId}");
                cards.AddRange(await AcademicKnowledgeMigrator.ReadAsync(model.Client, model.ModelId, model.ReasoningEffort,
                    background, DateTimeOffset.UtcNow, stop).ConfigureAwait(false));
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { throw; }
        catch (Exception error)
        {
            lock (_gate)
            {
                var pause = LearningRetryPause(++_knowledgeMigrationFailures);
                _knowledgeMigrationRetryAfter = DateTimeOffset.UtcNow + pause;
                _knowledgeStatus = $"“{groupName}”的旧记忆暂未整理成卡片：{FailureText(error)}。旧记忆照常使用，" +
                    $"约 {Math.Max(1, (int)Math.Ceiling(pause.TotalMinutes))} 分钟后重试。";
            }
            Changed?.Invoke();
            return false;
        }
        lock (_gate)
        {
            if (!ReferenceEquals(store, _store)) return false;
            store.CompleteKnowledgeMigration(input, cards, DateTimeOffset.UtcNow);
            _knowledgeMigrationFailures = 0;
            if (_knowledgePriorityGroup == input.GroupId) _knowledgePriorityGroup = null;
            _knowledgeStatus = remaining > 0
                ? $"“{groupName}”已整理成 {cards.Count} 张卡片，继续整理其余 {remaining} 个群。"
                : "旧记忆已全部整理成卡片。";
        }
        Changed?.Invoke();
        return remaining > 0;

        static string FailureText(Exception error)
        {
            var message = (error.Message ?? "").Trim().Replace('\n', ' ');
            return message.Length == 0 ? error.GetType().Name : message.Length > 80 ? message[..80] + "…" : message;
        }
    }
}
