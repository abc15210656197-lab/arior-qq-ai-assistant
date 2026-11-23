using QqAiAssistant.App.Presentation;
using QqAiAssistant.App.Services.AcademicWorkflow;

namespace QqAiAssistant.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    internal event Action? AcademicGroupsChanged;

    internal IReadOnlySet<string> GetIgnoredAcademicGroups() => _groupingPersistenceAvailable
        ? _bulkIgnoredGroupIds.ToHashSet(StringComparer.Ordinal)
        : new HashSet<string>(StringComparer.Ordinal);

    internal IReadOnlyList<AcademicReadingCandidate> GetReadingCandidates() => _groupingPersistenceAvailable
        ? Groups.Where(group => group.IsGroup && !group.IsBulkSelectionIgnored)
            .Select(group => new AcademicReadingCandidate(new(group.GroupId, group.NameAndRemark), CategoryId(group),
                !_pendingGroupingScopeKeys.Contains(group.GroupId), group.IsCurrent && group.HasVerifiedConversation))
            .OrderBy(candidate => candidate.Group.Name, StringComparer.CurrentCulture)
            .ThenBy(candidate => candidate.Group.Id, StringComparer.Ordinal).ToArray()
        : [];

    internal IReadOnlyList<AcademicDrawerGroup> GetBackgroundGroups() => _groupingPersistenceAvailable
        ? Groups.Where(group => group.IsGroup && !group.IsBulkSelectionIgnored)
            .Select(group => new AcademicDrawerGroup(group.GroupId, group.NameAndRemark))
            .OrderBy(group => group.Name, StringComparer.CurrentCulture).ThenBy(group => group.Id, StringComparer.Ordinal).ToArray()
        : [];

    internal IReadOnlyList<AcademicDrawerGroup> GetAcademicGroups() => _groupingPersistenceAvailable
        ? Groups.Where(group => group.IsGroup && !group.IsBulkSelectionIgnored &&
                !_pendingGroupingScopeKeys.Contains(group.GroupId) && CategoryId(group) == "academic")
            .Select(group => new AcademicDrawerGroup(group.GroupId, group.NameAndRemark))
            .OrderBy(group => group.Name, StringComparer.CurrentCulture).ThenBy(group => group.Id, StringComparer.Ordinal)
            .ToArray()
        : [];

    internal IReadOnlyList<AcademicDrawerGroup> GetCommunityAcademicGroups() => _groupingPersistenceAvailable
        ? Groups.Where(group => group.IsGroup && group.IsCurrent && group.HasVerifiedConversation &&
                !group.IsBulkSelectionIgnored && CategoryId(group) != "academic")
            .Select(group => new AcademicDrawerGroup(group.GroupId, group.NameAndRemark))
            .OrderBy(group => group.Name, StringComparer.CurrentCulture).ThenBy(group => group.Id, StringComparer.Ordinal)
            .ToArray()
        : [];
}
