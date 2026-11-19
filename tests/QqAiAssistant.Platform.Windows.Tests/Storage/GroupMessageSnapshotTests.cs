using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using QqAiAssistant.Contracts.Messages;
using QqAiAssistant.Contracts.Sources;
using QqAiAssistant.Core.Storage;
using QqAiAssistant.Platform.Windows.Security;
using QqAiAssistant.Platform.Windows.Storage;
using QqAiAssistant.Search.Authorization;
using QqAiAssistant.Search.Catalog;

namespace QqAiAssistant.Platform.Windows.Tests.Storage;

/// <summary>Disposable encrypted databases containing synthesized messages only; never a live QQ archive.</summary>
public sealed class GroupMessageSnapshotTests
{
    private const string Account = "10001";
    private const string Group = "20002";
    private const string HiddenGroup = "20003";
    private const string Sender = "30003";
    private static readonly DateTimeOffset Start = new(2026, 11, 12, 0, 0, 0, TimeSpan.Zero);

    [Fact]
    public void One_hundred_thousand_messages_are_paged_exactly_once_across_reopen_with_no_sampling()
    {
        using var directory = new TestDirectory();
        var archive = directory.Open();
        try
        {
            archive.BindAccount(Account);
            using (var connection = directory.Connection())
            {
                connection.Execute("BEGIN IMMEDIATE");
                for (var index = 0; index < 100_000; index++)
                {
                    var message = Envelope("scale-" + index, "合成全量阅读消息 " + index,
                        at: Start.AddMilliseconds(index / 3)).Message;
                    connection.Execute("INSERT INTO messages VALUES(?,?,?,?,?,?,?)", message.MessageId, Group, Sender,
                        message.ServerTimestampUtc.UtcTicks, StoredMessageCodec.Encode(message), message.VisibleText, "scale-hash-" + index);
                }
                connection.Execute("COMMIT");
            }
            var snapshot = archive.CreateGroupReadSnapshot(Account, Scope());
            Assert.Equal(100_000, snapshot.TotalMessages);
            var seen = new HashSet<string>(StringComparer.Ordinal);
            long cursor = 0;
            var pages = 0;
            while (true)
            {
                var page = archive.ReadGroupSnapshotPage(Account, Scope(), snapshot.SnapshotId, cursor,
                    maximumMessages: 512, maximumPayloadBytes: 1024 * 1024);
                Assert.InRange(page.Messages.Count, 1, 512);
                foreach (var message in page.Messages) Assert.True(seen.Add(message.MessageId));
                Assert.Equal(cursor + page.Messages.Count, page.NextSequence);
                cursor = page.NextSequence;
                pages++;
                if (pages == 83)
                {
                    archive.Dispose();
                    archive = directory.Open();
                    Assert.Equal(snapshot, archive.GetGroupReadSnapshot(Account, Scope(), snapshot.SnapshotId));
                }
                if (page.IsComplete) break;
            }
            Assert.Equal(100_000, cursor);
            Assert.Equal(100_000, seen.Count);
            Assert.Equal(196, pages);
        }
        finally { archive.Dispose(); }
    }

    [Fact]
    public void Stable_pages_include_each_equal_timestamp_once_and_apply_exact_group_and_time_scope()
    {
        using var directory = new TestDirectory();
        using var archive = directory.Open();
        archive.BindAccount(Account);
        var originals = Enumerable.Range(0, 27).Select(index => Envelope("same-" + index,
            "合成消息 " + index, at: Start.AddSeconds(index / 9))).ToArray();
        archive.Ingest(originals.Reverse().ToArray());
        archive.Ingest([
            Envelope("before", "范围之前", at: Start.AddTicks(-1)),
            Envelope("end", "结束边界", at: Start.AddHours(1)),
            Envelope("hidden", "隐藏群原文不能进入", group: HiddenGroup)
        ]);
        IGroupMessageSnapshotStore store = archive;
        var snapshot = store.CreateGroupReadSnapshot(Account, Scope());
        Assert.Equal(27, snapshot.TotalMessages);
        Assert.Equal(snapshot.TotalMessages, snapshot.UpperSequence);
        Assert.Equal(Start, snapshot.EarliestAtUtc);
        Assert.Equal(Start.AddSeconds(2), snapshot.LatestAtUtc);
        Assert.Equal(Group, snapshot.GroupId);
        Assert.Equal(Account, snapshot.AccountId);
        var messages = ReadAll(store, snapshot, maximum: 4);
        Assert.Equal(originals.Select(item => item.Message).OrderBy(message => message.ServerTimestampUtc)
            .ThenBy(message => message.MessageId, StringComparer.Ordinal).Select(message => message.MessageId),
            messages.Select(message => message.MessageId));
        Assert.Equal(27, messages.Select(message => message.MessageId).Distinct().Count());
        Assert.All(messages, message => Assert.True(Scope().Contains(message.GroupId, message.ServerTimestampUtc)));
    }

    [Fact]
    public void Snapshot_and_committed_cursor_survive_reopen_and_exclude_later_backfilled_messages()
    {
        using var directory = new TestDirectory();
        GroupMessageReadSnapshot snapshot;
        GroupMessageSnapshotPage first;
        var originals = Enumerable.Range(0, 7).Select(index => Envelope("resume-" + index,
            "原始快照 " + index, at: Start.AddMinutes(index + 1))).ToArray();
        using (var archive = directory.Open())
        {
            archive.BindAccount(Account);
            archive.Ingest(originals);
            snapshot = archive.CreateGroupReadSnapshot(Account, Scope());
            first = archive.ReadGroupSnapshotPage(Account, Scope(), snapshot.SnapshotId, maximumMessages: 3);
            Assert.Equal(3, first.NextSequence);
            Assert.False(first.IsComplete);
        }
        using var reopened = directory.Open();
        reopened.Ingest([
            Envelope("new-backfill", "后来归档的早期消息", at: Start.AddSeconds(1)),
            Envelope("new-current", "后来归档的新消息", at: Start.AddMinutes(20))
        ]);
        Assert.Equal(snapshot, reopened.GetGroupReadSnapshot(Account, Scope(), snapshot.SnapshotId));
        var remainder = reopened.ReadGroupSnapshotPage(Account, Scope(), snapshot.SnapshotId, first.NextSequence);
        var retried = reopened.ReadGroupSnapshotPage(Account, Scope(), snapshot.SnapshotId, first.NextSequence);
        Assert.Equal(7, remainder.NextSequence);
        Assert.True(remainder.IsComplete);
        Assert.Equal(remainder.Messages.Select(message => message.MessageId), retried.Messages.Select(message => message.MessageId));
        Assert.Equal(originals.Select(envelope => envelope.Message.MessageId),
            first.Messages.Concat(remainder.Messages).Select(message => message.MessageId));
        var fresh = reopened.CreateGroupReadSnapshot(Account, Scope());
        Assert.Equal(9, fresh.TotalMessages);
    }

    [Fact]
    public void Incremental_snapshot_pages_only_newer_or_late_arriving_members_and_loads_older_messages_separately()
    {
        using var directory = new TestDirectory();
        var baselineScope = new QueryScope([Group], Start, Start.AddMinutes(20), allowContext: true);
        var scope = new QueryScope([Group], Start, Start.AddHours(1), allowContext: true);
        var originals = Enumerable.Range(0, 15).Select(index => Envelope("context-" + index,
            "原始归档 " + index, at: Start.AddMinutes(index + 1))).ToArray();
        var late = Envelope("before-baseline-cutoff", "迟到入库", at: Start.AddSeconds(15));
        var current = Envelope("after-baseline-cutoff", "后续消息", at: Start.AddMinutes(21));
        GroupMessageReadSnapshot baseline;
        GroupMessageReadSnapshot delta;
        using (var archive = directory.Open())
        {
            archive.BindAccount(Account);
            archive.Ingest([..originals, Envelope("outside", "其他群", HiddenGroup)]);
            baseline = archive.CreateGroupReadSnapshot(Account, baselineScope);
            Assert.Equal(baseline, archive.FindCompletedGroupReadSnapshot(Account, baselineScope,
                baseline.CreatedAtUtc, baseline.TotalMessages, baseline.EarliestAtUtc, baseline.LatestAtUtc));
            archive.Ingest([late, current]);
            delta = archive.CreateIncrementalGroupReadSnapshot(Account, scope, baseline.SnapshotId);
        }
        using var reopened = directory.Open();
        Assert.Equal(delta, reopened.GetGroupReadSnapshot(Account, scope, delta.SnapshotId));
        Assert.Equal(baseline.SnapshotId, delta.PreviousSnapshotId);
        Assert.Equal(2, delta.TotalMessages);
        Assert.Equal(17, delta.CoveredMessageCount);
        Assert.Equal(late.Message.ServerTimestampUtc, delta.CoveredEarliestAtUtc);
        Assert.Equal(current.Message.ServerTimestampUtc, delta.CoveredLatestAtUtc);
        Assert.Equal([late.Message.MessageId, current.Message.MessageId],
            reopened.ReadGroupSnapshotPage(Account, scope, delta.SnapshotId).Messages.Select(message => message.MessageId));
        // All 15 earlier messages are context candidates now (up to 200); the reader keeps what fits one batch.
        Assert.Equal(originals.Select(envelope => envelope.Message.MessageId),
            reopened.ReadGroupSnapshotContext(Account, scope, delta.SnapshotId).Select(message => message.MessageId));
        Assert.Throws<UnauthorizedAccessException>(() => reopened.ReadGroupSnapshotContext(Account, Scope(), delta.SnapshotId));
        Assert.Throws<UnauthorizedAccessException>(() => reopened.CreateIncrementalGroupReadSnapshot(Account,
            new QueryScope([HiddenGroup], Start, Start.AddHours(1), allowContext: true), baseline.SnapshotId));

        var unchanged = reopened.CreateIncrementalGroupReadSnapshot(Account, scope, delta.SnapshotId);
        Assert.Equal(0, unchanged.TotalMessages);
        Assert.Equal(17, unchanged.CoveredMessageCount);
        Assert.Empty(reopened.ReadGroupSnapshotContext(Account, scope, unchanged.SnapshotId));
    }

    [Fact]
    public void Incremental_snapshot_does_not_lose_deferred_backfill_or_count_a_changed_original_twice()
    {
        using var directory = new TestDirectory();
        using var archive = directory.Open();
        archive.BindAccount(Account);
        var scope = new QueryScope([Group], Start, Start.AddHours(1), allowContext: true);
        var original = Envelope("original", "将会更正", at: Start.AddMinutes(1));
        var backfill = Envelope("backfill", "补入较早原文", at: Start.AddMinutes(2));
        var current = Envelope("current", "新通知", at: Start.AddMinutes(30));
        archive.Ingest([original]);
        var baseline = archive.CreateGroupReadSnapshot(Account, scope);
        archive.Ingest([backfill, current]);
        var recent = archive.CreateIncrementalGroupReadSnapshot(Account, scope, baseline.SnapshotId, Start.AddMinutes(20));
        Assert.Equal(current.Message.MessageId, Assert.Single(archive.ReadGroupSnapshotPage(Account, scope, recent.SnapshotId).Messages).MessageId);
        Assert.Equal(2, recent.CoveredMessageCount);

        using (var connection = directory.Connection())
            connection.Execute("UPDATE messages SET content_hash=? WHERE id=?", "corrected-fixture-hash", original.Message.MessageId);
        var repaired = archive.CreateIncrementalGroupReadSnapshot(Account, scope, recent.SnapshotId);
        Assert.Equal([original.Message.MessageId, backfill.Message.MessageId],
            archive.ReadGroupSnapshotPage(Account, scope, repaired.SnapshotId).Messages.Select(message => message.MessageId));
        Assert.Equal(3, repaired.CoveredMessageCount);
        Assert.Equal(current.Message.MessageId, Assert.Single(archive.ReadGroupSnapshotContext(Account, scope, repaired.SnapshotId)).MessageId);

        var complete = archive.CreateIncrementalGroupReadSnapshot(Account, scope, repaired.SnapshotId);
        Assert.Equal(0, complete.TotalMessages);
        Assert.Equal(3, complete.CoveredMessageCount);
    }

    [Fact]
    public void Legacy_summary_lookup_rejects_ambiguous_membership_and_snapshots_created_after_the_summary()
    {
        using var directory = new TestDirectory();
        using var archive = directory.Open();
        archive.BindAccount(Account);
        var scope = new QueryScope([Group], Start, Start.AddHours(1), allowContext: true);
        archive.Ingest([Envelope("legacy-first", "当时归档")]);
        var first = archive.CreateGroupReadSnapshot(Account, scope);
        var expanded = new QueryScope([Group], Start, Start.AddHours(2), allowContext: true);
        var authorisedTooLate = new QueryScope([Group], Start, Start.AddMinutes(59), allowContext: true);
        Assert.Equal(first, archive.FindCompletedGroupReadSnapshot(Account, expanded, first.CreatedAtUtc,
            first.TotalMessages, first.EarliestAtUtc, first.LatestAtUtc, requireExactEnd: false));
        Assert.Null(archive.FindCompletedGroupReadSnapshot(Account, expanded, first.CreatedAtUtc,
            first.TotalMessages, first.EarliestAtUtc, first.LatestAtUtc));
        Assert.Null(archive.FindCompletedGroupReadSnapshot(Account, authorisedTooLate, first.CreatedAtUtc,
            first.TotalMessages, first.EarliestAtUtc, first.LatestAtUtc, requireExactEnd: false));
        var second = archive.CreateGroupReadSnapshot(Account, scope);
        var future = second.CreatedAtUtc.AddMinutes(1);

        Assert.Null(archive.FindCompletedGroupReadSnapshot(Account, scope, first.CreatedAtUtc.AddTicks(-1),
            first.TotalMessages, first.EarliestAtUtc, first.LatestAtUtc));
        Assert.Null(archive.FindCompletedGroupReadSnapshot(Account, scope, future,
            second.TotalMessages, second.EarliestAtUtc, second.LatestAtUtc));
        Assert.Null(archive.FindCompletedGroupReadSnapshot(Account, scope, future,
            first.TotalMessages, first.EarliestAtUtc, first.LatestAtUtc?.AddTicks(1)));
    }

    [Fact]
    public void A_deleted_high_rowid_cannot_be_replaced_by_a_later_message_in_the_frozen_snapshot()
    {
        using var directory = new TestDirectory();
        using var archive = directory.Open();
        archive.BindAccount(Account);
        var first = Envelope("rowid-first", "保留的原消息");
        var removed = Envelope("rowid-last", "后来删除的原消息", at: Start.AddSeconds(1));
        archive.Ingest([first, removed]);
        var snapshot = archive.CreateGroupReadSnapshot(Account, Scope());
        long removedRowId;
        using (var connection = directory.Connection())
        {
            removedRowId = long.Parse(connection.Query("SELECT rowid FROM messages WHERE id=?", removed.Message.MessageId)[0][0]!, CultureInfo.InvariantCulture);
            connection.Execute("DELETE FROM observations WHERE message_id=?", removed.Message.MessageId);
            connection.Execute("DELETE FROM messages WHERE id=?", removed.Message.MessageId);
        }
        var replacement = Envelope("rowid-replacement", "新插入绝不能冒充快照原消息", at: Start.AddSeconds(2));
        archive.Ingest([replacement]);
        using (var connection = directory.Connection())
            Assert.Equal(removedRowId, long.Parse(connection.Query("SELECT rowid FROM messages WHERE id=?", replacement.Message.MessageId)[0][0]!, CultureInfo.InvariantCulture));
        Assert.Throws<GroupMessageSnapshotChangedException>(() =>
            archive.ReadGroupSnapshotPage(Account, Scope(), snapshot.SnapshotId));
    }

    [Fact]
    public void Snapshot_identifier_never_bypasses_current_group_time_or_account_authorization()
    {
        using var directory = new TestDirectory();
        using var archive = directory.Open();
        archive.BindAccount(Account);
        archive.Ingest([Envelope("scope", "合成范围内消息")]);
        var snapshot = archive.CreateGroupReadSnapshot(Account, Scope());
        QueryScope[] narrowed =
        [
            new([HiddenGroup], Start, Start.AddHours(1)),
            new([Group], Start.AddTicks(1), Start.AddHours(1)),
            new([Group], Start, Start.AddMinutes(30))
        ];
        foreach (var scope in narrowed)
        {
            Assert.Throws<UnauthorizedAccessException>(() => archive.GetGroupReadSnapshot(Account, scope, snapshot.SnapshotId));
            Assert.Throws<UnauthorizedAccessException>(() => archive.ReadGroupSnapshotPage(Account, scope, snapshot.SnapshotId));
        }
        Assert.Throws<InvalidOperationException>(() => archive.GetGroupReadSnapshot("10002", Scope(), snapshot.SnapshotId));
        Assert.Throws<InvalidOperationException>(() => archive.ReadGroupSnapshotPage("10002", Scope(), snapshot.SnapshotId));
        Assert.Throws<InvalidOperationException>(() => archive.CreateGroupReadSnapshot("10002", Scope()));
        Assert.Throws<ArgumentException>(() => archive.CreateGroupReadSnapshot(Account,
            new QueryScope([Group, HiddenGroup], Start, Start.AddHours(1))));
        Assert.Throws<ArgumentException>(() => archive.CreateGroupReadSnapshot(Account,
            new QueryScope(["qqdm:10001:20002"], Start, Start.AddHours(1))));
        Assert.Single(archive.ReadGroupSnapshotPage(Account, Scope(), snapshot.SnapshotId).Messages);
    }

    [Fact]
    public void Page_budget_never_truncates_or_skips_an_oversized_first_original()
    {
        using var directory = new TestDirectory();
        using var archive = directory.Open();
        archive.BindAccount(Account);
        var original = Envelope("large-first", string.Concat(Enumerable.Repeat("完整长消息🙂\n", 1000)));
        var following = Envelope("following", "后续原消息", at: Start.AddSeconds(1));
        archive.Ingest([original, following]);
        var snapshot = archive.CreateGroupReadSnapshot(Account, Scope());
        var first = archive.ReadGroupSnapshotPage(Account, Scope(), snapshot.SnapshotId, maximumPayloadBytes: 512);
        Assert.Equal(original.Message.VisibleText, Assert.Single(first.Messages).VisibleText);
        Assert.True(first.PayloadBytes > 512);
        Assert.Equal(1, first.NextSequence);
        Assert.True(first.HasMore);
        var next = archive.ReadGroupSnapshotPage(Account, Scope(), snapshot.SnapshotId, first.NextSequence, maximumPayloadBytes: 512);
        Assert.Equal(following.Message.MessageId, Assert.Single(next.Messages).MessageId);
        Assert.True(next.IsComplete);
        Assert.Equal(2, next.NextSequence);
    }

    [Fact]
    public void A_single_payload_over_the_explicit_guard_fails_before_decoding_instead_of_sampling()
    {
        using var directory = new TestDirectory();
        using var archive = directory.Open();
        archive.BindAccount(Account);
        using (var connection = directory.Connection())
            connection.Execute("INSERT INTO messages VALUES('msg_native_oversized',?,?,?,zeroblob(?),'x','synthetic')",
                Group, Sender, Start.UtcTicks, EncryptedMessageArchive.MaximumFullReadPayloadBytes + 1);
        var snapshot = archive.CreateGroupReadSnapshot(Account, Scope());
        Assert.Equal(1, snapshot.TotalMessages);
        Assert.Throws<GroupMessageSnapshotReadLimitException>(() => archive.ReadGroupSnapshotPage(Account, Scope(), snapshot.SnapshotId));
    }

    [Theory]
    [InlineData("GroupId")]
    [InlineData("ServerTimestampUtc")]
    [InlineData("MessageId")]
    [InlineData("SenderId")]
    [InlineData("AccountId")]
    [InlineData("ContentHash")]
    [InlineData("InvalidJson")]
    public void A_payload_or_identity_that_disagrees_with_its_frozen_index_fails_closed(string tampering)
    {
        using var directory = new TestDirectory();
        using var archive = directory.Open();
        archive.BindAccount(Account);
        var original = Envelope("integrity", "合成原始消息");
        archive.Ingest([original]);
        var snapshot = archive.CreateGroupReadSnapshot(Account, Scope());
        using (var connection = directory.Connection())
        {
            if (tampering == "ContentHash")
                connection.Execute("UPDATE messages SET content_hash='changed' WHERE id=?", original.Message.MessageId);
            else
            {
                var payload = JsonNode.Parse(StoredMessageCodec.Encode(original.Message))!.AsObject();
                switch (tampering)
                {
                    case "GroupId":
                        payload["GroupId"] = HiddenGroup;
                        payload["Conversation"]!["PeerId"] = HiddenGroup;
                        break;
                    case "ServerTimestampUtc": payload[tampering] = Start.AddTicks(1); break;
                    case "MessageId": payload[tampering] = "msg_native_different"; break;
                    case "SenderId": payload[tampering] = "90009"; break;
                    case "AccountId": payload["Conversation"]!["AccountId"] = "10002"; break;
                }
                connection.Execute("UPDATE messages SET payload=? WHERE id=?",
                    tampering == "InvalidJson" ? "not JSON" : payload.ToJsonString(), original.Message.MessageId);
            }
        }
        Assert.Throws<GroupMessageSnapshotChangedException>(() => archive.ReadGroupSnapshotPage(Account, Scope(), snapshot.SnapshotId));
    }

    [Fact]
    public void Cancellation_empty_snapshots_and_invalid_cursors_do_not_advance_or_poison_a_read()
    {
        using var directory = new TestDirectory();
        var archive = directory.Open();
        archive.BindAccount(Account);
        var empty = archive.CreateGroupReadSnapshot(Account, Scope());
        Assert.Equal(0, empty.TotalMessages);
        Assert.Null(empty.EarliestAtUtc);
        Assert.Null(empty.LatestAtUtc);
        Assert.True(archive.ReadGroupSnapshotPage(Account, Scope(), empty.SnapshotId).IsComplete);
        archive.Ingest([Envelope("cancel", "合成消息")]);
        var snapshot = archive.CreateGroupReadSnapshot(Account, Scope());
        var cancelled = new CancellationToken(true);
        Assert.Throws<OperationCanceledException>(() => archive.CreateGroupReadSnapshot(Account, Scope(), cancelled));
        Assert.Throws<OperationCanceledException>(() => archive.GetGroupReadSnapshot(Account, Scope(), snapshot.SnapshotId, cancelled));
        Assert.Throws<OperationCanceledException>(() => archive.ReadGroupSnapshotPage(Account, Scope(), snapshot.SnapshotId, cancellationToken: cancelled));
        Assert.Throws<ArgumentOutOfRangeException>(() => archive.ReadGroupSnapshotPage(Account, Scope(), snapshot.SnapshotId, afterSequence: 2));
        Assert.Throws<ArgumentOutOfRangeException>(() => archive.ReadGroupSnapshotPage(Account, Scope(), snapshot.SnapshotId, afterSequence: -1));
        Assert.Throws<ArgumentOutOfRangeException>(() => archive.ReadGroupSnapshotPage(Account, Scope(), snapshot.SnapshotId, maximumMessages: 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => archive.ReadGroupSnapshotPage(Account, Scope(), snapshot.SnapshotId, maximumPayloadBytes: 0));
        Assert.Single(archive.ReadGroupSnapshotPage(Account, Scope(), snapshot.SnapshotId).Messages);
        Assert.Empty(archive.ReadGroupSnapshotPage(Account, Scope(), empty.SnapshotId).Messages);
        archive.Dispose();
        Assert.Throws<ObjectDisposedException>(() => archive.ReadGroupSnapshotPage(Account, Scope(), snapshot.SnapshotId));
        Assert.Throws<ObjectDisposedException>(() => archive.CreateGroupReadSnapshot(Account, Scope()));
    }

    [Fact]
    public void A_snapshot_over_one_hundred_thousand_messages_is_exhaustively_paged_without_the_old_full_read_limit()
    {
        using var directory = new TestDirectory();
        using var archive = directory.Open();
        archive.BindAccount(Account);
        var template = StoredMessageCodec.Encode(new CanonicalMessage(
            MessageIdentity.Restore("msg_native_bulk_template", "native_bulk", Group, MessageIdentityKind.StableNative),
            Group, "合成大群", Sender, "合成发送者", Start, Start, Start,
            [new MessageElement(0, MessageElementKind.Text, "合成大群原消息")], new(Account, ConversationKind.Group, Group)));
        using (var connection = directory.Connection())
            connection.Execute("""
                WITH RECURSIVE n(x) AS (VALUES(1) UNION ALL SELECT x+1 FROM n WHERE x<100001)
                INSERT INTO messages
                SELECT 'msg_native_bulk_'||printf('%06d',x),?,?,?,
                    replace(?,'msg_native_bulk_template','msg_native_bulk_'||printf('%06d',x)),
                    'synthetic','synthetic-content-hash' FROM n
                """, Group, Sender, Start.UtcTicks, template);
        Assert.Throws<FullScopeReadLimitException>(() => archive.ReadFullScope(Scope()));
        var snapshot = archive.CreateGroupReadSnapshot(Account, Scope());
        Assert.Equal(100001, snapshot.TotalMessages);
        var cursor = 0L;
        var total = 0L;
        string? last = null;
        while (true)
        {
            var page = archive.ReadGroupSnapshotPage(Account, Scope(), snapshot.SnapshotId, cursor,
                maximumMessages: EncryptedMessageArchive.MaximumGroupSnapshotPageMessages);
            Assert.NotEmpty(page.Messages);
            foreach (var message in page.Messages)
            {
                Assert.Equal("msg_native_bulk_" + (++total).ToString("D6", CultureInfo.InvariantCulture), message.MessageId);
                Assert.Equal("合成大群原消息", message.VisibleText);
                last = message.MessageId;
            }
            Assert.Equal(total, page.NextSequence);
            cursor = page.NextSequence;
            if (page.IsComplete) break;
        }
        Assert.Equal(snapshot.TotalMessages, total);
        Assert.Equal("msg_native_bulk_100001", last);
    }

    private static IReadOnlyList<CanonicalMessage> ReadAll(IGroupMessageSnapshotStore store, GroupMessageReadSnapshot snapshot, int maximum)
    {
        var result = new List<CanonicalMessage>();
        var after = 0L;
        while (true)
        {
            var page = store.ReadGroupSnapshotPage(Account, Scope(), snapshot.SnapshotId, after, maximum);
            Assert.Equal(after + page.Messages.Count, page.NextSequence);
            result.AddRange(page.Messages);
            after = page.NextSequence;
            if (page.IsComplete) return result;
            Assert.NotEmpty(page.Messages);
        }
    }

    private static QueryScope Scope() => new([Group], Start, Start.AddHours(1));

    private static SourceMessageEnvelope Envelope(string nativeId, string text, string group = Group, DateTimeOffset? at = null)
    {
        var sent = at ?? Start;
        var observed = sent.AddHours(1);
        var identity = MessageIdentity.CreateStableNative(group, "synthetic:" + nativeId);
        var message = new CanonicalMessage(identity, group, "合成群", Sender, "合成发送者", sent, observed, observed,
            [new MessageElement(0, MessageElementKind.Text, text)], new(Account, ConversationKind.Group, group));
        var observation = new MessageObservation("synthetic-observation-" + identity.MessageId, identity.MessageId,
            MessageSourceType.NapCatRealtime, "synthetic-snapshot-batch", nativeId,
            Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(nativeId))).ToLowerInvariant(), "synthetic/v1", "synthetic/1",
            new SourceTimestampMetadata(sent.ToString("O", CultureInfo.InvariantCulture), SourceTimestampKind.Iso8601,
                SourceTimeZoneStatus.ExplicitOffset, originalUtcOffsetMinutes: 0, fractionalSecondDigits: 7), [], observed);
        return new(message, observation);
    }

    private sealed class TestDirectory : IDisposable
    {
        private const string Parent = @"D:\QQ-AI-Assistant\Temp\encrypted-archive-tests";
        private readonly string _path = Path.Combine(Parent, "group-snapshot-" + Guid.NewGuid().ToString("N"));
        private readonly byte[] _key = RandomNumberGenerator.GetBytes(32);

        internal TestDirectory()
        {
            ManagedPathGuard.ValidateExistingPathChain(FixedRuntimeLayout.CreateProduction(), _path);
            Directory.CreateDirectory(_path);
        }

        private string DatabasePath => Path.Combine(_path, "messages.db");
        internal EncryptedMessageArchive Open() => EncryptedMessageArchive.OpenForTests(DatabasePath, _key);
        internal EncryptedSqliteConnection Connection() => new(DatabasePath, _key);

        public void Dispose()
        {
            CryptographicOperations.ZeroMemory(_key);
            var resolved = Path.GetFullPath(_path);
            if (!string.Equals(Path.GetDirectoryName(resolved), Parent, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("The synthetic test directory escaped its exact D-drive parent.");
            ManagedPathGuard.ValidateExistingPathChain(FixedRuntimeLayout.CreateProduction(), resolved);
            if (Directory.Exists(resolved)) Directory.Delete(resolved, recursive: true);
        }
    }
}
