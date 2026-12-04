using System.IO;
using QqAiAssistant.App.Services.LocalAi;
using QqAiAssistant.Contracts.Messages;

namespace QqAiAssistant.App.Services.AcademicWorkflow;

internal sealed partial class AcademicWorkflowController
{
    private const int MaximumResummarySources = 6;

    private async Task<bool> ResummarizeAsync(AcademicWorkflowStore store, string account,
        Dictionary<string, string> allowed, AcademicWorkflowSnapshot snapshot, CancellationToken token, string? workspaceMemory,
        AcademicGroupBackgroundModelSelection? selectedProvider, bool wasRefreshRequested)
    {
        HashSet<string> groups;
        lock (_gate)
        {
            if (_resummaryBlocked) return false;
            groups = allowed.Keys.Concat(_communityGroups.Where(group =>
                snapshot.CommunityGroupIds.Contains(group.Id, StringComparer.Ordinal)).Select(group => group.Id))
                .ToHashSet(StringComparer.Ordinal);
        }
        if (groups.Count == 0) return false;
        var batch = store.GetResummaryBatch(groups, snapshot.AuthorizationVersion, MaximumResummarySources);
        if (batch.Targets.Count == 0) return false;

        var included = new HashSet<string>(StringComparer.Ordinal);
        var notices = new List<AcademicNotice>();
        var anchors = new List<CanonicalMessage?>();
        var characters = 0;
        foreach (var source in batch.Targets.Select(item => item.Source).DistinctBy(source => source.MessageId))
        {
            token.ThrowIfCancellationRequested();
            var message = _session.ReadAcademicSource(account, source);
            var reading = ReadingOptionsFor(source);
            var notice = CreateArchivedNotice(source, message, reading);
            if (notices.Count != 0 && characters + notice.Text.Length > AcademicNoticeExtractor.MaximumBatchCharacters / 2) break;
            included.Add(source.MessageId);
            if (message is null || !HasReadableSource(notice, reading, allowStandaloneFile: true)) continue;
            notices.Add(notice);
            anchors.Add(message);
            characters += notice.Text.Length;
        }

        IReadOnlyDictionary<string, IReadOnlyList<AcademicCandidate>> extracted =
            new Dictionary<string, IReadOnlyList<AcademicCandidate>>(StringComparer.Ordinal);
        var rejected = new HashSet<string>(StringComparer.Ordinal);
        var model = SummaryModel(store.ReadLearningSnapshot().Settings, selectedProvider);
        if (notices.Count > 0)
        {
            if (!await PrepareModelAsync(model, token)) return false;
            token.ThrowIfCancellationRequested();
            SetNotice($"正在按新规则重新整理已提取事项，剩余 {batch.Pending:N0} 项。");
            var groupNames = string.Join("、", notices.Select(notice => notice.Source.GroupName).Distinct(StringComparer.Ordinal));
            using var monitorTrigger = ModelActivityHub.PushTriggerReason(ModelPlanetKind.Academic,
                wasRefreshRequested ? "全面刷新后重新整理已提取事项" : "继续重整已提取事项");
            SetBusy(true, groupNames, $"按新规则重新核对 · 本批 {notices.Count} 条原文 · 剩余 {batch.Pending:N0} 项",
                DateTimeOffset.UtcNow);
            try
            {
                var enabled = snapshot.EnabledAtUtc!.Value;
                await AttachContextAsync(account, enabled, notices, anchors, notices.Select(notice => notice.Source.SentAtUtc < enabled).ToArray(),
                    AcademicNoticeExtractor.MaximumBatchCharacters - Math.Min(characters, AcademicNoticeExtractor.MaximumBatchCharacters / 2),
                    token, allowStandaloneFile: true).ConfigureAwait(false);
                var sourceIds = notices.Select(notice => notice.Source.MessageId).ToArray();
                await AttachMediaAsync(account, enabled.AddDays(-7), notices, token, _batchMediaReadAhead,
                    promoteFileOnly: true, supportsImages: selectedProvider is null || ApiConnection.SupportsImages).ConfigureAwait(false);
                included.ExceptWith(sourceIds.Skip(notices.Count));
                notices.RemoveAll(notice => string.IsNullOrWhiteSpace(notice.Text));
                if (notices.Count > 0)
                    extracted = await ExtractResummaryWithIsolationAsync(notices, Extract, rejected, token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
            catch (Exception error)
            {
                lock (_gate)
                {
                    token.ThrowIfCancellationRequested();
                    if (error is LocalAiException) _modelPrepared = false;
                    _resummaryBlocked = true;
                    _notice = error switch
                    {
                        LocalAiException { Code: "timeout" } => $"{model.ProviderLabel} 单条通知处理超时。原事项已保留，可重试整理。",
                        LocalAiException => $"{model.ProviderLabel} 暂未完成学业重整请求。原事项已保留，可重试整理。",
                        _ => "已提取事项的重新整理暂未完成。原事项已保留，可重试整理。"
                    };
                }
                return false;
            }
            finally { SetBusy(false); }
        }

        var matches = batch.Targets.Where(target => included.Contains(target.Source.MessageId))
            .Select(target => (Target: target, Candidate: FindResummaryCandidate(target,
            extracted.GetValueOrDefault(target.Source.MessageId) ?? []))).ToArray();
        var contested = matches.Where(result => result.Candidate is not null)
            .GroupBy(result => (result.Target.Source.MessageId, result.Candidate))
            .Where(group => group.Skip(1).Any()).Select(group => group.Key).ToHashSet();
        lock (_gate)
        {
            token.ThrowIfCancellationRequested();
            var acceptedSources = store.ApplyResummaryBatch(matches.Select(result => contested.Contains((result.Target.Source.MessageId, result.Candidate))
                ? (result.Target, (AcademicCandidate?)null) : result).ToArray(), snapshot.AuthorizationVersion, rejected,
                notices.Where(notice => !rejected.Contains(notice.Source.MessageId)).ToArray(), extracted);
            SaveClarificationResults(store, extracted, acceptedSources);
            SignalLearning();
            var progress = store.GetResummaryBatch(groups, snapshot.AuthorizationVersion, maximumSources: 1);
            _notice = progress.Pending > 0 ? $"已重新整理 {progress.Updated:N0} 项，剩余 {progress.Pending:N0} 项。" :
                $"旧事项复核结束，更新 {progress.Updated:N0} 项，保留 {progress.Skipped:N0} 项原内容。" +
                (progress.Rejected > 0 ? $"其中 {progress.Rejected:N0} 项的模型输出未通过核验。" : "");
        }
        Changed?.Invoke();
        return true;

        async Task<IReadOnlyDictionary<string, IReadOnlyList<AcademicCandidate>>> Extract(IReadOnlyList<AcademicNotice> part)
        {
            var dynamicMemory = BuildNoticeMemory(store, part);
            var prepared = part.ToList();
            var verification = VerificationOptionsFor(part[0].Source);
            using var checks = UseChecksOf(model, part[0].Source);
            var result = await ExtractWithContextExpansionAsync(account, store, prepared,
                sources => BackgroundLocalAiClient.RunAlongsideChatAsync(model.Client,
                    () => ExtractSavedNoticesAsync(sources, token, workspaceMemory, dynamicMemory, model, verification)),
                token, maximumConcurrentTurns: model.Extractor.MaximumConcurrentAuxiliaryTurns).ConfigureAwait(false);
            foreach (var expanded in prepared)
            {
                var index = notices.FindIndex(notice => notice.Source.MessageId == expanded.Source.MessageId);
                if (index >= 0) notices[index] = expanded;
            }
            return result;
        }
    }

    private static Task<IReadOnlyDictionary<string, IReadOnlyList<AcademicCandidate>>> ExtractSavedNoticesAsync(
        IReadOnlyList<AcademicNotice> notices, CancellationToken token, string? workspaceMemory, string? dynamicMemory,
        AcademicSummaryModel model, (bool VerifyWithProgram, bool VerifyWithAi) verification)
    {
        return notices is [var large] && large.Text.Length > AcademicNoticeExtractor.MaximumBatchCharacters
            ? ExtractNoticeSegmentsAsync(large, Extract, token)
            : Extract(notices);

        Task<IReadOnlyDictionary<string, IReadOnlyList<AcademicCandidate>>> Extract(IReadOnlyList<AcademicNotice> part) =>
            part[0].Source.IsCommunity
                ? model.Extractor.ExtractCommunityAsync(part, token, workspaceMemory, null, dynamicMemory,
                    model.ModelId, model.ReasoningEffort, recheckExisting: true,
                    verifyWithProgram: verification.VerifyWithProgram, verifyWithAi: verification.VerifyWithAi)
                : model.Extractor.ExtractAsync(part, token, workspaceMemory, null, dynamicMemory,
                    model.ModelId, model.ReasoningEffort, recheckExisting: true,
                    verifyWithProgram: verification.VerifyWithProgram, verifyWithAi: verification.VerifyWithAi);
    }

    internal static async Task<IReadOnlyDictionary<string, IReadOnlyList<AcademicCandidate>>> ExtractResummaryWithIsolationAsync(
        IReadOnlyList<AcademicNotice> notices,
        Func<IReadOnlyList<AcademicNotice>, Task<IReadOnlyDictionary<string, IReadOnlyList<AcademicCandidate>>>> extract,
        HashSet<string> rejected, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        try { return await extract(notices); }
        catch (Exception error) when (notices is [var single] && IsRejectedResummaryReply(error))
        {
            token.ThrowIfCancellationRequested();
            rejected.Add(single.Source.MessageId);
            return new Dictionary<string, IReadOnlyList<AcademicCandidate>>(StringComparer.Ordinal);
        }
        catch (Exception error) when (notices.Count > 1 &&
            (IsRejectedResummaryReply(error) || error is LocalAiException { Code: "timeout" }))
        {
            var split = notices.Count / 2;
            var first = await ExtractResummaryWithIsolationAsync(notices.Take(split).ToArray(), extract, rejected, token);
            var second = await ExtractResummaryWithIsolationAsync(notices.Skip(split).ToArray(), extract, rejected, token);
            return AcademicExtractionResult.Merge(first, second);
        }
    }

    private static bool IsRejectedResummaryReply(Exception error) => error is InvalidDataException or
        LocalAiException { Code: "invalid_response" or "empty_response" or "response_too_large" or "unsupported_response" };

    internal static AcademicCandidate? FindResummaryCandidate(AcademicResummaryTarget target,
        IReadOnlyList<AcademicCandidate> candidates)
    {
        var original = target.Original.Value;
        var compatible = candidates.Where(candidate => candidate.Kind == original.Kind && candidate.Change == original.Change &&
            (original.Date is null || candidate.Date is null || original.Date == candidate.Date) &&
            (original.Time is null || candidate.Time is null || original.Time == candidate.Time) &&
            (string.IsNullOrWhiteSpace(original.Course) || string.IsNullOrWhiteSpace(candidate.Course) || original.Course == candidate.Course))
            .ToArray();
        var strong = compatible.Where(candidate => candidate.Title == original.Title ||
            candidate.Evidence.Length >= 12 && original.Evidence.Contains(candidate.Evidence, StringComparison.Ordinal) ||
            original.Evidence.Length >= 12 && candidate.Evidence.Contains(original.Evidence, StringComparison.Ordinal)).ToArray();
        if (strong is [var clear]) return clear;
        // When the old title was a time/location fragment, the exact archived notice may be the only link.
        return strong.Length == 0 && target.IsOnlyItemForSource && candidates.Count == 1 && compatible is [var single]
            ? single : null;
    }
}
