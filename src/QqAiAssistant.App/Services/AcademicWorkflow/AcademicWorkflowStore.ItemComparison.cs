using QqAiAssistant.App.Services.LocalAi;

namespace QqAiAssistant.App.Services.AcademicWorkflow;

public sealed partial class AcademicWorkflowStore
{
    // Recently expired items stay in the compact catalog so late follow-ups, corrections, or reposts still match. How many
    // days they stay is the advanced option ExpiredCatalogWindow (30 by default), read once per call under the store lock.
    // An item the model asked to expand is sent whole: a card's quote is at most 2,400 characters and its details 1,600.
    // These bounds only guard against a damaged store.
    private const int MaximumExpandedEvidenceLength = 8_000;
    private const int MaximumExpandedDetailsLength = 1_600;
    private const int MaximumExpandedSessions = 24;

    internal void AttachSavedItemComparisons(List<AcademicNotice> notices, IReadOnlySet<string> visibleAuthorizedGroups,
        DateTimeOffset? referenceUtc = null, IReadOnlySet<string>? autoUnrelatedIds = null)
    {
        for (var index = 0; index < notices.Count; index++)
        {
            var notice = notices[index];
            if (notice.SavedItemsForComparison.Count != 0 || notice.CatalogSavedItems.Count != 0 ||
                notice.ExpandedSavedItems.Count != 0 || notice.OmittedCatalogItems != 0 ||
                notice.AttachedMaterials.Any(IsSavedWebExcerpt))
                notices[index] = notice with
                {
                    SavedItemsForComparison = [],
                    CatalogSavedItems = [],
                    ExpandedSavedItems = [],
                    OmittedCatalogItems = 0,
                    AttachedMaterials = notice.AttachedMaterials.Where(material => !IsSavedWebExcerpt(material)).ToArray()
                };
        }
        AcademicSavedItemComparison[] catalog;
        AcademicItem[] snapshotItems;
        HashSet<string> authorized;
        var omitted = 0;
        lock (_sync)
        {
            if (!CanSendToCurrentRecipient) return;
            authorized = LearningGroups(_state);
            authorized.IntersectWith(visibleAuthorizedGroups);
            if (authorized.Count == 0 || notices.Count == 0) return;
            AttachReplyWebExcerpts(notices, authorized);
            var referenceInstant = referenceUtc ?? notices.Max(notice => notice.Source.SentAtUtc);
            var cutoffDate = BeijingDate(referenceInstant).AddDays(-CurrentAdvancedOptions.ExpiredCatalogDays);
            var eligible = AuthorizedItemViews(authorized)
                .Where(item => IsSavedComparisonItem(item, authorized) &&
                    IsWithinCatalogWindow(item, cutoffDate) &&
                    AcademicExtractionWire.CleanName(item.Value.DisplayTitle ?? item.Value.Title, 200) is not null)
                .ToArray();
            if (eligible.Length == 0) return;
            if (eligible.Length > AcademicExtractionWire.MaximumSavedItemComparisons)
            {
                // The limit only bounds the request size. The processing ledger says when it was reached.
                omitted = eligible.Length - AcademicExtractionWire.MaximumSavedItemComparisons;
                eligible = eligible
                    .OrderByDescending(item => LatestRelevantDate(item) ?? DateOnly.MaxValue)
                    .ThenByDescending(item => item.Sources.Count > 0
                        ? item.Sources.Max(source => source.SentAtUtc)
                        : item.PreviousValues is { Count: > 0 } revisions
                            ? revisions.Max(revision => revision.ChangedAtUtc)
                            : DateTimeOffset.MinValue)
                    .ThenBy(item => item.Id, StringComparer.Ordinal)
                    .Take(AcademicExtractionWire.MaximumSavedItemComparisons)
                    .ToArray();
            }
            // Stable ItemId order and batch-independent group codes keep the prompt-cache prefix byte-identical across groups and rounds.
            // Changing the expired-item window changes which items are listed, so the cached prefix is rebuilt once after a change.
            Array.Sort(eligible, static (left, right) => StringComparer.Ordinal.Compare(left.Id, right.Id));
            var wireIds = BuildCatalogWireIds(eligible);
            catalog = eligible.Select(item => CompactComparisonValue(item, wireIds.GetValueOrDefault(item.Id), authorized, autoUnrelatedIds)!)
                .ToArray();
            snapshotItems = eligible.Select(CopyItem).ToArray();
        }
        if (catalog.Length == 0) return;

        for (var index = 0; index < notices.Count; index++)
        {
            var notice = notices[index];
            if (!authorized.Contains(notice.Source.GroupId)) continue;
            notices[index] = notice with
            {
                SavedItemsForComparison = catalog,
                CatalogSavedItems = snapshotItems,
                OmittedCatalogItems = omitted
            };
        }
    }

    /// <summary>
    /// Resolves full details for specific saved item IDs requested by the model in Round 2 (lookup.expand_items).
    /// Re-verifies live authorization under lock so revoked or unauthorized items are never expanded or disclosed.
    /// </summary>
    internal AcademicSavedItemDetail[] ResolveSavedItemDetails(AcademicNotice notice,
        IReadOnlyList<string> requestedItemIds, IReadOnlySet<string> visibleAuthorizedGroups, out int rejectedCount,
        IReadOnlySet<string>? autoUnrelatedIds = null)
    {
        ArgumentNullException.ThrowIfNull(notice);
        ArgumentNullException.ThrowIfNull(requestedItemIds);
        ArgumentNullException.ThrowIfNull(visibleAuthorizedGroups);
        rejectedCount = 0;
        if (requestedItemIds.Count == 0) return [];

        var aliasToFullId = new Dictionary<string, string>(StringComparer.Ordinal);
        var wireByFullId = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var entry in notice.SavedItemsForComparison)
        {
            if (string.IsNullOrWhiteSpace(entry.ItemId)) continue;
            aliasToFullId.TryAdd(entry.ItemId, entry.ItemId);
            if (!string.IsNullOrWhiteSpace(entry.WireId))
            {
                aliasToFullId.TryAdd(entry.WireId, entry.ItemId);
                wireByFullId.TryAdd(entry.ItemId, entry.WireId);
            }
        }

        lock (_sync)
        {
            if (!CanSendToCurrentRecipient)
            {
                rejectedCount = requestedItemIds.Count;
                return [];
            }
            var authorized = LearningGroups(_state);
            authorized.IntersectWith(visibleAuthorizedGroups);
            if (authorized.Count == 0 || !authorized.Contains(notice.Source.GroupId))
            {
                rejectedCount = requestedItemIds.Count;
                return [];
            }

            var eligible = AuthorizedItemViews(authorized).Where(item => IsSavedComparisonItem(item, authorized)).ToArray();
            var byId = eligible.ToDictionary(item => item.Id, StringComparer.Ordinal);
            var fallbackWireIds = BuildCatalogWireIds(eligible);
            var results = new List<AcademicSavedItemDetail>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var enabledAt = _state.EnabledAtUtc;
            foreach (var raw in requestedItemIds.Take(AcademicLookupReply.MaximumExpandItems))
            {
                var trimmed = raw?.Trim();
                if (string.IsNullOrEmpty(trimmed)) continue;
                var fullId = aliasToFullId.GetValueOrDefault(trimmed) ?? trimmed;
                if (!seen.Add(fullId)) continue;
                if (!byId.TryGetValue(fullId, out var stored))
                {
                    rejectedCount++;
                    continue;
                }
                var wireId = wireByFullId.GetValueOrDefault(stored.Id) ?? fallbackWireIds.GetValueOrDefault(stored.Id);
                var detail = BuildSavedItemDetail(stored, notice, authorized, autoUnrelatedIds, enabledAt, wireId);
                if (detail is null)
                {
                    rejectedCount++;
                    continue;
                }
                results.Add(detail);
            }
            return results.ToArray();
        }
    }

    internal static AcademicSavedItemDetail? BuildSavedItemDetail(AcademicItem item, AcademicNotice notice,
        IReadOnlySet<string> authorized, IReadOnlySet<string>? autoUnrelatedIds,
        DateTimeOffset? enabledAtUtc = null, string? wireId = null)
    {
        var value = item.Value;
        var title = AcademicExtractionWire.CleanName(value.DisplayTitle ?? value.Title, 200);
        if (title is null) return null;
        var registration = value.Registration;
        var session = registration?.Session is { } original ? DescribeSlot(original, null) : null;
        var allSessions = item.GetRegistrationSessions()
            .Take(MaximumExpandedSessions)
            .Select(slot => DescribeSlot(slot, slot.Title ?? registration?.ActivityTitle)).ToArray();
        var scheduled = item.GetDisposition() == AcademicItemDisposition.Held
            ? item.GetRegistrationSessions().Where(item.IsRegistrationSessionSelected)
                .Take(MaximumExpandedSessions)
                .Select(slot => DescribeSlot(slot, slot.Title ?? registration?.ActivityTitle)).ToArray()
            : [];
        var primarySource = item.Sources
            .OrderByDescending(source => !source.IsCommunity && source.GroupId == notice.Source.GroupId)
            .ThenByDescending(source => !source.IsCommunity)
            .ThenBy(source => source.SentAtUtc)
            .FirstOrDefault();
        var canUpdateTarget = !notice.Source.IsCommunity && IsModelContextItem(item) &&
            item.Sources.Any(source => !source.IsCommunity && source.GroupId == notice.Source.GroupId &&
                (enabledAtUtc is null || source.SentAtUtc >= enabledAtUtc.Value.AddDays(-7)) &&
                (source.SentAtUtc < notice.Source.SentAtUtc ||
                    source.SentAtUtc == notice.Source.SentAtUtc && StringComparer.Ordinal.Compare(source.MessageId, notice.Source.MessageId) < 0));
        return new AcademicSavedItemDetail(
            ItemId: item.Id,
            Title: title,
            Kind: value.Kind,
            Course: AcademicExtractionWire.CleanName(value.Course ?? value.GroupCourse, 150),
            Audience: AcademicExtractionWire.CleanName(value.Audience, 300),
            DateRole: value.DateRole,
            Date: value.Date,
            Time: value.Time,
            EndTime: value.EndTime,
            Location: AcademicExtractionWire.CleanName(value.Location, 200),
            TimeWording: AcademicExtractionWire.CleanName(value.ScheduleWording, 40),
            Details: CleanMultilineDetail(value.Details, MaximumExpandedDetailsLength),
            Evidence: CleanMultilineDetail(value.Evidence, MaximumExpandedEvidenceLength),
            ActivityTitle: AcademicExtractionWire.CleanName(registration?.ActivityTitle, 160),
            Session: session,
            IsOfficial: item.IsManual && item.Sources.Count == 0 || item.Sources.Any(source => !source.IsCommunity),
            IsCompleted: item.IsCompleted,
            IsReview: item.Status == AcademicItemStatus.Review)
        {
            WireId = wireId,
            UserSetTime = item.UserTimeFor(),
            PriorScheduleEvidence = CatalogPrimaryCitation(item, notice),
            SourceGroupName = AcademicExtractionWire.CleanName(primarySource?.GroupName, 256),
            RegistrationActions = AcademicRegistrationActions.Describe(item, autoUnrelatedIds?.Contains(item.Id) == true, authorized),
            CanUpdateTarget = canUpdateTarget,
            Sessions = allSessions,
            ScheduledSessions = scheduled
        };

        AcademicSavedSessionComparison DescribeSlot(AcademicRegistrationSession slot, string? title)
        {
            var userTime = item.UserTimeFor(item.RegistrationSessionId(slot));
            return new(slot.Date, slot.Time, slot.EndTime, AcademicExtractionWire.CleanName(slot.Location, 200))
            {
                Title = AcademicExtractionWire.CleanName(title, 160),
                UserSetTime = userTime,
                PriorScheduleEvidence = userTime is null ? null : CatalogCitation(slot.Evidence, notice)
            };
        }
    }

    private static bool IsSavedWebExcerpt(AcademicNotice material) =>
        material.IsExcerpt && material.LinkedMaterial is { Origin: AcademicMaterialOrigin.Web };

    private void AttachReplyWebExcerpts(List<AcademicNotice> notices, IReadOnlySet<string> authorized)
    {
        // Only an actual reply target or its resolved ancestor can reuse its archived web passages.
        // A match on title, room, time, group name or another post of the same URL is insufficient.
        var carriersByNotice = notices.Select((notice, index) => (Notice: notice, Index: index))
            .Where(row => row.Notice.ReadsWebLinks && authorized.Contains(row.Notice.Source.GroupId))
            .Select(row => (row.Index, Carriers: (row.Notice.Context ?? [])
                .Where(context => AcademicNoticeMaterialReader.IsBoundReplyWebSource(row.Notice, context))
                .Select(context => context.Source).ToArray()))
            .Where(row => row.Carriers.Length != 0).ToArray();
        if (carriersByNotice.Length == 0) return;

        var keys = carriersByNotice.SelectMany(row => row.Carriers).Select(Key).ToHashSet();
        var quotes = AuthorizedItemViews(authorized).Where(item => !item.IsManual && item.Timetable is null &&
                item.Sources.Count > 0 && item.Sources.All(source => authorized.Contains(source.GroupId)))
            .SelectMany(item => CandidateScheduleEvidence(item.Value))
            .Where(evidence => evidence.LinkedMaterial is { Origin: AcademicMaterialOrigin.Web } && keys.Contains(Key(evidence.Source)))
            .Distinct().ToLookup(evidence => Key(evidence.Source));
        foreach (var (index, carriers) in carriersByNotice)
        {
            var notice = notices[index];
            var material = carriers.SelectMany(source => quotes[Key(source)].Select(evidence =>
                new AcademicNotice(source, evidence.Quote)
                {
                    LinkedMaterial = evidence.LinkedMaterial,
                    LinkedMaterialAnchorId = notice.Source.MessageId,
                    IsExcerpt = true
                })).ToArray();
            if (material.Length != 0)
                notices[index] = notice with { AttachedMaterials = notice.AttachedMaterials.Concat(material).ToArray() };
        }

        static (string Group, string Message, DateTimeOffset Sent) Key(AcademicSource source) =>
            (source.GroupId, source.MessageId, source.SentAtUtc);
    }

    internal static bool IsWithinCatalogWindow(AcademicItem item, DateOnly cutoffDate) =>
        LatestRelevantDate(item) is not { } latest || latest >= cutoffDate;

    private static DateOnly? LatestRelevantDate(AcademicItem item)
    {
        DateOnly? latest = null;
        void Consider(DateOnly? candidate)
        {
            if (candidate is { } date && date != default && (latest is null || date > latest.Value))
                latest = date;
        }

        var value = item.Value;
        Consider(value.Date);
        if (value.DateOptions is { IsDefaultOrEmpty: false } options)
            foreach (var option in options) Consider(option);
        if (value.UnrepresentableRange?.EndsAtUtc is { } endsAtUtc)
            Consider(BeijingDate(endsAtUtc));
        foreach (var session in item.GetRegistrationSessions())
            Consider(session.Date);
        Consider(item.CalendarPlacement?.Date);
        return latest;
    }

    private static DateOnly BeijingDate(DateTimeOffset instant) =>
        DateOnly.FromDateTime(BeijingTime.Of(instant).DateTime);

    private static AcademicSavedItemComparison? CompactComparisonValue(AcademicItem item, string? wireId,
        IReadOnlySet<string> authorized, IReadOnlySet<string>? autoUnrelatedIds)
    {
        var value = item.Value;
        var title = AcademicExtractionWire.CleanName(value.DisplayTitle ?? value.Title, 200);
        if (title is null) return null;
        var isOfficial = item.IsManual && item.Sources.Count == 0 || item.Sources.Any(source => !source.IsCommunity);
        var hasSessions = item.GetRegistrationSessions().Count > 0;
        var groupCode = CatalogGroupCode(item);
        return new(title, value.Kind, Course: null, Audience: null, value.DateRole, value.Date, value.Time, value.EndTime,
            AcademicExtractionWire.CleanName(value.Location, 200), AcademicExtractionWire.CleanName(value.ScheduleWording, 40),
            ActivityTitle: null, Session: null, isOfficial, item.IsCompleted)
        {
            ItemId = item.Id,
            WireId = wireId,
            IsReview = item.Status == AcademicItemStatus.Review,
            HasSessions = hasSessions,
            UserSetTime = item.UserTimeFor(),
            UserTimedSessions = item.UserTimedSessionIds is { IsDefaultOrEmpty: false }
                ? item.GetRegistrationSessions().Where(slot => item.UserTimeFor(item.RegistrationSessionId(slot)) is not null)
                    .Take(MaximumExpandedSessions).Select(slot => new AcademicSavedSessionComparison(slot.Date, slot.Time, slot.EndTime, null)
                    { Title = AcademicExtractionWire.CleanName(slot.Title ?? value.Registration?.ActivityTitle, 160) }).ToArray()
                : [],
            RegistrationActions = AcademicRegistrationActions.Describe(item, autoUnrelatedIds?.Contains(item.Id) == true, authorized),
            GroupCode = groupCode
        };
    }

    private static string? CatalogGroupCode(AcademicItem item)
    {
        if (item.IsManual && item.Sources.Count == 0) return "manual";
        var official = item.Sources
            .Where(source => !source.IsCommunity && !string.IsNullOrWhiteSpace(source.GroupId))
            .Select(source => AcademicExtractionWire.ShortGroupCode(source.GroupId))
            .Distinct(StringComparer.Ordinal)
            .OrderBy(code => code, StringComparer.Ordinal)
            .Take(3)
            .ToArray();
        if (official.Length > 0) return string.Join(",", official);
        var community = item.Sources
            .Where(source => source.IsCommunity && !string.IsNullOrWhiteSpace(source.GroupId))
            .Select(source => AcademicExtractionWire.ShortGroupCode(source.GroupId))
            .Distinct(StringComparer.Ordinal)
            .OrderBy(code => code, StringComparer.Ordinal)
            .Take(3)
            .ToArray();
        return community.Length > 0 ? string.Join(",", community) : null;
    }

    private static Dictionary<string, string> BuildCatalogWireIds(IReadOnlyList<AcademicItem> items)
    {
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var item in items)
        {
            if (!IsCompactableHexGuid(item.Id)) continue;
            var prefix = item.Id[..8];
            counts[prefix] = counts.GetValueOrDefault(prefix) + 1;
        }
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var item in items)
        {
            if (!IsCompactableHexGuid(item.Id)) continue;
            var prefix = item.Id[..8];
            if (counts.GetValueOrDefault(prefix) == 1) map[item.Id] = prefix;
        }
        return map;
    }

    private static bool IsCompactableHexGuid(string? id) =>
        id is { Length: 32 } && !id.AsSpan().ContainsAnyExcept("0123456789abcdef");

    private static string? CleanMultilineDetail(string? value, int maximumLength)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var cleaned = string.Concat(value.Where(character => character != '\0' &&
            (!char.IsControl(character) || character is '\r' or '\n' or '\t'))).Trim();
        if (cleaned.Length > maximumLength)
        {
            var cut = char.IsHighSurrogate(cleaned[maximumLength - 1]) ? maximumLength - 1 : maximumLength;
            cleaned = cleaned[..cut].TrimEnd();
        }
        return cleaned.Length == 0 ? null : cleaned;
    }
}
