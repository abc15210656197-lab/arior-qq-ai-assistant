using System.Globalization;
using System.Text.RegularExpressions;

namespace QqAiAssistant.Contracts.Messages;

public enum MessageSourceType
{
    Fixture,
    UserImport,
    NapCatRealtime,
    NapCatBackfill,
    // Persisted as integers: new kernels are appended so older rows keep their meaning.
    SnowLumaRealtime,
    SnowLumaBackfill
}

public enum ParserWarningCode
{
    UnknownElementOmitted,
    UnsupportedMetadataOmitted,
    FieldTruncated,
    TimestampPrecisionReduced
}

public sealed record ParserWarning
{
    public ParserWarning(
        ParserWarningCode code,
        string fieldPath,
        int occurrenceCount = 1)
    {
        if (!Enum.IsDefined(code))
        {
            throw new ArgumentOutOfRangeException(nameof(code));
        }
        ArgumentException.ThrowIfNullOrWhiteSpace(fieldPath);
        var normalizedPath = fieldPath.Trim();
        if (normalizedPath.Length > 120 ||
            normalizedPath.Any(character =>
                !(char.IsAsciiLetterOrDigit(character) ||
                  character is '.' or '_' or '[' or ']' or '-')))
        {
            throw new ArgumentException(
                "Warning field paths must be bounded schema paths.",
                nameof(fieldPath));
        }
        ArgumentOutOfRangeException.ThrowIfLessThan(occurrenceCount, 1);

        Code = code;
        FieldPath = normalizedPath;
        OccurrenceCount = occurrenceCount;
    }

    public ParserWarningCode Code { get; }

    public string FieldPath { get; }

    public int OccurrenceCount { get; }
}

public enum SourceTimestampKind
{
    Iso8601,
    UnixSeconds,
    UnixMilliseconds
}

public enum SourceTimeZoneStatus
{
    ExplicitUtcDesignator,
    ExplicitOffset,
    Absent
}

public sealed record SourceTimestampMetadata
{
    private static readonly Regex Iso8601Timestamp = new(
        "^(?<date>[0-9]{4}-[0-9]{2}-[0-9]{2}T[0-9]{2}:[0-9]{2}:[0-9]{2})(?:\\.(?<fraction>[0-9]{1,7}))?(?<zone>Z|[+-][0-9]{2}:[0-9]{2})$",
        RegexOptions.CultureInvariant | RegexOptions.ExplicitCapture);
    private static readonly Regex UnixTimestamp = new(
        "^[+-]?[0-9]+$",
        RegexOptions.CultureInvariant);

    public SourceTimestampMetadata(
        string normalizedSourceValue,
        SourceTimestampKind kind,
        SourceTimeZoneStatus timeZoneStatus,
        int? originalUtcOffsetMinutes,
        int fractionalSecondDigits)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(normalizedSourceValue);
        if (!Enum.IsDefined(kind))
        {
            throw new ArgumentOutOfRangeException(nameof(kind));
        }
        if (!Enum.IsDefined(timeZoneStatus))
        {
            throw new ArgumentOutOfRangeException(nameof(timeZoneStatus));
        }

        var normalized = normalizedSourceValue.Trim();
        if (normalized.Length > 40 ||
            normalized.Any(character =>
                !(char.IsAsciiDigit(character) ||
                  character is '-' or '+' or ':' or '.' or 'T' or 'Z')))
        {
            throw new ArgumentException(
                "Source timestamps must use a bounded machine timestamp representation.",
                nameof(normalizedSourceValue));
        }
        if (originalUtcOffsetMinutes is < -14 * 60 or > 14 * 60)
        {
            throw new ArgumentOutOfRangeException(nameof(originalUtcOffsetMinutes));
        }
        if (fractionalSecondDigits is < 0 or > 7)
        {
            throw new ArgumentOutOfRangeException(nameof(fractionalSecondDigits));
        }
        var parsed = kind switch
        {
            SourceTimestampKind.Iso8601 => ParseIso8601(normalized),
            SourceTimestampKind.UnixSeconds => ParseUnix(normalized, milliseconds: false),
            SourceTimestampKind.UnixMilliseconds => ParseUnix(normalized, milliseconds: true),
            _ => throw new ArgumentOutOfRangeException(nameof(kind))
        };
        if (timeZoneStatus != parsed.TimeZoneStatus ||
            originalUtcOffsetMinutes != parsed.UtcOffsetMinutes ||
            fractionalSecondDigits != parsed.FractionalSecondDigits)
        {
            throw new ArgumentException(
                "Source timestamp declarations do not match the machine value.");
        }

        NormalizedSourceValue = normalized;
        Kind = kind;
        TimeZoneStatus = timeZoneStatus;
        OriginalUtcOffsetMinutes = originalUtcOffsetMinutes;
        FractionalSecondDigits = fractionalSecondDigits;
        UtcInstant = parsed.UtcInstant;
    }

    public string NormalizedSourceValue { get; }

    public SourceTimestampKind Kind { get; }

    public SourceTimeZoneStatus TimeZoneStatus { get; }

    public int? OriginalUtcOffsetMinutes { get; }

    public int FractionalSecondDigits { get; }

    public DateTimeOffset UtcInstant { get; }

    private static ParsedTimestamp ParseIso8601(string sourceValue)
    {
        var match = Iso8601Timestamp.Match(sourceValue);
        if (!match.Success || !DateTimeOffset.TryParseExact(
                sourceValue,
                [
                    "yyyy-MM-dd'T'HH:mm:ssK",
                    "yyyy-MM-dd'T'HH:mm:ss.FFFFFFFK"
                ],
                CultureInfo.InvariantCulture,
                DateTimeStyles.None,
                out var parsed))
        {
            throw new ArgumentException(
                "ISO-8601 source timestamps require an explicit Z or numeric offset.",
                nameof(sourceValue));
        }

        var zone = match.Groups["zone"].Value;
        return new ParsedTimestamp(
            parsed.ToUniversalTime(),
            zone == "Z"
                ? SourceTimeZoneStatus.ExplicitUtcDesignator
                : SourceTimeZoneStatus.ExplicitOffset,
            checked((int)parsed.Offset.TotalMinutes),
            match.Groups["fraction"].Length);
    }

    private static ParsedTimestamp ParseUnix(string sourceValue, bool milliseconds)
    {
        if (!UnixTimestamp.IsMatch(sourceValue) ||
            !long.TryParse(
                sourceValue,
                NumberStyles.AllowLeadingSign,
                CultureInfo.InvariantCulture,
                out var value))
        {
            throw new ArgumentException(
                "Unix source timestamps must be signed base-10 integers.",
                nameof(sourceValue));
        }

        try
        {
            var parsed = milliseconds
                ? DateTimeOffset.FromUnixTimeMilliseconds(value)
                : DateTimeOffset.FromUnixTimeSeconds(value);
            return new ParsedTimestamp(
                parsed.ToUniversalTime(),
                SourceTimeZoneStatus.Absent,
                UtcOffsetMinutes: null,
                FractionalSecondDigits: 0);
        }
        catch (ArgumentOutOfRangeException exception)
        {
            throw new ArgumentException(
                "Unix source timestamp is outside the supported date range.",
                nameof(sourceValue),
                exception);
        }
    }

    private sealed record ParsedTimestamp(
        DateTimeOffset UtcInstant,
        SourceTimeZoneStatus TimeZoneStatus,
        int? UtcOffsetMinutes,
        int FractionalSecondDigits);
}

public sealed record MessageObservation
{
    public MessageObservation(
        string observationId,
        string messageId,
        MessageSourceType sourceType,
        string batchId,
        string? externalId,
        string rawPayloadSha256,
        string schemaVersion,
        string parserVersion,
        SourceTimestampMetadata sourceTimestamp,
        IReadOnlyList<ParserWarning>? parserWarnings,
        DateTimeOffset observedAt)
    {
        if (!Enum.IsDefined(sourceType))
        {
            throw new ArgumentOutOfRangeException(nameof(sourceType));
        }
        ArgumentException.ThrowIfNullOrWhiteSpace(rawPayloadSha256);

        if (rawPayloadSha256.Length != 64 ||
            rawPayloadSha256.Any(character =>
                !char.IsAsciiHexDigit(character) || char.IsUpper(character)))
        {
            throw new ArgumentException(
                "Raw payload SHA-256 must contain 64 lowercase hexadecimal characters.",
                nameof(rawPayloadSha256));
        }

        if (observedAt == default)
        {
            throw new ArgumentException("Observation time must be present.", nameof(observedAt));
        }

        ObservationId = OpaqueIdentifierRules.Require(observationId, nameof(observationId));
        MessageId = OpaqueIdentifierRules.Require(messageId, nameof(messageId));
        SourceType = sourceType;
        BatchId = OpaqueIdentifierRules.Require(batchId, nameof(batchId));
        ExternalId = string.IsNullOrWhiteSpace(externalId)
            ? null
            : OpaqueIdentifierRules.Require(externalId, nameof(externalId));
        RawPayloadSha256 = rawPayloadSha256;
        SchemaVersion = OpaqueIdentifierRules.Require(schemaVersion, nameof(schemaVersion));
        ParserVersion = OpaqueIdentifierRules.Require(parserVersion, nameof(parserVersion));
        SourceTimestamp = sourceTimestamp ??
            throw new ArgumentNullException(nameof(sourceTimestamp));
        var normalizedWarnings = (parserWarnings ?? [])
            .Distinct()
            .ToArray();
        if (normalizedWarnings.Length > 20)
        {
            throw new ArgumentException(
                "An observation cannot contain more than 20 parser warnings.",
                nameof(parserWarnings));
        }

        ParserWarnings = Array.AsReadOnly(normalizedWarnings);
        ObservedAtUtc = observedAt.ToUniversalTime();
    }

    public string ObservationId { get; }

    public string MessageId { get; }

    public MessageSourceType SourceType { get; }

    public string BatchId { get; }

    public string? ExternalId { get; }

    public string RawPayloadSha256 { get; }

    public string SchemaVersion { get; }

    public string ParserVersion { get; }

    public SourceTimestampMetadata SourceTimestamp { get; }

    public IReadOnlyList<ParserWarning> ParserWarnings { get; }

    public DateTimeOffset ObservedAtUtc { get; }

}
