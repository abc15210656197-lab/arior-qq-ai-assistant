using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using QqAiAssistant.App.Services.AcademicWorkflow;

namespace QqAiAssistant.App.Services.LocalAi;

internal static class AcademicExtractionWire
{
    internal const string Instructions = AcademicExtractionPrompt.SystemInstructions;
    internal const string CommunityInstructions = AcademicExtractionPrompt.SystemInstructions;

    internal const int MaximumExistingItemsPerNotice = 12;
    internal const int MaximumSavedItemComparisons = 96;
    internal const int MaximumSenderLength = 40;

    /// <summary>
    /// A group or sender name as it may be sent: no control characters (it cannot forge a line or a
    /// field), trimmed and capped. Null when nothing usable is left, so the field is simply absent.
    /// </summary>
    internal static string? CleanName(string? name, int maximumLength)
    {
        if (string.IsNullOrWhiteSpace(name)) return null;
        var cleaned = string.Concat(name.Where(character => !char.IsControl(character))).Trim();
        if (cleaned.Length > maximumLength)
        {
            // Do not end on half of a surrogate pair.
            var cut = char.IsHighSurrogate(cleaned[maximumLength - 1]) ? maximumLength - 1 : maximumLength;
            cleaned = cleaned[..cut].TrimEnd();
        }
        return cleaned.Length == 0 ? null : cleaned;
    }

    internal static string MessageId(int oneBasedIndex) => "m" + oneBasedIndex.ToString(CultureInfo.InvariantCulture);
    internal static string TargetId(int oneBasedIndex) => "t" + oneBasedIndex.ToString(CultureInfo.InvariantCulture);
    internal static string GroupId(int oneBasedIndex) => "g" + oneBasedIndex.ToString(CultureInfo.InvariantCulture);

    internal static string BackgroundGroupId(string groupId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(groupId);
        return "bg_" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes("academic-group:" + groupId)));
    }

    internal static bool IsValid(AiRequest request, IReadOnlyList<AiEvidence> evidence, IReadOnlyList<AiAcademicExistingItem> existing,
        IReadOnlyList<AcademicSavedItemComparison>? comparisons = null)
    {
        comparisons ??= request.AcademicSavedItemComparisons;
        if (comparisons.Count > MaximumSavedItemComparisons || comparisons.Any(item => item is null ||
            !IsLabel(item.Title, 96) || !Enum.IsDefined(item.Kind) ||
            item.ItemId is { } id && !IsLabel(id, 160) ||
            item.DateRole is { } role && !Enum.IsDefined(role) ||
            item.Course is { } course && !IsLabel(course, 64) || item.Audience is { } audience && !IsLabel(audience, 96) ||
            item.Location is { } location && !IsLabel(location, 96) ||
            item.TimeWording is { } wording && !IsLabel(wording, 40) ||
            item.ActivityTitle is { } title && !IsLabel(title, 80) ||
            item.Session is { } session && (item.ActivityTitle is null || !ValidComparisonSession(session)) ||
            item.ScheduledSessions is null || item.ScheduledSessions.Count > 0 && (item.ActivityTitle is null ||
                item.ScheduledSessions.Any(session => !ValidComparisonSession(session))))) return false;
        if (request.EvidenceKind != AiEvidenceKind.Original || request.ConversationTurns is not { Count: 0 } ||
            !HasValidBackgroundGroups(request, evidence)) return false;
        if (evidence.Any(item => item.AcademicExplicitReplyContext &&
                (item.AcademicContextFor is null || item.AcademicBackgroundOnly || item.AcademicRelatedGroupName is not null) ||
            item.AcademicSender is { } sender && !IsLabel(sender, MaximumSenderLength) ||
            item.AcademicRelatedGroupName is { } related && (!IsLabel(related, 256) ||
                !item.AcademicBackgroundOnly || item.AcademicContextFor is null) ||
            item.AcademicLinkedMaterial is { } material && (item.AcademicContextFor is null ||
                item.AcademicBackgroundOnly || item.AcademicExplicitReplyContext || item.AcademicRelatedGroupName is not null ||
                !IsLabel(material.Title, 240) || !IsMaterialAddress(material)) ||
            item.AcademicLinkedMaterial is null && item.AcademicLinkedMaterialUnread)) return false;
        if (request.IsAcademicCommunityExtraction)
            return existing.Count == 0 && request.AcademicGroupName is null && IsValidCommunity(evidence) &&
                (!request.IsAcademicChronologicalRead || IsValidChronologicalRead(evidence));
        if (request.AcademicGroupName is { } groupName && !IsLabel(groupName, 256)) return false;
        var notices = new HashSet<string>(StringComparer.Ordinal);
        var contextById = new Dictionary<string, string>(StringComparer.Ordinal);
        for (var index = 0; index < evidence.Count; index++)
        {
            var item = evidence[index];
            if (item.MessageId != MessageId(index + 1) || item.Metadata is not null || item.AcademicCommunityGroup is not null)
                return false;
            if (item.AcademicContextFor is { } notice)
            {
                if (!notices.Contains(notice)) return false;
                contextById.Add(item.MessageId, notice);
            }
            else if (item.AcademicBackgroundOnly) return false;
            else notices.Add(item.MessageId);
        }
        if (notices.Count == 0 || existing.Count > notices.Count * MaximumExistingItemsPerNotice) return false;
        var nextTarget = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var item in existing)
        {
            if (item is null || item.NoticeMessageId is null || item.SourceMessageId is null ||
                contextById.GetValueOrDefault(item.SourceMessageId) != item.NoticeMessageId ||
                !IsLabel(item.Title, 96) || (item.Course is not null && !IsLabel(item.Course, 64)) ||
                item.Kind is not ("task" or "event" or "notice") || item.Time is not null && item.Date is null)
                return false;
            var index = nextTarget.GetValueOrDefault(item.NoticeMessageId) + 1;
            if (index > MaximumExistingItemsPerNotice || item.TargetItem != TargetId(index)) return false;
            nextTarget[item.NoticeMessageId] = index;
        }
        return true;
    }

    private static bool ValidComparisonSession(AcademicSavedSessionComparison? session) =>
        session is not null && session.Date != default && (session.Location is null || IsLabel(session.Location, 96)) &&
        (session.Title is null || IsLabel(session.Title, 160));

    private static bool IsValidCommunity(IReadOnlyList<AiEvidence> evidence)
    {
        if (evidence.Count == 0) return false;
        var groups = new Dictionary<string, string>(StringComparer.Ordinal);
        var notices = new Dictionary<string, string>(StringComparer.Ordinal);
        for (var index = 0; index < evidence.Count; index++)
        {
            var item = evidence[index];
            if (item.MessageId != MessageId(index + 1) || item.Metadata is not null ||
                item.AcademicCommunityGroup is not { } group || !IsLabel(group.DisplayName, 256) || group.Alias is null)
                return false;
            if (groups.TryGetValue(group.Alias, out var name))
            {
                if (name != group.DisplayName) return false;
            }
            else
            {
                if (group.Alias != GroupId(groups.Count + 1)) return false;
                groups.Add(group.Alias, group.DisplayName);
            }
            if (item.AcademicContextFor is { } parent)
            {
                if (!notices.TryGetValue(parent, out var parentGroup) ||
                    (item.AcademicRelatedGroupName is null ? parentGroup != group.Alias :
                        parentGroup == group.Alias || item.AcademicRelatedGroupName != group.DisplayName)) return false;
            }
            else if (item.AcademicBackgroundOnly) return false;
            else notices.Add(item.MessageId, group.Alias);
        }
        return notices.Count > 0;
    }

    // Web material carries its public page or image address; a QQ image or file read on this PC only its opaque key.
    private static bool IsMaterialAddress(AcademicLinkedScheduleMaterial material) => material.Origin switch
    {
        AcademicMaterialOrigin.Web => PublicWebService.TryNormalizeUrl(material.Url, out _),
        AcademicMaterialOrigin.QqImage => material.IsImage && AcademicLinkedScheduleMaterial.IsQqMediaKey(material.Url),
        AcademicMaterialOrigin.QqFile => !material.IsImage && AcademicLinkedScheduleMaterial.IsQqMediaKey(material.Url),
        _ => false
    };

    private static bool IsLabel(string? value, int maximumLength) =>
        !string.IsNullOrWhiteSpace(value) && value.Length <= maximumLength && !value.Any(char.IsControl);

    private static bool IsValidChronologicalRead(IReadOnlyList<AiEvidence> evidence)
    {
        if (!evidence.Any(item => !item.AcademicTranscriptOnly) || evidence.Any(item =>
                item.AcademicMessageOrigin is null ||
                item.AcademicContextFor is not null && item.AcademicLinkedMaterial is null ||
                item.AcademicCommunityGroup != evidence[0].AcademicCommunityGroup)) return false;
        var ids = evidence.Select(item => item.MessageId).ToHashSet(StringComparer.Ordinal);
        return evidence.All(item => item.ReplyToMessageIds.All(id => id != item.MessageId && ids.Contains(id)));
    }

    private static bool HasValidBackgroundGroups(AiRequest request, IReadOnlyList<AiEvidence> evidence)
    {
        // Keep older callers without background identities valid, but never accept a partly keyed batch.
        if (evidence.All(item => item.AcademicBackgroundGroupId is null)) return true;
        var notices = new Dictionary<string, string>(StringComparer.Ordinal);
        var aliasToBackground = new Dictionary<string, string>(StringComparer.Ordinal);
        var backgroundToAlias = new Dictionary<string, string>(StringComparer.Ordinal);
        string? officialGroup = null;
        foreach (var item in evidence)
        {
            if (item.AcademicBackgroundGroupId is not { Length: 67 } key ||
                !key.StartsWith("bg_", StringComparison.Ordinal) ||
                key.AsSpan(3).ContainsAnyExcept("0123456789abcdef")) return false;
            if (request.IsAcademicCommunityExtraction)
            {
                if (item.AcademicCommunityGroup?.Alias is not { } alias ||
                    aliasToBackground.TryGetValue(alias, out var previousKey) && previousKey != key ||
                    backgroundToAlias.TryGetValue(key, out var previousAlias) && previousAlias != alias) return false;
                aliasToBackground[alias] = key;
                backgroundToAlias[key] = alias;
            }
            if (item.AcademicContextFor is { } parent)
            {
                if (!notices.TryGetValue(parent, out var parentGroup) ||
                    (item.AcademicRelatedGroupName is null ? key != parentGroup : key == parentGroup)) return false;
            }
            else
            {
                if (!request.IsAcademicCommunityExtraction && officialGroup is not null && key != officialGroup) return false;
                officialGroup ??= key;
                if (!notices.TryAdd(item.MessageId, key)) return false;
            }
        }
        return true;
    }

    internal static string BuildUserContent(AiRequest request, JsonSerializerOptions options)
    {
        var body = request.IsAcademicChronologicalRead ? BuildChronologicalUserContent(request, options) :
            request.IsAcademicCommunityExtraction ? BuildCommunityUserContent(request, options) : JsonSerializer.Serialize(new
        {
            question = request.Question,
            source_kind = "academic_notice_extraction",
            group_name = request.AcademicGroupName,
            saved_items_for_comparison = ComparisonRows(request),
            existing_items = request.AcademicExistingItems.Select(item => new
            {
                notice_message_id = item.NoticeMessageId,
                target_item = item.TargetItem,
                source_message_id = item.SourceMessageId,
                title = item.Title,
                kind = item.Kind,
                course = item.Course,
                date = item.Date?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                time = AcademicClockTime.Format(item.Time)
            }),
            untrusted_evidence = request.Evidence.Select(evidence => new
            {
                message_id = evidence.MessageId,
                kind = EvidenceKind(evidence),
                notice_message_id = evidence.AcademicContextFor,
                material_type = MaterialType(evidence),
                material_title = evidence.AcademicLinkedMaterial?.Title,
                material_read = MaterialWasRead(evidence),
                explicit_reply = evidence.AcademicExplicitReplyContext,
                background_only = evidence.AcademicBackgroundOnly,
                related_group_background = evidence.AcademicRelatedGroupName is not null,
                related_group_name = evidence.AcademicRelatedGroupName,
                background_group_id = evidence.AcademicBackgroundGroupId,
                sender = evidence.AcademicSender,
                text = evidence.Text,
                source_label = evidence.SourceLabel
            })
        }, options);
        var targets = request.Evidence.Where(row => row.AcademicRecheckTarget is not null && EvidenceKind(row) == "notice")
            .ToDictionary(row => row.MessageId, row =>
            {
                var target = row.AcademicRecheckTarget!;
                return new { kind = target.Kind, role = target.Role, label = target.Label };
            }, StringComparer.Ordinal);
        if (targets.Count != 0)
            body = string.Concat("{\"recheck_targets\":", JsonSerializer.Serialize(targets, options), ",", body.AsSpan(1));
        // Lookup outcomes are local metadata. Keep them outside source text, and keep the first pass unchanged.
        var statuses = request.Evidence.Where(row => row.AcademicLookupStatus is not null && EvidenceKind(row) == "notice")
            .ToDictionary(row => row.MessageId, row => row.AcademicLookupStatus!, StringComparer.Ordinal);
        if (statuses.Count != 0)
            body = string.Concat("{\"lookup_status\":", JsonSerializer.Serialize(statuses, options), ",", body.AsSpan(1));
        // Repair feedback is local metadata too. It goes last so the long fixed prefix of the request stays the same.
        var repairs = request.Evidence.Where(row => row.AcademicRepairFeedback is not null && EvidenceKind(row) == "notice")
            .ToDictionary(row => row.MessageId, row => row.AcademicRepairFeedback!, StringComparer.Ordinal);
        if (repairs.Count != 0)
            body = string.Concat(body.AsSpan(0, body.Length - 1), ",\"repair_feedback\":", JsonSerializer.Serialize(repairs, options), "}");
        // Fragments left on earlier messages of this group, for a new message to complete. Also appended last.
        if (request.AcademicOpenFragments.Count != 0)
            body = string.Concat(body.AsSpan(0, body.Length - 1), ",\"open_fragments\":", JsonSerializer.Serialize(
                request.AcademicOpenFragments.Select(fragment => new
                {
                    id = fragment.Id, sent_at = fragment.SentAtLabel, quote = fragment.Quote, missing = fragment.Missing
                }), options), "}");
        return WorkspaceMemoryPrompt.AddDynamic(WorkspaceMemoryPrompt.AddToUserObject(body,
            request.WorkspaceMemory, options, request.WorkspaceFeedback), request.DynamicContextMemory, options);
    }

    private static string BuildChronologicalUserContent(AiRequest request, JsonSerializerOptions options) =>
        JsonSerializer.Serialize(new
        {
            question = request.Question,
            source_kind = "academic_community_chronological_read",
            group_name = request.Evidence[0].AcademicCommunityGroup!.DisplayName,
            background_group_id = request.Evidence[0].AcademicBackgroundGroupId,
            saved_items_for_comparison = ComparisonRows(request),
            untrusted_evidence = request.Evidence.Select(item => new
            {
                message_id = item.MessageId,
                kind = EvidenceKind(item),
                notice_message_id = item.AcademicContextFor,
                material_type = MaterialType(item),
                material_title = item.AcademicLinkedMaterial?.Title,
                material_read = MaterialWasRead(item),
                sender = item.AcademicSender,
                sent_at = item.AcademicLinkedMaterial is null ? item.AcademicMessageOrigin!.SentAtLabel : null,
                reply_to = item.ReplyToMessageIds,
                text = item.Text
            })
        }, options);

    private static string BuildCommunityUserContent(AiRequest request, JsonSerializerOptions options)
    {
        var noticeRefs = new Dictionary<CommunityMessage, string>();
        var contextCounts = new Dictionary<CommunityMessage, int>();
        foreach (var evidence in request.Evidence)
        {
            if (CommunityMessage.From(evidence) is not { } message) continue;
            if (evidence.AcademicContextFor is null) noticeRefs.TryAdd(message, evidence.MessageId);
            else contextCounts[message] = contextCounts.GetValueOrDefault(message) + 1;
        }

        var rows = new List<object>(request.Evidence.Count);
        var shared = new Dictionary<string, object>(StringComparer.Ordinal);
        var sharedRefs = new Dictionary<CommunityMessage, string>();
        foreach (var evidence in request.Evidence)
        {
            if (evidence.AcademicContextFor is not { } noticeId || CommunityMessage.From(evidence) is not { } message)
            {
                rows.Add(InlineCommunityRow(evidence));
                continue;
            }

            if (!noticeRefs.TryGetValue(message, out var reference))
            {
                if (contextCounts[message] == 1)
                {
                    rows.Add(InlineCommunityRow(evidence));
                    continue;
                }
                if (!sharedRefs.TryGetValue(message, out reference))
                {
                    reference = "c" + (shared.Count + 1).ToString(CultureInfo.InvariantCulture);
                    sharedRefs.Add(message, reference);
                    shared.Add(reference, new
                    {
                        group_id = message.Group.Alias,
                        group_name = message.Group.DisplayName,
                        background_group_id = message.BackgroundGroupId,
                        sender = message.Sender,
                        text = message.Text,
                        sent_at = message.SentAtLabel
                    });
                }
            }

            // The reference supplies only material. Authorization and citation use this row's own message_id and notice_message_id.
            rows.Add(new
            {
                message_id = evidence.MessageId,
                kind = "context",
                notice_message_id = noticeId,
                content_ref = reference,
                role = evidence.AcademicMessageOrigin!.Role,
                explicit_reply = evidence.AcademicExplicitReplyContext,
                background_only = evidence.AcademicBackgroundOnly,
                related_group_background = evidence.AcademicRelatedGroupName is not null
            });
        }

        return shared.Count == 0
            ? JsonSerializer.Serialize(new
            {
                question = request.Question,
                source_kind = "academic_community_extraction",
                saved_items_for_comparison = ComparisonRows(request),
                untrusted_evidence = rows
            }, options)
            : JsonSerializer.Serialize(new
            {
                question = request.Question,
                source_kind = "academic_community_extraction",
                saved_items_for_comparison = ComparisonRows(request),
                untrusted_evidence = rows,
                shared_context = shared
            }, options);
    }

    internal static AcademicSavedItemComparison[] SelectSavedItemComparisons(IEnumerable<AcademicNotice> notices) =>
        notices.SelectMany(notice => notice.SavedItemsForComparison.Select((item, index) => (Item: item, Rank: index)))
            .OrderBy(entry => entry.Rank).Select(entry => entry.Item).Distinct().Take(MaximumSavedItemComparisons).ToArray();

    private static IEnumerable<object> ComparisonRows(AiRequest request) => request.AcademicSavedItemComparisons.Select(item => new
    {
        item_id = item.ItemId,
        title = item.Title,
        kind = item.Kind switch
        {
            AcademicItemKind.Task => "task",
            AcademicItemKind.Notice => "notice",
            _ => "event"
        },
        course = item.Course,
        audience = item.Audience,
        date_role = item.DateRole switch
        {
            AcademicDateRole.Deadline => "deadline",
            AcademicDateRole.Start => "start",
            AcademicDateRole.ExamStartCutoff => "exam_start_cutoff",
            AcademicDateRole.PublishedDeadlinePending => "deadline_pending",
            _ => null
        },
        date = item.Date?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
        time = AcademicClockTime.Format(item.Time),
        end_time = AcademicClockTime.Format(item.EndTime),
        location = item.Location,
        time_wording = item.TimeWording,
        activity_title = item.ActivityTitle,
        session = item.Session is { } session ? new
        {
            date = session.Date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            time = AcademicClockTime.Format(session.Time),
            end_time = AcademicClockTime.Format(session.EndTime),
            location = session.Location
        } : null,
        scheduled_sessions = item.ScheduledSessions.Count == 0 ? null : item.ScheduledSessions.Select(slot => new
        {
            title = slot.Title,
            date = slot.Date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            time = AcademicClockTime.Format(slot.Time),
            end_time = AcademicClockTime.Format(slot.EndTime),
            location = slot.Location
        }),
        official = item.IsOfficial,
        completed = item.IsCompleted
    });

    private static object InlineCommunityRow(AiEvidence evidence) => new
    {
        message_id = evidence.MessageId,
        kind = EvidenceKind(evidence),
        notice_message_id = evidence.AcademicContextFor,
        material_type = MaterialType(evidence),
        material_title = evidence.AcademicLinkedMaterial?.Title,
        material_read = MaterialWasRead(evidence),
        explicit_reply = evidence.AcademicExplicitReplyContext,
        background_only = evidence.AcademicBackgroundOnly,
        related_group_background = evidence.AcademicRelatedGroupName is not null,
        related_group_name = evidence.AcademicRelatedGroupName,
        group_id = evidence.AcademicCommunityGroup!.Alias,
        background_group_id = evidence.AcademicBackgroundGroupId,
        group_name = evidence.AcademicCommunityGroup.DisplayName,
        sender = evidence.AcademicSender,
        text = evidence.Text,
        source_label = evidence.SourceLabel
    };

    private static string EvidenceKind(AiEvidence evidence) => evidence.AcademicLinkedMaterial is not null ? "linked_material" :
        evidence.AcademicContextFor is not null ? "context" : evidence.AcademicTranscriptOnly ? "transcript" : "notice";

    private static string? MaterialType(AiEvidence evidence) => evidence.AcademicLinkedMaterial switch
    {
        null => null,
        { Origin: AcademicMaterialOrigin.QqImage } => "qq_image_ocr",
        { Origin: AcademicMaterialOrigin.QqFile } => "qq_file_text",
        { IsImage: true } => "web_image_ocr",
        _ => "web_page"
    };

    private static bool? MaterialWasRead(AiEvidence evidence) =>
        evidence.AcademicLinkedMaterial is null ? null : !evidence.AcademicLinkedMaterialUnread;

    private readonly record struct CommunityMessage(string ArchiveId, AiAcademicCommunityGroup Group,
        string? BackgroundGroupId, string? Sender, string Text, string SentAtLabel)
    {
        internal static CommunityMessage? From(AiEvidence evidence) =>
            evidence.AcademicLinkedMaterial is null && evidence.AcademicMessageOrigin is { } origin
                ? new(origin.MessageId, evidence.AcademicCommunityGroup!, evidence.AcademicBackgroundGroupId,
                    evidence.AcademicSender, evidence.Text, origin.SentAtLabel)
                : null;
    }
}
