using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using QqAiAssistant.SourceProbe;
using Xunit;

namespace QqAiAssistant.SourceProbe.Tests;

public sealed class HistoryConflictDiagnosticTests
{
    private static readonly Guid Generation = Guid.Parse("99f510f7-8075-4cc1-9bf3-2c2f56940c1b");
    private static JsonObject Scope() => JsonSerializer.SerializeToNode(new
    {
        active = true, scope_generation = Generation.ToString(), conversation_ids = new[] { "20001", "qqdm:10001:30001" },
        start_inclusive = "2026-10-13T16:00:00+00:00", end_exclusive = "2026-10-20T16:00:00+00:00"
    })!.AsObject();

    private static JsonObject Sync(params (string Id, string Code, string Time)[] values) => JsonSerializer.SerializeToNode(new
    {
        states = values.Select(value => new { conversation_id = value.Id, status = value.Code, observed_at = value.Time }).ToArray()
    })!.AsObject();

    [Fact]
    public void SelectsOnlyLatestConflictInsideActiveScope()
    {
        var chosen = HistoryConflictDiagnostic.Select(Scope(), Sync(
            ("20001", "错误码：MessageIdentityConflict", "2026-10-20T12:00:00Z"),
            ("qqdm:10001:30001", "错误码：MessageIdentityConflict", "2026-10-20T12:01:00Z"),
            ("99999", "错误码：MessageIdentityConflict", "2026-10-20T12:02:00Z")));
        Assert.Equal("qqdm:10001:30001", chosen!.ConversationId);
        Assert.Equal(Generation, chosen.Generation);
    }

    [Fact]
    public void MissingOrInactiveConflictDoesNotChooseAnyConversation()
    {
        Assert.Null(HistoryConflictDiagnostic.Select(Scope(), Sync(("20001", "错误码：SourceUnavailable", "2026-10-20T12:00:00Z"))));
        var scope = Scope(); scope["active"] = false;
        Assert.Null(HistoryConflictDiagnostic.Select(scope, Sync()));
    }

    [Theory]
    [InlineData("generation")]
    [InlineData("start")]
    [InlineData("end")]
    [InlineData("conversation")]
    [InlineData("active")]
    public void ChangedScopeDiscardsDiagnosticResult(string change)
    {
        var selection = HistoryConflictDiagnostic.Select(Scope(), Sync(("20001", "错误码：MessageIdentityConflict", "2026-10-20T12:00:00Z")))!;
        var scope = Scope();
        switch (change)
        {
            case "generation": scope["scope_generation"] = Guid.NewGuid().ToString(); break;
            case "start": scope["start_inclusive"] = "2026-10-14T16:00:00Z"; break;
            case "end": scope["end_exclusive"] = "2026-10-19T16:00:00Z"; break;
            case "conversation": scope["conversation_ids"] = JsonSerializer.SerializeToNode(new[] { "20002" }); break;
            case "active": scope["active"] = false; break;
        }
        Assert.False(HistoryConflictDiagnostic.StillAuthorized(selection, scope));
    }

    [Fact]
    public void PrivateSelectionCannotSwitchAuthenticatedAccount()
    {
        var selection = HistoryConflictDiagnostic.Select(Scope(), Sync(("qqdm:10001:30001", "错误码：MessageIdentityConflict", "2026-10-20T12:00:00Z")))!;
        Assert.Throws<InvalidDataException>(() => selection.ForVerifiedAccount("10002"));
        Assert.Equal("30001", selection.ForVerifiedAccount("10001").Identity.PeerId);
    }

    [Fact]
    public void ResultSerializationContainsOnlyClosedMetadata()
    {
        var result = new HistoryConflictDiagnosticResult(HistoryConflictDiagnosticStatus.Unavailable,
            HistoryConflictDiagnosticStage.ArchiveComparison);
        var json = JsonSerializer.Serialize(result, new JsonSerializerOptions { Converters = { new JsonStringEnumConverter() } });
        Assert.Contains("Unavailable", json);
        Assert.DoesNotContain("conversation_id", json);
        Assert.DoesNotContain("http", json);
        Assert.False(result.ArchiveMutationRequested);
        Assert.False(result.ModelRequestSubmitted);
        Assert.False(result.SourceValuesIncluded);
        Assert.False(result.ResumedFromSavedCheckpoint);
        var resumed = result with { ResumedFromSavedCheckpoint = true };
        var resumedJson = JsonSerializer.Serialize(resumed);
        Assert.Contains("\"ResumedFromSavedCheckpoint\":true", resumedJson);
        Assert.DoesNotContain("OlderCursor", resumedJson);
    }
}
