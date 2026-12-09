using System.IO;
using QqAiAssistant.App.Services.AcademicWorkflow;
using QqAiAssistant.App.Services.LocalAi;

namespace QqAiAssistant.App.Tests.Services;

/// <summary>Fewer and leaner organizing requests: small-talk batches, the default waits and the per-batch breakdown (synthetic data).</summary>
public sealed class AcademicTokenSavingTests
{
    private static readonly DateTimeOffset Sent = new(2026, 11, 20, 2, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task The_model_decides_what_an_acknowledgement_means_even_if_the_entire_batch_is_short(bool community)
    {
        var client = new CountingClient("""[{"source":"m1","disposition":"background","decision_reason":"答复上文。","items":[]},{"source":"m2","disposition":"background","decision_reason":"表达情绪。","items":[]}]""");
        var extractor = new AcademicNoticeExtractor(client);
        AcademicNotice[] notices = [Notice("m-1", "收到", community), Notice("m-2", "哈哈哈", community)];

        var result = community ? await extractor.ExtractCommunityAsync(notices) : await extractor.ExtractAsync(notices);

        Assert.Equal(1, client.Calls);
        Assert.Equal("答复上文。", AcademicExtractionResult.DecisionReason(result, "m-1"));
        Assert.Equal("表达情绪。", AcademicExtractionResult.DecisionReason(result, "m-2"));
        Assert.NotNull(AcademicExtractionResult.InputComposition(result));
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
    [InlineData(3, 10, 10, 20)]
    [InlineData(5, 30, 5, 30)]
    [InlineData(3, 30, 10, 30)]
    [InlineData(15, 30, 15, 30)]
    public void Known_earlier_defaults_move_to_current_defaults_and_other_choices_stay(int quiet, int maxAge, int expectedQuiet, int expectedMaxAge)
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
                Assert.Equal(10, store.ReadLearningSnapshot().Settings.OfficialGroupQuietWindowMinutes);
                Assert.Equal(60, store.ReadLearningSnapshot().Settings.OfficialQuietSettleSeconds);
                store.SaveLearningInterval(AcademicLearningInterval.OfficialQuietWindow, 5);
                store.SaveLearningInterval(AcademicLearningInterval.OfficialQuietSettle, 120);
            }
            using var reopened = QqAiAssistant.Platform.Windows.Storage.EncryptedMessageArchive.OpenForTests(path, key);
            reopened.BindAccount("10001");
            var reloaded = new AcademicWorkflowStore(reopened, "10001").ReadLearningSnapshot().Settings;
            Assert.Equal(5, reloaded.OfficialGroupQuietWindowMinutes);
            Assert.Equal(120, reloaded.OfficialQuietSettleSeconds);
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
