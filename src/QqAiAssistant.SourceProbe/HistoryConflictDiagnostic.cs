using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using QqAiAssistant.Contracts.Messages;
using QqAiAssistant.Mcp;
using QqAiAssistant.OneBotGateway;
using QqAiAssistant.Platform.Windows.Security;
using QqAiAssistant.Platform.Windows.Storage;
using QqAiAssistant.Search.Authorization;

namespace QqAiAssistant.SourceProbe;

internal enum HistoryConflictDiagnosticStatus
{
    Completed, InactiveScope, NoCurrentConflict, InvalidScope, ScopeChanged, Unavailable, TimedOut
}

internal enum HistoryConflictDiagnosticStage
{
    CurrentScope, SyncSelection, RuntimeValidation, LocalLogin, SavedCheckpoint, SourcePage, ArchiveComparison, FinalScopeCheck
}

// Only closed enums, booleans and aggregate counts are serialized by the CLI.
internal sealed record HistoryConflictDiagnosticResult(HistoryConflictDiagnosticStatus Status,
    HistoryConflictDiagnosticStage Stage, ArchiveConflictDiagnosticResult? Comparison = null,
    bool ResumedFromSavedCheckpoint = false)
{
    public bool ArchiveMutationRequested => false;
    public bool ModelRequestSubmitted => false;
    public bool SourceValuesIncluded => false;
}

internal sealed record ConflictDiagnosticSelection(Guid Generation, string ConversationId,
    DateTimeOffset Start, DateTimeOffset End)
{
    internal ConversationDescriptor ForVerifiedAccount(string accountId)
    {
        ConversationRef reference;
        if (ConversationId.StartsWith("qqdm:", StringComparison.Ordinal))
        {
            var parts = ConversationId.Split(':');
            if (parts.Length != 3 || parts[1] != accountId) throw new InvalidDataException();
            reference = new ConversationRef(accountId, ConversationKind.Private, parts[2]);
        }
        else reference = new ConversationRef(accountId, ConversationKind.Group, ConversationId);
        return new(reference, "本机只读诊断");
    }
}

internal static class HistoryConflictDiagnostic
{
    private const string ConflictMarker = "错误码：MessageIdentityConflict";

    public static async Task<HistoryConflictDiagnosticResult> RunAsync()
    {
        var stage = HistoryConflictDiagnosticStage.CurrentScope;
        using var lifetime = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        try
        {
            var pipe = new McpNamedPipeClient();
            var scope = await ReadScope(pipe, lifetime.Token);
            if (scope["active"]?.GetValue<bool>() != true)
                return new(HistoryConflictDiagnosticStatus.InactiveScope, stage);
            stage = HistoryConflictDiagnosticStage.SyncSelection;
            if (!Guid.TryParse(scope["scope_generation"]?.GetValue<string>(), out var generation))
                return new(HistoryConflictDiagnosticStatus.InvalidScope, stage);
            var states = await pipe.CallAsync("qq_get_sync_status",
                JsonSerializer.SerializeToElement(new { scope_generation = generation }), lifetime.Token);
            var selection = Select(scope, states);
            if (selection is null) return new(HistoryConflictDiagnosticStatus.NoCurrentConflict, stage);

            stage = HistoryConflictDiagnosticStage.RuntimeValidation;
            var runtime = await Task.Run(WindowsStorageProbe.Run, lifetime.Token);
            lifetime.Token.ThrowIfCancellationRequested();
            stage = HistoryConflictDiagnosticStage.LocalLogin;
            using var client = new LoopbackOneBotClient(new LoopbackOneBotOptions(
                new Uri("http://127.0.0.1:3000/"), new Uri("ws://127.0.0.1:3001/"),
                LocalOneBotCredentials.ReadToken(runtime)));
            var login = await client.GetLoginInfoAsync(lifetime.Token);
            var conversation = selection.ForVerifiedAccount(login.UserId);
            if (!StillAuthorized(selection, await ReadScope(pipe, lifetime.Token)))
                return new(HistoryConflictDiagnosticStatus.ScopeChanged, stage);

            stage = HistoryConflictDiagnosticStage.SavedCheckpoint;
            using var archive = ArchiveConflictDiagnostics.Open(runtime, login.UserId);
            var cursor = archive.ReadHistoryResumeCursor(conversation.Identity, selection.Start, selection.End);
            if (!StillAuthorized(selection, await ReadScope(pipe, lifetime.Token)))
                return new(HistoryConflictDiagnosticStatus.ScopeChanged, stage);
            stage = HistoryConflictDiagnosticStage.SourcePage;
            // The last committed incomplete anchor is the page that failed to commit.
            // Exactly one source request: bypass normal pagination candidate probes, never retry or persist.
            var page = await client.GetConversationHistoryDiagnosticPageAsync(conversation, cursor, lifetime.Token);
            if (page.Any(item => item.Message.Conversation != conversation.Identity))
                throw new InvalidDataException();
            var incoming = page.Select(item => item.Message)
                .Where(message => message.ServerTimestampUtc >= selection.Start && message.ServerTimestampUtc < selection.End)
                .ToArray();
            stage = HistoryConflictDiagnosticStage.ArchiveComparison;
            var result = archive.Compare(incoming);
            stage = HistoryConflictDiagnosticStage.FinalScopeCheck;
            if (!StillAuthorized(selection, await ReadScope(pipe, lifetime.Token)))
                return new(HistoryConflictDiagnosticStatus.ScopeChanged, stage);
            return new(HistoryConflictDiagnosticStatus.Completed, stage, result, cursor is not null);
        }
        catch (OperationCanceledException) { return new(HistoryConflictDiagnosticStatus.TimedOut, stage); }
        catch (Exception)
        {
            // No source error message, stack trace, identifier, or decoded payload escapes.
            return new(HistoryConflictDiagnosticStatus.Unavailable, stage);
        }
    }

    private static async Task<JsonObject> ReadScope(McpNamedPipeClient pipe, CancellationToken cancellation) =>
        await pipe.CallAsync("qq_get_active_scope", JsonSerializer.SerializeToElement(new { }), cancellation);

    internal static ConflictDiagnosticSelection? Select(JsonObject scope, JsonObject sync)
        => SelectWithMarker(scope, sync, ConflictMarker);

    internal static ConflictDiagnosticSelection? SelectWithMarker(JsonObject scope, JsonObject sync, string marker)
    {
        if (scope["active"]?.GetValue<bool>() != true) return null;
        var generation = Guid.Parse(scope["scope_generation"]!.GetValue<string>());
        var start = ParseTime(scope["start_inclusive"]);
        var end = ParseTime(scope["end_exclusive"]);
        var keys = scope["conversation_ids"]!.AsArray();
        if (keys.Count is < 1 or > ConversationLimits.MaximumSelected) throw new InvalidDataException();
        var scopeKeys = keys.Select(node => node!.GetValue<string>()).ToHashSet(StringComparer.Ordinal);
        if (scopeKeys.Count != keys.Count || scopeKeys.Any(key => key.Length is < 1 or > 64))
            throw new InvalidDataException();
        _ = new QueryScope(scopeKeys, start, end);
        var states = sync["states"]!.AsArray();
        if (states.Count > ConversationLimits.MaximumSelected) throw new InvalidDataException();
        var candidate = states.Where(node => node?["status"]?.GetValue<string>()
                .Contains(marker, StringComparison.Ordinal) == true)
            .Select(node => new
            {
                Id = node!["conversation_id"]!.GetValue<string>(),
                ObservedAt = ParseTime(node["observed_at"])
            }).Where(row => scopeKeys.Contains(row.Id)).OrderByDescending(row => row.ObservedAt).FirstOrDefault();
        if (candidate is null) return null;
        var selection = new ConflictDiagnosticSelection(generation, candidate.Id, start, end);
        // Validate both group and account-qualified private key syntax without disclosing either.
        var account = candidate.Id.StartsWith("qqdm:", StringComparison.Ordinal)
            ? candidate.Id.Split(':').ElementAtOrDefault(1) ?? string.Empty : "10000";
        _ = selection.ForVerifiedAccount(account);
        return selection;
    }

    internal static bool StillAuthorized(ConflictDiagnosticSelection selection, JsonObject scope)
    {
        if (scope["active"]?.GetValue<bool>() != true ||
            !Guid.TryParse(scope["scope_generation"]?.GetValue<string>(), out var generation) || generation != selection.Generation)
            return false;
        return ParseTime(scope["start_inclusive"]) == selection.Start &&
            ParseTime(scope["end_exclusive"]) == selection.End &&
            scope["conversation_ids"]!.AsArray().Any(node => node?.GetValue<string>() == selection.ConversationId);
    }

    private static DateTimeOffset ParseTime(JsonNode? node) => DateTimeOffset.Parse(node!.GetValue<string>(),
        CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);
}
