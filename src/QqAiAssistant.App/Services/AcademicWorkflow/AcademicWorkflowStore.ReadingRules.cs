using System.Text;
using System.Text.Json;
using QqAiAssistant.App.Services.LocalAi;

namespace QqAiAssistant.App.Services.AcademicWorkflow;

public sealed partial class AcademicWorkflowStore
{
    private const int MaximumReadingRules = 24;

    internal AcademicReadingRule[] ReadReadingRules()
    {
        lock (_sync)
            return _state.ReadingRules?.Select(CopyReadingRule).ToArray() ?? AcademicReadingRule.Defaults();
    }

    internal static AcademicReadingRule[] NormalizeReadingRules(IReadOnlyList<AcademicReadingRule> rules)
    {
        ArgumentNullException.ThrowIfNull(rules);
        if (rules.Count is < 1 or > MaximumReadingRules || rules.Any(rule => rule is null || rule.Name is null ||
            rule.CategoryIds is null || rule.GroupIds is null))
            throw new ArgumentException("读取规则组数据无效。", nameof(rules));
        var normalized = rules.Select(rule => CopyReadingRule(rule) with
        {
            Name = rule.Name.Trim(), Instructions = rule.Instructions?.Trim() ?? "", Reading = NormalizeReadingOptions(rule)
        }).ToArray();
        if (!ValidReadingRules(normalized)) throw new ArgumentException("请检查规则名称、说明长度及会话归属。", nameof(rules));
        return normalized;
    }

    internal void SaveReadingRules(AcademicReadingRule[] rules, IReadOnlySet<string> eligibleOfficial,
        IReadOnlySet<string> eligibleCommunity, DateTimeOffset now)
    {
        lock (_sync)
        {
            var official = _state.GroupIds.Where(eligibleOfficial.Contains).ToArray();
            var community = _state.CommunityGroupIds.Where(eligibleCommunity.Contains).ToArray();
            if (_state.ReadingRules?.SequenceEqual(rules, ReadingRuleComparer.Instance) == true &&
                _state.GroupIds.SequenceEqual(official) && _state.CommunityGroupIds.SequenceEqual(community)) return;
            ChangeReadingScope(official, community, now, confirm: false, rules);
        }
    }

    internal void AuthorizeReadingRule(AcademicReadingMode mode, IReadOnlyCollection<string> members,
        IReadOnlySet<string> eligibleOfficial, IReadOnlySet<string> eligibleCommunity, DateTimeOffset now)
    {
        var selected = mode switch
        {
            AcademicReadingMode.Official => eligibleOfficial,
            AcademicReadingMode.Community => eligibleCommunity,
            _ => throw new ArgumentException("该规则组没有可授权的读取方式。", nameof(mode))
        };
        if (members.Count == 0 || members.Any(id => !selected.Contains(id)))
            throw new InvalidOperationException("规则组没有可授权的群聊，或读取范围已变化。");

        lock (_sync)
        {
            // Consent granted to a former recipient must never carry forward to another rule or mode.
            var currentRecipient = _state.Recipient == _currentRecipient;
            IEnumerable<string> official = currentRecipient ? _state.GroupIds.Where(eligibleOfficial.Contains) : [];
            IEnumerable<string> community = currentRecipient ? _state.CommunityGroupIds.Where(eligibleCommunity.Contains) : [];
            if (mode == AcademicReadingMode.Official) official = official.Union(members, StringComparer.Ordinal);
            else community = community.Union(members, StringComparer.Ordinal);
            var priorities = official.Order(StringComparer.Ordinal).ToArray();
            var periodic = community.Order(StringComparer.Ordinal).ToArray();
            ValidateReadingScope(priorities, periodic);
            if (currentRecipient && _state.GroupIds.SequenceEqual(priorities) && _state.CommunityGroupIds.SequenceEqual(periodic)) return;
            var keepPaused = !_state.Enabled && _state.EnabledAtUtc is not null;
            ChangeReadingScope(priorities, periodic, now, confirm: true, _state.ReadingRules, keepPaused);
        }
    }

    private static void ValidateReadingScope(string[] official, string[] community)
    {
        if (official.Length > MaximumAuthorizedGroups || community.Length > MaximumAuthorizedGroups ||
            official.Any(id => !ValidCommunityGroupId(id)) || community.Any(id => !ValidCommunityGroupId(id)) ||
            official.Intersect(community, StringComparer.Ordinal).Any())
            throw new ArgumentException("读取授权范围无效。");
        if (official.Length + community.Length == 0)
            throw new InvalidOperationException("当前没有可授权的群聊。");
    }

    internal void ResumeReading(DateTimeOffset now)
    {
        lock (_sync)
        {
            if (_state.EnabledAtUtc is null || _state.Enabled || _state.GroupIds.Length + _state.CommunityGroupIds.Length == 0) return;
            ChangeReadingScope(_state.GroupIds, _state.CommunityGroupIds, now, confirm: true, _state.ReadingRules);
        }
    }

    internal static string? BuildReadingRulesPrompt(IEnumerable<(AcademicSource Source, AcademicReadingRule Rule)> matches)
    {
        const int maximumBytes = 12 * 1024;
        var prompt = new StringBuilder();
        var bytes = 0;
        foreach (var (source, rule) in matches)
        {
            var entry = JsonSerializer.Serialize(new
            {
                user_academic_reading_rule = new
                {
                    group_id = AcademicExtractionWire.BackgroundGroupId(source.GroupId),
                    group_name = AcademicExtractionWire.CleanName(source.GroupName, 256),
                    rule_name = rule.Name, instructions = rule.Instructions
                }
            }, JsonOptions);
            var size = Encoding.UTF8.GetByteCount(entry) + Environment.NewLine.Length;
            if (bytes + size > maximumBytes) break;
            prompt.AppendLine(entry);
            bytes += size;
        }
        return prompt.Length == 0 ? null : prompt.ToString();
    }

    private void ChangeReadingScope(string[] official, string[] community, DateTimeOffset now, bool confirm,
        AcademicReadingRule[]? rules, bool keepPaused = false)
    {
        var enabled = (confirm && !keepPaused || _state.Enabled) && official.Length + community.Length != 0;
        var activated = confirm && (_state.Recipient != _currentRecipient || enabled && !_state.Enabled);
        var changedOfficial = activated || !_state.GroupIds.SequenceEqual(official);
        var changedCommunity = !_state.CommunityGroupIds.SequenceEqual(community) || activated && community.Length > 0;
        var removed = _pending.Values.Where(job => !official.Contains(job.Source.GroupId, StringComparer.Ordinal))
            .Select(job => job.Source.MessageId).ToArray();
        var migrated = confirm && _state.Recipient != _currentRecipient ? _pending.Values
            .Where(job => official.Contains(job.Source.GroupId, StringComparer.Ordinal))
            .Select(job => job with { Attempts = 0, RetryAtUtc = now, AuthorizationVersion = 0 }).ToArray() : [];
        var firstCommunity = _state.CommunityAuthorizationVersion == 0;
        // Keep the progress shared by retained groups when a rule joins their scope. When
        // the recipient or the full periodic scope changes there is no retained cursor.
        var retainedCursor = _state.Recipient == _currentRecipient &&
            community.Intersect(_state.CommunityGroupIds, StringComparer.Ordinal).Any() ? _state.CommunityThroughUtc : null;
        DateTimeOffset? communityThrough = community.Length == 0 ? null : retainedCursor ??
            (firstCommunity ? now.ToUniversalTime().AddDays(-7) : now.ToUniversalTime());
        Persist(_state with
        {
            ReadingRules = rules,
            Enabled = enabled,
            Recipient = confirm ? _currentRecipient : _state.Recipient,
            EnabledAtUtc = confirm ? _state.EnabledAtUtc ?? now.ToUniversalTime() : _state.EnabledAtUtc,
            GroupIds = official,
            AuthorizationVersion = _state.AuthorizationVersion + (changedOfficial ? 1 : 0),
            CommunityGroupIds = community,
            CommunityThroughUtc = communityThrough,
            CommunityAuthorizationVersion = _state.CommunityAuthorizationVersion + (changedCommunity ? 1 : 0),
            CommunityCoverageVersion = firstCommunity && community.Length > 0 ? CurrentCommunityCoverageVersion : _state.CommunityCoverageVersion
        }, migrated, NoHandledJobs, removed);
    }

    private static bool ValidReadingRules(AcademicReadingRule[]? rules) => rules is null ||
        rules.Length is > 0 and <= MaximumReadingRules && rules.All(rule => rule is not null &&
            ValidIdentifier(rule.Id) && rule.Id.Length <= 48 && !string.IsNullOrWhiteSpace(rule.Name) &&
            rule.Name.Length <= 48 && !rule.Name.Any(char.IsControl) && Enum.IsDefined(rule.Mode) &&
            rule.Instructions is { Length: <= 1000 } && !rule.Instructions.Any(ch => char.IsControl(ch) && ch is not ('\r' or '\n' or '\t')) &&
            rule.CategoryIds is { Length: <= MaximumAuthorizedGroups } && rule.CategoryIds.All(ValidIdentifier) &&
            rule.GroupIds is { Length: <= MaximumAuthorizedGroups } && rule.GroupIds.All(ValidCommunityGroupId) &&
            (rule.Reading is null || rule.Reading.IsValid && rule.Mode != AcademicReadingMode.Excluded)) &&
        rules[^1].IsFallback && !rules.Take(rules.Length - 1).Any(rule => rule.IsFallback) &&
        Unique(rules.Select(rule => rule.Id)) && Unique(rules.SelectMany(rule => rule.CategoryIds)) &&
        Unique(rules.SelectMany(rule => rule.GroupIds));

    // A rule that does not read keeps no options, and options equal to its mode's defaults are not stored, so they
    // keep following the mode. Everything else is kept within range with each lookup limit at least the first window.
    private static AcademicReadingOptions? NormalizeReadingOptions(AcademicReadingRule rule)
    {
        if (rule.Mode == AcademicReadingMode.Excluded || rule.Reading is null) return null;
        var modeDefaultVerify = rule.Mode == AcademicReadingMode.Official;
        var options = rule.Reading.Normalized() with
        {
            VerifyWithProgram = rule.Reading.VerifyWithProgram is { } program && program != modeDefaultVerify ? program : null,
            VerifyWithAi = rule.Reading.VerifyWithAi is { } ai && ai != modeDefaultVerify ? ai : null
        };
        return options == AcademicReadingOptions.For(rule.Mode) ? null : options;
    }

    private static bool Unique(IEnumerable<string> ids) => ids.All(new HashSet<string>(StringComparer.Ordinal).Add);

    private static AcademicReadingRule CopyReadingRule(AcademicReadingRule rule) =>
        rule with { CategoryIds = rule.CategoryIds.ToArray(), GroupIds = rule.GroupIds.ToArray() };

    private sealed class ReadingRuleComparer : IEqualityComparer<AcademicReadingRule>
    {
        internal static readonly ReadingRuleComparer Instance = new();
        public bool Equals(AcademicReadingRule? x, AcademicReadingRule? y) =>
            ReferenceEquals(x, y) || x is not null && y is not null && AcademicReadingRule.Same(x, y);
        public int GetHashCode(AcademicReadingRule obj) => StringComparer.Ordinal.GetHashCode(obj.Id);
    }
}
