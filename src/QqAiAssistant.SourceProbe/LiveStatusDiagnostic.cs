using System.Text.Json.Serialization;
using QqAiAssistant.OneBotGateway;
using QqAiAssistant.Platform.Windows.Security;
using QqAiAssistant.Platform.Windows.Storage;

namespace QqAiAssistant.SourceProbe;

/// <summary>
/// Explicit development diagnostic, not an approval, collector, or archive reader.
/// Only login metadata and the group-list count are requested. Identifying values
/// remain internal, and no third-party log or message content is read.
/// </summary>
internal static class LiveStatusDiagnostic
{
    public static async Task<LiveStatusResult> RunAsync()
    {
        try
        {
            // This also checks the current free-space and fixed D-volume boundary.
            // Do not reuse a stale preflight or create the login-acceptance marker.
            var runtime = await Task.Run(WindowsStorageProbe.Run);
            using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            using var client = new LoopbackOneBotClient(new LoopbackOneBotOptions(
                new Uri("http://127.0.0.1:3000/"),
                new Uri("ws://127.0.0.1:3001/"),
                LocalOneBotCredentials.ReadToken(runtime)));
            _ = await client.GetLoginInfoAsync(cancellation.Token);
            var groups = await client.GetGroupsAsync(cancellation.Token);
            return new LiveStatusResult(true, groups.Count);
        }
        catch (Exception)
        {
            // Provider, filesystem, and native exceptions can contain sensitive
            // local data. This diagnostic intentionally emits neither details nor
            // a stack trace, and leaves all collection/authorization gates closed.
            return new LiveStatusResult(false, 0);
        }
    }
}

internal sealed record LiveStatusResult(
    [property: JsonPropertyName("online")] bool Online,
    [property: JsonPropertyName("groupCount")] int GroupCount)
{
    [JsonPropertyName("mode")]
    public string Mode => "local-login-and-group-count-diagnostic";

    // The expected pinned dependency, not a claim that a running peer has
    // supplied or cryptographically attested this version.
    [JsonPropertyName("pinnedNapCatVersion")]
    public string PinnedNapCatVersion => "4.18.38";

    [JsonPropertyName("onlineMeaning")]
    public string OnlineMeaning => "authenticated-local-api-reachable-not-continuous-qq-connectivity";
}
