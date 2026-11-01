using System.Globalization;
using System.Text.Json;
using QqAiAssistant.Contracts.Messages;
using QqAiAssistant.Search.Authorization;

namespace QqAiAssistant.Platform.Windows.Storage;

public sealed partial class EncryptedMessageArchive
{
    /// <summary>
    /// Finds only a proven native reference for an exact message inside the supplied
    /// current scope. The opaque reference is for a read-only QQ lookup, never logs.
    /// </summary>
    public string? ReadScopedNativeMessageReference(QueryScope scope, string messageId, bool snowLuma = false)
    {
        // Each kernel can only resolve its own references; ask for the one currently connected.
        var (realtime, backfill) = snowLuma
            ? (MessageSourceType.SnowLumaRealtime, MessageSourceType.SnowLumaBackfill)
            : (MessageSourceType.NapCatRealtime, MessageSourceType.NapCatBackfill);
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentNullException.ThrowIfNull(messageId);
        lock (_sync)
        {
            ThrowIfDisposed();
            var source = ReadScopedMessage(scope, messageId);
            if (source is null || source.Identity.Kind != MessageIdentityKind.StableNative) return null;

            // Bound both row count and materialized bytes before decoding metadata.
            // Older, immutable message payloads need not be rewritten to recover the
            // native short ID already retained by the original intake observation.
            var rows = _connection.Query(
                "SELECT CASE WHEN length(CAST(payload AS BLOB))<=65536 THEN payload ELSE NULL END " +
                "FROM observations WHERE message_id=? AND source IN (?,?) ORDER BY rowid DESC LIMIT 32",
                source.MessageId, (int)realtime, (int)backfill);
            foreach (var row in rows)
            {
                if (row[0] is not { } payload) continue;
                try
                {
                    using var json = JsonDocument.Parse(payload, new JsonDocumentOptions { MaxDepth = 16 });
                    var metadata = json.RootElement;
                    if (metadata.ValueKind != JsonValueKind.Object ||
                        !metadata.TryGetProperty("MessageId", out var observedMessage) ||
                        observedMessage.ValueKind != JsonValueKind.String || observedMessage.GetString() != source.MessageId ||
                        !metadata.TryGetProperty("SourceType", out var sourceType) || sourceType.ValueKind != JsonValueKind.Number ||
                        !sourceType.TryGetInt32(out var kind) ||
                        (kind != (int)realtime && kind != (int)backfill) ||
                        !metadata.TryGetProperty("ExternalId", out var externalId) || externalId.ValueKind != JsonValueKind.String)
                        continue;
                    var reference = externalId.GetString();
                    if (snowLuma ? !SourceNativeIdentity.TryParseSnowLuma(reference, out _, out _) : !IsNativeMessageReference(reference))
                        continue;
                    if (!ObservationProvesMessageLocked((MessageSourceType)kind, source, reference)) continue;
                    return reference;
                }
                catch (JsonException) { /* Invalid metadata grants no source lookup. */ }
            }
            return null;
        }
    }

    private static bool IsNativeMessageReference(string? value) => value is { Length: > 0 and <= 20 } &&
        (value[0] == '-' ? value.Length > 1 && value.AsSpan(1).IndexOfAnyExceptInRange('0', '9') < 0 :
            value.AsSpan().IndexOfAnyExceptInRange('0', '9') < 0) &&
        long.TryParse(value, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out _);
}
