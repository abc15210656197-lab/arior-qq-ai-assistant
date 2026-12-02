using QqAiAssistant.App.Presentation;

namespace QqAiAssistant.App.Services.AcademicWorkflow;

internal sealed partial class AcademicWorkflowController
{
    private AcademicReadingRule[] _readingRules = AcademicReadingRule.Defaults();
    private AcademicReadingCandidate[] _readingCandidates = [];
    private Dictionary<string, AcademicReadingRule> _readingRulesByGroup = new(StringComparer.Ordinal);
    private string _readingRulesContext = Guid.NewGuid().ToString("N");

    /// <summary>Whether a question over these group chats gets the review pass by default, from their rule groups.</summary>
    internal bool ReviewsAnswersFor(IReadOnlyList<(string GroupId, string CategoryId)> groups)
    {
        var rules = Volatile.Read(ref _readingRules);
        return groups.Count == 0 ? rules[^1].ReviewsAnswers :
            groups.Any(group => AcademicReadingRule.For(rules, group.GroupId, group.CategoryId).ReviewsAnswers);
    }

    /// <summary>What summarizing may read for a notice of this source, from its rule group (its mode's defaults if none).</summary>
    internal AcademicReadingOptions ReadingOptionsFor(AcademicSource source)
    {
        lock (_gate)
            return _readingRulesByGroup.GetValueOrDefault(source.GroupId) is { Mode: not AcademicReadingMode.Excluded } rule
                ? rule.Options
                : AcademicReadingOptions.For(source.IsCommunity ? AcademicReadingMode.Community : AcademicReadingMode.Official);
    }

    /// <summary>Whether notice extraction runs local program verification and/or separate AI review for this source.</summary>
    internal (bool VerifyWithProgram, bool VerifyWithAi) VerificationOptionsFor(AcademicSource source)
    {
        lock (_gate)
        {
            if (_readingRulesByGroup.GetValueOrDefault(source.GroupId) is { Mode: not AcademicReadingMode.Excluded } rule)
                return (rule.VerifiesExtractionWithProgram, rule.VerifiesExtractionWithAi);
            var fallback = source.IsCommunity ? AcademicReadingMode.Community : AcademicReadingMode.Official;
            var options = AcademicReadingOptions.For(fallback);
            return (options.EffectiveVerifyWithProgram(fallback), options.EffectiveVerifyWithAi(fallback));
        }
    }

    /// <summary>Whether image-only messages of an immediately read group are queued: its rule group reads images.</summary>
    private bool ReadsImages(string groupId)
    {
        lock (_gate)
            return !_disposed && _groups.Any(group => group.Id == groupId) &&
                _readingRulesByGroup.GetValueOrDefault(groupId) is { Mode: AcademicReadingMode.Official } rule && rule.Options.ReadImages;
    }

    public Task SaveReadingRulesAsync(IReadOnlyList<AcademicReadingRule> rules, string? expectedContext = null)
    {
        var normalized = AcademicWorkflowStore.NormalizeReadingRules(rules);
        return ChangeAsync(store =>
        {
            CheckReadingRulesContext(expectedContext);
            var resolved = ResolveReadingScope(normalized);
            store.SaveReadingRules(normalized, ScopeIds(resolved.Official), ScopeIds(resolved.Community), DateTimeOffset.UtcNow);
            _readingRules = normalized;
            _readingRulesContext = Guid.NewGuid().ToString("N");
            ApplyReadingScope(resolved, invalidate: true);
        });
    }

    public Task AuthorizeReadingRuleAsync(string ruleId, IReadOnlyList<string> expectedGroupIds, string? expectedContext = null) =>
        ChangeAsync(store =>
        {
            CheckReadingRulesContext(expectedContext);
            var rule = _readingRules.FirstOrDefault(rule => rule.Id == ruleId);
            if (rule is null) throw new InvalidOperationException("规则组已变化，请重新查看读取范围。");
            var members = GroupIdsForReadingRule(rule);
            if (members.Length == 0 || expectedGroupIds.Count != members.Length ||
                !members.ToHashSet(StringComparer.Ordinal).SetEquals(expectedGroupIds))
                throw new InvalidOperationException("规则组的读取范围已变化，请重新查看后授权。");
            store.AuthorizeReadingRule(rule.Mode, members, ScopeIds(_groups), ScopeIds(_communityGroups), DateTimeOffset.UtcNow);
            ApplyReadingScope((_groups, _communityGroups, _readingRulesByGroup), invalidate: true);
        });

    private string[] GroupIdsForReadingRule(AcademicReadingRule rule)
    {
        var eligible = rule.Mode switch
        {
            AcademicReadingMode.Official => _groups,
            AcademicReadingMode.Community => _communityGroups,
            _ => []
        };
        return eligible.Where(group => _readingRulesByGroup[group.Id].Id == rule.Id).Select(group => group.Id).ToArray();
    }

    private Dictionary<string, AcademicReadingRuleScope> ReadingScopes(AcademicWorkflowSnapshot? workflow)
    {
        var authorized = workflow is { RequiresProviderAuthorization: false };
        var official = authorized ? workflow!.GroupIds.ToHashSet(StringComparer.Ordinal) : [];
        var community = authorized ? workflow!.CommunityGroupIds.ToHashSet(StringComparer.Ordinal) : [];
        return _readingRules.ToDictionary(rule => rule.Id, rule =>
        {
            var members = GroupIdsForReadingRule(rule);
            var approved = rule.Mode == AcademicReadingMode.Official ? official : community;
            return new AcademicReadingRuleScope(members, members.Where(approved.Contains).ToHashSet(StringComparer.Ordinal));
        }, StringComparer.Ordinal);
    }

    private void CheckReadingRulesContext(string? expectedContext)
    {
        if (expectedContext is not null && expectedContext != _readingRulesContext)
            throw new InvalidOperationException("当前账号或读取规则已变化，请重新打开规则页。");
    }

    private (AcademicDrawerGroup[] Official, AcademicDrawerGroup[] Community, Dictionary<string, AcademicReadingRule> Matched)
        ResolveReadingScope(IReadOnlyList<AcademicReadingRule> rules)
    {
        var matched = AcademicReadingRule.Match(rules, _readingCandidates);
        var official = _readingCandidates.Where(candidate =>
        {
            var rule = matched[candidate.Group.Id];
            // A group added directly to a rule has been selected by the user. A category does not
            // implicitly confirm the identity of newly discovered conversations in that category.
            return rule.Mode == AcademicReadingMode.Official && (candidate.CanReadOfficial ||
                rule.GroupIds.Contains(candidate.Group.Id, StringComparer.Ordinal));
        }).Select(candidate => candidate.Group).ToArray();
        var community = _readingCandidates.Where(candidate => candidate.CanReadCommunity &&
            matched[candidate.Group.Id].Mode == AcademicReadingMode.Community).Select(candidate => candidate.Group).ToArray();
        return (official, community, matched);
    }

    private void ApplyReadingScope((AcademicDrawerGroup[] Official, AcademicDrawerGroup[] Community,
        Dictionary<string, AcademicReadingRule> Matched) scope, bool invalidate)
    {
        var changed = invalidate || !_groups.SequenceEqual(scope.Official) || !_communityGroups.SequenceEqual(scope.Community) ||
            _readingRulesByGroup.Count != scope.Matched.Count || scope.Matched.Any(pair =>
                !_readingRulesByGroup.TryGetValue(pair.Key, out var prior) || !AcademicReadingRule.Same(prior, pair.Value));
        _groups = scope.Official;
        _communityGroups = scope.Community;
        _readingRulesByGroup = scope.Matched;
        if (!changed) return;
        _running?.Cancel();
        _itemRecheckRun?.Cancel();
        ResetQuietWindow();
        ResetLearningRun();
        ResetCommunityRun();
        ClearFailureHold();
        _officialNextSummaryUtc = default;
        _officialSummaryCycleActive = false;
        _resummaryBlocked = false;
    }

    private static HashSet<string> ScopeIds(IEnumerable<AcademicDrawerGroup> groups) =>
        groups.Select(group => group.Id).ToHashSet(StringComparer.Ordinal);

    private string? BuildNoticeMemory(AcademicWorkflowStore store, IReadOnlyList<AcademicNotice> notices,
        IReadOnlySet<string>? authorizedGroups = null)
    {
        authorizedGroups ??= LearningGroups(store);
        (AcademicSource Source, AcademicReadingRule Rule)[] matches;
        lock (_gate) matches = notices.Where(notice => authorizedGroups.Contains(notice.Source.GroupId))
            .DistinctBy(notice => notice.Source.GroupId, StringComparer.Ordinal).Select(notice =>
                (notice.Source, Rule: _readingRulesByGroup.GetValueOrDefault(notice.Source.GroupId)))
            .Where(pair => pair.Rule is { Instructions.Length: > 0 } && pair.Rule.Mode != AcademicReadingMode.Excluded)
            .Select(pair => (pair.Source, pair.Rule!)).ToArray();
        return store.BuildDynamicMemoryPrompt(authorizedGroups, notices, AcademicWorkflowStore.BuildReadingRulesPrompt(matches));
    }
}
