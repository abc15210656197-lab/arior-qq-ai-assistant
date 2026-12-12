using System.Net;
using System.Text.Json;
using QqAiAssistant.Contracts.Sources;

namespace QqAiAssistant.OneBotGateway.Tests;

public sealed class GroupHistoryStartBoundaryTests
{
    private static readonly DateTimeOffset Start = DateTimeOffset.FromUnixTimeSeconds(1787209200);
    private static readonly DateTimeOffset End = Start.AddSeconds(2);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DirectReadContinuesAtStartAndDeduplicatesOverlappingMessages(bool stalled)
    {
        var handler = new BoundaryPages(stalled);
        using var client = new LoopbackOneBotClient(LoopbackOneBotClientTests.Options(), handler);

        var result = await client.ReadGroupHistoryAsync("123456", "group", Start, End);

        Assert.Equal(new[] { "0", "10" }, handler.Cursors);
        Assert.Equal(2, result.PagesRead);
        Assert.Equal(!stalled, result.ReachedRequestedStart);
        Assert.False(result.PageLimitReached);
        Assert.Equal(stalled ? new[] { "10", "11" } : new[] { "10", "11", "9" },
            result.Messages.Select(item => item.Observation.ExternalId));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CoordinatorContinuesAtStartAndKeepsReplayChecksInTheArchive(bool stalled)
    {
        var handler = new BoundaryPages(stalled);
        using var client = new LoopbackOneBotClient(LoopbackOneBotClientTests.Options(), handler);
        var sink = new RecordingSink();
        var coordinator = new OneBotCollectionCoordinator(client, sink);

        var result = Assert.Single(await coordinator.BackfillAsync(
            new Dictionary<string, string> { ["123456"] = "group" }, Start, End));

        Assert.Equal(new[] { "0", "10" }, handler.Cursors);
        Assert.Equal(2, result.PagesRead);
        Assert.Equal(!stalled, result.ReachedRequestedStart);
        Assert.False(result.PageLimitReached);
        Assert.False(result.Failed);
        Assert.Equal(4, result.MessagesStored);
        Assert.Equal(stalled ? new[] { "10", "11", "10", "11" } : new[] { "10", "11", "9", "10" },
            sink.ObservedIds);
    }

    private sealed class RecordingSink : IOneBotArchiveSink
    {
        public List<string?> ObservedIds { get; } = [];

        public ValueTask StoreAsync(IReadOnlyList<SourceMessageEnvelope> messages, CancellationToken cancellationToken)
        {
            ObservedIds.AddRange(messages.Select(item => item.Observation.ExternalId));
            return ValueTask.CompletedTask;
        }
    }

    private sealed class BoundaryPages(bool stalled) : HttpMessageHandler
    {
        public List<string> Cursors { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(token));
            Cursors.Add(body.RootElement.GetProperty("message_seq").GetString()!);
            if (Cursors.Count > 2) throw new InvalidOperationException("Unexpected history request.");

            // ID 10 is the inclusive anchor. ID 9 shares its timestamp on the older page.
            (int Id, int Seconds)[] entries = Cursors.Count == 1 || stalled
                ? [(10, 0), (11, 1), (12, 2)]
                : [(8, -1), (9, 0), (10, 0)];
            var messages = entries.Select(entry => new
            {
                message_type = "group", group_id = 123456, user_id = 20002000, message_id = entry.Id,
                time = Start.ToUnixTimeSeconds() + entry.Seconds, sender = new { nickname = "synthetic" },
                message = "test"
            });
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(JsonSerializer.Serialize(new { status = "ok", retcode = 0, data = new { messages } }))
            };
        }
    }
}
