using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using QqAiAssistant.Contracts.Messages;
using QqAiAssistant.Contracts.Sources;

namespace QqAiAssistant.Sources.Import.Fixtures;

internal sealed class FixtureMessageSource : IFixtureMessageSource
{
    public const string SupportedSchema = "qq-ai-fixture/v1";
    public const string ParserVersion = "fixture-parser/1";
    private const int MaximumLineLength = 1024 * 1024;
    private const long MaximumFixtureBytes = 64L * 1024L * 1024L;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = false,
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };
    private static readonly Regex IsoTimestamp = new(
        "^(?<date>[0-9]{4}-[0-9]{2}-[0-9]{2}T[0-9]{2}:[0-9]{2}:[0-9]{2})(?:\\.(?<fraction>[0-9]{1,7}))?(?<zone>Z|[+-][0-9]{2}:[0-9]{2})$",
        RegexOptions.CultureInvariant | RegexOptions.ExplicitCapture,
        TimeSpan.FromMilliseconds(500));

    private readonly string _fixturePath;
    private readonly string _batchId;
    private readonly DateTimeOffset _observedAtUtc;

    public FixtureMessageSource(
        string fixturePath,
        string batchId,
        DateTimeOffset observedAt)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(fixturePath);
        ArgumentException.ThrowIfNullOrWhiteSpace(batchId);

        _fixturePath = Path.GetFullPath(fixturePath);
        var fixtureRoot = Path.GetFullPath(
            Path.Combine(AppContext.BaseDirectory, "Fixtures"));
        if (!_fixturePath.StartsWith(
                fixtureRoot + Path.DirectorySeparatorChar,
                StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException(
                "Fixture sources may only read the test output Fixtures directory.",
                nameof(fixturePath));
        }

        _batchId = RequireOpaque(
            batchId,
            nameof(batchId),
            MessageContractLimits.IdentifierMaximumLength);
        _observedAtUtc = observedAt.ToUniversalTime();
        if (observedAt == default)
        {
            throw new ArgumentException("Observation time is required.", nameof(observedAt));
        }
    }

    public MessageSourceType SourceType => MessageSourceType.Fixture;

    public async IAsyncEnumerable<SourceMessageEnvelope> ReadAsync(
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var fixture = new FileInfo(_fixturePath);
        if (!fixture.Exists)
        {
            throw new FileNotFoundException("Fixture file was not found.", _fixturePath);
        }
        if (fixture.Length > MaximumFixtureBytes)
        {
            throw new FixtureFormatException(
                0,
                $"fixture exceeds {MaximumFixtureBytes} bytes.");
        }

        await using var stream = new FileStream(
            _fixturePath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            bufferSize: 64 * 1024,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        using var reader = new StreamReader(
            stream,
            new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true),
            detectEncodingFromByteOrderMarks: true,
            bufferSize: 64 * 1024,
            leaveOpen: false);
        var boundedReader = new BoundedTextLineReader(reader);

        var lineNumber = 0;
        while (true)
        {
            string? line;
            try
            {
                line = await boundedReader.ReadLineAsync(
                    MaximumLineLength,
                    cancellationToken);
            }
            catch (LineTooLongException exception)
            {
                throw new FixtureFormatException(
                    lineNumber + 1,
                    $"line exceeds {MaximumLineLength} characters.",
                    exception);
            }

            if (line is null)
            {
                yield break;
            }

            lineNumber++;
            if (string.IsNullOrWhiteSpace(line))
            {
                continue;
            }

            yield return ParseLine(line, lineNumber);
        }
    }

    private SourceMessageEnvelope ParseLine(string rawLine, int lineNumber)
    {
        FixtureRecord record;
        try
        {
            record = JsonSerializer.Deserialize<FixtureRecord>(rawLine, JsonOptions) ??
                throw new JsonException("record is null.");
        }
        catch (JsonException exception)
        {
            throw new FixtureFormatException(
                lineNumber,
                "record is not valid fixture JSON.",
                exception);
        }

        try
        {
            if (!string.Equals(
                    record.Schema,
                    SupportedSchema,
                    StringComparison.Ordinal))
            {
                throw new InvalidOperationException(
                    $"unsupported schema '{record.Schema}'.");
            }

            var externalId = RequireOpaque(
                record.ExternalId,
                "external_id",
                MessageContractLimits.IdentifierMaximumLength);
            var groupId = RequireOpaque(
                record.GroupId,
                "group_id",
                MessageContractLimits.IdentifierMaximumLength);
            var groupName = RequireDisplay(record.GroupName, "group_name");
            var senderId = RequireOpaque(
                record.SenderId,
                "sender_id",
                MessageContractLimits.IdentifierMaximumLength);
            var senderName = RequireDisplay(record.SenderName, "sender_name");
            var (sentAt, sourceTimestamp) = ParseTimestamp(record.SentAt);
            if (record.Elements is null || record.Elements.Length == 0)
            {
                throw new InvalidOperationException("elements must be non-empty.");
            }

            var elements = record.Elements
                .Select((element, index) => new MessageElement(
                    index,
                    ParseKind(element.Kind),
                    RequireElementText(element.Text, $"elements[{index}].text"),
                    element.Attributes))
                .ToArray();
            var identity = MessageIdentity.CreateStableNative(groupId, externalId);
            var rawHash = Convert.ToHexString(
                    SHA256.HashData(Encoding.UTF8.GetBytes(rawLine)))
                .ToLowerInvariant();
            var observationId = StableId(
                "obs",
                _batchId,
                lineNumber.ToString(System.Globalization.CultureInfo.InvariantCulture),
                rawHash);
            var message = new CanonicalMessage(
                identity,
                groupId,
                groupName,
                senderId,
                senderName,
                sentAt,
                _observedAtUtc,
                _observedAtUtc,
                elements);
            var observation = new MessageObservation(
                observationId,
                message.MessageId,
                SourceType,
                _batchId,
                externalId,
                rawHash,
                SupportedSchema,
                ParserVersion,
                sourceTimestamp,
                parserWarnings: [],
                observedAt: _observedAtUtc);
            var envelope = new SourceMessageEnvelope(message, observation);
            if (envelope.Observation.SourceType != SourceType)
            {
                throw new InvalidOperationException(
                    "fixture observation source does not match its adapter.");
            }

            return envelope;
        }
        catch (Exception exception) when (
            exception is ArgumentException or InvalidOperationException)
        {
            throw new FixtureFormatException(
                lineNumber,
                exception.Message,
                exception);
        }
    }

    private static MessageElementKind ParseKind(string? kind) =>
        kind switch
        {
            "text" => MessageElementKind.Text,
            "link" => MessageElementKind.Link,
            "mention" => MessageElementKind.Mention,
            "file" => MessageElementKind.File,
            "image" => MessageElementKind.Image,
            "reply_reference" => MessageElementKind.ReplyReference,
            "unknown" => MessageElementKind.Unknown,
            _ => throw new InvalidOperationException(
                $"unsupported element kind '{kind}'.")
        };

    private static (DateTimeOffset Value, SourceTimestampMetadata Metadata)
        ParseTimestamp(string? sourceValue)
    {
        if (string.IsNullOrWhiteSpace(sourceValue))
        {
            throw new InvalidOperationException("sent_at is required.");
        }

        var normalized = sourceValue.Trim();
        var match = IsoTimestamp.Match(normalized);
        if (!match.Success || !DateTimeOffset.TryParseExact(
                normalized,
                [
                    "yyyy-MM-dd'T'HH:mm:ssK",
                    "yyyy-MM-dd'T'HH:mm:ss.FFFFFFFK"
                ],
                System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.None,
                out var parsed))
        {
            throw new InvalidOperationException(
                "sent_at must be an ISO-8601 timestamp with an explicit zone.");
        }

        var zone = match.Groups["zone"].Value;
        var status = zone == "Z"
            ? SourceTimeZoneStatus.ExplicitUtcDesignator
            : SourceTimeZoneStatus.ExplicitOffset;
        var metadata = new SourceTimestampMetadata(
            normalized,
            SourceTimestampKind.Iso8601,
            status,
            checked((int)parsed.Offset.TotalMinutes),
            match.Groups["fraction"].Length);
        return (metadata.UtcInstant, metadata);
    }

    private static string Require(string? value, string fieldName)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new InvalidOperationException($"{fieldName} is required.");
        }

        return value.Trim();
    }

    private static string RequireElementText(string? value, string fieldName)
    {
        if (value is null || value.Length == 0)
        {
            throw new InvalidOperationException($"{fieldName} is required.");
        }

        return value;
    }

    private static string RequireDisplay(string? value, string fieldName)
    {
        var normalized = Require(value, fieldName);
        if (normalized.Length > 256 || normalized.Any(char.IsControl))
        {
            throw new InvalidOperationException($"{fieldName} is invalid.");
        }

        return normalized;
    }

    private static string RequireOpaque(
        string? value,
        string fieldName,
        int maximumLength)
    {
        var normalized = Require(value, fieldName);
        if (normalized.Length > maximumLength ||
            normalized.Any(character =>
                !(char.IsAsciiLetterOrDigit(character) ||
                  character is '.' or '_' or ':' or '@' or '/' or '-')))
        {
            throw new InvalidOperationException(
                $"{fieldName} must be a bounded opaque identifier.");
        }

        return normalized;
    }

    private static string StableId(string prefix, params string[] parts)
    {
        var canonical = string.Join('\0', parts);
        var hash = Convert.ToHexString(
                SHA256.HashData(Encoding.UTF8.GetBytes(canonical)))
            .ToLowerInvariant();
        return $"{prefix}_{hash}";
    }

    private sealed record FixtureRecord(
        string? Schema,
        string? ExternalId,
        string? GroupId,
        string? GroupName,
        string? SenderId,
        string? SenderName,
        string? SentAt,
        FixtureElement[]? Elements);

    private sealed record FixtureElement(
        string? Kind,
        string? Text,
        Dictionary<string, string>? Attributes);

    private sealed class BoundedTextLineReader(StreamReader reader)
    {
        private readonly char[] _buffer = new char[4096];
        private int _offset;
        private int _count;

        public async ValueTask<string?> ReadLineAsync(
            int maximumCharacters,
            CancellationToken cancellationToken)
        {
            var builder = new StringBuilder();
            var sawInput = false;
            while (true)
            {
                if (_offset >= _count)
                {
                    _count = await reader.ReadAsync(
                        _buffer.AsMemory(),
                        cancellationToken);
                    _offset = 0;
                    if (_count == 0)
                    {
                        return sawInput ? TrimCarriageReturn(builder) : null;
                    }
                }

                var newline = Array.IndexOf(
                    _buffer,
                    '\n',
                    _offset,
                    _count - _offset);
                var segmentEnd = newline >= 0 ? newline : _count;
                var segmentLength = segmentEnd - _offset;
                if (builder.Length + segmentLength > maximumCharacters)
                {
                    throw new LineTooLongException();
                }

                builder.Append(_buffer, _offset, segmentLength);
                sawInput = true;
                _offset = newline >= 0 ? newline + 1 : _count;
                if (newline >= 0)
                {
                    return TrimCarriageReturn(builder);
                }
            }
        }

        private static string TrimCarriageReturn(StringBuilder builder)
        {
            if (builder.Length > 0 && builder[^1] == '\r')
            {
                builder.Length--;
            }

            return builder.ToString();
        }
    }

    private sealed class LineTooLongException : Exception
    {
    }
}
