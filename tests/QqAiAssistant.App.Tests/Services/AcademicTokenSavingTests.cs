using System.IO;
using QqAiAssistant.App.Services.AcademicWorkflow;
using QqAiAssistant.App.Services.LocalAi;

namespace QqAiAssistant.App.Tests.Services;

/// <summary>Fewer and leaner organizing requests: small-talk batches, the default waits and the per-batch breakdown (synthetic data).</summary>
public sealed class AcademicTokenSavingTests
{
    private static readonly DateTimeOffset Sent = new(2026, 11, 20, 2, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData("收到", true)]
    [InlineData("好的呀", true)]
    [InlineData("哈哈哈哈哈", true)]
    [InlineData("666", true)]
    [InlineData("谢谢老师～", true)]
    [InlineData("[表情]", true)]
    [InlineData("👍👍", true)]
    [InlineData("？", true)]
    [InlineData("OK", true)]
    [InlineData("6点开会", false)]
    [InlineData("收到，明天交", false)]
    [InlineData("+1", false)]
    [InlineData("好的 我报名", false)]
    [InlineData("周五交作业", false)]
    [InlineData("https://example.com", false)]
    [InlineData("请同学们看群公告", false)]
    public void Small_talk_is_told_apart_from_anything_that_might_matter(string text, bool smallTalk) =>
        Assert.Equal(smallTalk, AcademicSmallTalk.IsSmallTalkText(text));

    [Fact]
    public void A_message_with_a_link_picture_or_material_is_never_small_talk()
    {
        Assert.True(AcademicSmallTalk.IsSmallTalk(Notice("m-1", "收到")));
        Assert.False(AcademicSmallTalk.IsSmallTalk(Notice("m-1", "收到") with { LinkedUrls = ["https://example.com"] }));
        Assert.False(AcademicSmallTalk.IsSmallTalk(Notice("m-1", "收到") with { IsImageText = true }));
        Assert.False(AcademicSmallTalk.IsSmallTalk(Notice("m-1", "收到") with { RepairFeedback = "引用不符" }));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_batch_of_nothing_but_small_talk_is_answered_here_without_a_model_call(bool community)
    {
        var client = new CountingClient("""[{"source":"m1","disposition":"background","decision_reason":"寒暄。","items":[]}]""");
        var extractor = new AcademicNoticeExtractor(client);
        AcademicNotice[] notices = [Notice("m-1", "收到", community), Notice("m-2", "哈哈哈", community)];

        var result = community ? await extractor.ExtractCommunityAsync(notices) : await extractor.ExtractAsync(notices);

        Assert.Equal(0, client.Calls);
        Assert.All(notices, notice =>
        {
            Assert.Empty(result[notice.Source.MessageId]);
            Assert.Equal(AcademicNoticeExtractor.SmallTalkReason, AcademicExtractionResult.DecisionReason(result, notice.Source.MessageId));
        });
        Assert.Null(AcademicExtractionResult.InputComposition(result));
    }

    [Fact]
    public async Task One_message_that_is_not_small_talk_sends_the_batch_and_records_what_was_sent()
    {
        var client = new CountingClient("""
            [{"source":"m1","disposition":"background","decision_reason":"寒暄。","items":[]},
             {"source":"m2","disposition":"background","decision_reason":"没有具体安排。","items":[]}]
            """);
        AcademicNotice[] notices = [Notice("m-1", "收到"), Notice("m-2", "请同学们看群公告")];

        var result = await new AcademicNoticeExtractor(client).ExtractAsync(notices);

        Assert.Equal(1, client.Calls);
        var sent = Assert.IsType<AcademicRequestComposition>(AcademicExtractionResult.InputComposition(result));
        Assert.Equal(1, sent.Calls);
        Assert.True(sent.InstructionCharacters > 5_000);
        Assert.True(sent.MessageCharacters >= "请同学们看群公告".Length);
        Assert.Contains("整理说明", sent.Describe(), StringComparison.Ordinal);
        Assert.Contains("%", AcademicRequestComposition.Sum(sent, sent)!.DescribeShares(), StringComparison.Ordinal);

        var run = AcademicProcessingLedgerBuilder.BuildSucceeded(AcademicProcessingRunMode.Official, Sent, Sent.AddSeconds(5),
            "30001", "线代群", "gpt-6.1-terra", notices, result);
        Assert.Equal(sent, run.InputComposition);
    }

    [Theory]
    [InlineData(3, 10, 15, 20)]
    [InlineData(5, 30, 5, 30)]
    [InlineData(3, 30, 15, 30)]
    public void The_earlier_default_waits_move_to_the_longer_ones_and_other_choices_stay(int quiet, int maxAge, int expectedQuiet, int expectedMaxAge)
    {
        var upgraded = new AcademicLearningSettings { OfficialGroupQuietWindowMinutes = quiet, OfficialGroupMaxAgeMinutes = maxAge }
            .WithCurrentDefaultWaits();

        Assert.Equal(expectedQuiet, upgraded.OfficialGroupQuietWindowMinutes);
        Assert.Equal(expectedMaxAge, upgraded.OfficialGroupMaxAgeMinutes);
    }

    [Fact]
    public void A_wait_saved_by_this_version_stays_even_when_it_is_the_earlier_default()
    {
        var path = Path.Combine(@"D:\QQ-AI-Assistant\Temp", $"arior-token-{Guid.NewGuid():N}.db");
        var key = System.Security.Cryptography.RandomNumberGenerator.GetBytes(32);
        try
        {
            using (var archive = QqAiAssistant.Platform.Windows.Storage.EncryptedMessageArchive.OpenForTests(path, key))
            {
                archive.BindAccount("10001");
                var store = new AcademicWorkflowStore(archive, "10001");
                Assert.Equal(15, store.ReadLearningSnapshot().Settings.OfficialGroupQuietWindowMinutes);
                store.SaveLearningInterval(AcademicLearningInterval.OfficialQuietWindow, 3);
            }
            using var reopened = QqAiAssistant.Platform.Windows.Storage.EncryptedMessageArchive.OpenForTests(path, key);
            reopened.BindAccount("10001");
            Assert.Equal(3, new AcademicWorkflowStore(reopened, "10001").ReadLearningSnapshot().Settings.OfficialGroupQuietWindowMinutes);
        }
        finally
        {
            System.Security.Cryptography.CryptographicOperations.ZeroMemory(key);
            foreach (var suffix in new[] { "", "-wal", "-shm", "-journal" })
                if (File.Exists(path + suffix)) File.Delete(path + suffix);
        }
    }

    private static AcademicNotice Notice(string messageId, string text, bool community = false) =>
        new(new AcademicSource(messageId, "30001", "线代群", Sent, IsCommunity: community), text, "王同学");

    private sealed class CountingClient(string answer) : ILocalAiClient
    {
        public int Calls { get; private set; }
        public Task<IReadOnlyList<AiModel>> GetModelsAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<AiModel>>([new("gpt-6.1-terra")]);
        public Task<AiCompletion> CompleteAsync(AiRequest request, CancellationToken cancellationToken = default)
        {
            Calls++;
            return Task.FromResult(new AiCompletion(answer, AiCompletionStatus.Completed, "stop"));
        }
    }
}
