using System.Text.Json;
using System.Text.Json.Nodes;
using QqAiAssistant.Contracts.Messages;
using QqAiAssistant.Contracts.Sources;
using QqAiAssistant.OneBotGateway;

namespace QqAiAssistant.OneBotGateway.Tests;

/// <summary>Only synthetic messages. Diagnostic fields contain no input values.</summary>
public sealed class SourceValidationDiagnosticTests
{
    private static readonly DateTimeOffset Observed = DateTimeOffset.Parse("2026-10-24T01:00:00Z");

    public static IEnumerable<object[]> Cases()
    {
        foreach (var kind in new[] { ConversationKind.Group, ConversationKind.Private })
        {
            yield return [kind, "missing-time", SourceValidationStage.Timestamp, SourceValidationField.Time, SourceValidationReason.Missing];
            yield return [kind, "milliseconds", SourceValidationStage.Timestamp, SourceValidationField.Time, SourceValidationReason.OutOfRange];
            yield return [kind, "time-type", SourceValidationStage.Timestamp, SourceValidationField.Time, SourceValidationReason.WrongType];
            yield return [kind, "missing-message", SourceValidationStage.Segment, SourceValidationField.Message, SourceValidationReason.Missing];
            yield return [kind, "129-segments", SourceValidationStage.Segment, SourceValidationField.Message, SourceValidationReason.TooManySegments];
            yield return [kind, "long-text", SourceValidationStage.Segment, SourceValidationField.Text, SourceValidationReason.TextTooLong];
            yield return [kind, "long-url", SourceValidationStage.ElementConstruction, SourceValidationField.Url, SourceValidationReason.AttributeTooLong];
            yield return [kind, "control-file", SourceValidationStage.ElementConstruction, SourceValidationField.File, SourceValidationReason.UnsupportedControl];
            yield return [kind, "missing-data", SourceValidationStage.Segment, SourceValidationField.SegmentData, SourceValidationReason.Missing];
            yield return [kind, "invalid-link", SourceValidationStage.Segment, SourceValidationField.Url, SourceValidationReason.InvalidLink];
            yield return [kind, "invalid-sender", SourceValidationStage.Envelope, SourceValidationField.SenderId, SourceValidationReason.InvalidIdentifier];
            yield return [kind, "other-account", SourceValidationStage.Envelope, SourceValidationField.AccountId, SourceValidationReason.ConstraintViolation];
        }
        yield return [ConversationKind.Private, "other-target", SourceValidationStage.Envelope, SourceValidationField.ConversationId, SourceValidationReason.ConstraintViolation];
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public void KnownValidationFailuresAreExplainedWithoutAcceptingOrEchoingTheInput(ConversationKind kind, string fault,
        SourceValidationStage stage, SourceValidationField field, SourceValidationReason reason)
    {
        var value = JsonNode.Parse("""
            {"group_id":"123456","self_id":"10001000","user_id":"123456","message_id":"98765",
             "time":1787209200,"sender":{"nickname":"Synthetic"},"message_type":"group",
             "message":[{"type":"text","data":{"text":"Synthetic secret source"}}]}
            """)!;
        if (kind == ConversationKind.Private) { value["group_id"] = "0"; value["message_type"] = "private"; }
        switch (fault)
        {
            case "missing-time": value.AsObject().Remove("time"); break;
            case "milliseconds": value["time"] = 1787209200123L; break;
            case "time-type": value["time"] = new JsonArray(1, 2); break;
            case "missing-message": value.AsObject().Remove("message"); break;
            case "129-segments": value["message"] = new JsonArray(Enumerable.Range(0, 129)
                .Select(_ => JsonNode.Parse("""{"type":"text","data":{"text":"x"}}""")).ToArray()); break;
            case "long-text": value["message"]![0]!["data"]!["text"] = new string('x', 65537); break;
            case "long-url": value["message"] = Segment("image", new JsonObject { ["url"] = "https://example.invalid/" + new string('x', 2048) }); break;
            case "control-file": value["message"] = Segment("file", new JsonObject { ["file_id"] = "Synthetic\u0001secret" }); break;
            case "missing-data": value["message"]![0]!.AsObject().Remove("data"); break;
            case "invalid-link": value["message"] = Segment("share", new JsonObject { ["url"] = "file:///synthetic-secret" }); break;
            case "invalid-sender": value["user_id"] = "bad-synthetic"; break;
            case "other-account": value["self_id"] = "999999"; break;
            case "other-target": value["target_id"] = "999999"; break;
            default: throw new InvalidOperationException();
        }
        using var document = JsonDocument.Parse(value.ToJsonString());
        var error = Assert.Throws<OneBotGatewayException>(() => Normalize(document.RootElement, kind));
        Assert.Equal(stage, error.ValidationStage);
        Assert.Equal(field, error.ValidationField);
        Assert.Equal(reason, error.ValidationReason);
        if (fault == "invalid-sender") Assert.Equal(OneBotGatewayFailure.InvalidMessage, error.Failure);
        Assert.DoesNotContain("secret", error.ToString(), StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("1787209200123", error.ToString(), StringComparison.Ordinal);
        Assert.Null(error.InnerException);
    }

    [Fact]
    public void DiagnosticsRejectUndeclaredEnumValuesAndKeepTheirDetailsWhenPhaseIsAttached()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new OneBotGatewayException("Synthetic", OneBotGatewayFailure.InvalidMessage,
            readPhase: (SourceReadPhase)999));
        Assert.Throws<ArgumentOutOfRangeException>(() => new OneBotGatewayException("Synthetic", OneBotGatewayFailure.InvalidMessage,
            validationStage: (SourceValidationStage)999));
        Assert.Throws<ArgumentOutOfRangeException>(() => new OneBotGatewayException("Synthetic", OneBotGatewayFailure.InvalidMessage,
            validationField: (SourceValidationField)999));
        Assert.Throws<ArgumentOutOfRangeException>(() => new OneBotGatewayException("Synthetic", OneBotGatewayFailure.InvalidMessage,
            validationReason: (SourceValidationReason)999));
        var error = new OneBotGatewayException("Synthetic", OneBotGatewayFailure.InvalidMessage,
            validationStage: SourceValidationStage.Timestamp, validationField: SourceValidationField.Time,
            validationReason: SourceValidationReason.OutOfRange).WithDiagnostics(readPhase: SourceReadPhase.CursorProbe,
                stage: SourceValidationStage.Envelope, field: SourceValidationField.Message);
        Assert.Equal(SourceReadPhase.CursorProbe, error.ReadPhase);
        Assert.Equal(SourceValidationStage.Timestamp, error.ValidationStage);
        Assert.Equal(SourceValidationField.Time, error.ValidationField);
        Assert.Equal(SourceValidationReason.OutOfRange, error.ValidationReason);
    }

    private static JsonArray Segment(string type, JsonObject data) => new(new JsonObject { ["type"] = type, ["data"] = data });
    private static object Normalize(JsonElement value, ConversationKind kind) => kind == ConversationKind.Group
        ? OneBotMessageNormalizer.NormalizeGroupMessage(value, "Synthetic conversation", Observed,
            MessageSourceType.NapCatBackfill, "batch_synthetic", new("10001000", kind, "123456"))
        : OneBotMessageNormalizer.NormalizePrivateMessage(value, new(new("10001000", kind, "123456"), "Synthetic conversation"),
            Observed, MessageSourceType.NapCatBackfill, "batch_synthetic");
}
