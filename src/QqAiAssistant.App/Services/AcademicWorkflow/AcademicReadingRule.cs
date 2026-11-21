using QqAiAssistant.App.Presentation;

namespace QqAiAssistant.App.Services.AcademicWorkflow;

internal enum AcademicReadingMode { Official, Community, Excluded }

internal sealed record AcademicReadingRule(string Id, string Name, AcademicReadingMode Mode, string Instructions,
    string[] CategoryIds, string[] GroupIds, bool IsFallback = false, bool? ReviewAnswers = null,
    AcademicReadingOptions? Reading = null)
{
    /// <summary>Whether a question including this group's chats gets the review pass by default; unset follows the mode.</summary>
    internal bool ReviewsAnswers => ReviewAnswers ?? Mode == AcademicReadingMode.Official;

    /// <summary>What summarizing reads for this rule's notices; unset (every rule saved before these options) follows the mode.</summary>
    /// A stored value outside its range (never written by this version) is read clamped rather than rejected.
    internal AcademicReadingOptions Options => Reading is null ? AcademicReadingOptions.For(Mode) :
        Reading.IsValid ? Reading : Reading.Normalized();

    internal static AcademicReadingRule[] Defaults() =>
    [
        new("official", "官方通知", AcademicReadingMode.Official, "", ["academic"], []),
        new("other", "其他群聊", AcademicReadingMode.Community, "", [], [], IsFallback: true)
    ];

    internal static bool Same(AcademicReadingRule first, AcademicReadingRule second) =>
        first.Id == second.Id && first.Name == second.Name && first.Mode == second.Mode &&
        first.Instructions == second.Instructions && first.IsFallback == second.IsFallback &&
        first.ReviewsAnswers == second.ReviewsAnswers && first.Options == second.Options &&
        first.CategoryIds.SequenceEqual(second.CategoryIds, StringComparer.Ordinal) &&
        first.GroupIds.SequenceEqual(second.GroupIds, StringComparer.Ordinal);

    /// <summary>The rule a chat follows: its own assignment, then its category's, then the last (fallback) rule.</summary>
    internal static AcademicReadingRule For(IReadOnlyList<AcademicReadingRule> rules, string groupId, string categoryId) =>
        rules.FirstOrDefault(rule => rule.GroupIds.Contains(groupId, StringComparer.Ordinal)) ??
        rules.FirstOrDefault(rule => rule.CategoryIds.Contains(categoryId, StringComparer.Ordinal)) ?? rules[^1];

    internal static Dictionary<string, AcademicReadingRule> Match(IReadOnlyList<AcademicReadingRule> rules,
        IEnumerable<AcademicReadingCandidate> candidates)
    {
        var groups = rules.SelectMany(rule => rule.GroupIds.Select(id => (Id: id, Rule: rule)))
            .ToDictionary(pair => pair.Id, pair => pair.Rule, StringComparer.Ordinal);
        var categories = rules.SelectMany(rule => rule.CategoryIds.Select(id => (Id: id, Rule: rule)))
            .ToDictionary(pair => pair.Id, pair => pair.Rule, StringComparer.Ordinal);
        return candidates.ToDictionary(candidate => candidate.Group.Id, candidate => groups.TryGetValue(candidate.Group.Id, out var rule)
            ? rule : categories.GetValueOrDefault(candidate.CategoryId) ?? rules[^1], StringComparer.Ordinal);
    }
}

internal sealed record AcademicReadingCandidate(AcademicDrawerGroup Group, string CategoryId,
    bool CanReadOfficial, bool CanReadCommunity);
