using System.Text.Json.Serialization;
using QqAiAssistant.Contracts.Messages;

namespace QqAiAssistant.App.Services.AcademicWorkflow;

public sealed partial record AcademicRevision
{
    /// <summary>The earlier archive source whose complete content was verified to match this message.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public AcademicSource? ExactDuplicateOf { get; init; }

    [JsonIgnore]
    internal bool IsDuplicateMatchRestricted { get; init; }

    internal bool IsExactDuplicate => ExactDuplicateOf is not null || IsDuplicateMatchRestricted;
}

public sealed partial record AcademicItem
{
    internal IReadOnlyList<AcademicSource> ContentSources()
    {
        var duplicateIds = (PreviousValues ?? []).Where(revision => revision.IsExactDuplicate && revision.FollowUp is not null)
            .Select(revision => (revision.FollowUp!.Current.Source.GroupId, revision.FollowUp.Current.Source.MessageId,
                revision.FollowUp.Current.Source.SentAtUtc)).ToHashSet();
        return duplicateIds.Count == 0 ? Sources : Sources.Where(source =>
            !duplicateIds.Contains((source.GroupId, source.MessageId, source.SentAtUtc))).ToArray();
    }
}

internal sealed record AcademicExactDuplicateCatalog(AcademicItem[] CapturedItems, AcademicItem[] EligibleItems,
    IReadOnlySet<string> OfficialGroups, IReadOnlySet<string> CommunityGroups, DateTimeOffset AuthorizedFromUtc,
    long OfficialAuthorization, long CommunityAuthorization, long ItemRevision, long ArchiveRemovalRevision,
    AcademicExactDuplicateIndex Index)
{
    internal bool Allows(AcademicSource source) => source.SentAtUtc >= AuthorizedFromUtc &&
        (source.IsCommunity ? CommunityGroups : OfficialGroups).Contains(source.GroupId);
}

internal sealed class AcademicExactDuplicateIndex
{
    private readonly Lock _gate = new();
    private AcademicExactDuplicateCatalog? _catalog;
    private Dictionary<(string GroupId, string MessageId, DateTimeOffset SentAtUtc, bool IsCommunity), string?> _knownText = [];
    private Dictionary<string, List<(AcademicItem Item, AcademicSource Source)[]>> _byText = new(StringComparer.Ordinal);
    private List<(AcademicItem Item, AcademicSource Source)[]> _unavailable = [];

    internal IReadOnlyList<(AcademicItem Item, AcademicSource Source)[]> Find(AcademicExactDuplicateCatalog catalog,
        IEnumerable<string> textHashes, DateTimeOffset newest, Func<AcademicSource, CanonicalMessage?> read, CancellationToken token)
    {
        lock (_gate)
        {
            if (!Matches(catalog)) Rebuild(catalog, newest, read, token);
            else
            {
                // Sources may arrive in a history backfill after a card is loaded.
                for (var i = _unavailable.Count - 1; i >= 0; i--)
                {
                    token.ThrowIfCancellationRequested();
                    var entries = _unavailable[i];
                    var source = entries[0].Source;
                    if (source.SentAtUtc >= newest || read(source) is not { } archived) continue;
                    Remember(entries, archived, _knownText, _byText);
                    _unavailable.RemoveAt(i);
                }
            }
            return textHashes.Where(_byText.ContainsKey).SelectMany(key => _byText[key])
                .Where(entries => entries[0].Source.SentAtUtc < newest).ToArray();
        }
    }

    private bool Matches(AcademicExactDuplicateCatalog catalog) => _catalog is { } current &&
        ReferenceEquals(current.EligibleItems, catalog.EligibleItems) && current.ItemRevision == catalog.ItemRevision &&
        current.ArchiveRemovalRevision == catalog.ArchiveRemovalRevision && current.AuthorizedFromUtc == catalog.AuthorizedFromUtc &&
        current.OfficialAuthorization == catalog.OfficialAuthorization && current.CommunityAuthorization == catalog.CommunityAuthorization &&
        current.OfficialGroups.SetEquals(catalog.OfficialGroups) && current.CommunityGroups.SetEquals(catalog.CommunityGroups);

    private void Rebuild(AcademicExactDuplicateCatalog catalog, DateTimeOffset newest,
        Func<AcademicSource, CanonicalMessage?> read, CancellationToken token)
    {
        var reuse = _catalog?.ArchiveRemovalRevision == catalog.ArchiveRemovalRevision;
        var known = new Dictionary<(string, string, DateTimeOffset, bool), string?>();
        var byText = new Dictionary<string, List<(AcademicItem, AcademicSource)[]>>(StringComparer.Ordinal);
        var unavailable = new List<(AcademicItem, AcademicSource)[]>();
        var groups = catalog.EligibleItems.SelectMany(item => AcademicWorkflowStore.ExactDuplicateSources(item)
            .Where(catalog.Allows).Select(source => (Item: item, Source: source))).GroupBy(entry => SourceKey(entry.Source));
        foreach (var group in groups)
        {
            token.ThrowIfCancellationRequested();
            var entries = group.ToArray();
            if (reuse && _knownText.TryGetValue(group.Key, out var digest))
            {
                known.Add(group.Key, digest);
                AddText(entries, digest, byText);
            }
            else if (entries[0].Source.SentAtUtc < newest && read(entries[0].Source) is { } archived)
                Remember(entries, archived, known, byText);
            else unavailable.Add(entries);
        }

        _knownText = known;
        _byText = byText;
        _unavailable = unavailable;
        _catalog = catalog;
    }

    private static void Remember((AcademicItem Item, AcademicSource Source)[] entries, CanonicalMessage archived,
        Dictionary<(string, string, DateTimeOffset, bool), string?> knownText,
        Dictionary<string, List<(AcademicItem, AcademicSource)[]>> byText)
    {
        var text = AcademicMessageFingerprint.NormalizedText(archived);
        var digest = text is null ? null : AcademicMessageFingerprint.Hash(text);
        knownText.Add(SourceKey(entries[0].Source), digest);
        AddText(entries, digest, byText);
    }

    private static void AddText((AcademicItem, AcademicSource)[] entries, string? digest,
        Dictionary<string, List<(AcademicItem, AcademicSource)[]>> byText)
    {
        if (digest is null) return;
        if (!byText.TryGetValue(digest, out var matches)) byText[digest] = matches = [];
        matches.Add(entries);
    }

    private static (string, string, DateTimeOffset, bool) SourceKey(AcademicSource source) =>
        (source.GroupId, source.MessageId, source.SentAtUtc, source.IsCommunity);
}

internal sealed record AcademicExactDuplicateMatch(AcademicNotice Notice, string ItemId, AcademicSource EarlierSource,
    string SourceQuote);
