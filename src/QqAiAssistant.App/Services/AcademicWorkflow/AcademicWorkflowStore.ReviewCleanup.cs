namespace QqAiAssistant.App.Services.AcademicWorkflow;

public sealed partial class AcademicWorkflowStore
{
    internal int DismissReviewsBefore(DateTimeOffset cutoffExclusiveUtc, IReadOnlySet<string> visibleGroups,
        IReadOnlySet<string>? excludedItemIds = null)
    {
        if (cutoffExclusiveUtc == default) throw new ArgumentOutOfRangeException(nameof(cutoffExclusiveUtc));
        ArgumentNullException.ThrowIfNull(visibleGroups);
        lock (_sync)
        {
            // A new corroborating notice keeps an item in review, even if its first notice is old.
            // Ignore only the current visible review queue; preserve archived messages and user work.
            var targets = _state.Items.Where(item => item.Status == AcademicItemStatus.Review && item.GetDisposition() == AcademicItemDisposition.Pending &&
                excludedItemIds?.Contains(item.Id) != true &&
                !item.IsCompleted && !item.IsManual && item.Timetable is null && item.Sources.Count > 0 &&
                item.Sources.Any(source => visibleGroups.Contains(source.GroupId)) &&
                item.Sources.All(source => source.SentAtUtc != default && source.SentAtUtc < cutoffExclusiveUtc))
                .ToArray();
            if (targets.Length == 0) return 0;
            var ids = targets.Select(item => item.Id).ToHashSet(StringComparer.Ordinal);
            var state = _state with
            {
                Items = _state.Items.Select(item => ids.Contains(item.Id)
                    ? item with { Status = AcademicItemStatus.Dismissed } : item).ToArray()
            };
            foreach (var item in targets)
                state = WithFeedback(state, item, AcademicFeedbackAction.Ignored,
                    reason: "按用户指定的消息发送时间批量清理旧待确认，仅忽略本次事项。", isBulk: true);
            Persist(state);
            return targets.Length;
        }
    }
}
