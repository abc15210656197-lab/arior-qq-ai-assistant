using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using QqAiAssistant.Contracts.Messages;
using QqAiAssistant.Contracts.Sources;
using QqAiAssistant.Core.Storage;
using QqAiAssistant.Mcp;
using QqAiAssistant.OneBotGateway;
using QqAiAssistant.Platform.Windows.Security;
using QqAiAssistant.Platform.Windows.Storage;
using QqAiAssistant.Search.Authorization;
using QqAiAssistant.Search.Catalog;

namespace QqAiAssistant.Platform.Windows.Tests.Storage;

/// <summary>
/// Native encrypted-storage tests use synthesized bytes only. The realtime
/// source label exercises the production ingestion boundary, not a QQ account.
/// Every database is isolated in a disposable GUID directory under D:\Temp.
/// </summary>
public sealed class EncryptedMessageArchiveTests
{
    private static readonly DateTimeOffset Start = new(2026, 8, 18, 8, 0, 0, TimeSpan.Zero);
    private const string Group = "synthetic-course-group";

    [Fact]
    public void AcademicStateAndJobsCompareAndCommitTogether()
    {
        const string account = "10001";
        using var directory = new ArchiveTestDirectory();
        using var archive = directory.Open();
        archive.BindAccount(account);
        var job = new ArchiveAcademicWorkflowJob("first", Start.UtcTicks, null);
        archive.WriteAcademicWorkflowState(account, null, "A", [job], []);

        Assert.Throws<InvalidOperationException>(() => archive.WriteAcademicWorkflowState(account, null, "B", [], ["first"]));
        Assert.Throws<InvalidOperationException>(() => archive.WriteAcademicWorkflowState(account, "a", "B", [], ["first"]));
        var unchanged = archive.ReadAcademicWorkflowState(account);
        Assert.Equal("A", unchanged.State);
        Assert.Equal(job, Assert.Single(unchanged.Jobs));

        archive.WriteAcademicWorkflowState(account, "A", "A", [], ["first"]);
        var saved = archive.ReadAcademicWorkflowState(account);
        Assert.Equal("A", saved.State);
        Assert.Empty(saved.Jobs);
    }

    [Fact]
    public void FullScopeReadReturnsAllMoreThanThousandRowsWithExactScopeBoundaries()
    {
        using var directory = new ArchiveTestDirectory();
        using var archive = directory.Open();
        var expected = Enumerable.Range(0, 1101).Select(index => Envelope($"full-{index}", $"full-observation-{index}",
            $"完整原文{index}", sentAt: Start.AddSeconds(index))).ToArray();
        foreach (var batch in expected.Chunk(500)) archive.Ingest(batch);
        archive.Ingest([
            Envelope("full-before", "full-before-obs", "不允许范围之前", sentAt: Start.AddTicks(-1)),
            Envelope("full-end", "full-end-obs", "不允许结束边界", sentAt: Start.AddHours(1)),
            Envelope("full-other", "full-other-obs", "不允许其他群", group: "other-full-group")]);
        var messages = ((IFullScopeMessageQueryStore)archive).ReadFullScope(new QueryScope([Group], Start, Start.AddHours(1)));
        Assert.Equal(1101, messages.Count);
        Assert.Equal(expected.Select(value => value.Message.MessageId), messages.Select(value => value.MessageId));
        Assert.All(messages, value => Assert.DoesNotContain("不允许", value.VisibleText));
    }

    [Fact]
    public void FullScopeResourceCountIsGuardedBeforeAnyInvalidPayloadIsDecodedAndNoSamplingOccurs()
    {
        using var directory = new ArchiveTestDirectory();
        using var archive = directory.Open();
        using (var connection = directory.OpenConnection())
            connection.Execute("WITH RECURSIVE n(x) AS (VALUES(1) UNION ALL SELECT x+1 FROM n WHERE x<100001) " +
                "INSERT INTO messages SELECT 'full-limit-'||x,?,?,?,'invalid-payload','x','synthetic' FROM n",
                Group, "synthetic-sender", Start.UtcTicks);
        var error = Assert.Throws<FullScopeReadLimitException>(() => archive.ReadFullScope(new QueryScope([Group], Start, Start.AddHours(1))));
        Assert.Contains("10万条或64 MiB", error.Message);
        Assert.Contains("没有抽样或上传部分消息", error.Message);
        // A large unrelated group never makes an empty selected group overflow its bounded query.
        Assert.Empty(archive.ReadFullScope(new QueryScope(["unrelated-empty"], Start, Start.AddHours(1))));
    }

    [Fact]
    public void FullScopeStoredPayloadByteGuardRunsBeforePayloadDecoding()
    {
        using var directory = new ArchiveTestDirectory();
        using var archive = directory.Open();
        using (var connection = directory.OpenConnection())
            connection.Execute("INSERT INTO messages VALUES('full-byte-limit',?,?,?,zeroblob(?),'x','synthetic')",
                Group, "synthetic-sender", Start.UtcTicks, EncryptedMessageArchive.MaximumFullReadPayloadBytes + 1);
        var error = Assert.Throws<FullScopeReadLimitException>(() => archive.ReadFullScope(new QueryScope([Group], Start, Start.AddHours(1))));
        Assert.Contains("64 MiB", error.Message);
        Assert.Contains("没有抽样或上传部分消息", error.Message);
    }

    [Fact]
    public void FullScopeCancellationAndDisposalFailClosedAndEmptyRangeIsReturnedAsEmpty()
    {
        using var directory = new ArchiveTestDirectory();
        var archive = directory.Open();
        var scope = new QueryScope([Group], Start, Start.AddHours(1));
        Assert.Empty(archive.ReadFullScope(scope));
        archive.Ingest([Envelope("full-cancel", "full-cancel-obs", "合成消息")]);
        Assert.Throws<OperationCanceledException>(() => archive.ReadFullScope(scope, new CancellationToken(true)));
        archive.Dispose();
        Assert.Throws<ObjectDisposedException>(() => archive.ReadFullScope(scope));
    }

    [Fact]
    public void BoundedEvidenceReadAppliesScopeAndLimitBeforeReturningMessages()
    {
        using var directory = new ArchiveTestDirectory();
        using var archive = directory.Open();
        archive.Ingest([
            Envelope("bounded-first", "bounded-obs-first", "范围内第一条", sentAt: Start),
            Envelope("bounded-second", "bounded-obs-second", "范围内第二条", sentAt: Start.AddMinutes(1)),
            Envelope("bounded-end", "bounded-obs-end", "不可见结束边界", sentAt: Start.AddHours(1)),
            Envelope("bounded-other", "bounded-obs-other", "不可见其他群", group: "synthetic-other-group")]);
        var scope = new QueryScope([Group], Start, Start.AddHours(1));
        var one = archive.ReadMessages(scope, 1);
        Assert.Single(one);
        Assert.Equal("范围内第一条", one[0].VisibleText);
        Assert.Equal(2, archive.ReadMessages(scope, 1001).Count);
        Assert.Throws<ArgumentOutOfRangeException>(() => archive.ReadMessages(scope, 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => archive.ReadMessages(scope, 1002));
    }

    [Fact]
    public void KeywordSearchCoversTheWholeScopeSoTheNewestMatchBeyondAThousandRowsIsFound()
    {
        using var directory = new ArchiveTestDirectory();
        using var archive = directory.Open();
        var chatter = Enumerable.Range(0, 1500).Select(index => Envelope($"kw-{index}", $"kw-obs-{index}",
            $"日常闲聊{index}", sentAt: Start.AddSeconds(index))).ToArray();
        foreach (var batch in chatter.Chunk(500)) archive.Ingest(batch);
        archive.Ingest([
            Envelope("kw-hit", "kw-obs-hit", "高数期中考试在仙Ⅰ-101", sentAt: Start.AddMinutes(50)),
            Envelope("kw-english", "kw-obs-english", "Quiz moved to Friday", sentAt: Start.AddMinutes(51)),
            Envelope("kw-outside", "kw-obs-outside", "期中考试（其他群）", group: "other-keyword-group")]);
        var scope = new QueryScope([Group], Start, Start.AddHours(1));

        var found = archive.ReadMessagesMatchingAny(scope, ["期中考试", "quiz"], 1024 * 1024);

        Assert.False(found.ExceedsBudget);
        Assert.Equal(1502, found.ScopedCount);
        Assert.Equal(2, found.MatchedCount);
        Assert.Equal(new[] { "高数期中考试在仙Ⅰ-101", "Quiz moved to Friday" }, found.Messages.Select(message => message.VisibleText));
        // No terms means the whole scope.
        Assert.Equal(1502, archive.ReadMessagesMatchingAny(scope, [], 1024 * 1024).MatchedCount);
    }

    [Fact]
    public void KeywordMatchesThatCannotBeSentWholeAreMeasuredWithoutDecodingAndReturnNothing()
    {
        using var directory = new ArchiveTestDirectory();
        using var archive = directory.Open();
        archive.Ingest(Enumerable.Range(0, 20).Select(index => Envelope($"kw-big-{index}", $"kw-big-obs-{index}",
            "考试" + new string('文', 2000), sentAt: Start.AddSeconds(index))).ToArray());
        var scope = new QueryScope([Group], Start, Start.AddHours(1));

        var found = archive.ReadMessagesMatchingAny(scope, ["考试"], 10_000);

        Assert.True(found.ExceedsBudget);
        Assert.Empty(found.Messages);
        Assert.Equal(20, found.MatchedCount);
        Assert.Throws<OperationCanceledException>(() => archive.ReadMessagesMatchingAny(scope, ["考试"], 10_000,
            new CancellationToken(true)));
    }

    [Fact]
    public void EmptyRangeSummariesHaveZeroMessagesAndNullDateBounds()
    {
        using var directory = new ArchiveTestDirectory();
        using var archive = directory.Open();
        var expected = new ArchiveRangeSummary(0, null, null);

        Assert.Equal(expected, archive.GetRangeSummary(new QueryScope([Group], Start, Start.AddHours(1))));
        Assert.Equal(expected, archive.GetSelectedGroupRangeSummary([Group]));
        archive.Ingest([Envelope("range-other", "range-other-obs", "其他群合成消息", group: "other-group")]);
        Assert.Equal(expected, archive.GetRangeSummary(new QueryScope([Group], Start, Start.AddHours(1))));
        Assert.Equal(expected, archive.GetSelectedGroupRangeSummary([Group]));
        Assert.Equal(new ArchiveCounts(1, 1), archive.Count());
    }

    [Fact]
    public void RangeSummaryUsesInclusiveStartExclusiveEndAndOnlySelectedGroups()
    {
        using var directory = new ArchiveTestDirectory();
        using var archive = directory.Open();
        var second = "second-selected-group";
        var before = Start.AddTicks(-1);
        var middle = Start.AddMinutes(30);
        var end = Start.AddHours(1);
        archive.Ingest([
            Envelope("range-before", "range-obs-before", "开始之前", sentAt: before),
            Envelope("range-start", "range-obs-start", "包含开始", sentAt: Start),
            Envelope("range-middle", "range-obs-middle", "包含中间", sentAt: middle),
            Envelope("range-end", "range-obs-end", "不包含结束", sentAt: end),
            Envelope("range-second", "range-obs-second", "另一个已选群", group: second, sentAt: middle.AddMinutes(5)),
            Envelope("range-hidden", "range-obs-hidden", "不能混入未选群", group: "unselected-group", sentAt: Start.AddMinutes(50))
        ]);
        var beforeQueries = archive.Count();

        Assert.Equal(new ArchiveRangeSummary(2, Start, middle),
            archive.GetRangeSummary(new QueryScope([Group], Start, end)));
        Assert.Equal(new ArchiveRangeSummary(3, Start, middle.AddMinutes(5)),
            archive.GetRangeSummary(new QueryScope([Group, second], Start, end)));
        Assert.Equal(new ArchiveRangeSummary(1, end, end),
            archive.GetRangeSummary(new QueryScope([Group], end, end.AddTicks(1))));
        Assert.Equal(new ArchiveRangeSummary(0, null, null),
            archive.GetRangeSummary(new QueryScope([Group], end.AddTicks(1), end.AddHours(1))));
        Assert.Equal(beforeQueries, archive.Count());
    }

    [Fact]
    public void SelectedGroupMetadataHasNoTimeRestrictionAndDoesNotIncludeOtherGroups()
    {
        using var directory = new ArchiveTestDirectory();
        using var archive = directory.Open();
        var first = Start.AddYears(-2);
        var last = Start.AddYears(2);
        archive.Ingest([
            Envelope("selected-first", "selected-obs-first", "合成较早消息", sentAt: first),
            Envelope("selected-last", "selected-obs-last", "合成较晚消息", sentAt: last),
            Envelope("selected-second", "selected-obs-second", "另一个所选群", group: "selected-second", sentAt: Start),
            Envelope("selected-third", "selected-obs-third", "第三个所选群", group: "selected-third", sentAt: Start.AddDays(1)),
            Envelope("unselected-earlier", "unselected-obs-earlier", "其他群不扩大日期", group: "unselected", sentAt: first.AddYears(-1)),
            Envelope("unselected-later", "unselected-obs-later", "其他群不扩大日期", group: "unselected", sentAt: last.AddYears(1))
        ]);
        var before = archive.Count();

        Assert.Equal(new ArchiveRangeSummary(2, first, last), archive.GetSelectedGroupRangeSummary([Group]));
        Assert.Equal(new ArchiveRangeSummary(2, first, last), archive.GetSelectedGroupRangeSummary([Group, Group]));
        Assert.Equal(new ArchiveRangeSummary(2, first, last), archive.GetSelectedGroupRangeSummary([" " + Group + " "]));
        Assert.Equal(new ArchiveRangeSummary(4, first, last),
            archive.GetSelectedGroupRangeSummary([Group, "selected-second", "selected-third"]));
        Assert.Equal(before, archive.Count());
    }

    [Fact]
    public void LocalMetadataRejectsInvalidGroupSelectionsWithoutChangingArchive()
    {
        using var directory = new ArchiveTestDirectory();
        using var archive = directory.Open();
        archive.Ingest([Envelope("metadata-valid", "metadata-valid-obs", "仅合成测试")]);
        var before = archive.Count();

        Assert.Throws<ArgumentNullException>(() => archive.GetRangeSummary(null!));
        Assert.Throws<ArgumentNullException>(() => archive.GetSelectedGroupRangeSummary(null!));
        Assert.Throws<ArgumentException>(() => archive.GetSelectedGroupRangeSummary([]));
        Assert.Equal(new ArchiveRangeSummary(1, Start, Start), archive.GetSelectedGroupRangeSummary([Group, "b", "c", "d"]));
        Assert.Equal(new ArchiveRangeSummary(1, Start, Start), archive.GetSelectedGroupRangeSummary([Group, Group, Group, Group]));
        Assert.Throws<ArgumentException>(() => archive.GetSelectedGroupRangeSummary(Enumerable.Repeat(Group, ConversationLimits.MaximumSelected + 1).ToArray()));
        foreach (var invalid in new[] { "", " ", "'; DROP TABLE messages; --", "group with spaces", "group\\escape", "bad\ncontrol", new string('g', 161) })
            Assert.Throws<ArgumentException>(() => archive.GetSelectedGroupRangeSummary([invalid]));
        Assert.Throws<ArgumentNullException>(() => archive.GetSelectedGroupRangeSummary([null!]));
        Assert.Equal(before, archive.Count());
    }

    [Fact]
    public void MetadataQueriesDoNotReadOrDecodeMessagePayloadsAndLeaveCountsUnchanged()
    {
        using var directory = new ArchiveTestDirectory();
        using (var written = directory.Open())
            written.Ingest([
                Envelope("metadata-only", "metadata-only-obs", "完全合成并将故意损坏的正文"),
                Envelope("metadata-other", "metadata-other-obs", "其他群合成正文", group: "other-group")
            ]);
        using (var connection = directory.OpenConnection())
            connection.Execute("UPDATE messages SET payload=?", "not-valid-canonical-message-json");
        using var archive = directory.Open();
        var counts = archive.Count();

        Assert.Equal(new ArchiveRangeSummary(1, Start, Start),
            archive.GetRangeSummary(new QueryScope([Group], Start, Start.AddTicks(1))));
        Assert.Equal(new ArchiveRangeSummary(1, Start, Start), archive.GetSelectedGroupRangeSummary([Group]));
        Assert.Equal(new ArchiveCounts(2, 2), counts);
        Assert.Equal(counts, archive.Count());
        Assert.Throws<JsonException>(() => archive.SnapshotMessages(new QueryScope([Group], Start, Start.AddTicks(1))));
    }

    [Fact]
    public void MetadataQueriesRejectDisposedArchive()
    {
        using var directory = new ArchiveTestDirectory();
        var archive = directory.Open();
        archive.Dispose();

        Assert.Throws<ObjectDisposedException>(() => archive.GetRangeSummary(new QueryScope([Group], Start, Start.AddHours(1))));
        Assert.Throws<ObjectDisposedException>(() => archive.GetSelectedGroupRangeSummary([Group]));
    }

    [Fact]
    public async Task SyntheticOneBotArchiveReopenAndNamedPipeQueryRespectScopeAndRevocation()
    {
        using var directory = new ArchiveTestDirectory();
        SourceMessageEnvelope Normalize(string groupId, int messageId, DateTimeOffset time, string text, MessageSourceType source) =>
            OneBotMessageNormalizer.NormalizeGroupMessage(JsonSerializer.SerializeToElement(new
            {
                group_id = groupId, user_id = "123456789", message_id = messageId, time = time.ToUnixTimeSeconds(),
                sender = new { user_id = "123456789", nickname = "完全合成的发送者", card = "" },
                message = new[] { new { type = "text", data = new { text } } }
            }), "完全合成的集成测试群", Start.AddDays(2), source, "synthetic-integration");
        var visible = Normalize("987654321", 1, Start, "校园卡完全合成集成原文", MessageSourceType.NapCatRealtime);
        using (var written = directory.Open())
        {
            written.Ingest([
                visible,
                Normalize("987654321", 1, Start, "校园卡完全合成集成原文", MessageSourceType.NapCatBackfill),
                Normalize("987654321", 2, Start.AddHours(1), "校园卡结束边界不可见", MessageSourceType.NapCatRealtime),
                Normalize("987654322", 3, Start, "校园卡其他群不可见", MessageSourceType.NapCatRealtime)]);
            Assert.Equal(new ArchiveCounts(3, 4), written.Count());
        }
        using var archive = directory.Open();
        var scopes = new ActiveQueryScopeManager();
        var proposal = scopes.Propose(new QueryScope(["987654321"], Start, Start.AddHours(1)));
        var active = scopes.Apply(proposal, scopes.Confirm(proposal));
        var tools = new ScopedMcpToolService(scopes, archive);
        var pipeName = "qq_ai_synthetic_" + Guid.NewGuid().ToString("N");
        using var lifetime = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var serverTask = new McpNamedPipeServer(pipeName, tools).RunAsync(lifetime.Token);
        try
        {
            var client = new McpNamedPipeClient(pipeName);
            var arguments = JsonSerializer.SerializeToElement(new { scope_generation = active.Generation.ToString(), query = "校园卡" });
            var response = await client.CallAsync("qq_search_messages", arguments, lifetime.Token);
            var match = Assert.Single(response["matches"]!.AsArray());
            Assert.Equal(visible.Message.MessageId, match!["message_id"]!.GetValue<string>());
            var originalText = match["original_text"]!.GetValue<string>();
            Assert.Equal("校园卡完全合成集成原文", originalText);
            Assert.DoesNotContain("不可见", originalText);
            Assert.Contains(visible.Message.MessageId, match["citation"]!.GetValue<string>());
            scopes.Revoke();
            var refused = await Assert.ThrowsAsync<McpToolExecutionException>(() => client.CallAsync("qq_search_messages", arguments, lifetime.Token).AsTask());
            Assert.Equal("no_active_scope", refused.Code);
        }
        finally { lifetime.Cancel(); await serverTask; }
    }

    [Fact]
    public void PersistAndReopenPreservesUnicodeAndEncryptsDatabaseWalAndShm()
    {
        using var directory = new ArchiveTestDirectory();
        var marker = "SYNTHETIC_SECRET_" + Guid.NewGuid().ToString("N").ToUpperInvariant();
        var original = $"{marker} 南大课件：\"双引号\"、'单引号'、\\路径、🌸、e\u0301\r\n下一行\t原样保存。";
        var envelope = Envelope("native-unicode", "observation-unicode", original);
        using (var archive = directory.Open())
        {
            archive.Ingest([envelope]);
            Assert.Equal(original, Assert.Single(archive.SnapshotMessages()).VisibleText);
            Assert.True(File.Exists(directory.DatabasePath + "-wal"));
            Assert.True(File.Exists(directory.DatabasePath + "-shm"));
            AssertStoredFilesContainNoPlaintext(directory.DatabasePath, marker);
        }
        using (var reopened = directory.Open())
        {
            var stored = Assert.Single(reopened.SnapshotMessages());
            Assert.Equal(envelope.Message.MessageId, stored.MessageId);
            Assert.Equal(original, stored.VisibleText);
            Assert.Equal(envelope.Message.ServerTimestampUtc, stored.ServerTimestampUtc);
            Assert.Equal(new ArchiveCounts(1, 1), reopened.Count());
        }
        AssertStoredFilesContainNoPlaintext(directory.DatabasePath, marker);
    }

    [Fact]
    public void WrongKeyAndInvalidKeyLengthsAreRejectedWithoutChangingStoredData()
    {
        using var directory = new ArchiveTestDirectory();
        using (var archive = directory.Open())
        {
            archive.Ingest([Envelope("native-key", "observation-key", "只用正确密钥读取的合成消息")]);
        }
        var wrongKey = RandomNumberGenerator.GetBytes(32);
        try
        {
            Assert.Throws<CryptographicException>(() => EncryptedMessageArchive.OpenForTests(directory.DatabasePath, wrongKey));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(wrongKey);
        }
        Assert.Throws<ArgumentException>(() => EncryptedMessageArchive.OpenForTests(directory.DatabasePath, new byte[31]));
        Assert.Throws<ArgumentException>(() => EncryptedMessageArchive.OpenForTests(directory.DatabasePath, new byte[33]));
        using var reopened = directory.Open();
        Assert.Equal(new ArchiveCounts(1, 1), reopened.Count());
        Assert.Equal("只用正确密钥读取的合成消息", Assert.Single(reopened.SnapshotMessages()).VisibleText);
    }

    [Fact]
    public void SameObservationReplayIsIdempotentAndAdditionalSourcesRemainDistinct()
    {
        using var directory = new ArchiveTestDirectory();
        var realtime = Envelope("native-replay", "obs-realtime", "合成通知", observedAt: Start.AddHours(1));
        var backfill = Envelope("native-replay", "obs-backfill", "合成通知", source: MessageSourceType.NapCatBackfill,
            observedAt: Start.AddHours(3));
        using (var archive = directory.Open())
        {
            var first = archive.Ingest([realtime]);
            Assert.Equal(new IngestionReport(1, 0, 1, 0), first);
            Assert.Equal(new IngestionReport(0, 1, 0, 1), archive.Ingest([realtime]));
            Assert.Equal(new IngestionReport(0, 1, 1, 0), archive.Ingest([backfill]));
            Assert.Equal(new ArchiveCounts(1, 2), archive.Count());
            var stored = Assert.Single(archive.SnapshotMessages());
            Assert.Equal(Start.AddHours(1), stored.FirstObservedAtUtc);
            Assert.Equal(Start.AddHours(3), stored.LastObservedAtUtc);
        }
        using var reopened = directory.Open();
        Assert.Equal(new ArchiveCounts(1, 2), reopened.Count());
        Assert.Equal(new IngestionReport(0, 1, 0, 1), reopened.Ingest([realtime]));
        Assert.Equal(new IngestionReport(0, 1, 0, 1), reopened.Ingest([backfill]));
    }

    [Fact]
    public void ConflictingMessageRollsBackEarlierRowsInTheSameBatch()
    {
        using var directory = new ArchiveTestDirectory();
        using var archive = directory.Open();
        var original = Envelope("native-conflict", "obs-original", "不可被覆盖的合成原文");
        archive.Ingest([original]);
        var precedingNew = Envelope("native-new", "obs-new", "失败批次中应回滚的新消息");
        var conflicting = Envelope("native-conflict", "obs-conflicting", "相同编号的不同正文");
        Assert.Throws<MessageIdentityConflictException>(() => archive.Ingest([precedingNew, conflicting]));
        Assert.Equal(new ArchiveCounts(1, 1), archive.Count());
        Assert.Equal(original.Message.MessageId, Assert.Single(archive.SnapshotMessages()).MessageId);
        Assert.Equal(original.Message.VisibleText, Assert.Single(archive.SnapshotMessages()).VisibleText);
        Assert.Equal(new IngestionReport(1, 0, 1, 0), archive.Ingest([precedingNew]));
    }

    [Fact]
    public void ConflictingObservationRollsBackNewRowsAndMergedObservationWindow()
    {
        using var directory = new ArchiveTestDirectory();
        using var archive = directory.Open();
        var original = Envelope("native-observation", "same-observation", "合成正文", observedAt: Start.AddHours(1));
        archive.Ingest([original]);
        var precedingNew = Envelope("native-new", "obs-new", "要回滚的新消息");
        var changedObservation = Envelope("native-observation", "same-observation", "合成正文", observedAt: Start.AddHours(4));
        Assert.Throws<MessageIdentityConflictException>(() => archive.Ingest([precedingNew, changedObservation]));
        Assert.Equal(new ArchiveCounts(1, 1), archive.Count());
        var stored = Assert.Single(archive.SnapshotMessages());
        Assert.Equal(original.Message.FirstObservedAtUtc, stored.FirstObservedAtUtc);
        Assert.Equal(original.Message.LastObservedAtUtc, stored.LastObservedAtUtc);
    }

    [Fact]
    public void ScopedQueriesUseInclusiveStartExclusiveEndAndOnlyAuthorizedGroups()
    {
        using var directory = new ArchiveTestDirectory();
        using var archive = directory.Open();
        var atStart = Envelope("at-start", "obs-start", "校园卡通知", sentAt: Start);
        var inside = Envelope("inside", "obs-inside", "校园卡通知", sentAt: Start.AddMinutes(30));
        archive.Ingest([
            atStart,
            inside,
            Envelope("before", "obs-before", "校园卡范围之前", sentAt: Start.AddTicks(-1)),
            Envelope("end", "obs-end", "校园卡结束边界", sentAt: Start.AddHours(1)),
            Envelope("other", "obs-other", "校园卡其他群", group: "synthetic-other-group")]);
        var scope = new QueryScope([Group], Start, Start.AddHours(1));
        Assert.Equal(new[] { atStart.Message.MessageId, inside.Message.MessageId }, archive.SnapshotMessages(scope).Select(message => message.MessageId));
        Assert.Equal(new[] { atStart.Message.MessageId, inside.Message.MessageId }, archive.SearchCandidates(scope, "校园卡", 100).Select(message => message.MessageId));
        Assert.Single(archive.SearchCandidates(scope, "校园卡", 1));
        Assert.Equal(2, archive.GetGroups().Count);
    }

    [Fact]
    public void SearchMatchesLiteralSubstringCaseInsensitivelyAndDoesNotTreatSqlAsCode()
    {
        using var directory = new ArchiveTestDirectory();
        using var archive = directory.Open();
        var literal = Envelope("literal", "obs-literal", "CampusCard 南大 Ωmega École 学生_ 表格% 单引号'");
        var decoy = Envelope("decoy", "obs-decoy", "其他学生X 表格X");
        archive.Ingest([literal, decoy]);
        var scope = new QueryScope([Group], Start, Start.AddHours(1));
        foreach (var query in new[] { "campuscard", "南大", "ωMEGA", "éCOLE", "学生_", "表格%", "单引号'" })
        {
            Assert.Equal(literal.Message.MessageId, Assert.Single(archive.SearchCandidates(scope, query, 100)).MessageId);
        }
        Assert.Empty(archive.SearchCandidates(scope, "' OR 1=1 --", 100));
        Assert.Empty(archive.SearchCandidates(scope, "'; DROP TABLE messages; --", 100));
        Assert.Equal(new ArchiveCounts(2, 2), archive.Count());
    }

    [Fact]
    public void DemonstrationSourceIsRejectedBeforeAnyProductionRowsAreWritten()
    {
        using var directory = new ArchiveTestDirectory();
        using var archive = directory.Open();
        var production = Envelope("production", "obs-production", "合成生产消息");
        var demonstration = Envelope("fixture", "obs-fixture", "演示消息", source: MessageSourceType.Fixture);
        Assert.Throws<ArgumentException>(() => archive.Ingest([production, demonstration]));
        Assert.Equal(new ArchiveCounts(0, 0), archive.Count());
        Assert.Equal(new IngestionReport(1, 0, 1, 0), archive.Ingest([production]));
    }

    [Fact]
    public void UserProtectedSecretRoundTripsAndCorruptedCiphertextIsRejected()
    {
        var secret = RandomNumberGenerator.GetBytes(32);
        byte[]? recovered = null;
        try
        {
            var protectedSecret = WindowsProtectedSecret.Protect(secret);
            Assert.False(protectedSecret.AsSpan().SequenceEqual(secret));
            Assert.Equal(-1, protectedSecret.AsSpan().IndexOf(secret));
            recovered = WindowsProtectedSecret.Unprotect(protectedSecret);
            Assert.Equal(secret, recovered);
            protectedSecret[^1] ^= 0x80;
            Assert.Throws<CryptographicException>(() => WindowsProtectedSecret.Unprotect(protectedSecret));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(secret);
            if (recovered is not null)
            {
                CryptographicOperations.ZeroMemory(recovered);
            }
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(2)]
    public void UnsupportedArchiveVersionFailsWithoutHoldingTheDatabaseOpen(int version)
    {
        using var directory = new ArchiveTestDirectory();
        using (directory.Open())
        {
        }
        using (var connection = directory.OpenConnection())
        {
            connection.Execute("UPDATE archive_version SET version=?", version);
        }
        Assert.Throws<InvalidDataException>(() => directory.Open());
        using (var repair = directory.OpenConnection())
        {
            repair.Execute("UPDATE archive_version SET version=1");
        }
        using var reopened = directory.Open();
        Assert.Equal(new ArchiveCounts(0, 0), reopened.Count());
    }

    [Fact]
    public void MultipleVersionRowsAreRejectedAsInvalidSchema()
    {
        using var directory = new ArchiveTestDirectory();
        using (directory.Open())
        {
        }
        using (var connection = directory.OpenConnection())
        {
            connection.Execute("INSERT INTO archive_version VALUES(1)");
        }
        Assert.Throws<InvalidDataException>(() => directory.Open());
    }

    [Fact]
    public void IncompatibleExistingTablesFailClosed()
    {
        using var directory = new ArchiveTestDirectory();
        using (var connection = directory.OpenConnection())
        {
            connection.Execute("CREATE TABLE messages(id TEXT PRIMARY KEY)");
        }
        Assert.Throws<IOException>(() => directory.Open());
    }

    [Fact]
    public void StateAndCoveragePersistInsideTheEncryptedArchive()
    {
        using var directory = new ArchiveTestDirectory();
        using (var archive = directory.Open())
        {
            Assert.Null(archive.GetState("active-scope"));
            archive.SetState("active-scope", "{\"synthetic\":\"南大授权范围\"}");
            archive.RecordCoverage(Group, Start, Start.AddHours(1), "synthetic-import", "incomplete", observedAt: Start.AddDays(2));
        }
        using var reopened = directory.Open();
        Assert.Equal("{\"synthetic\":\"南大授权范围\"}", reopened.GetState("active-scope"));
        var coverage = Assert.Single(reopened.GetCoverage());
        Assert.Equal(Group, coverage.GroupId);
        Assert.Equal(Start, coverage.StartUtc);
        Assert.Equal(Start.AddHours(1), coverage.EndUtc);
        Assert.Equal("incomplete", coverage.Status);
        Assert.Equal(Start.AddDays(2), coverage.ObservedAtUtc);
        Assert.Throws<ArgumentException>(() => reopened.RecordCoverage(Group, Start, Start, "synthetic-import", "bad-window"));
    }

    private static SourceMessageEnvelope Envelope(
        string nativeId,
        string observationId,
        string text,
        string group = Group,
        DateTimeOffset? sentAt = null,
        DateTimeOffset? observedAt = null,
        MessageSourceType source = MessageSourceType.NapCatRealtime)
    {
        var serverTime = (sentAt ?? Start).ToUniversalTime();
        var observationTime = (observedAt ?? serverTime.AddHours(1)).ToUniversalTime();
        var message = new CanonicalMessage(MessageIdentity.CreateStableNative(group, nativeId), group, "完全合成的课程群",
            "synthetic-sender", "完全合成的发送人", serverTime, observationTime, observationTime,
            [new MessageElement(0, MessageElementKind.Text, text)]);
        var observation = new MessageObservation("synthetic-" + observationId, message.MessageId, source,
            "synthetic-batch-" + observationId, nativeId,
            Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("synthetic-payload:" + observationId))).ToLowerInvariant(),
            "synthetic/v1", "synthetic/1",
            new SourceTimestampMetadata(serverTime.ToString("O", CultureInfo.InvariantCulture), SourceTimestampKind.Iso8601,
                SourceTimeZoneStatus.ExplicitOffset, originalUtcOffsetMinutes: 0, fractionalSecondDigits: 7), [], observationTime);
        return new SourceMessageEnvelope(message, observation);
    }

    private static void AssertStoredFilesContainNoPlaintext(string databasePath, string marker)
    {
        var markerBytes = Encoding.UTF8.GetBytes(marker);
        foreach (var path in new[] { databasePath, databasePath + "-wal", databasePath + "-shm" })
        {
            if (!File.Exists(path))
            {
                continue;
            }
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var contents = new MemoryStream();
            file.CopyTo(contents);
            var bytes = contents.ToArray();
            Assert.Equal(-1, bytes.AsSpan().IndexOf(markerBytes));
            Assert.False(bytes.AsSpan().StartsWith("SQLite format 3\0"u8));
        }
    }

    private sealed class ArchiveTestDirectory : IDisposable
    {
        private const string Parent = @"D:\QQ-AI-Assistant\Temp\encrypted-archive-tests";
        private readonly string _directory = Path.Combine(Parent, Guid.NewGuid().ToString("N"));
        private readonly byte[] _key = RandomNumberGenerator.GetBytes(32);

        internal ArchiveTestDirectory()
        {
            ManagedPathGuard.ValidateExistingPathChain(FixedRuntimeLayout.CreateProduction(), _directory);
            Directory.CreateDirectory(_directory);
        }

        internal string DatabasePath => Path.Combine(_directory, "messages.db");
        internal EncryptedMessageArchive Open() => EncryptedMessageArchive.OpenForTests(DatabasePath, _key);
        internal EncryptedSqliteConnection OpenConnection() => new(DatabasePath, _key);

        public void Dispose()
        {
            CryptographicOperations.ZeroMemory(_key);
            var resolved = Path.GetFullPath(_directory);
            if (!string.Equals(Path.GetDirectoryName(resolved), Parent, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException("The disposable test path escaped its exact D-drive parent.");
            }
            ManagedPathGuard.ValidateExistingPathChain(FixedRuntimeLayout.CreateProduction(), resolved);
            if (Directory.Exists(resolved))
            {
                Directory.Delete(resolved, recursive: true);
            }
        }
    }
}
