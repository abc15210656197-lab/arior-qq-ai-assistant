using System.Text.Json;
using System.Text.Json.Nodes;
using System.Globalization;
using QqAiAssistant.Contracts.Messages;
using QqAiAssistant.Contracts.Sources;
using QqAiAssistant.Mcp;
using QqAiAssistant.OneBotGateway;
using QqAiAssistant.Platform.Windows.Security;
using QqAiAssistant.Platform.Windows.Storage;
using QqAiAssistant.Search.Authorization;

namespace QqAiAssistant.SourceProbe;

internal enum HistoryDirectionDiagnosticStatus
{ Completed, InactiveScope, NoCurrentStall, NoInScopeAnchor, InvalidScope, ScopeChanged, SourceUnavailable, TimedOut }
internal enum HistoryDirectionDiagnosticStage
{ CurrentScope, SyncSelection, RuntimeValidation, LocalLogin, NewestPage, ConfiguredDirection, AlternativeDirection, FinalScopeCheck }
internal sealed record HistoryDirectionObservation(bool Succeeded, int Count, int OlderCount, int NewSameSecondCount,
    OneBotGatewayFailure Failure = OneBotGatewayFailure.Unspecified);
internal sealed record HistoryDirectionDiagnosticResult(HistoryDirectionDiagnosticStatus Status,
    HistoryDirectionDiagnosticStage Stage, int LatestCount = 0,
    HistoryDirectionObservation? Configured = null, HistoryDirectionObservation? Alternative = null,
    OneBotGatewayFailure SourceFailure = OneBotGatewayFailure.Unspecified,
    int KnownOlderInLatest = 0, int KnownNewerInLatest = 0)
{
    public bool ArchiveMutationRequested => false;
    public bool ModelRequestSubmitted => false;
    public bool SourceValuesIncluded => false;
    public bool CountsRestrictedToAuthorizedWindow => true;
    public bool HistoryCompleteAsserted => false;
}

/// <summary>At most newest + two directed pages. Source values stay inside the process; no archive is opened.</summary>
internal static class HistoryDirectionDiagnostic
{
    public static async Task<HistoryDirectionDiagnosticResult> RunAsync()
    {
        var stage = HistoryDirectionDiagnosticStage.CurrentScope;
        using var lifetime = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        try
        {
            var pipe = new McpNamedPipeClient();
            var scope = await ReadScope(pipe, lifetime.Token);
            if (scope["active"]?.GetValue<bool>() != true) return new(HistoryDirectionDiagnosticStatus.InactiveScope, stage);
            stage = HistoryDirectionDiagnosticStage.SyncSelection;
            if (!Guid.TryParse(scope["scope_generation"]?.GetValue<string>(), out var generation))
                return new(HistoryDirectionDiagnosticStatus.InvalidScope, stage);
            var sync = await pipe.CallAsync("qq_get_sync_status", JsonSerializer.SerializeToElement(new { scope_generation = generation }), lifetime.Token);
            var selection = Select(scope, sync);
            if (selection is null) return new(HistoryDirectionDiagnosticStatus.NoCurrentStall, stage);
            stage = HistoryDirectionDiagnosticStage.RuntimeValidation;
            var runtime = await Task.Run(WindowsStorageProbe.Run, lifetime.Token);
            lifetime.Token.ThrowIfCancellationRequested();
            if (!await StillAuthorized()) return new(HistoryDirectionDiagnosticStatus.ScopeChanged, stage);
            stage = HistoryDirectionDiagnosticStage.LocalLogin;
            using var client = new LoopbackOneBotClient(new LoopbackOneBotOptions(
                new Uri("http://127.0.0.1:3000/"), new Uri("ws://127.0.0.1:3001/"), LocalOneBotCredentials.ReadToken(runtime)));
            var login = await client.GetLoginInfoAsync(lifetime.Token);
            var conversation = selection.ForVerifiedAccount(login.UserId);
            if (!await StillAuthorized()) return new(HistoryDirectionDiagnosticStatus.ScopeChanged, stage);
            stage = HistoryDirectionDiagnosticStage.NewestPage;
            var latest = await client.GetConversationHistoryDirectionDiagnosticPageAsync(conversation, null, true, lifetime.Token);
            RequireIdentity(latest, conversation.Identity);
            if (!await StillAuthorized()) return new(HistoryDirectionDiagnosticStatus.ScopeChanged, stage);
            var authorizedLatest = WithinWindow(latest, selection);
            if (authorizedLatest.Count == 0) return new(HistoryDirectionDiagnosticStatus.NoInScopeAnchor, stage);
            // Use an interior timestamp, not a possible source boundary. A
            // latest page that already contains earlier messages supplies
            // direct evidence for whether each flag reads toward those messages.
            var anchor = SelectAnchor(authorizedLatest);
            var cursor = anchor.Observation.ExternalId;
            if (cursor is null) return new(HistoryDirectionDiagnosticStatus.NoInScopeAnchor, stage);

            stage = HistoryDirectionDiagnosticStage.ConfiguredDirection;
            var configured = await Observe(true);
            if (!await StillAuthorized()) return new(HistoryDirectionDiagnosticStatus.ScopeChanged, stage);
            stage = HistoryDirectionDiagnosticStage.AlternativeDirection;
            var alternative = await Observe(false);
            stage = HistoryDirectionDiagnosticStage.FinalScopeCheck;
            if (!await StillAuthorized()) return new(HistoryDirectionDiagnosticStatus.ScopeChanged, stage);
            return new(HistoryDirectionDiagnosticStatus.Completed, stage, authorizedLatest.Count, configured, alternative,
                KnownOlderInLatest: authorizedLatest.Count(item => item.Message.ServerTimestampUtc < anchor.Message.ServerTimestampUtc),
                KnownNewerInLatest: authorizedLatest.Count(item => item.Message.ServerTimestampUtc > anchor.Message.ServerTimestampUtc));

            async Task<bool> StillAuthorized() => HistoryConflictDiagnostic.StillAuthorized(selection, await ReadScope(pipe, lifetime.Token));
            async Task<HistoryDirectionObservation> Observe(bool reverseOrder)
            {
                lifetime.Token.ThrowIfCancellationRequested();
                if (!await StillAuthorized()) throw new ScopeChangedException();
                try
                {
                    var page = await client.GetConversationHistoryDirectionDiagnosticPageAsync(conversation, cursor, reverseOrder, lifetime.Token);
                    RequireIdentity(page, conversation.Identity);
                    return Compare(authorizedLatest, WithinWindow(page, selection), anchor.Message.ServerTimestampUtc);
                }
                catch (OneBotGatewayException exception) when (exception.Failure != OneBotGatewayFailure.IdentityMismatch)
                { return new(false, 0, 0, 0, exception.Failure); }
            }
        }
        catch (ScopeChangedException) { return new(HistoryDirectionDiagnosticStatus.ScopeChanged, stage); }
        catch (OperationCanceledException) { return new(HistoryDirectionDiagnosticStatus.TimedOut, stage); }
        catch (OneBotGatewayException exception) { return new(HistoryDirectionDiagnosticStatus.SourceUnavailable, stage, SourceFailure: exception.Failure); }
        catch { return new(HistoryDirectionDiagnosticStatus.SourceUnavailable, stage); }
    }

    internal static ConflictDiagnosticSelection? Select(JsonObject scope, JsonObject sync)
    {
        var repeated = HistoryConflictDiagnostic.SelectWithMarker(scope, sync, "错误码：CursorRepeated");
        if (repeated is not null) return repeated;
        // Realtime status can supersede a prior history error. An explicitly
        // selected single authorized conversation is still unambiguous; never
        // broaden or choose a random conversation from a multiple selection.
        if (scope["active"]?.GetValue<bool>() != true || scope["conversation_ids"] is not JsonArray { Count: 1 } ids ||
            !Guid.TryParse(scope["scope_generation"]?.GetValue<string>(), out var generation) || generation == Guid.Empty) return null;
        var id = ids[0]!.GetValue<string>();
        var start = DateTimeOffset.Parse(scope["start_inclusive"]!.GetValue<string>(), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);
        var end = DateTimeOffset.Parse(scope["end_exclusive"]!.GetValue<string>(), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);
        _ = new QueryScope([id], start, end);
        var selection = new ConflictDiagnosticSelection(generation, id, start, end);
        var account = id.StartsWith("qqdm:", StringComparison.Ordinal) ? id.Split(':').ElementAtOrDefault(1) ?? string.Empty : "10000";
        _ = selection.ForVerifiedAccount(account);
        return selection;
    }

    internal static HistoryDirectionObservation Compare(IReadOnlyList<SourceMessageEnvelope> latest,
        IReadOnlyList<SourceMessageEnvelope> page, DateTimeOffset anchorTime)
    {
        var known = latest.Select(item => item.Message.MessageId).ToHashSet(StringComparer.Ordinal);
        return new(true, page.Count, page.Count(item => item.Message.ServerTimestampUtc < anchorTime),
            page.Count(item => item.Message.ServerTimestampUtc == anchorTime && !known.Contains(item.Message.MessageId)));
    }

    internal static SourceMessageEnvelope SelectAnchor(IReadOnlyList<SourceMessageEnvelope> latest)
    {
        if (latest.Count is < 1 or > 50) throw new ArgumentException("A bounded source page is required.");
        return latest.OrderBy(item => item.Message.ServerTimestampUtc).ElementAt(latest.Count / 2);
    }

    private static IReadOnlyList<SourceMessageEnvelope> WithinWindow(IReadOnlyList<SourceMessageEnvelope> page,
        ConflictDiagnosticSelection selection) => page.Where(item => item.Message.ServerTimestampUtc >= selection.Start &&
            item.Message.ServerTimestampUtc < selection.End).ToArray();
    private static void RequireIdentity(IReadOnlyList<SourceMessageEnvelope> page, ConversationRef reference)
    {
        if (page.Any(item => item.Message.Conversation != reference))
            throw new OneBotGatewayException("Diagnostic source identity mismatch.", OneBotGatewayFailure.IdentityMismatch);
    }
    private static ValueTask<JsonObject> ReadScope(McpNamedPipeClient pipe, CancellationToken cancellation) =>
        pipe.CallAsync("qq_get_active_scope", JsonSerializer.SerializeToElement(new { }), cancellation);
    private sealed class ScopeChangedException : Exception { }
}
