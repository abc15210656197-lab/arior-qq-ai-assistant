using System.Runtime.CompilerServices;
using QqAiAssistant.App.Services;
using QqAiAssistant.Contracts.Messages;
using QqAiAssistant.Contracts.Sources;
using QqAiAssistant.OneBotGateway;

namespace QqAiAssistant.App.Tests.Services;

public sealed class HistoryFailurePreservationTests
{
    private static readonly DateTimeOffset Start = DateTimeOffset.Parse("2026-10-12T00:00:00Z");
    private static readonly ConversationDescriptor Group = new(new ConversationRef("55555", ConversationKind.Group, "20001"), "合成会话");

    [Fact]
    public async Task ArchiveWriteFailureRetainsOriginalInnerExceptionWithoutAdvancingCheckpoint()
    {
        var client = new Client { Page = new([Message()], "next") };
        var cause = new IOException("sensitive write details");
        var saves = 0;
        var updates = new List<ConversationBackfillProgress>();
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => new ConversationHistoryBackfill(client,
            _ => null, (_, _) => saves++, _ => throw cause, updates.Add)
            .RunAsync([Group], Start, Start.AddDays(1), CancellationToken.None));

        Assert.Same(cause, error.InnerException);
        Assert.Equal(HistoryFailureCode.StorageIo, HistoryFailureClassifier.Classify(error));
        Assert.Equal(0, saves);
        Assert.Equal(1, client.Calls);
        Assert.Contains(updates, item => item.Pages == 1 && item.Stored == 0);
    }

    [Fact]
    public async Task CheckpointWriteFailureIsNotRetriedAndRetainsOriginalInnerException()
    {
        var client = new Client();
        var cause = new InvalidDataException("sensitive checkpoint details");
        var saves = 0;
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => new ConversationHistoryBackfill(client,
            _ => null, (_, _) => { saves++; throw cause; }, _ => { })
            .RunAsync([Group], Start, Start.AddDays(1), CancellationToken.None));

        Assert.Same(cause, error.InnerException);
        Assert.Equal(HistoryFailureCode.InvalidData, HistoryFailureClassifier.Classify(error));
        Assert.Equal(1, saves);
        Assert.Equal(1, client.Calls);
    }

    [Fact]
    public async Task CheckpointReadFailureHasStartingProgressAndOriginalSafeClassification()
    {
        var client = new Client();
        var cause = new InvalidDataException("sensitive checkpoint details");
        var updates = new List<ConversationBackfillProgress>();
        var error = await Assert.ThrowsAsync<InvalidDataException>(() => new ConversationHistoryBackfill(client,
            _ => throw cause, (_, _) => { }, _ => { }, updates.Add)
            .RunAsync([Group], Start, Start.AddDays(1), CancellationToken.None));

        Assert.Same(cause, error);
        Assert.Single(updates);
        Assert.Equal(0, updates[0].Pages);
        Assert.Equal(0, client.Calls);
        Assert.Equal(HistoryFailureCode.InvalidData, HistoryFailureClassifier.Classify(error));
    }

    [Fact]
    public async Task SourceFailureEmitsAllowlistedCodeWithoutProviderExceptionText()
    {
        var client = new Client { Failure = new OneBotGatewayException("sensitive provider details") };
        var updates = new List<ConversationBackfillProgress>();
        var result = await new ConversationHistoryBackfill(client, _ => null, (_, _) => { }, _ => { }, updates.Add)
            .RunAsync([Group], Start, Start.AddDays(1), CancellationToken.None);

        Assert.Equal(1, result.Failed);
        Assert.Equal(HistoryFailureCode.SourceUnavailable, updates[^1].ErrorCode);
        Assert.All(updates, update => Assert.DoesNotContain("sensitive", update.Status));
    }

    private static SourceMessageEnvelope Message()
    {
        var identity = MessageIdentity.CreateStableNative(Group.Identity.ScopeKey, "synthetic");
        var message = new CanonicalMessage(identity, Group.Identity.ScopeKey, Group.DisplayName, "30001", "合成成员",
            Start, Start, Start, [new MessageElement(0, MessageElementKind.Text, "合成正文")], Group.Identity);
        return new(message, new MessageObservation("observation_synthetic", identity.MessageId, MessageSourceType.NapCatBackfill,
            "batch_synthetic", "synthetic", new string('a', 64), "onebot_v11", "test_v1",
            new SourceTimestampMetadata(Start.ToUnixTimeSeconds().ToString(), SourceTimestampKind.UnixSeconds,
                SourceTimeZoneStatus.Absent, null, 0), [], Start));
    }

    private sealed class Client : IReadOnlyOneBotClient
    {
        public OneBotHistoryPage Page { get; init; } = new([], null);
        public Exception? Failure { get; init; }
        public int Calls { get; private set; }
        public Task<OneBotHistoryPage> GetConversationHistoryPageAsync(ConversationDescriptor conversation,
            string? olderCursor = null, int count = 50, CancellationToken cancellationToken = default)
        {
            Calls++;
            if (Failure is not null) throw Failure;
            return Task.FromResult(Page);
        }
        public Task<OneBotLoginInfo> GetLoginInfoAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<OneBotGroup>> GetGroupsAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<OneBotHistoryPage> GetGroupHistoryPageAsync(string groupId, string groupName, string? olderCursor = null,
            int count = 50, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<OneBotHistoryRead> ReadGroupHistoryAsync(string groupId, string groupName, DateTimeOffset startUtcInclusive,
            DateTimeOffset endUtcExclusive, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<OneBotForwardNode>> GetForwardMessagesAsync(string forwardId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<OneBotGroupFiles> GetGroupRootFilesAsync(string groupId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<Uri> GetGroupFileUrlAsync(string groupId, string fileId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public async IAsyncEnumerable<SourceMessageEnvelope> ReadGroupEventsAsync(IReadOnlyDictionary<string, string> selectedGroups,
            [EnumeratorCancellation] CancellationToken cancellationToken = default) { await Task.CompletedTask; yield break; }
    }
}
