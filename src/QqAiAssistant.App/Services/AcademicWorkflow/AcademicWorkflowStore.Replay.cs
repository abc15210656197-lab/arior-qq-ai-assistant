using System.IO;
using System.Text.Json;
using QqAiAssistant.Platform.Windows.Storage;

namespace QqAiAssistant.App.Services.AcademicWorkflow;

public sealed partial class AcademicWorkflowStore
{
    // A group can have both kinds of source in a historical capture even though its live reading rules are exclusive.
    private IReadOnlySet<(string GroupId, bool IsCommunity)>? _replaySourceRoles;

    internal static AcademicWorkflowStore OpenReplay(EncryptedMessageArchive archive, string accountId,
        IReadOnlyList<AcademicItem> items, IReadOnlyList<AcademicClarificationQuestion> questions,
        IReadOnlySet<string> groups, IReadOnlyList<AcademicTimetable>? timetables)
    {
        var store = new AcademicWorkflowStore(archive, accountId);
        if (store._previousPayload is not null) return store.RestoreReplaySourceRoles(groups);
        if (items.Count > MaximumItems || items.Any(item => item is null || !ValidIdentifier(item.Id)) ||
            items.Select(item => item.Id).Distinct(StringComparer.Ordinal).Count() != items.Count ||
            questions.Count > MaximumClarificationQuestions)
            throw new InvalidDataException("回放数据中的事项或补充问题记录无效。");

        var state = new AcademicWorkflowState
        {
            Revision = 1,
            PreviewConfirmed = true,
            PreviewSeeded = true,
            GroupIds = groups.Order(StringComparer.Ordinal).ToArray(),
            Items = items.ToArray(),
            Timetables = timetables?.ToArray() ?? []
        };
        var payload = JsonSerializer.Serialize(state, JsonOptions);
        _ = ReadState(payload);

        // Clarification IDs are bound to the replay account, while the captured content and state stay intact.
        var seededQuestions = questions.Select(question => question with
        {
            Id = store.ClarificationId(question.Source.GroupId, question.Topic, question.SubjectKey)
        }).ToArray();
        if (seededQuestions.Select(question => question.Id).Distinct(StringComparer.Ordinal).Count() != seededQuestions.Length)
            throw new InvalidDataException("回放数据包含重复的补充问题。");
        store.WriteClarificationState(archive.ReadAcademicClarificationState(accountId), seededQuestions);
        _ = store.ReadClarifications(groups);
        archive.WriteAcademicWorkflowState(accountId, null, payload, [], []);
        return new AcademicWorkflowStore(archive, accountId).RestoreReplaySourceRoles(groups);
    }

    private AcademicWorkflowStore RestoreReplaySourceRoles(IReadOnlySet<string> visibleGroups)
    {
        _replaySourceRoles = _state.Items.SelectMany(item => item.Sources)
            .Where(source => visibleGroups.Contains(source.GroupId))
            .Select(source => (source.GroupId, source.IsCommunity)).ToHashSet();
        return this;
    }
}
