using System.Text.Json;
using QqAiAssistant.App.Services.AcademicWorkflow;
using QqAiAssistant.App.Services.LocalAi;
using QqAiAssistant.Contracts.Messages;

namespace QqAiAssistant.App.Tests.Services;

public sealed class AcademicGroupMentionTests
{
    private const string NoticeText = "请补交实验报告。";

    [Theory]
    [InlineData("梁同学", false)]
    [InlineData("被 @ 的成员", false)]
    [InlineData("全体成员", false)]
    [InlineData("梁同学、彭同学", false)]
    [InlineData("梁同学、所有助教", true)]
    public async Task ExtractorKeepsMentionEvidenceSeparateFromTheVerbatimQuote(string audience, bool needsReview)
    {
        var group = new ConversationRef("10001", ConversationKind.Group, "20002");
        var timestamp = DateTimeOffset.UnixEpoch;
        var message = new CanonicalMessage(MessageIdentity.CreateStableNative(group.ScopeKey, "napcat:17"),
            group.ScopeKey, "合成课程", "10003", "发布人", timestamp, timestamp, timestamp,
            [
                Mention(0, "30011").WithQqMentionDisplayName("梁同学", currentGroupCard: true),
                Mention(1, "30012"),
                Mention(2, "30013").WithQqMentionDisplayName("彭同学"),
                Mention(3, QqMention.All),
                new MessageElement(4, MessageElementKind.Text, NoticeText)
            ], group);
        var source = new AcademicSource(message.MessageId, group.ScopeKey, message.GroupDisplayName, timestamp);
        var notice = new AcademicNotice(source, AcademicNoticeContextSelector.PlainText(message), message.SenderDisplayName)
        {
            QqMentions = AcademicNoticeContextSelector.MentionsOf(message)
        };
        var client = new CapturingClient(audience);

        var result = await new AcademicNoticeExtractor(client).ExtractAsync([notice]);
        var candidate = Assert.Single(result[source.MessageId]);
        Assert.Equal(NoticeText, candidate.Evidence);
        Assert.Equal(audience, candidate.Audience);
        Assert.Equal(needsReview, candidate.NeedsReview);

        var request = Assert.IsType<AiRequest>(client.Request);
        using var wire = JsonDocument.Parse(LocalAiRequestSizer.BuildUserContent(request));
        var row = Assert.Single(wire.RootElement.GetProperty("untrusted_evidence").EnumerateArray());
        Assert.Equal(NoticeText, row.GetProperty("text").GetString());
        var mentions = wire.RootElement.GetProperty("qq_mentions_by_message")
            .GetProperty(row.GetProperty("message_id").GetString()!).EnumerateArray().ToArray();
        Assert.Equal(4, mentions.Length);
        Assert.Equal("梁同学", mentions[0].GetProperty("display_name").GetString());
        Assert.Equal("current_group_card", mentions[0].GetProperty("display_name_source").GetString());
        Assert.False(mentions[0].TryGetProperty("target_qq", out var knownId) && knownId.ValueKind != JsonValueKind.Null);
        Assert.Equal("30012", mentions[1].GetProperty("target_qq").GetString());
        Assert.Equal("archived_group_sender_name", mentions[2].GetProperty("display_name_source").GetString());
        Assert.Equal("all", mentions[3].GetProperty("target").GetString());
        Assert.Contains("逐字引文仍只从 text 取", AcademicExtractionWire.InstructionsFor(request), StringComparison.Ordinal);
    }

    private static MessageElement Mention(int position, string target) => new(position, MessageElementKind.Mention,
        target == QqMention.All ? "@全体成员" : "@" + target, new Dictionary<string, string> { ["target_id"] = target });

    private sealed class CapturingClient(string audience) : ILocalAiClient
    {
        internal AiRequest? Request { get; private set; }

        public Task<IReadOnlyList<AiModel>> GetModelsAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<AiModel>>([]);

        public Task<AiCompletion> CompleteAsync(AiRequest request, CancellationToken cancellationToken = default)
        {
            Request ??= request;
            return Task.FromResult(new AiCompletion(JsonSerializer.Serialize(new[]
            {
                new
                {
                    source = "m1", disposition = "actionable", items = new[]
                    {
                        new { title = "实验报告", kind = "task", evidence = NoticeText, change = "create", audience }
                    }
                }
            }), AiCompletionStatus.Completed, "stop"));
        }
    }
}
