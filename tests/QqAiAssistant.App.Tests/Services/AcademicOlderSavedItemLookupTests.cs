using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using QqAiAssistant.App.Services;
using QqAiAssistant.App.Services.AcademicWorkflow;
using QqAiAssistant.App.Services.LocalAi;
using QqAiAssistant.Platform.Windows.Storage;

namespace QqAiAssistant.App.Tests.Services;

public sealed class AcademicOlderSavedItemLookupTests
{
    [Fact]
    public async Task ModelCanFindAnAuthorizedExpiredCardAndCiteItsIdWithoutSendingItInFirstRound()
    {
        var path = Path.Combine(@"D:\QQ-AI-Assistant\Temp", $"academic-older-{Guid.NewGuid():N}.db");
        var key = RandomNumberGenerator.GetBytes(32);
        var now = new DateTimeOffset(2026, 11, 27, 4, 0, 0, TimeSpan.Zero);
        try
        {
            using var archive = EncryptedMessageArchive.OpenForTests(path, key);
            archive.BindAccount("200001");
            var store = new AcademicWorkflowStore(archive, "200001");
            store.Enable(["40001", "40002"], now.AddDays(-100));
            AcademicItem Seed(string group, string title, int age)
            {
                var date = now.AddDays(-age);
                var source = new AcademicSource(group, group, group, date);
                Assert.True(store.Enqueue(source));
                var job = Assert.Single(store.GetDueJobs(date, 64));
                store.Apply(job, [new(title, AcademicItemKind.Event, title,
                    Date: DateOnly.FromDateTime(date.Date), DateRole: AcademicDateRole.Start)], date);
                return store.Snapshot().Items.Single(item => item.Sources.Any(s => s.MessageId == group));
            }

            var old = Seed("40001", "天文摄影比赛", 64);
            var hidden = Seed("40002", "天文摄影交流会", 60);
            var visible = new HashSet<string>(StringComparer.Ordinal) { "40001" };
            var notice = new AcademicNotice(new("certificate", "40001", "学院通知", now), "天文摄影比赛证书可以领取了。");
            var notices = new List<AcademicNotice> { notice };
            store.AttachSavedItemComparisons(notices, visible, now);
            Assert.Empty(notices[0].SavedItemsForComparison);
            var requests = new List<AiRequest>();
            var client = new ScriptedClient(request =>
            {
                requests.Add(request);
                _ = CodexCliAiClient.Prepare(request);
                if (requests.Count == 1)
                    return """
                        [{"source":"m1","disposition":"background","decision_reason":"需查找之前的比赛事项。","items":[],
                          "lookup":{"complete":false,"direction":"saved_items","missing":["reference"],"terms":["天文摄影"]}}]
                        """;
                var item = new
                {
                    title = old.Value.Title,
                    kind = "event",
                    evidence = notice.Text,
                    change = "create",
                    same_saved_item = old.Id
                };
                return JsonSerializer.Serialize(new[] { new
                {
                    source = "m1", disposition = "actionable", items = new[] { item }, lookup = new { complete = true }
                } });
            });
            var extractor = new AcademicNoticeExtractor(client);
            var result = await AcademicContextExpansion.RunAsync(notices, part => extractor.ExtractAsync(part),
                (current, request, _) =>
                {
                    Assert.Equal(AcademicLookupDirection.SavedItems, request.Direction);
                    Assert.False(request.HasMessageLookup);
                    var found = store.SearchAdditionalSavedItems(current, request.QueryTerms, visible, out var status);
                    return Task.FromResult<AcademicNotice?>(found with { LookupStatus = status });
                }, CancellationToken.None, limits: _ => new AcademicLookupLimits(2, 0));

            Assert.Equal(2, requests.Count);
            Assert.Empty(requests[0].AcademicExpandedSavedItems);
            Assert.Empty(requests[1].AcademicSavedItemComparisons);
            Assert.Equal(old.Id, Assert.Single(requests[1].AcademicExpandedSavedItems).Item.ItemId);
            var candidates = result[notice.Source.MessageId];
            Assert.Equal(old.Id, Assert.Single(candidates).SameSavedItemId);
            Assert.DoesNotContain(hidden.Id, JsonSerializer.Serialize(requests[1].AcademicExpandedSavedItems));
            Assert.True(store.Enqueue(notice.Source));
            store.Apply(Assert.Single(store.GetDueJobs(now, 64)), candidates, now);
            Assert.Equal(old.Id, Assert.Single(store.Snapshot().Items, item =>
                item.Sources.Any(source => source.MessageId == notice.Source.MessageId)).Id);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
            foreach (var suffix in new[] { "", "-wal", "-shm", "-journal" })
                File.Delete(path + suffix);
        }
    }

    private sealed class ScriptedClient(Func<AiRequest, string> respond) : ILocalAiClient
    {
        public Task<IReadOnlyList<AiModel>> GetModelsAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<AiModel>>([]);

        public Task<AiCompletion> CompleteAsync(AiRequest request, CancellationToken cancellationToken = default) =>
            Task.FromResult(new AiCompletion(respond(request), AiCompletionStatus.Completed, "stop"));
    }
}
