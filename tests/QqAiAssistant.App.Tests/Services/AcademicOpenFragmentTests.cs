using System.IO;
using System.Security.Cryptography;
using System.Text.Encodings.Web;
using System.Text.Json;
using QqAiAssistant.App.Services.AcademicWorkflow;
using QqAiAssistant.App.Services.LocalAi;
using QqAiAssistant.Platform.Windows.Storage;

namespace QqAiAssistant.App.Tests.Services;

/// <summary>Synthetic groups, notices and scripted fake replies only; a throwaway encrypted test archive.</summary>
public sealed class AcademicOpenFragmentTests
{
    private static readonly DateTimeOffset BaseTime = new(2026, 11, 16, 2, 0, 0, TimeSpan.Zero);
    private const string Group = "20001";

    [Fact]
    public async Task A_background_row_may_leave_a_verbatim_fragment_and_anything_unverifiable_is_dropped()
    {
        var notice = Notice("half", "这个下周五之前交哈", BaseTime);

        var kept = await Extract(notice, """[{"source":"m1","disposition":"background","decision_reason":"没说交什么","items":[],"fragment":{"quote":"下周五之前交","missing":"交什么"}}]""");
        Assert.Equal(("下周五之前交", "交什么"), AcademicExtractionResult.LeftFragments(kept)["half"]);

        var rewritten = await Extract(notice, """[{"source":"m1","disposition":"background","decision_reason":"没说交什么","items":[],"fragment":{"quote":"下周五前交","missing":"交什么"}}]""");
        Assert.Empty(AcademicExtractionResult.LeftFragments(rewritten));

        var withItem = await Extract(Notice("task", "请完成实验报告。", BaseTime),
            """[{"source":"m1","items":[{"title":"实验报告","kind":"task","evidence":"请完成实验报告。","change":"create"}],"fragment":{"quote":"请完成实验报告。","missing":"截止"}}]""");
        Assert.Empty(AcademicExtractionResult.LeftFragments(withItem));
        Assert.Single(withItem["task"]);
    }

    [Fact]
    public async Task Open_fragments_of_the_group_are_sent_newest_first_under_local_aliases_after_the_fixed_prompt()
    {
        var older = Fragment("frag-old", "m-old", BaseTime.AddDays(-3), "实验报告写完", "截止");
        var newer = Fragment("frag-new", "m-new", BaseTime.AddDays(-1), "下周五之前交", "交什么");
        var otherGroup = Fragment("frag-other", "m-x", BaseTime.AddDays(-1), "另一群的话", "主题", group: "20002");
        var ownMessage = Fragment("frag-self", "now", BaseTime.AddDays(-2), "交第五章", "截止");
        var notice = Notice("now", "交第五章作业", BaseTime) with { OpenFragments = [older, newer, otherGroup, ownMessage] };
        var client = new ScriptedClient("""[{"source":"m1","items":[]}]""");

        await new AcademicNoticeExtractor(client).ExtractAsync([notice]);

        var sent = client.Requests[0].AcademicOpenFragments;
        Assert.Equal(["f1", "f2"], sent.Select(fragment => fragment.Id));
        Assert.Equal(["下周五之前交", "实验报告写完"], sent.Select(fragment => fragment.Quote));
        using var wire = JsonDocument.Parse(AcademicExtractionWire.BuildUserContent(client.Requests[0],
            new JsonSerializerOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping }));
        Assert.Equal("question", wire.RootElement.EnumerateObject().First().Name);
        Assert.Equal("open_fragments", wire.RootElement.EnumerateObject().Last().Name);
        Assert.Equal("交什么", wire.RootElement.GetProperty("open_fragments")[0].GetProperty("missing").GetString());
    }

    [Fact]
    public async Task A_message_that_builds_an_item_can_close_the_fragments_it_completed()
    {
        var fragment = Fragment("frag-1", "m-old", BaseTime.AddDays(-1), "下周五之前交", "交什么");
        var notice = Notice("now", "请完成实验报告。", BaseTime) with { OpenFragments = [fragment] };
        const string item = """{"title":"实验报告","kind":"task","evidence":"请完成实验报告。","change":"create"}""";

        var resolved = await Extract(notice, $$"""[{"source":"m1","items":[{{item}}],"resolves_fragments":["f1","f9"]}]""");
        Assert.Equal(["frag-1"], AcademicExtractionResult.CompletedFragments(resolved)["now"]);

        var noItem = await Extract(notice, """[{"source":"m1","disposition":"background","decision_reason":"闲聊","items":[],"resolves_fragments":["f1"]}]""");
        Assert.Empty(AcademicExtractionResult.CompletedFragments(noItem));
    }

    [Fact]
    public void The_store_keeps_one_fragment_per_message_closes_expires_and_survives_a_reopen()
    {
        using var fixture = new TestArchive();
        var store = fixture.Open();
        store.Enable([Group], BaseTime.AddDays(-30));
        var first = Source("m1", BaseTime.AddDays(-2));

        store.RecordFragments([(first, "下周五之前交", "交什么"), (Source("m2", BaseTime.AddDays(-1)), "实验报告写完", "截止")], BaseTime);
        store.RecordFragments([(first, "下周五之前交哈", "交什么作业")], BaseTime);

        var reopened = fixture.Open();
        var open = reopened.ReadOpenFragments(Group, BaseTime);
        Assert.Equal(["m2", "m1"], open.Select(fragment => fragment.Source.MessageId));
        Assert.Equal("下周五之前交哈", open[1].Quote);
        Assert.Empty(reopened.ReadOpenFragments("20002", BaseTime));
        Assert.Empty(reopened.ReadOpenFragments(null, BaseTime, new HashSet<string>()));

        Assert.Equal(1, reopened.CloseFragments([open[0].Id, "unknown"]));
        Assert.Equal(["m1"], fixture.Open().ReadOpenFragments(Group, BaseTime).Select(fragment => fragment.Source.MessageId));

        // Fourteen days after the message was sent, an uncompleted fragment is no longer shown.
        Assert.Empty(fixture.Open().ReadOpenFragments(Group, first.SentAtUtc + AcademicWorkflowStore.FragmentLifetime));
    }

    [Fact]
    public void The_store_bounds_fragments_per_group_and_rejects_invalid_text()
    {
        using var fixture = new TestArchive();
        var store = fixture.Open();
        store.Enable([Group], BaseTime.AddDays(-30));

        store.RecordFragments(Enumerable.Range(1, AcademicWorkflowStore.MaximumOpenFragmentsPerGroup + 5)
            .Select(index => (Source($"m{index}", BaseTime.AddMinutes(-index)), $"碎片{index}", "缺主题")).ToArray(), BaseTime);

        var open = store.ReadOpenFragments(Group, BaseTime);
        Assert.Equal(AcademicWorkflowStore.MaximumOpenFragmentsPerGroup, open.Count);
        Assert.Equal("m1", open[0].Source.MessageId);
        Assert.Throws<ArgumentException>(() => store.RecordFragments([(Source("bad", BaseTime), new string('长', 401), "缺")], BaseTime));
        Assert.Throws<ArgumentException>(() => store.RecordFragments([(Source("bad", BaseTime), "原话", "一行\n两行")], BaseTime));
    }

    private static async Task<IReadOnlyDictionary<string, IReadOnlyList<AcademicCandidate>>> Extract(AcademicNotice notice, string reply) =>
        await new AcademicNoticeExtractor(new ScriptedClient(reply)).ExtractAsync([notice]);

    private static AcademicSource Source(string id, DateTimeOffset sentAt, string group = Group) => new(id, group, "合成课程群", sentAt);

    private static AcademicNotice Notice(string id, string text, DateTimeOffset sentAt) => new(Source(id, sentAt), text, "合成发件人");

    private static AcademicOpenFragment Fragment(string id, string messageId, DateTimeOffset sentAt, string quote, string missing,
        string group = Group) => new(id, Source(messageId, sentAt, group), quote, missing, sentAt);

    private sealed class ScriptedClient(string reply) : ILocalAiClient
    {
        public List<AiRequest> Requests { get; } = [];
        public Task<IReadOnlyList<AiModel>> GetModelsAsync(CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public Task<AiCompletion> CompleteAsync(AiRequest request, CancellationToken cancellationToken = default)
        {
            Requests.Add(request);
            return Task.FromResult(new AiCompletion(reply, AiCompletionStatus.Completed, "stop"));
        }
    }

    private sealed class TestArchive : IDisposable
    {
        private readonly string _path = Path.Combine(@"D:\QQ-AI-Assistant\Temp", $"arior-fragments-{Guid.NewGuid():N}.db");
        private readonly byte[] _key = RandomNumberGenerator.GetBytes(32);
        private EncryptedMessageArchive? _archive;

        internal AcademicWorkflowStore Open()
        {
            _archive ??= EncryptedMessageArchive.OpenForTests(_path, _key);
            _archive.BindAccount("10001");
            return new AcademicWorkflowStore(_archive, "10001");
        }

        public void Dispose()
        {
            _archive?.Dispose();
            CryptographicOperations.ZeroMemory(_key);
            foreach (var suffix in new[] { "", "-wal", "-shm", "-journal" })
                if (File.Exists(_path + suffix)) File.Delete(_path + suffix);
        }
    }
}
