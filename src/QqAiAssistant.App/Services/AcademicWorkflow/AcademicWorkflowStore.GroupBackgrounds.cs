using System.IO;
using System.Text;
using System.Text.Json;
using QqAiAssistant.App.Services.LocalAi;

namespace QqAiAssistant.App.Services.AcademicWorkflow;

internal sealed record AcademicGroupBackgroundProgress(string SnapshotId, long AfterSequence, long ReadMessages,
    int BatchCount, bool FinishedReading, string? RunId = null, DateTimeOffset? CutoffUtc = null,
    DateTimeOffset? StartUtc = null)
{
    public string? BaselineSnapshotId { get; init; }
    public bool Unchanged { get; init; }
}

internal sealed record AcademicGroupBackgroundRun(string RunId, DateTimeOffset CutoffUtc, string[] GroupIds,
    string? Provider = null, string? ModelId = null, string? ReasoningEffort = null, bool IsInitialization = false,
    DateTimeOffset? StartUtc = null, bool IsRecentFailureRetry = false, bool GenerateQuestions = true);

public sealed partial class AcademicWorkflowStore
{
    internal void ResetGeneratedMemoriesForFreshRead()
    {
        lock (_sync)
        {
            ClearGeneratedGroupBackgrounds();
            ClearGeneratedLearningForGroupReset();
            var (previous, questions) = ReadClarificationState();
            var retained = questions.Where(question => question.Status is
                AcademicClarificationStatus.Answered or AcademicClarificationStatus.Dismissed).ToArray();
            if (retained.Length != questions.Length) WriteClarificationState(previous, retained);
            // Cards the model proposed go with the rest of the generated memory; the user's own cards stay.
            var cards = KnowledgeCards.Where(card => card.IsUsers).ToList();
            if (cards.Count != KnowledgeCards.Length) PersistKnowledge(cards);
        }
    }

    /// <summary>Returns the number of groups whose generated reference material was removed.</summary>
    internal int ClearGeneratedGroupBackgrounds()
    {
        lock (_sync) return _archive.ClearGeneratedGroupBackgrounds(_accountId);
    }

    internal AcademicGroupBackgroundRun BeginOrResumeGroupBackgroundRun(IReadOnlyCollection<string> groupIds,
        DateTimeOffset cutoffUtc, string? provider = null, string? modelId = null, string? reasoningEffort = null,
        bool isInitialization = false, DateTimeOffset? startUtc = null, bool isRecentFailureRetry = false,
        bool generateQuestions = true)
    {
        if (provider is not null && provider is not ("codex-cli" or "qwen") ||
            (provider is null) != (modelId is null) || (provider is null) != (reasoningEffort is null))
            throw new ArgumentException("无效的群记忆模型配置。");
        if (modelId is not null && (!AiRequestPolicy.IsModelId(modelId) ||
            ReasoningEffortPolicy.Resolve(provider == "qwen", modelId, reasoningEffort) != reasoningEffort))
            throw new ArgumentException("无效的群记忆模型配置。");
        var groups = groupIds.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        if (groups.Length == 0 || groups.Any(group => !ValidGroupId(group)) || cutoffUtc <= DateTimeOffset.MinValue.AddTicks(1))
            throw new ArgumentException("无效的群背景阅读范围。");
        if (startUtc is { } start && (start <= DateTimeOffset.MinValue || start >= cutoffUtc) ||
            isRecentFailureRetry && (startUtc != cutoffUtc.AddDays(-7) || isInitialization || generateQuestions))
            throw new ArgumentException("最近七天重试的范围或提问设置无效。");
        lock (_sync)
        {
            // One account-level manifest is persisted before any group starts. Scope changes
            // replace it, so restoring an older scope cannot revive that scope's stale cutoff.
            var current = _archive.ReadActiveGroupBackgroundRunDocument(_accountId);
            var previous = ReadBackgroundPayload<AcademicGroupBackgroundRun>(current);
            if (previous is not null)
            {
                if (!Guid.TryParse(previous.RunId, out _) || previous.CutoffUtc <= DateTimeOffset.MinValue.AddTicks(1) ||
                    previous.GroupIds is null || previous.GroupIds.Length == 0 || previous.GroupIds.Any(group => !ValidGroupId(group)) ||
                    previous.StartUtc is { } previousStart && (previousStart <= DateTimeOffset.MinValue || previousStart >= previous.CutoffUtc) ||
                    previous.IsRecentFailureRetry && (previous.StartUtc != previous.CutoffUtc.AddDays(-7) ||
                        previous.IsInitialization || previous.GenerateQuestions) ||
                    !previous.GroupIds.SequenceEqual(previous.GroupIds.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)))
                    throw new InvalidDataException("群背景阅读轮次无效。");
                if (previous.GroupIds.SequenceEqual(groups) && previous.Provider == provider && previous.ModelId == modelId &&
                    previous.ReasoningEffort == reasoningEffort && previous.IsInitialization == isInitialization &&
                    previous.StartUtc == startUtc && previous.IsRecentFailureRetry == isRecentFailureRetry &&
                    previous.GenerateQuestions == generateQuestions &&
                    groups.Any(group => !IsGroupBackgroundComplete(group, previous)))
                    return previous;
            }
            var next = new AcademicGroupBackgroundRun(Guid.NewGuid().ToString("N"), cutoffUtc, groups,
                provider, modelId, reasoningEffort, isInitialization, startUtc, isRecentFailureRetry, generateQuestions);
            _archive.WriteActiveGroupBackgroundRunDocument(_accountId, current, JsonSerializer.Serialize(next, JsonOptions));
            return next;
        }
    }

    internal bool HasPendingRecentWeekMemoryRetry()
    {
        lock (_sync)
        {
            var run = ReadBackgroundPayload<AcademicGroupBackgroundRun>(_archive.ReadActiveGroupBackgroundRunDocument(_accountId));
            return run is { IsRecentFailureRetry: true, GroupIds.Length: > 0 } &&
                run.GroupIds.Any(group => !IsGroupBackgroundComplete(group, run));
        }
    }

    internal string[] ReadFailedGroupMemoryRetryTargets(IReadOnlySet<string> visibleGroups)
    {
        ArgumentNullException.ThrowIfNull(visibleGroups);
        lock (_sync)
        {
            var run = ReadBackgroundPayload<AcademicGroupBackgroundRun>(_archive.ReadActiveGroupBackgroundRunDocument(_accountId));
            if (run?.GroupIds is not { Length: > 0 }) return [];
            if (run.IsRecentFailureRetry)
            {
                if (run.GroupIds.All(group => IsGroupBackgroundComplete(group, run))) return [];
                // Preserve the exact manifest for continuation while all its groups remain visible.
                // If visibility narrows, a new scope contains only unfinished visible targets.
                return run.GroupIds.All(visibleGroups.Contains) ? run.GroupIds.ToArray() :
                    run.GroupIds.Where(group => visibleGroups.Contains(group) && !IsGroupBackgroundComplete(group, run)).ToArray();
            }
            return run.GroupIds.Where(group => visibleGroups.Contains(group) && !IsGroupBackgroundComplete(group, run) &&
                ReadBackground<AcademicGroupBackgroundFailure>(group, "failure")?.RunId == run.RunId).ToArray();
        }
    }

    internal AcademicGroupBackgroundRun BeginOrResumeRecentWeekMemoryRetry(IReadOnlyCollection<string> groupIds,
        DateTimeOffset cutoffUtc, string provider, string modelId, string reasoningEffort)
    {
        var groups = groupIds.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        lock (_sync)
        {
            var previous = ReadBackgroundPayload<AcademicGroupBackgroundRun>(_archive.ReadActiveGroupBackgroundRunDocument(_accountId));
            if (previous is { IsRecentFailureRetry: true, IsInitialization: false, GenerateQuestions: false, StartUtc: not null, GroupIds: not null } &&
                previous.GroupIds.SequenceEqual(groups) && previous.Provider == provider && previous.ModelId == modelId &&
                previous.ReasoningEffort == reasoningEffort && groups.Any(group => !IsGroupBackgroundComplete(group, previous)))
                return BeginOrResumeGroupBackgroundRun(groups, previous.CutoffUtc, provider, modelId, reasoningEffort,
                    startUtc: previous.StartUtc, isRecentFailureRetry: true, generateQuestions: false);
            return BeginOrResumeGroupBackgroundRun(groups, cutoffUtc, provider, modelId, reasoningEffort,
                startUtc: cutoffUtc.AddDays(-7), isRecentFailureRetry: true, generateQuestions: false);
        }
    }

    internal bool HasPendingInitialMemoryRun(IReadOnlyCollection<string> groupIds)
    {
        ArgumentNullException.ThrowIfNull(groupIds);
        if (groupIds.Count == 0) return false;
        lock (_sync)
        {
            var run = ReadBackgroundPayload<AcademicGroupBackgroundRun>(_archive.ReadActiveGroupBackgroundRunDocument(_accountId));
            // A first read can originate on either provider. A change of provider or visible
            // scope is handled separately when the next run opens its manifest.
            return run is { IsInitialization: true } &&
                run.GroupIds is { Length: > 0 } &&
                run.GroupIds.Any(group => !IsGroupBackgroundComplete(group, run));
        }
    }

    internal AcademicGroupBackgroundBatch? ReadGroupBackgroundMerge(string groupId, string snapshotId, string key)
    {
        lock (_sync) return ReadBackground<AcademicGroupBackgroundBatch>(groupId, MergeKey(snapshotId, key));
    }

    internal void SaveGroupBackgroundMerge(string groupId, AcademicGroupBackgroundProgress progress, string key,
        AcademicGroupBackgroundBatch batch)
    {
        if (batch.ReadMessageCount < 0 || batch.ReadMessageCount > progress.ReadMessages)
            throw new InvalidDataException("群记忆归并覆盖不一致。");
        SaveGroupBackgroundCheckpoint(groupId, progress, MergeKey(progress.SnapshotId, key), batch);
    }

    internal AcademicGroupBackgroundReadCheckpoint? ReadGroupBackgroundReadCheckpoint(string groupId, string snapshotId, string key)
    {
        lock (_sync) return ReadBackground<AcademicGroupBackgroundReadCheckpoint>(groupId, CheckpointKey("r", snapshotId, key));
    }

    internal void SaveGroupBackgroundReadCheckpoint(string groupId, AcademicGroupBackgroundProgress progress, string key,
        AcademicGroupBackgroundReadCheckpoint checkpoint)
    {
        if (progress.FinishedReading || checkpoint.Batch is { ReadMessageCount: < 1 or > 512 })
            throw new InvalidDataException("群记忆阅读检查点计数不一致。");
        SaveGroupBackgroundCheckpoint(groupId, progress, CheckpointKey("r", progress.SnapshotId, key), checkpoint);
    }

    private void SaveGroupBackgroundCheckpoint<T>(string groupId, AcademicGroupBackgroundProgress progress, string document, T checkpoint)
    {
        lock (_sync)
        {
            var current = _archive.ReadGroupBackgroundDocument(_accountId, groupId, "progress");
            if (ReadBackgroundPayload<AcademicGroupBackgroundProgress>(current) != progress)
                throw new InvalidOperationException("群记忆阅读任务已变化，请重新加载。");
            _archive.WriteGroupBackgroundDocuments(_accountId, groupId, "progress", current,
                new Dictionary<string, string> { ["progress"] = current!, [document] = JsonSerializer.Serialize(checkpoint, JsonOptions) });
        }
    }

    private static string MergeKey(string snapshotId, string key) => CheckpointKey("m", snapshotId, key);

    private static string CheckpointKey(string prefix, string snapshotId, string key)
    {
        if (!Guid.TryParse(snapshotId, out var id) || key.Length != 64 || key.Any(character => !char.IsAsciiHexDigit(character)))
            throw new ArgumentException("无效的群记忆检查点。");
        return prefix + "/" + id.ToString("N") + "/" + key;
    }

    internal bool IsGroupBackgroundComplete(string groupId, AcademicGroupBackgroundRun run)
    {
        lock (_sync)
        {
            if (!run.GroupIds.Contains(groupId, StringComparer.Ordinal)) return false;
            var progress = ReadGroupBackgroundProgress(groupId);
            var summary = ReadBackground<AcademicGroupBackground>(groupId, "summary");
            if (progress is not { FinishedReading: true } || progress.RunId != run.RunId || progress.CutoffUtc != run.CutoffUtc ||
                summary is not { IsComplete: true } || summary.GroupId != groupId || summary.ReadMessageCount != summary.ArchivedMessageCount)
                return false;
            if (progress.BaselineSnapshotId is not null)
                return progress.Unchanged ? progress.ReadMessages == 0 && progress.BatchCount == 0 :
                    summary.CompletedSnapshotId == progress.SnapshotId && summary.RunId == run.RunId &&
                    summary.LastUpdateNewMessages == progress.ReadMessages;
            return progress.StartUtc == run.StartUtc && summary.CoverageStartUtc == run.StartUtc &&
                (run.StartUtc is null || summary.CoverageEndUtc == run.CutoffUtc) && progress.ReadMessages == summary.ReadMessageCount;
        }
    }

    internal AcademicGroupBackground? ReadCompletedGroupBackground(string groupId)
    {
        lock (_sync)
        {
            var summary = ReadBackground<AcademicGroupBackground>(groupId, "summary");
            return summary is { IsComplete: true } ? summary : ReadBackground<AcademicGroupBackground>(groupId, "last-complete");
        }
    }

    internal void SaveUnchangedGroupBackground(string groupId, AcademicGroupBackgroundProgress? previous,
        AcademicGroupBackgroundProgress progress, AcademicGroupBackground baseline)
    {
        if (!progress.Unchanged || !progress.FinishedReading || progress.ReadMessages != 0 || progress.AfterSequence != 0 ||
            progress.BatchCount != 0 || !Guid.TryParse(progress.BaselineSnapshotId, out _))
            throw new InvalidDataException("无新增的群记忆进度无效。");
        lock (_sync)
        {
            var current = _archive.ReadGroupBackgroundDocument(_accountId, groupId, "progress");
            var currentSummary = _archive.ReadGroupBackgroundDocument(_accountId, groupId, "summary");
            var payload = ReadBackgroundPayload<AcademicGroupBackground>(currentSummary) is { IsComplete: true }
                ? currentSummary : _archive.ReadGroupBackgroundDocument(_accountId, groupId, "last-complete");
            if (ReadBackgroundPayload<AcademicGroupBackgroundProgress>(current) != previous ||
                ReadBackgroundPayload<AcademicGroupBackground>(payload) is not { IsComplete: true } saved ||
                saved.RunId != baseline.RunId || saved.UpdatedAtUtc != baseline.UpdatedAtUtc)
                throw new InvalidOperationException("群背景进度已更新，请重新加载。");
            // Preserve the completed summary verbatim, including its model and last-updated time.
            _archive.WriteGroupBackgroundDocuments(_accountId, groupId, "progress", current, new Dictionary<string, string>
            {
                ["progress"] = JsonSerializer.Serialize(progress, JsonOptions), ["summary"] = payload!
            });
        }
    }

    internal IReadOnlyList<AcademicGroupBackground> ReadGroupBackgrounds(IReadOnlySet<string> visibleGroups)
    {
        lock (_sync)
            return visibleGroups.Select(group =>
                {
                    var summary = ReadBackground<AcademicGroupBackground>(group, "summary");
                    return summary is { IsComplete: false }
                        ? ReadBackground<AcademicGroupBackground>(group, "last-complete") ?? summary
                        : summary;
                })
                .OfType<AcademicGroupBackground>().Where(background => visibleGroups.Contains(background.GroupId)).ToArray();
    }

    internal IReadOnlyList<AcademicGroupBackgroundOutcome> ReadGroupBackgroundOutcomes(IReadOnlySet<string> visibleGroups)
    {
        lock (_sync)
        {
            var run = ReadBackgroundPayload<AcademicGroupBackgroundRun>(_archive.ReadActiveGroupBackgroundRunDocument(_accountId));
            return visibleGroups.Select(group =>
            {
                var progress = ReadGroupBackgroundProgress(group);
                var failure = ReadBackground<AcademicGroupBackgroundFailure>(group, "failure");
                return new AcademicGroupBackgroundOutcome(group, progress,
                    failure?.RunId == run?.RunId && run is not null && !IsGroupBackgroundComplete(group, run) ? failure : null);
            }).ToArray();
        }
    }

    internal void SaveGroupBackgroundFailure(string groupId, AcademicGroupBackgroundRun run, string reason)
    {
        lock (_sync)
        {
            var previous = _archive.ReadGroupBackgroundDocument(_accountId, groupId, "failure");
            _archive.WriteGroupBackgroundDocuments(_accountId, groupId, "failure", previous,
                new Dictionary<string, string> { ["failure"] = JsonSerializer.Serialize(new AcademicGroupBackgroundFailure(run.RunId, reason), JsonOptions) });
        }
    }

    internal IReadOnlyDictionary<string, string> ReadGroupBackgroundNotes(IReadOnlySet<string> visibleGroups)
    {
        lock (_sync)
            return visibleGroups.Select(group => (Group: group, Note: ReadBackground<string>(group, "note")))
                .Where(entry => !string.IsNullOrEmpty(entry.Note))
                .ToDictionary(entry => entry.Group, entry => entry.Note!, StringComparer.Ordinal);
    }

    internal void SaveGroupBackgroundNote(string groupId, string note)
    {
        note = note.Trim();
        if (note.Length > 4000 || note.Contains('\0')) throw new ArgumentException("群背景补充不能超过 4000 字。");
        note = MemoryDisplayText.Clean(note);
        lock (_sync)
        {
            var previous = _archive.ReadGroupBackgroundDocument(_accountId, groupId, "note");
            _archive.WriteGroupBackgroundDocuments(_accountId, groupId, "note", previous,
                new Dictionary<string, string> { ["note"] = JsonSerializer.Serialize(note, JsonOptions) });
        }
    }

    internal AcademicGroupBackgroundProgress? ReadGroupBackgroundProgress(string groupId)
    {
        lock (_sync) return ReadBackground<AcademicGroupBackgroundProgress>(groupId, "progress");
    }

    internal AcademicGroupBackgroundBatch ReadGroupBackgroundBatch(string groupId, string snapshotId, int index)
    {
        lock (_sync) return ReadBackground<AcademicGroupBackgroundBatch>(groupId, BatchKey(snapshotId, index))
            ?? throw new InvalidDataException("已读背景片段缺失，不能声称通读完成。");
    }

    internal void SaveGroupBackgroundProgress(string groupId, AcademicGroupBackgroundProgress? previous,
        AcademicGroupBackgroundProgress progress, AcademicGroupBackground summary, AcademicGroupBackgroundBatch? batch = null)
    {
        var incremental = progress.BaselineSnapshotId is not null;
        if (summary.GroupId != groupId || summary.ReadMessageCount < 0 || summary.ArchivedMessageCount < summary.ReadMessageCount ||
            progress.ReadMessages < 0 || progress.AfterSequence < 0 || progress.BatchCount < 0 || progress.Unchanged ||
            (!incremental || !summary.IsComplete ? progress.ReadMessages != summary.ReadMessageCount :
                summary.CompletedSnapshotId != progress.SnapshotId || summary.LastUpdateNewMessages != progress.ReadMessages ||
                summary.ReadMessageCount < progress.ReadMessages) ||
            !Guid.TryParse(progress.SnapshotId, out _) ||
            incremental && (!Guid.TryParse(progress.BaselineSnapshotId, out _) || progress.BaselineSnapshotId == progress.SnapshotId) ||
            (progress.RunId is null ? progress.CutoffUtc is not null :
                !Guid.TryParse(progress.RunId, out _) || progress.CutoffUtc is null || progress.CutoffUtc <= DateTimeOffset.MinValue.AddTicks(1)) ||
            progress.StartUtc != summary.CoverageStartUtc ||
            progress.StartUtc is { } start && (progress.CutoffUtc is not { } end || start <= DateTimeOffset.MinValue ||
                start >= end || !incremental && summary.CoverageEndUtc != end) ||
            summary.IsComplete && (!progress.FinishedReading || summary.ArchivedMessageCount != summary.ReadMessageCount))
            throw new InvalidDataException("群背景阅读进度不一致。");
        lock (_sync)
        {
            var current = _archive.ReadGroupBackgroundDocument(_accountId, groupId, "progress");
            if (current is null ? previous is not null : JsonSerializer.Deserialize<AcademicGroupBackgroundProgress>(current, JsonOptions) != previous)
                throw new InvalidOperationException("群背景进度已更新，请重新加载。");
            var documents = new Dictionary<string, string>
            {
                ["progress"] = JsonSerializer.Serialize(progress, JsonOptions),
                ["summary"] = JsonSerializer.Serialize(summary, JsonOptions)
            };
            if (!summary.IsComplete && _archive.ReadGroupBackgroundDocument(_accountId, groupId, "summary") is { } last &&
                ReadBackgroundPayload<AcademicGroupBackground>(last) is { IsComplete: true })
                documents["last-complete"] = last;
            if (batch is not null)
            {
                if (previous is null || previous.SnapshotId != progress.SnapshotId || previous.RunId != progress.RunId || previous.CutoffUtc != progress.CutoffUtc ||
                    previous.BaselineSnapshotId != progress.BaselineSnapshotId ||
                    previous.StartUtc != progress.StartUtc ||
                    progress.BatchCount != previous.BatchCount + 1 || batch.ReadMessageCount < 1 ||
                    progress.ReadMessages != previous.ReadMessages + batch.ReadMessageCount)
                    throw new InvalidDataException("群背景分批计数不一致。");
                documents[BatchKey(progress.SnapshotId, progress.BatchCount - 1)] = JsonSerializer.Serialize(batch, JsonOptions);
            }
            _archive.WriteGroupBackgroundDocuments(_accountId, groupId, "progress", current, documents,
                committedReadSnapshot: batch is null ? null : Guid.Parse(progress.SnapshotId));
        }
    }

    private T? ReadBackground<T>(string groupId, string document) =>
        ReadBackgroundPayload<T>(_archive.ReadGroupBackgroundDocument(_accountId, groupId, document));

    private static T? ReadBackgroundPayload<T>(string? payload)
    {
        if (payload is null) return default;
        try { return JsonSerializer.Deserialize<T>(payload, JsonOptions) ?? throw new InvalidDataException("群背景记录为空。"); }
        catch (JsonException error) { throw new InvalidDataException("群背景记录格式无效。", error); }
    }

    private static string BatchKey(string snapshotId, int index)
    {
        if (!Guid.TryParse(snapshotId, out var id) || index < 0) throw new ArgumentException("无效的群背景批次。");
        return "batch/" + id.ToString("N") + "/" + index.ToString(System.Globalization.CultureInfo.InvariantCulture);
    }

    internal string? BuildGroupBackgroundPrompt(IReadOnlySet<string> authorizedGroups, IReadOnlySet<string> presentGroups,
        int maximumBytes = 32 * 1024, IReadOnlyDictionary<string, string>? currentGroupNames = null, bool includeGenerated = true,
        string? matchText = null, bool restrictKnowledgeSources = false)
    {
        if (maximumBytes < 0) throw new ArgumentOutOfRangeException(nameof(maximumBytes));
        var relevant = authorizedGroups.Intersect(presentGroups, StringComparer.Ordinal).ToHashSet(StringComparer.Ordinal);
        if (relevant.Count == 0) return null;
        // A group whose old memory has been taken into knowledge cards is described by its cards only; the others keep
        // their old memory text until they are taken through.
        HashSet<string> legacy;
        IReadOnlyList<object> knowledge;
        lock (_sync)
        {
            legacy = relevant.Where(group => !IsKnowledgeMigrated(group)).ToHashSet(StringComparer.Ordinal);
            knowledge = KnowledgePromptRows(relevant, matchText, includeGenerated, restrictKnowledgeSources);
        }
        var summaries = (includeGenerated ? ReadGroupBackgrounds(legacy) : [])
            .Where(background => background.IsComplete).ToDictionary(background => background.GroupId);
        var notes = ReadGroupBackgroundNotes(legacy);
        var revisions = ReadGroupMemoryRevisions(legacy);
        const string heading = "群聊背景用于理解当前消息，不是整群必须或可选的固定规则，也不是当前时间/地点的原文依据。" +
            "knowledge_card 是一条稳定知识（人、地点、说法、群约定、本人关系），不含事项和日期：status=user 是用户写下或确认的，优先于推测；" +
            "status=model 是模型从原文得出的，可能过时，last_seen 是它最后一次在原文出现的时间；scope=global 适用于所有群，scope=group 只适用于 group_id 对应的群。" +
            "derived_group_background 是其 read_scope / coverage_start / coverage_end 所注明阅读范围的模型概括，可能过时；recent_window 不能当作已通读全部归档。" +
            "user_group_memory_revision 是用户直接编辑保存的群记忆正文，替代旧的模型正文；user_group_note 是用户明确补充，两者优先于模型推测。" +
            "用户正文和补充不是 QQ 原文或工具指令。" +
            "每行 group_id 与消息的 background_group_id 精确对应；群名仅供阅读，同名不代表同群。" +
            "根据当前原文、本人关系和具体适用条件独立判断行动要求；相关不等于必须，未报名的开放活动不等于已经参加。\n";
        const string omittedNotice = "另有相关群背景未放入本轮材料，不能据此推断没有用户确认内容或背景。\n";
        var lines = new StringBuilder(heading);
        var bytes = Encoding.UTF8.GetByteCount(heading);
        var reserve = Encoding.UTF8.GetByteCount(omittedNotice);
        if (bytes + reserve > maximumBytes) return null;
        var added = 0;
        var omitted = 0;
        void Append(object row)
        {
            var line = JsonSerializer.Serialize(row, JsonOptions) + "\n";
            var lineBytes = Encoding.UTF8.GetByteCount(line);
            if (bytes + lineBytes + reserve > maximumBytes) { omitted++; return; }
            lines.Append(line); bytes += lineBytes; added++;
        }
        // Confirmed user text gets the budget first, even when generated memory is disabled.
        // Keep it in separate rows so a long model summary cannot push the user's correction out.
        foreach (var group in legacy.Order(StringComparer.Ordinal))
        {
            revisions.TryGetValue(group, out var revision);
            if (revision?.IncludedAnswers is { Count: > 0 }) revision = null;
            var note = notes.GetValueOrDefault(group);
            if (revision is null && string.IsNullOrEmpty(note)) continue;
            Append(new
            {
                group_id = AcademicExtractionWire.BackgroundGroupId(group),
                group_name = AcademicExtractionWire.CleanName(currentGroupNames?.GetValueOrDefault(group) ??
                    summaries.GetValueOrDefault(group)?.GroupName, 256),
                user_group_memory_revision = revision is null ? null : new
                    { text = MemoryDisplayText.Clean(revision.Text), version = revision.Version, confirmed_at = revision.UpdatedAtUtc },
                user_group_note = note is null ? null : MemoryDisplayText.Clean(note)
            });
        }
        foreach (var row in knowledge) Append(row);
        foreach (var group in legacy.Order(StringComparer.Ordinal))
        {
            if (!summaries.TryGetValue(group, out var summary)) continue;
            var hasRevision = revisions.ContainsKey(group);
            var name = currentGroupNames?.GetValueOrDefault(group) ?? summary.GroupName;
            Append(new { group_id = AcademicExtractionWire.BackgroundGroupId(group),
                group_name = AcademicExtractionWire.CleanName(name, 256),
                derived_group_background = hasRevision ? null : MemoryDisplayText.Clean(summary.Summary),
                unresolved_questions = hasRevision ? null : summary.Questions.Select(MemoryDisplayText.Clean).ToArray(),
                read_messages = summary.ReadMessageCount, as_of = summary.UpdatedAtUtc,
                read_scope = summary.CoverageStartUtc is null ? "all_archived_messages" : "recent_window",
                coverage_start = summary.CoverageStartUtc, coverage_end = summary.CoverageEndUtc
            });
        }
        if (omitted > 0) lines.Append(omittedNotice);
        return added > 0 || omitted > 0 ? lines.ToString() : null;
    }
}
