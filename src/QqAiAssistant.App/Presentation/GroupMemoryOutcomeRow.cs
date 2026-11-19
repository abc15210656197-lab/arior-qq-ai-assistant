namespace QqAiAssistant.App.Presentation;

internal enum GroupMemoryOutcome { Complete, Unchanged, Failed, Running, Queued, Checkpoint, Pending }

internal sealed record GroupMemoryOutcomeRow(string GroupId, string Name, GroupMemoryOutcome Outcome, string Detail)
{
    public string Label => Describe(Outcome);

    internal static string Describe(GroupMemoryOutcome outcome) => outcome switch
    {
        GroupMemoryOutcome.Complete => "成功",
        GroupMemoryOutcome.Unchanged => "无新增",
        GroupMemoryOutcome.Failed => "失败",
        GroupMemoryOutcome.Running => "整理中",
        GroupMemoryOutcome.Queued => "排队中",
        GroupMemoryOutcome.Checkpoint => "可续跑",
        _ => "待处理"
    };

    internal static GroupMemoryOutcomeRow[] FromSnapshot(AcademicDrawerSnapshot snapshot)
    {
        var summaries = snapshot.GroupBackgrounds.ToDictionary(group => group.GroupId, StringComparer.Ordinal);
        var outcomes = snapshot.GroupBackgroundOutcomes.ToDictionary(group => group.GroupId, StringComparer.Ordinal);
        var activity = snapshot.GroupBackgroundActivity;
        var active = activity?.ActiveGroups.ToDictionary(group => group.GroupId, StringComparer.Ordinal);
        var currentRun = snapshot.IsBuildingGroupBackgrounds && activity is { Finished: null, TargetGroupIds.Count: > 0 } ? activity : null;
        var groups = currentRun is null ? snapshot.AllVisibleGroups : snapshot.AllVisibleGroups.Where(group => currentRun.TargetGroupIds.Contains(group.Id));
        return groups.Select(group =>
        {
            var summary = summaries.GetValueOrDefault(group.Id);
            var saved = outcomes.GetValueOrDefault(group.Id);
            var progress = saved?.Progress;
            var failure = saved?.Failure;
            var complete = summary is { IsComplete: true };
            var unchanged = complete && (progress?.Unchanged == true || activity?.UnchangedGroupIds.Contains(group.Id) == true);
            var hasNewProgress = progress is not null && (!complete || !unchanged && progress.RunId != summary!.RunId);
            var detail = progress is { } checkpoint
                ? $"已保存{(checkpoint.BaselineSnapshotId is null ? "进度" : "新增进度")} {checkpoint.ReadMessages:N0} 条" +
                    (checkpoint.FinishedReading ? " · 待合并" : "")
                : "已有阅读记录";
            if (active?.GetValueOrDefault(group.Id) is { } work)
                return new GroupMemoryOutcomeRow(group.Id, group.Name, GroupMemoryOutcome.Running, work.Stage);
            if (currentRun is not null && !currentRun.CompletedGroupIds.Contains(group.Id) && !currentRun.FailedGroupIds.Contains(group.Id))
                return new GroupMemoryOutcomeRow(group.Id, group.Name, GroupMemoryOutcome.Queued,
                    complete ? "上次总结可查看" : "等待可用名额");
            if (failure is not null && (!complete || hasNewProgress || failure.RunId != summary!.RunId))
                return new GroupMemoryOutcomeRow(group.Id, group.Name, GroupMemoryOutcome.Failed,
                    failure.Reason + (complete ? " · 上次总结可查看" : ""));
            if (unchanged)
                return new GroupMemoryOutcomeRow(group.Id, group.Name, GroupMemoryOutcome.Unchanged, "没有新增消息 · 沿用上次记忆");
            if (complete && !hasNewProgress)
            {
                var summaryDetail = summary!.LastUpdateNewMessages is { } added
                    ? $"新增 {added:N0} 条 · 累计已整理 {summary.ReadMessageCount:N0} 条"
                    : (summary.CoverageStartUtc is not null ? "最近一周 · " : "全部归档 · ") +
                        (summary.ReadMessageCount == 0 ? "此范围没有归档消息" : $"已生成总结 · {summary.ReadMessageCount:N0} 条消息");
                return new GroupMemoryOutcomeRow(group.Id, group.Name, GroupMemoryOutcome.Complete, summaryDetail);
            }
            if (progress is not null || summary is not null)
                return new GroupMemoryOutcomeRow(group.Id, group.Name, GroupMemoryOutcome.Checkpoint,
                    detail + (complete ? " · 上次总结可查看" : ""));
            return new GroupMemoryOutcomeRow(group.Id, group.Name, GroupMemoryOutcome.Pending, "暂无整理记录");
        }).ToArray();
    }
}
