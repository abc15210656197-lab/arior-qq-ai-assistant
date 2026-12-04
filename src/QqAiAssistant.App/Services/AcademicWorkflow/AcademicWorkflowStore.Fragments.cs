namespace QqAiAssistant.App.Services.AcademicWorkflow;

/// <summary>
/// The verbatim part of a message that was not enough for an item on its own but looked like half of one (for example
/// "下周交" without saying what). It is shown to the model with later messages of the same group until one of them
/// completes it, the user clears it, or it expires.
/// </summary>
public sealed record AcademicOpenFragment(string Id, AcademicSource Source, string Quote, string Missing,
    DateTimeOffset CreatedAtUtc);

public sealed partial class AcademicWorkflowStore
{
    internal const int MaximumFragmentQuoteLength = 400;
    internal const int MaximumFragmentMissingLength = 80;
    internal const int MaximumOpenFragmentsPerGroup = 30;
    internal const int MaximumOpenFragments = 240;
    /// <summary>A fragment no later message completed within this time is dropped; its message stays in the archive.</summary>
    internal static readonly TimeSpan FragmentLifetime = TimeSpan.FromDays(14);

    /// <summary>Open fragments, newest first, of one group or of all groups; expired ones are never returned.</summary>
    internal IReadOnlyList<AcademicOpenFragment> ReadOpenFragments(string? groupId, DateTimeOffset now,
        IReadOnlySet<string>? availableGroupIds = null)
    {
        lock (_sync)
        {
            return (_state.OpenFragments ?? [])
                .Where(fragment => !IsExpired(fragment, now) &&
                    (groupId is null || fragment.Source.GroupId == groupId) &&
                    (availableGroupIds is null || availableGroupIds.Contains(fragment.Source.GroupId)))
                .OrderByDescending(fragment => fragment.Source.SentAtUtc)
                .ToArray();
        }
    }

    /// <summary>
    /// Keeps the fragments the model left on messages it read. One fragment per message; a message already holding one
    /// keeps the newer text. Expired fragments are dropped, and each group keeps only its newest ones.
    /// </summary>
    internal void RecordFragments(IReadOnlyList<(AcademicSource Source, string Quote, string Missing)> fragments, DateTimeOffset now)
    {
        lock (_sync)
        {
            var next = WithRecordedFragments(_state, fragments, now);
            if (!ReferenceEquals(next, _state)) Persist(next);
        }
    }

    private static AcademicWorkflowState WithRecordedFragments(AcademicWorkflowState state,
        IReadOnlyList<(AcademicSource Source, string Quote, string Missing)> fragments, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(fragments);
        if (fragments.Count == 0 || now == default) return state;
        foreach (var (source, quote, missing) in fragments)
        {
            ValidateSource(source);
            if (!ValidFragmentText(quote, MaximumFragmentQuoteLength, multiline: true) ||
                !ValidFragmentText(missing, MaximumFragmentMissingLength, multiline: false))
                throw new ArgumentException("Invalid academic fragment.", nameof(fragments));
        }
        var incoming = fragments.DistinctBy(fragment => fragment.Source.MessageId, StringComparer.Ordinal)
            .Select(fragment => new AcademicOpenFragment(NewId(), fragment.Source, fragment.Quote, fragment.Missing, now))
            .ToArray();
        var replaced = incoming.Select(fragment => fragment.Source.MessageId).ToHashSet(StringComparer.Ordinal);
        var next = (state.OpenFragments ?? [])
            .Where(fragment => !IsExpired(fragment, now) && !replaced.Contains(fragment.Source.MessageId))
            .Concat(incoming)
            .GroupBy(fragment => fragment.Source.GroupId, StringComparer.Ordinal)
            .SelectMany(group => group.OrderByDescending(fragment => fragment.Source.SentAtUtc).Take(MaximumOpenFragmentsPerGroup))
            .OrderByDescending(fragment => fragment.Source.SentAtUtc)
            .Take(MaximumOpenFragments)
            .ToArray();
        return state with { OpenFragments = next.Length == 0 ? null : next };
    }

    /// <summary>Closes fragments a later message completed, or that the user cleared. Unknown ids are ignored.</summary>
    internal int CloseFragments(IEnumerable<string> fragmentIds)
    {
        lock (_sync)
        {
            var next = WithClosedFragments(_state, fragmentIds);
            var removed = (_state.OpenFragments?.Length ?? 0) - (next.OpenFragments?.Length ?? 0);
            if (removed > 0) Persist(next);
            return removed;
        }
    }

    private static AcademicWorkflowState WithClosedFragments(AcademicWorkflowState state, IEnumerable<string> fragmentIds)
    {
        ArgumentNullException.ThrowIfNull(fragmentIds);
        var ids = fragmentIds.Where(ValidIdentifier).ToHashSet(StringComparer.Ordinal);
        if (ids.Count == 0 || state.OpenFragments is not { Length: > 0 } existing) return state;
        var next = existing.Where(fragment => !ids.Contains(fragment.Id)).ToArray();
        return next.Length == existing.Length ? state : state with { OpenFragments = next.Length == 0 ? null : next };
    }

    private static bool IsExpired(AcademicOpenFragment fragment, DateTimeOffset now) =>
        fragment.Source.SentAtUtc + FragmentLifetime <= now;

    private static bool ValidFragmentText(string? text, int maximumLength, bool multiline) =>
        !string.IsNullOrWhiteSpace(text) && text.Length <= maximumLength && !text.Contains('\0') &&
        (multiline ? !text.Any(character => char.IsControl(character) && character is not ('\n' or '\r' or '\t')) : !text.Any(char.IsControl));

    private static bool ValidOpenFragments(AcademicOpenFragment[]? fragments) => fragments is null ||
        fragments.Length <= MaximumOpenFragments &&
        fragments.All(fragment => fragment is not null && ValidIdentifier(fragment.Id) && fragment.Source is not null &&
            HasValidSourceMetadata(fragment.Source) && fragment.CreatedAtUtc != default &&
            ValidFragmentText(fragment.Quote, MaximumFragmentQuoteLength, multiline: true) &&
            ValidFragmentText(fragment.Missing, MaximumFragmentMissingLength, multiline: false)) &&
        fragments.Select(fragment => fragment.Id).Distinct(StringComparer.Ordinal).Count() == fragments.Length;
}
