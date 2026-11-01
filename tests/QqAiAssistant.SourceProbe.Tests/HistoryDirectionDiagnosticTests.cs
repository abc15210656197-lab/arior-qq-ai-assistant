using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using QqAiAssistant.Contracts.Messages;
using QqAiAssistant.Contracts.Sources;
using QqAiAssistant.OneBotGateway;
using QqAiAssistant.SourceProbe;
using Xunit;

namespace QqAiAssistant.SourceProbe.Tests;

public sealed class HistoryDirectionDiagnosticTests
{
    private static readonly DateTimeOffset Time = DateTimeOffset.Parse("2026-10-24T01:00:00Z");

    [Fact]
    public void InteriorAnchorHasKnownEarlierAndLaterEvidenceInsteadOfProbingAHistoryBoundary()
    {
        var page = new[] { Message("100", Time.AddMinutes(2)), Message("1", Time), Message("50", Time.AddMinutes(1)) };
        Assert.Equal(Time.AddMinutes(1), HistoryDirectionDiagnostic.SelectAnchor(page).Message.ServerTimestampUtc);
        Assert.Throws<ArgumentException>(() => HistoryDirectionDiagnostic.SelectAnchor([]));
        Assert.Throws<ArgumentException>(() => HistoryDirectionDiagnostic.SelectAnchor(Enumerable.Repeat(page[0], 51).ToArray()));
    }

    [Fact]
    public void ComparisonMeasuresEarlierMessagesAndNewSameSecondWithoutInferringIdOrder()
    {
        var latest = new[] { Message("100", Time), Message("1", Time.AddSeconds(1)) };
        var repeated = HistoryDirectionDiagnostic.Compare(latest, latest, Time);
        Assert.Equal(0, repeated.OlderCount); Assert.Equal(0, repeated.NewSameSecondCount);
        var older = HistoryDirectionDiagnostic.Compare(latest, [Message("99", Time.AddSeconds(-1)), Message("2", Time)], Time);
        Assert.Equal(1, older.OlderCount); Assert.Equal(1, older.NewSameSecondCount);
        Assert.True(older.Succeeded); Assert.Equal(2, older.Count);
    }

    [Fact]
    public void SelectionRequiresAnActiveExplicitSingleScopeOrCurrentScopedRepeatedCursor()
    {
        var scope = JsonSerializer.SerializeToNode(new
        {
            active = true, scope_generation = Guid.NewGuid(), conversation_ids = new[] { "20001" },
            start_inclusive = Time.AddDays(-1), end_exclusive = Time.AddDays(1)
        })!.AsObject();
        JsonObject Sync(string id, string code) => JsonSerializer.SerializeToNode(new
        { states = new[] { new { conversation_id = id, status = "错误码：" + code, observed_at = Time } } })!.AsObject();
        Assert.NotNull(HistoryDirectionDiagnostic.Select(scope, Sync("20001", "CursorRepeated")));
        Assert.NotNull(HistoryDirectionDiagnostic.Select(scope, Sync("20001", "SourceApiRejected")));
        Assert.Equal("20001", HistoryDirectionDiagnostic.Select(scope, Sync("99999", "CursorRepeated"))!.ConversationId);
        scope["conversation_ids"] = JsonSerializer.SerializeToNode(new[] { "20001", "30001" });
        Assert.Null(HistoryDirectionDiagnostic.Select(scope, Sync("20001", "SourceApiRejected")));
        Assert.Null(HistoryDirectionDiagnostic.Select(scope, Sync("99999", "CursorRepeated")));
        Assert.Equal("20001", HistoryDirectionDiagnostic.Select(scope, Sync("20001", "CursorRepeated"))!.ConversationId);
        scope["active"] = false;
        Assert.Null(HistoryDirectionDiagnostic.Select(scope, Sync("20001", "CursorRepeated")));
    }

    [Fact]
    public void ResultsHaveOnlyClosedMetadataAndNeverAssertHistoryCompletion()
    {
        var result = new HistoryDirectionDiagnosticResult(HistoryDirectionDiagnosticStatus.Completed,
            HistoryDirectionDiagnosticStage.FinalScopeCheck, 50,
            new(true, 50, 0, 0), new(true, 50, 49, 0));
        Assert.False(result.ArchiveMutationRequested); Assert.False(result.ModelRequestSubmitted);
        Assert.False(result.SourceValuesIncluded); Assert.False(result.HistoryCompleteAsserted);
        Assert.True(result.CountsRestrictedToAuthorizedWindow);
        var json = JsonSerializer.Serialize(result, new JsonSerializerOptions { Converters = { new JsonStringEnumConverter() } });
        Assert.DoesNotContain("20001", json); Assert.DoesNotContain("Cursor", json);
        Assert.DoesNotContain("OriginalText", json); Assert.DoesNotContain("MessageId", json);
        foreach (var type in new[] { typeof(HistoryDirectionDiagnosticResult), typeof(HistoryDirectionObservation) })
            Assert.DoesNotContain(type.GetProperties(BindingFlags.Public | BindingFlags.Instance), property =>
                property.PropertyType == typeof(string) || property.PropertyType == typeof(Uri) || property.PropertyType == typeof(Exception));
    }

    private static SourceMessageEnvelope Message(string id, DateTimeOffset time)
    {
        var value = JsonSerializer.SerializeToElement(new
        {
            group_id = "20001", user_id = "10001", message_id = id, time = time.ToUnixTimeSeconds(),
            sender = new { nickname = "Synthetic" }, message = new[] { new { type = "text", data = new { text = "Synthetic source" } } }
        });
        return OneBotMessageNormalizer.NormalizeGroupMessage(value, "Synthetic", Time.AddDays(1),
            MessageSourceType.NapCatBackfill, "batch_synthetic", new("10000", ConversationKind.Group, "20001"));
    }
}
