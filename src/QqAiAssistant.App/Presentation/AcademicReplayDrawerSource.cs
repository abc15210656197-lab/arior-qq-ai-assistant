using QqAiAssistant.App.Services;
using QqAiAssistant.App.Services.AcademicWorkflow;
using QqAiAssistant.Platform.Windows.Storage;

namespace QqAiAssistant.App.Presentation;

internal sealed partial class AcademicReplayDrawerSource : IAcademicDrawerSource, IDisposable
{
    private const string ReplayAccount = "10001";
    private readonly Lock _gate = new();
    private readonly EncryptedMessageArchive _archive;
    private readonly AcademicWorkflowStore _store;
    private readonly AcademicDrawerGroup[] _groups;
    private readonly HashSet<string> _groupIds;
    private readonly IReadOnlyDictionary<string, string> _unrelatedReasons;
    private readonly Func<AcademicSource, Task>? _openEvidence;
    private AcademicDrawerSnapshot _snapshot;
    private bool _disposed;

    private AcademicReplayDrawerSource(EncryptedMessageArchive archive, AcademicWorkflowStore store,
        AcademicDrawerGroup[] groups, IReadOnlyDictionary<string, string>? unrelatedReasons,
        Func<AcademicSource, Task>? openEvidence)
    {
        _archive = archive;
        _store = store;
        _groups = groups;
        _groupIds = groups.Select(group => group.Id).ToHashSet(StringComparer.Ordinal);
        _unrelatedReasons = unrelatedReasons is null
            ? new Dictionary<string, string>(StringComparer.Ordinal)
            : new Dictionary<string, string>(unrelatedReasons, StringComparer.Ordinal);
        _openEvidence = openEvidence;
        _snapshot = ReadSnapshot();
    }

    internal static AcademicReplayDrawerSource Open(string directory, IReadOnlyList<AcademicItem> items,
        IReadOnlyList<AcademicClarificationQuestion> questions, IReadOnlyDictionary<string, string>? unrelatedReasons = null,
        Func<AcademicSource, Task>? openEvidence = null, IReadOnlyList<AcademicTimetable>? timetables = null)
    {
        var groups = items.SelectMany(item => item.Sources).Concat(questions.Select(question => question.Source))
            .OrderByDescending(source => source.SentAtUtc).DistinctBy(source => source.GroupId)
            .Select(source => new AcademicDrawerGroup(source.GroupId, source.GroupName)).ToArray();
        var archive = EncryptedMessageArchive.OpenAcademicReplay(directory);
        try
        {
            archive.BindAccount(ReplayAccount);
            var store = AcademicWorkflowStore.OpenReplay(archive, ReplayAccount, items, questions,
                groups.Select(group => group.Id).ToHashSet(StringComparer.Ordinal), timetables);
            return new(archive, store, groups, unrelatedReasons, openEvidence);
        }
        catch
        {
            archive.Dispose();
            throw;
        }
    }

    /// <summary>Synthetic evidence pictures for layout and demonstration fixtures; none by default.</summary>
    internal Func<AcademicSource, AcademicEvidenceImages>? EvidenceImages { get; set; }
    internal Func<AcademicSource, IReadOnlyList<AcademicEvidenceMediaItem>>? EvidenceAttachments { get; set; }
    internal Func<AcademicSource, int, CancellationToken, Task<AcademicEvidenceImages>>? EvidenceImage { get; set; }

    public Task<AcademicEvidenceImages> ReadEvidenceImagesAsync(AcademicSource source) =>
        Task.FromResult(EvidenceImages?.Invoke(source) ?? AcademicEvidenceImages.None);

    public Task<IReadOnlyList<AcademicEvidenceMediaItem>> ReadEvidenceAttachmentsAsync(AcademicSource source) =>
        Task.FromResult(EvidenceAttachments?.Invoke(source) ?? []);

    public Task<AcademicEvidenceImages> ReadEvidenceImageAsync(AcademicSource source, int position, CancellationToken cancellationToken) =>
        EvidenceImage?.Invoke(source, position, cancellationToken) ?? Task.FromResult(AcademicEvidenceImages.None);

    public event Action? Changed;

    public AcademicDrawerSnapshot GetSnapshot()
    {
        lock (_gate) return _snapshot;
    }

    public Task SaveAsync(AcademicDrawerDraft draft) => ChangeAsync(store =>
        store.SaveManual(draft.Id, new(draft.Title, draft.Kind, "", draft.Course, draft.Date, draft.Time,
            draft.Location, Details: draft.Details, EndTime: draft.EndTime)));

    public Task SetCompletedAsync(string itemId, bool completed) => ChangeAsync(store => store.SetCompleted(itemId, completed));

    public Task ResolveReviewAsync(string itemId, bool accept) => ChangeAsync(store =>
    {
        if (accept) store.Approve(itemId);
        else store.Dismiss(itemId);
    });

    public Task SetItemDispositionAsync(string itemId, AcademicItemDisposition disposition) => ChangeAsync(store =>
        store.SetItemDisposition(itemId, disposition, _snapshot.UnrelatedItems?.GetValueOrDefault(itemId)));

    public Task SetParticipationAsync(string itemId, bool participate) => ChangeAsync(store =>
        store.SetParticipation(itemId, participate, _snapshot.UnrelatedItems?.ContainsKey(itemId) == true));

    public Task SetRegistrationSessionAsync(string itemId, AcademicRegistrationSession session, bool selected) => ChangeAsync(store =>
        store.SetRegistrationSession(itemId, session, selected, _groupIds));

    public Task RestoreReadItemAsync(string itemId) => ChangeAsync(store => store.RestoreReadItem(itemId));

    public Task AcknowledgeScheduleUpdateAsync(string itemId, string key) =>
        ChangeAsync(store => store.AcknowledgeScheduleUpdate(itemId, key, _groupIds));

    public Task AcknowledgeUserScheduleUpdateAsync(string itemId, string key) =>
        ChangeAsync(store => store.AcknowledgeUserScheduleUpdate(itemId, key, _groupIds));

    public Task AdoptUserScheduleUpdateAsync(string itemId, string key) =>
        ChangeAsync(store => store.RecordUserChange("采用群里最新时间", () => store.AdoptUserScheduleUpdate(itemId, key, _groupIds)));

    public Task ResolveScheduleProposalAsync(string itemId, string proposalId, bool accept, AcademicDrawerDraft? correction = null) =>
        ChangeAsync(store => store.ResolveScheduleProposal(itemId, proposalId, accept, _groupIds,
            correction is null ? null : new AcademicScheduleCorrection(correction.Title, correction.Date,
                correction.Time, correction.EndTime, correction.Location)));

    public Task PlaceHeldItemAsync(string itemId, DateOnly date, TimeOnly? time) => ChangeAsync(store =>
        store.PlaceHeldItem(itemId, date, time));

    public Task RescheduleWeekItemAsync(string itemId, DateOnly date, TimeOnly? time) => ChangeAsync(store =>
        store.RecordUserChange("调整周历时间", () => store.RescheduleWeekItem(itemId, date, time)));

    public Task DeleteWeekItemAsync(string itemId) => ChangeAsync(store =>
        store.RecordUserChange("删除周历事项", () => store.DeleteWeekItem(itemId)));

    public Task MarkItemUnrelatedAsync(string itemId) => SetItemDispositionAsync(itemId, AcademicItemDisposition.Unrelated);

    public Task DeleteUnrelatedItemAsync(string itemId) => ChangeAsync(store =>
    {
        var item = _snapshot.Workflow?.Items.FirstOrDefault(entry => entry.Id == itemId);
        if (item?.GetDisposition(_snapshot.UnrelatedItems?.ContainsKey(itemId) == true) != AcademicItemDisposition.Unrelated)
            throw new InvalidOperationException("此事项已不在与我无关中，请刷新后再试。");
        store.DeleteUnrelatedItem(itemId);
    });

    public Task KeepItemAsync(string itemId) => SetItemDispositionAsync(itemId, AcademicItemDisposition.Pending);

    public Task AnswerClarificationAsync(string id, string answer) => ChangeAsync(store =>
        store.AnswerClarification(id, answer, _groupIds, DateTimeOffset.UtcNow));

    public Task DismissClarificationAsync(string id) => ChangeAsync(store =>
        store.DismissClarification(id, _groupIds, DateTimeOffset.UtcNow));

    public Task OpenEvidenceAsync(AcademicSource source) => _openEvidence?.Invoke(source) ??
        Unavailable("回放保留事项中的原文摘录，可在「详情与来源」中查看。");

    public Task RefreshAsync() => Task.CompletedTask;
    public Task ClearPendingQueueAsync() => Task.CompletedTask;
    public Task EnableAsync(IReadOnlyList<string> groupIds) => Unavailable();
    public Task EnableCommunityAsync(IReadOnlyList<string> groupIds) => Unavailable();
    public Task SetPausedAsync(bool paused) => Unavailable();
    public Task ImportPreviewAsync() => Unavailable();
    public Task RetryAsync() => Unavailable();
    public Task RecheckItemAsync(string itemId) => Unavailable("回放保留本轮模型的提炼结果，可根据原文验证事项。");
    public Task<AcademicProfileDiscovery?> DiscoverProfileAsync() => Task.FromResult<AcademicProfileDiscovery?>(null);
    public Task SaveProfileAsync(AcademicProfile profile) => Unavailable();

    private static Task Unavailable(string message = "这是回放验收窗口。后台读取和记忆设置请在工作台管理。") =>
        Task.FromException(new InvalidOperationException(message));

    private Task ChangeAsync(Action<AcademicWorkflowStore> action) => Task.Run(() =>
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            action(_store);
            _snapshot = ReadSnapshot();
        }
        Changed?.Invoke();
    });

    private AcademicDrawerSnapshot ReadSnapshot()
    {
        var workflow = _store.Snapshot();
        var unrelated = workflow.Items.Where(item => _unrelatedReasons.ContainsKey(item.Id) &&
                item.GetDisposition(autoUnrelated: true) == AcademicItemDisposition.Unrelated)
            .ToDictionary(item => item.Id, item => _unrelatedReasons[item.Id], StringComparer.Ordinal);
        return new(workflow, [], "回放结果已载入。", CanEnable: false, UnrelatedItems: unrelated)
        {
            AllVisibleGroups = _groups,
            Clarifications = _store.ReadClarifications(_groupIds)
        };
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _archive.Dispose();
        }
    }
}
