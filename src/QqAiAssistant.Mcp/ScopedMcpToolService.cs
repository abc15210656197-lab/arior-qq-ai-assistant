using System.Globalization;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using QqAiAssistant.Contracts.Messages;
using QqAiAssistant.Search.Authorization;
using QqAiAssistant.Search.Catalog;
using QqAiAssistant.Search.Query;

namespace QqAiAssistant.Mcp;

/// <summary>
/// Applies authorization before any archive read and once more after the
/// complete response is prepared. The transport cannot authorize a new scope.
/// </summary>
public sealed class ScopedMcpToolService(
    ActiveQueryScopeManager scopeManager,
    IMessageQueryStore messages,
    IMcpArchiveMetadataStore? metadata = null)
{
    private readonly ActiveQueryScopeManager _scopeManager = scopeManager ?? throw new ArgumentNullException(nameof(scopeManager));
    private readonly IMessageQueryStore _messages = messages ?? throw new ArgumentNullException(nameof(messages));
    private readonly IMcpArchiveMetadataStore _metadata = metadata ?? new EmptyMcpArchiveStore();
    public const int MaximumResultCharacters = 128 * 1024;
    // JSON-only channels: keep Chinese as UTF-8 text. The default encoder turns each
    // CJK character into a 6-character \uXXXX escape, so the 128 Ki-character limit
    // held only ~22k Chinese characters and the model read escaped text.
    internal static readonly JsonSerializerOptions WireJson = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    public JsonObject Call(string toolName, JsonElement arguments)
    {
        if (!McpToolCatalog.Names.Contains(toolName, StringComparer.Ordinal))
        {
            throw new ArgumentException("Unknown tool.", nameof(toolName));
        }
        if (arguments.ValueKind != JsonValueKind.Object)
        {
            throw InvalidArguments();
        }
        var definition = McpToolCatalog.CreateDefinitions().Single(node => node!["name"]!.GetValue<string>() == toolName)!;
        var allowed = definition["inputSchema"]!["properties"]!.AsObject().Select(pair => pair.Key).ToHashSet(StringComparer.Ordinal);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var argument in arguments.EnumerateObject())
        {
            if (!allowed.Contains(argument.Name) || !seen.Add(argument.Name))
            {
                throw InvalidArguments();
            }
        }

        if (toolName == "qq_get_active_scope")
        {
            var discovered = _scopeManager.GetCurrent();
            if (discovered is null)
            {
                return Serialize(new { active = false });
            }
            var active = _scopeManager.GetActive(discovered.Generation);
            var result = Serialize(new
            {
                active = true,
                scope_generation = active.Generation,
                group_ids = active.Scope.GroupIds.Where(id => !IsPrivateKey(id)).Order(StringComparer.Ordinal).ToArray(),
                conversation_ids = active.Scope.ConversationIds.Order(StringComparer.Ordinal).ToArray(),
                start_inclusive = active.Scope.StartUtcInclusive,
                end_exclusive = active.Scope.EndUtcExclusive,
                allow_context = active.Scope.AllowContext
            });
            _scopeManager.GetActive(active.Generation);
            return result;
        }

        var generationText = RequiredString(arguments, "scope_generation", 36);
        if (!Guid.TryParseExact(generationText, "D", out var generation) || generation == Guid.Empty)
        {
            throw InvalidArguments();
        }
        var scope = _scopeManager.GetActive(generation).Scope;
        JsonObject response;
        try
        {
            response = toolName switch
            {
                "qq_list_scope_groups" => ListGroups(scope, arguments),
                "qq_get_coverage" => Coverage(scope),
                "qq_search_messages" => Search(generation, scope, arguments),
                "qq_get_message_context" => Context(generation, scope, arguments),
                "qq_list_attachments" => Attachments(scope, arguments),
                "qq_read_attachment_text" => ReadAttachment(scope, arguments),
                "qq_get_sync_status" => SyncStatus(scope),
                _ => throw new ArgumentException("Unknown tool.", nameof(toolName))
            };
        }
        catch (FullScopeReadLimitException)
        {
            // The bounded full read refused before decoding; say so instead of a generic read error.
            throw ScopeTooLarge();
        }
        if (response.ToJsonString(WireJson).Length > MaximumResultCharacters)
        {
            throw new McpToolExecutionException("response_too_large", "Result exceeds the response limit; narrow the query or reduce maximum_results.");
        }
        _scopeManager.GetActive(generation);
        return response;
    }

    private JsonObject ListGroups(QueryScope scope, JsonElement arguments)
    {
        var offset = OptionalInteger(arguments, "offset", 0, 0, ConversationLimits.MaximumSelected);
        var maximum = OptionalInteger(arguments, "maximum_results", 200, 1, 200);
        var selected = scope.ConversationIds.Order(StringComparer.Ordinal).Skip(offset).Take(maximum).ToArray();
        var scopedMessages = InScope(scope);
        var perConversation = new Dictionary<string, (int Count, string? DisplayName)>(StringComparer.Ordinal);
        foreach (var message in scopedMessages)
        {
            if (perConversation.TryGetValue(message.GroupId, out var existing))
                perConversation[message.GroupId] = (existing.Count + 1, existing.DisplayName ?? message.GroupDisplayName);
            else
                perConversation[message.GroupId] = (1, message.GroupDisplayName);
        }
        var catalog = (_metadata.Snapshot().Conversations ?? [])
            .Where(item => scope.ConversationIds.Contains(item.ConversationId))
            .GroupBy(item => item.ConversationId, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.First(), StringComparer.Ordinal);
        return Serialize(new
        {
            total_conversations = scope.ConversationIds.Count,
            next_offset = offset + selected.Length < scope.ConversationIds.Count ? (int?)(offset + selected.Length) : null,
            groups = selected.Where(id => !IsPrivateKey(id)).Select(groupId =>
            {
                perConversation.TryGetValue(groupId, out var stats);
                return new
                {
                    group_id = groupId,
                    display_name = stats.DisplayName,
                    stored_messages_in_scope = stats.Count,
                    completeness = "not_asserted"
                };
            }).ToArray(),
            conversations = selected.Select(id =>
            {
                perConversation.TryGetValue(id, out var stats);
                return new
                {
                    conversation_id = id,
                    conversation_kind = IsPrivateKey(id) ? "private" : "group",
                    display_name = catalog.GetValueOrDefault(id)?.DisplayName ?? stats.DisplayName,
                    stored_messages_in_scope = stats.Count,
                    completeness = "not_asserted"
                };
            }).ToArray()
        });
    }

    private const int MaximumCoverageObservations = 100;

    private JsonObject Coverage(QueryScope scope)
    {
        var matching = _metadata.Snapshot().Coverage.Where(item => CoverageMatchesScope(item, scope)).ToArray();
        return Serialize(new
        {
            // Newest first: the latest attempts and failures matter most. Older
            // observations beyond the bound are counted, never silently dropped.
            observations = matching.OrderByDescending(item => item.ObservedAtUtc)
                .ThenByDescending(item => item.RequestedStartUtc ?? item.ObservedAtUtc)
                .ThenBy(item => item.GroupId, StringComparer.Ordinal).Take(MaximumCoverageObservations)
                .Select(item => ToCoverageObservation(item, scope)).ToArray(),
            total_observations = matching.Length,
            truncated = matching.Length > MaximumCoverageObservations,
            completeness = "not_asserted"
        });
    }

    private static bool CoverageMatchesScope(McpCoverageEvent item, QueryScope scope)
    {
        if (!scope.GroupIds.Contains(item.GroupId)) return false;
        if (item.RequestedStartUtc is { } start && item.RequestedEndUtc is { } end)
        {
            // Requested windows are not point-in-time observations, and neither
            // their end nor their actual later observation time is the query key.
            return start != default && end > start && start < scope.EndUtcExclusive && end > scope.StartUtcInclusive;
        }
        // Partial or unknown windows do not establish an overlap. Existing
        // four-argument records remain strictly bounded point observations.
        return item.RequestedStartUtc is null && item.RequestedEndUtc is null && item.ObservedAtUtc != default &&
               scope.Contains(item.GroupId, item.ObservedAtUtc);
    }

    private static object ToCoverageObservation(McpCoverageEvent item, QueryScope scope)
    {
        var hasWindow = item.RequestedStartUtc is not null && item.RequestedEndUtc is not null;
        return new
        {
            group_id = IsPrivateKey(item.GroupId) ? null : item.GroupId,
            conversation_id = item.GroupId,
            conversation_kind = IsPrivateKey(item.GroupId) ? "private" : "group",
            observed_at = item.ObservedAtUtc == default ? (DateTimeOffset?)null : item.ObservedAtUtc.ToUniversalTime(),
            kind = item.Kind,
            status = item.Status,
            requested_start_inclusive = hasWindow
                ? (DateTimeOffset?)(item.RequestedStartUtc!.Value < scope.StartUtcInclusive ? scope.StartUtcInclusive : item.RequestedStartUtc.Value)
                : null,
            requested_end_exclusive = hasWindow
                ? (DateTimeOffset?)(item.RequestedEndUtc!.Value > scope.EndUtcExclusive ? scope.EndUtcExclusive : item.RequestedEndUtc.Value)
                : null,
            window_semantics = hasWindow ? "requested_not_verified_coverage" : "point_observation"
        };
    }

    private JsonObject Search(Guid generation, QueryScope scope, JsonElement arguments)
    {
        var query = RequiredString(arguments, "query", 200);
        var maximum = OptionalInteger(arguments, "maximum_results", 20, 1, 100);
        if (arguments.TryGetProperty("group_ids", out _) && arguments.TryGetProperty("conversation_ids", out _))
            throw InvalidArguments();
        var legacyGroups = OptionalIdentifiers(arguments, "group_ids", ConversationLimits.MaximumSelected);
        if (legacyGroups?.Any(IsPrivateKey) == true) throw InvalidArguments();
        var groups = OptionalIdentifiers(arguments, "conversation_ids", ConversationLimits.MaximumSelected) ?? legacyGroups ?? scope.GroupIds;
        if (!groups.All(scope.GroupIds.Contains))
        {
            throw OutsideScope();
        }
        var start = OptionalTimestamp(arguments, "start_inclusive") ?? scope.StartUtcInclusive;
        var end = OptionalTimestamp(arguments, "end_exclusive") ?? scope.EndUtcExclusive;
        if (start < scope.StartUtcInclusive || end > scope.EndUtcExclusive || end <= start)
        {
            throw OutsideScope();
        }
        var senders = OptionalIdentifiers(arguments, "sender_ids", 100);
        var narrowed = new QueryScope(groups, start, end);
        var store = new FilteredStore(_messages, narrowed, senders);
        // Reuse the existing generation-bound query service. Prefiltering only
        // narrows data, and occurs before its result limit is applied.
        var hits = new ScopedMessageQueryService(_scopeManager, store).Search(generation, query, maximum);
        // Matches are the oldest first; reaching the bound means more may exist.
        return Serialize(new
        {
            matches = hits.Select(ToMessage).ToArray(), maximum_results = maximum,
            order = "oldest_first", limit_reached = hits.Count >= maximum
        });
    }

    private JsonObject Context(Guid generation, QueryScope scope, JsonElement arguments)
    {
        if (!_scopeManager.GetActive(generation).Scope.AllowContext)
        {
            throw new McpToolExecutionException("context_not_authorized", "The current scope does not authorize message context.");
        }
        var messageId = RequiredString(arguments, "message_id", 160);
        var before = OptionalInteger(arguments, "before", 3, 0, 10);
        var after = OptionalInteger(arguments, "after", 3, 0, 10);
        var scoped = InScope(scope);
        var anchor = scoped.SingleOrDefault(message => message.MessageId == messageId) ?? throw ObjectUnavailable();
        var sameGroup = scoped.Where(message => message.GroupId == anchor.GroupId)
            .OrderBy(message => message.ServerTimestampUtc).ThenBy(message => message.MessageId, StringComparer.Ordinal).ToArray();
        var index = Array.FindIndex(sameGroup, message => message.MessageId == messageId);
        var from = Math.Max(0, index - before);
        var count = Math.Min(sameGroup.Length, index + after + 1) - from;
        return Serialize(new { anchor_message_id = messageId, messages = sameGroup.Skip(from).Take(count).Select(ToMessage).ToArray() });
    }

    private JsonObject Attachments(QueryScope scope, JsonElement arguments)
    {
        var maximum = OptionalInteger(arguments, "maximum_results", 20, 1, 100);
        var offset = OptionalInteger(arguments, "offset", 0, 0, 100_000);
        var messageId = OptionalString(arguments, "message_id", 160);
        if (_metadata is IMcpAttachmentPageStore pagedStore && _messages is IScopedMessageLookupStore lookupStore)
        {
            CanonicalMessage? singleSource = null;
            if (messageId is not null)
            {
                singleSource = lookupStore.ReadScopedMessage(scope, messageId) ?? throw ObjectUnavailable();
            }
            var pageItems = pagedStore.ListAttachments(scope, messageId, maximum, offset);
            var sourceCache = new Dictionary<string, CanonicalMessage?>(StringComparer.Ordinal);
            if (singleSource is not null) sourceCache[singleSource.MessageId] = singleSource;
            CanonicalMessage? ResolveSource(string sourceId)
            {
                if (!sourceCache.TryGetValue(sourceId, out var resolved))
                    sourceCache[sourceId] = resolved = lookupStore.ReadScopedMessage(scope, sourceId);
                return resolved;
            }
            var pageAttachments = pageItems
                .Where(item => (messageId is null || item.SourceMessageId == messageId) && ResolveSource(item.SourceMessageId) is not null)
                .OrderBy(item => item.AttachmentId, StringComparer.Ordinal)
                .Take(maximum)
                .Select(item => new
                {
                    attachment_id = item.AttachmentId,
                    source_message_id = item.SourceMessageId,
                    display_name = item.DisplayName,
                    parsed_text_available = true,
                    source = ToSource(ResolveSource(item.SourceMessageId)!)
                }).ToArray();
            return Serialize(new { attachments = pageAttachments, next_offset = pageAttachments.Length == maximum ? (int?)(offset + pageAttachments.Length) : null });
        }
        var scoped = InScope(scope).ToDictionary(message => message.MessageId, StringComparer.Ordinal);
        if (messageId is not null && !scoped.ContainsKey(messageId))
        {
            throw ObjectUnavailable();
        }
        var available = _metadata is IMcpAttachmentPageStore pages
            ? pages.ListAttachments(scope, messageId, maximum, offset) : _metadata.Snapshot().Attachments;
        var attachments = available
            .Where(item => scoped.ContainsKey(item.SourceMessageId) && (messageId is null || item.SourceMessageId == messageId))
            .OrderBy(item => item.AttachmentId, StringComparer.Ordinal)
            .Skip(_metadata is IMcpAttachmentPageStore ? 0 : offset).Take(maximum)
            .Select(item => new
            {
                attachment_id = item.AttachmentId,
                source_message_id = item.SourceMessageId,
                display_name = item.DisplayName,
                parsed_text_available = item.ParsedText is not null || _metadata is IMcpAttachmentPageStore,
                source = ToSource(scoped[item.SourceMessageId])
            }).ToArray();
        return Serialize(new { attachments, next_offset = attachments.Length == maximum ? (int?)(offset + attachments.Length) : null });
    }

    private JsonObject ReadAttachment(QueryScope scope, JsonElement arguments)
    {
        var id = RequiredString(arguments, "attachment_id", 160);
        var offset = OptionalInteger(arguments, "offset", 0, 0, 32 * 1024 * 1024);
        var maximum = OptionalInteger(arguments, "maximum_characters", 4_000, 1, 8_000);
        if (_metadata is IMcpAttachmentPageStore pageStore)
        {
            var page = pageStore.ReadAttachmentText(scope, id, offset, maximum);
            var source = _messages is IScopedMessageLookupStore lookup
                ? lookup.ReadScopedMessage(scope, page.SourceMessageId)
                : InScope(scope).SingleOrDefault(item => item.MessageId == page.SourceMessageId);
            if (source is null) throw ObjectUnavailable();
            return Serialize(new { attachment_id = page.AttachmentId, source_message_id = page.SourceMessageId,
                offset = page.Offset, text = page.Text, next_offset = page.NextOffset, locator = page.Locator,
                source = ToSource(source) });
        }
        var scoped = InScope(scope).ToDictionary(message => message.MessageId, StringComparer.Ordinal);
        var attachment = _metadata.Snapshot().Attachments.SingleOrDefault(item => item.AttachmentId == id && scoped.ContainsKey(item.SourceMessageId))
            ?? throw ObjectUnavailable();
        if (attachment.ParsedText is null)
        {
            throw new McpToolExecutionException("text_not_available", "This attachment has no safely parsed text in the local archive.");
        }
        if (offset > attachment.ParsedText.Length)
        {
            throw InvalidArguments();
        }
        var count = Math.Min(maximum, attachment.ParsedText.Length - offset);
        return Serialize(new
        {
            attachment_id = id,
            source_message_id = attachment.SourceMessageId,
            offset,
            text = attachment.ParsedText.Substring(offset, count),
            next_offset = offset + count < attachment.ParsedText.Length ? (int?)(offset + count) : null,
            source = ToSource(scoped[attachment.SourceMessageId])
        });
    }

    private JsonObject SyncStatus(QueryScope scope) => Serialize(new
    {
        states = _metadata.Snapshot().SyncStates
            .Where(item => scope.GroupIds.Contains(item.GroupId))
            .GroupBy(item => item.GroupId, StringComparer.Ordinal)
            .Select(group => group.OrderByDescending(item => item.ObservedAtUtc).First())
            .OrderBy(item => item.GroupId, StringComparer.Ordinal).Take(ConversationLimits.MaximumSelected)
            .Select(item => new
            {
                group_id = IsPrivateKey(item.GroupId) ? null : item.GroupId,
                conversation_id = item.GroupId,
                observed_at = item.ObservedAtUtc == default ? (DateTimeOffset?)null : item.ObservedAtUtc.ToUniversalTime(),
                status = item.Status,
                status_semantics = "latest_current_diagnostic_not_historical_coverage"
            }).ToArray(),
        query_window_completeness = "not_asserted"
    });

    private CanonicalMessage[] InScope(QueryScope scope) => (_messages is IFullScopeMessageQueryStore full
            ? full.ReadFullScope(scope) : _messages.SnapshotMessages(scope))
        .Where(message => scope.Contains(message.GroupId, message.ServerTimestampUtc)).ToArray();

    private static object ToMessage(MessageSearchHit hit) => new
    {
        message_id = hit.MessageId,
        conversation_id = hit.GroupId, conversation_kind = IsPrivateKey(hit.GroupId) ? "private" : "group",
        group_id = IsPrivateKey(hit.GroupId) ? null : hit.GroupId, group_name = IsPrivateKey(hit.GroupId) ? null : hit.GroupDisplayName,
        conversation_name = hit.GroupDisplayName,
        sender_name = hit.SenderDisplayName, sent_at = hit.ServerTimestampUtc,
        original_text = hit.OriginalText, citation = hit.Citation
    };

    private static object ToMessage(CanonicalMessage message) => ToMessage(new MessageSearchHit(
        message.MessageId, message.GroupId, message.GroupDisplayName, message.SenderDisplayName,
        message.ServerTimestampUtc, message.VisibleText));

    private static object ToSource(CanonicalMessage message) => new
    {
        message_id = message.MessageId,
        group_id = IsPrivateKey(message.GroupId) ? null : message.GroupId,
        group_name = IsPrivateKey(message.GroupId) ? null : message.GroupDisplayName,
        conversation_id = message.GroupId,
        conversation_kind = IsPrivateKey(message.GroupId) ? "private" : "group",
        conversation_name = message.GroupDisplayName,
        sender_name = message.SenderDisplayName,
        sent_at = message.ServerTimestampUtc,
        citation = new MessageSearchHit(message.MessageId, message.GroupId, message.GroupDisplayName,
            message.SenderDisplayName, message.ServerTimestampUtc, message.VisibleText).Citation
    };

    private static bool IsPrivateKey(string id) => id.StartsWith("qqdm:", StringComparison.Ordinal);

    private static JsonObject Serialize(object value) => JsonSerializer.SerializeToNode(value)!.AsObject();

    private static string RequiredString(JsonElement arguments, string name, int maximum) =>
        OptionalString(arguments, name, maximum) ?? throw InvalidArguments();

    private static string? OptionalString(JsonElement arguments, string name, int maximum)
    {
        if (!arguments.TryGetProperty(name, out var value))
        {
            return null;
        }
        if (value.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(value.GetString()) ||
            value.GetString()!.Length > maximum || value.GetString()!.Any(char.IsControl))
        {
            throw InvalidArguments();
        }
        return value.GetString()!.Trim();
    }

    private static int OptionalInteger(JsonElement arguments, string name, int fallback, int minimum, int maximum)
    {
        if (!arguments.TryGetProperty(name, out var value))
        {
            return fallback;
        }
        if (value.ValueKind != JsonValueKind.Number || !value.TryGetInt32(out var number) || number < minimum || number > maximum)
        {
            throw InvalidArguments();
        }
        return number;
    }

    private static IReadOnlySet<string>? OptionalIdentifiers(JsonElement arguments, string name, int maximum)
    {
        if (!arguments.TryGetProperty(name, out var value))
        {
            return null;
        }
        if (value.ValueKind != JsonValueKind.Array || value.GetArrayLength() is < 1 || value.GetArrayLength() > maximum)
        {
            throw InvalidArguments();
        }
        var result = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in value.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(item.GetString()) ||
                item.GetString()!.Length > 160 || item.GetString()!.Any(char.IsControl) || !result.Add(item.GetString()!.Trim()))
            {
                throw InvalidArguments();
            }
        }
        return result;
    }

    private static DateTimeOffset? OptionalTimestamp(JsonElement arguments, string name)
    {
        var text = OptionalString(arguments, name, 40);
        if (text is null)
        {
            return null;
        }
        if (!DateTimeOffset.TryParseExact(text, ["yyyy-MM-dd'T'HH:mm:ssK", "yyyy-MM-dd'T'HH:mm:ss.FFFFFFFK"],
            CultureInfo.InvariantCulture, DateTimeStyles.None, out var timestamp) ||
            !(text.EndsWith('Z') || (text.Length >= 6 && text[^6] is '+' or '-')))
        {
            throw InvalidArguments();
        }
        return timestamp.ToUniversalTime();
    }

    private static McpToolExecutionException InvalidArguments() => new("invalid_arguments", "Arguments must match the published bounded tool schema.");
    private static McpToolExecutionException OutsideScope() => new("outside_scope", "Arguments may only narrow the current authorized scope.");
    private static McpToolExecutionException ObjectUnavailable() => new("object_unavailable", "The requested object is unavailable in the current scope.");
    private static McpToolExecutionException ScopeTooLarge() => new("scope_too_large",
        "The requested range exceeds the local full-read limit (100,000 messages or 64 MiB). Narrow conversation_ids or " +
        "start_inclusive/end_exclusive where the tool accepts them, or narrow the authorized time range in the client.");

    /// <summary>
    /// Narrows to the requested conversations, time and senders before the
    /// query engine applies its result limit. Search uses the archive's SQL
    /// candidate query when no sender filter is present; otherwise the bounded
    /// full read refuses an oversized scope instead of decoding it without limit.
    /// </summary>
    private sealed class FilteredStore(IMessageQueryStore source, QueryScope scope, IReadOnlySet<string>? senders) : IOptimizedMessageQueryStore
    {
        public IReadOnlyList<CanonicalMessage> SnapshotMessages() => Filter(ReadBounded());

        public IReadOnlyList<CanonicalMessage> SearchCandidates(QueryScope authorized, string query, int maximumResults) =>
            senders is null && source is IOptimizedMessageQueryStore optimized
                ? Filter(optimized.SearchCandidates(scope, query, maximumResults))
                : Filter(ReadBounded());

        private IReadOnlyList<CanonicalMessage> ReadBounded() =>
            source is IFullScopeMessageQueryStore full ? full.ReadFullScope(scope) : source.SnapshotMessages(scope);

        private CanonicalMessage[] Filter(IReadOnlyList<CanonicalMessage> messages) => messages
            .Where(message => scope.Contains(message.GroupId, message.ServerTimestampUtc) && (senders is null || senders.Contains(message.SenderId))).ToArray();
    }
}
