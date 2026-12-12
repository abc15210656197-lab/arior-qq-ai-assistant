using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using QqAiAssistant.Contracts.Messages;
using QqAiAssistant.Contracts.Sources;
using QqAiAssistant.Core.Storage;
using QqAiAssistant.Platform.Windows.Storage;
using QqAiAssistant.Search.Authorization;
using QqAiAssistant.Search.Catalog;

namespace QqAiAssistant.Platform.Windows.Tests.Storage;

/// <summary>Entirely synthetic account/catalog data; no live QQ calls or production archive reads.</summary>
public sealed class ConversationArchiveTests
{
    private const string Account = "10001";
    private const string Peer = "20002";
    private static readonly DateTimeOffset Start = new(2026, 10, 12, 0, 0, 0, TimeSpan.Zero);

    [Fact]
    public void AcademicReceiptsSurviveReopenAndOnlyTrackFreshAuthorizedRealtimeIngest()
    {
        using var directory = new TestDirectory();
        var group = new ConversationRef(Account, ConversationKind.Group, Peer);
        var fresh = Envelope(group, "11", at: Start.AddMinutes(1));
        var ordinary = Envelope(group, "12");
        var history = Envelope(group, "13", at: Start.AddHours(-1), source: MessageSourceType.NapCatBackfill);
        using (var archive = directory.Open())
        {
            archive.BindAccount(Account);
            archive.Ingest([ordinary]);
            Assert.Equal(0, archive.IngestAcademicRealtime(ordinary).NewMessages);
            archive.IngestHistory([history]);
            Assert.Throws<ArgumentException>(() => archive.IngestAcademicRealtime(history));
            var friend = new ConversationRef(Account, ConversationKind.Private, Peer);
            Assert.Throws<ArgumentException>(() => archive.IngestAcademicRealtime(Envelope(friend, "14")));
            Assert.Equal(1, archive.IngestAcademicRealtime(fresh).NewMessages);
            Assert.Equal(0, archive.IngestAcademicRealtime(fresh).NewMessages);
        }
        using var reopened = directory.Open();
        var receipt = Assert.Single(reopened.ReadAcademicRealtimeReceipts(Account, 12));
        Assert.Equal(new(fresh.Message.MessageId, group.ScopeKey, fresh.Message.ServerTimestampUtc, fresh.Message.SenderId), receipt);
        var arrival = Assert.Single(reopened.ReadAcademicRealtimeReceiptArrivals(Account, 12));
        Assert.Equal(receipt, arrival.Message);
        Assert.Equal(fresh.Message.FirstObservedAtUtc, arrival.FirstObservedAtUtc);
        Assert.Throws<InvalidOperationException>(() => reopened.ReadAcademicRealtimeReceipts("10002", 12));
        Assert.Throws<InvalidOperationException>(() => reopened.ReadAcademicRealtimeReceiptArrivals("10002", 12));
        Assert.Throws<InvalidOperationException>(() => reopened.CompleteAcademicRealtimeReceipts("10002", [receipt.MessageId]));
        Assert.Equal(receipt, Assert.Single(reopened.ReadAcademicRealtimeReceipts(Account, 12)));
        reopened.CompleteAcademicRealtimeReceipts(Account, [receipt.MessageId]);
        Assert.Empty(reopened.ReadAcademicRealtimeReceipts(Account, 12));
        Assert.Equal(new[] { ordinary.Message.MessageId, fresh.Message.MessageId },
            reopened.ReadAcademicMessageReferences(Account, new([group.ScopeKey], Start, Start.AddHours(1)), 10,
                CancellationToken.None).Select(index => index.MessageId));
    }

    [Fact]
    public void AccountQualifiedPrivateScopeCannotCollideWithGroupOrAnotherAccount()
    {
        var group = new ConversationRef(Account, ConversationKind.Group, Peer);
        var friend = new ConversationRef(Account, ConversationKind.Private, Peer);
        var another = new ConversationRef("10002", ConversationKind.Private, Peer);
        Assert.Equal(Peer, group.ScopeKey);
        Assert.Equal("qqdm:10001:20002", friend.ScopeKey);
        Assert.NotEqual(friend.ScopeKey, another.ScopeKey);
        Assert.NotEqual(MessageIdentity.CreateStableNative(group.ScopeKey, "napcat:1").MessageId,
            MessageIdentity.CreateStableNative(friend.ScopeKey, "napcat:1").MessageId);
        Assert.NotEqual(MessageIdentity.CreateStableNative(friend.ScopeKey, "napcat:1").MessageId,
            MessageIdentity.CreateStableNative(another.ScopeKey, "napcat:1").MessageId);
        Assert.Throws<ArgumentException>(() => new ConversationRef(Account, ConversationKind.Private, "bad:peer"));
        Assert.Throws<ArgumentException>(() => new ConversationRef(" 10001", ConversationKind.Group, Peer));
        Assert.Throws<ArgumentOutOfRangeException>(() => new ConversationRef(Account, (ConversationKind)99, Peer));
    }

    [Fact]
    public void PrivateCanonicalMessageRequiresMatchingAccountQualifiedMetadata()
    {
        var friend = new ConversationRef(Account, ConversationKind.Private, Peer);
        var identity = MessageIdentity.CreateStableNative(friend.ScopeKey, "napcat:private");
        Assert.Throws<ArgumentException>(() => new CanonicalMessage(identity, friend.ScopeKey, "合成好友", Peer,
            "合成发送者", Start, Start, Start, [new MessageElement(0, MessageElementKind.Text, "合成") ]));
        Assert.Throws<ArgumentException>(() => new CanonicalMessage(identity, friend.ScopeKey, "合成好友", Peer,
            "合成发送者", Start, Start, Start, [new MessageElement(0, MessageElementKind.Text, "合成") ],
            new ConversationRef(Account, ConversationKind.Group, Peer)));
    }

    [Fact]
    public void BoundAccountPersistsAndRefusesAllMismatchedIngestAndDirectoryWrites()
    {
        using var directory = new TestDirectory();
        using (var archive = directory.Open())
        {
            Assert.Null(archive.BoundAccountId);
            archive.BindAccount(Account);
            archive.BindAccount(Account);
            Assert.Throws<InvalidOperationException>(() => archive.BindAccount("10002"));
            Assert.Throws<InvalidOperationException>(() => archive.UpsertConversations("10002",
                [new ConversationDescriptor(new ConversationRef("10002", ConversationKind.Group, Peer), "错误账户") ]));
            Assert.Throws<ArgumentException>(() => archive.UpsertConversations(Account,
                [new ConversationDescriptor(new ConversationRef("10002", ConversationKind.Group, Peer), "错误账户") ]));
            var good = Envelope(new ConversationRef(Account, ConversationKind.Group, Peer), "1");
            var bad = Envelope(new ConversationRef("10002", ConversationKind.Group, Peer), "2");
            Assert.Throws<InvalidOperationException>(() => archive.Ingest([good, bad]));
            Assert.Throws<InvalidOperationException>(() => archive.Ingest([Envelope(null, "missing-account", scopeKey: Peer)]));
            Assert.Equal(new ArchiveCounts(0, 0), archive.Count());
            Assert.Empty(archive.GetConversations());
        }
        using var reopened = directory.Open();
        Assert.Equal(Account, reopened.BoundAccountId);
        Assert.Throws<InvalidOperationException>(() => reopened.BindAccount("10002"));
        Assert.Throws<InvalidOperationException>(() => reopened.GetConversationPage("qqdm:10002:20002"));
    }

    [Fact]
    public void AccountCacheOnlyPublishesACommittedBindingAndStillSeesABindingFromAnotherConnection()
    {
        using var directory = new TestDirectory();
        using var archive = directory.Open();
        using var reader = directory.Open();
        Assert.Null(reader.BoundAccountId);
        archive.Ingest([Envelope(null, "legacy", scopeKey: Peer)]);
        using var connection = directory.Connection();
        connection.Execute("CREATE TRIGGER synthetic_bind_failure BEFORE INSERT ON conversations BEGIN SELECT RAISE(ABORT,'bind failed'); END");

        Assert.Throws<IOException>(() => archive.BindAccount("10002"));
        Assert.Null(archive.BoundAccountId);
        Assert.Null(reader.BoundAccountId);

        connection.Execute("DROP TRIGGER synthetic_bind_failure");
        archive.BindAccount(Account);
        Assert.Equal(Account, archive.BoundAccountId);
        Assert.Equal(Account, reader.BoundAccountId);
        Assert.Equal(Account, Assert.Single(reader.GetConversationDescriptors()).Identity.AccountId);
        Assert.Throws<InvalidOperationException>(() => reader.BindAccount("10002"));
    }

    [Fact]
    public void DirectoryOnlyDescriptorsMatchTheCountedCatalogWithoutMessageAggregation()
    {
        using var directory = new TestDirectory();
        using var archive = directory.Open();
        Assert.Empty(archive.GetConversationDescriptors()); // No verified account yet.
        archive.BindAccount(Account);
        var activity = Start.AddHours(-3);
        archive.UpsertConversations(Account,
        [
            new ConversationDescriptor(new ConversationRef(Account, ConversationKind.Group, Peer), "合成群"),
            new ConversationDescriptor(new ConversationRef(Account, ConversationKind.Private, "20003"), "合成好友", "备注", lastActivityUtc: activity)
        ]);
        archive.Ingest([Envelope(new ConversationRef(Account, ConversationKind.Group, Peer), "1")]);

        var counted = archive.GetConversations().Select(item => item.Descriptor).OrderBy(item => item.Identity.ScopeKey, StringComparer.Ordinal);
        Assert.Equal(counted, archive.GetConversationDescriptors());
        Assert.Equal(activity, archive.GetConversationDescriptors().Single(item => item.Identity.Kind == ConversationKind.Private).LastActivityUtc);
    }

    [Fact]
    public void OldHistoryAndInFlightReceptionCannotReplaceTheVerifiedGroupName()
    {
        using var directory = new TestDirectory();
        var group = new ConversationRef(Account, ConversationKind.Group, Peer);
        using (var archive = directory.Open())
        {
            archive.BindAccount(Account);
            archive.UpsertConversations(Account, [new(group, "合成会话")]);
            archive.UpsertConversations(Account, [new(group, "更新后的群名")]);
            archive.IngestHistory([Envelope(group, "1", at: Start.AddDays(-1), source: MessageSourceType.NapCatBackfill)]);
            archive.Ingest([Envelope(group, "2", at: Start.AddMinutes(1))]);
        }

        using var reopened = directory.Open();
        var row = Assert.Single(reopened.GetConversations());
        Assert.Equal(group, row.Descriptor.Identity);
        Assert.Equal("更新后的群名", row.Descriptor.DisplayName);
        Assert.Equal(2, row.Messages);
        Assert.All(reopened.GetConversationPage(group.ScopeKey).Messages,
            message => Assert.Equal("合成会话", message.GroupDisplayName));
    }

    [Fact]
    public void IngestBatchUpdatesEachConversationOnceAndPreservesItsNameAndMembership()
    {
        using var directory = new TestDirectory();
        using var archive = directory.Open();
        archive.BindAccount(Account);
        var group = new ConversationRef(Account, ConversationKind.Group, Peer);
        var friend = new ConversationRef(Account, ConversationKind.Private, Peer);
        archive.UpsertConversations(Account, [new(group, "已退出的群", "原备注", isCurrent: false)]);
        using var connection = directory.Connection();
        connection.Execute("CREATE TABLE synthetic_catalog_writes(scope_key TEXT NOT NULL)");
        connection.Execute("CREATE TRIGGER synthetic_catalog_insert AFTER INSERT ON conversations " +
            "BEGIN INSERT INTO synthetic_catalog_writes VALUES(NEW.scope_key); END");
        connection.Execute("CREATE TRIGGER synthetic_catalog_update AFTER UPDATE ON conversations " +
            "BEGIN INSERT INTO synthetic_catalog_writes VALUES(NEW.scope_key); END");

        var newestGroupMessage = Envelope(group, "newest-group", at: Start.AddHours(2));
        var report = archive.Ingest([newestGroupMessage,
            Envelope(friend, "first-friend", at: Start.AddHours(-2), displayName: "首条会话名"),
            Envelope(group, "older-group", at: Start.AddHours(-3)), newestGroupMessage,
            Envelope(friend, "latest-friend", at: Start.AddHours(3), displayName: "另一会话名")]);

        Assert.Equal(new IngestionReport(4, 1, 4, 1), report);
        var descriptors = archive.GetConversationDescriptors().ToDictionary(item => item.Identity.ScopeKey);
        var storedGroup = descriptors[group.ScopeKey];
        Assert.False(storedGroup.IsCurrent);
        Assert.Equal("已退出的群", storedGroup.DisplayName);
        Assert.Equal("原备注", storedGroup.Remark);
        Assert.Equal(Start.AddHours(2), storedGroup.LastActivityUtc);
        Assert.Equal("首条会话名", descriptors[friend.ScopeKey].DisplayName);
        Assert.Equal(Start.AddHours(3), descriptors[friend.ScopeKey].LastActivityUtc);
        var writes = connection.Query("SELECT scope_key,count(*) FROM synthetic_catalog_writes GROUP BY scope_key")
            .ToDictionary(row => row[0]!, row => row[1]);
        Assert.Equal(2, writes.Count);
        Assert.Equal("1", writes[group.ScopeKey]);
        Assert.Equal("1", writes[friend.ScopeKey]);
    }

    [Fact]
    public void LiveMetadataCannotBeIngestedBeforeExplicitAccountBinding()
    {
        using var directory = new TestDirectory();
        using var archive = directory.Open();
        Assert.Throws<InvalidOperationException>(() => archive.Ingest([Envelope(new ConversationRef(Account, ConversationKind.Private, Peer), "1")]));
        Assert.Throws<InvalidOperationException>(() => archive.Ingest([Envelope(new ConversationRef(Account, ConversationKind.Group, Peer), "2")]));
        Assert.Throws<InvalidOperationException>(() => archive.UpsertConversations(Account, []));
        Assert.Equal(new ArchiveCounts(0, 0), archive.Count());
    }

    [Fact]
    public void ExistingLegacyGroupIdsAndPayloadRemainStableWhenExplicitlyAttachedToAccount()
    {
        using var directory = new TestDirectory();
        var legacy = Envelope(null, "legacy", scopeKey: Peer);
        using (var archive = directory.Open()) archive.Ingest([legacy]);
        // Simulate a pre-conversation payload, not merely a new payload with a null field.
        using (var connection = directory.Connection())
        {
            var row = connection.Query("SELECT payload FROM messages")[0][0]!;
            var json = JsonNode.Parse(row)!.AsObject();
            json.Remove("Conversation");
            connection.Execute("UPDATE messages SET payload=?", json.ToJsonString());
        }
        using var reopened = directory.Open();
        Assert.Null(reopened.BoundAccountId);
        Assert.Empty(reopened.GetConversations());
        Assert.Equal(Peer, Assert.Single(reopened.GetGroups()).GroupId);
        reopened.BindAccount(Account);
        var descriptor = Assert.Single(reopened.GetConversations());
        Assert.Equal(Account, descriptor.Descriptor.Identity.AccountId);
        Assert.Equal(Peer, descriptor.Descriptor.Identity.ScopeKey);
        var stored = Assert.Single(reopened.GetConversationPage(Peer).Messages);
        Assert.Equal(legacy.Message.MessageId, stored.MessageId);
        Assert.Null(stored.Conversation);
        Assert.Equal("完全合成的正文", stored.VisibleText);
        Assert.Equal(new ArchiveCounts(1, 1), reopened.Count());
        reopened.Ingest([Envelope(new ConversationRef(Account, ConversationKind.Group, Peer), "legacy")]);
        var upgraded = Assert.Single(reopened.GetConversationPage(Peer).Messages);
        Assert.Equal(legacy.Message.MessageId, upgraded.MessageId);
        Assert.Equal(new ConversationRef(Account, ConversationKind.Group, Peer), upgraded.Conversation);
        Assert.Equal(new ArchiveCounts(1, 1), reopened.Count());
    }

    [Fact]
    public void CatalogKeepsZeroMessageConversationsRemarksAndInactiveEntriesAcrossRestart()
    {
        using var directory = new TestDirectory();
        var group = new ConversationDescriptor(new ConversationRef(Account, ConversationKind.Group, Peer), "合成群", lastActivityUtc: Start);
        var friend = new ConversationDescriptor(new ConversationRef(Account, ConversationKind.Private, Peer), "合成好友", "我的合成备注");
        using (var archive = directory.Open())
        {
            archive.BindAccount(Account);
            archive.UpsertConversations(Account, [group, friend], complete: true);
            archive.UpsertConversations(Account, [friend], complete: true);
        }
        using var reopened = directory.Open();
        Assert.Equal(2, reopened.GetConversations().Count);
        var persistedGroup = reopened.GetConversations().Single(value => value.Descriptor.Identity.Kind == ConversationKind.Group);
        var persistedFriend = reopened.GetConversations().Single(value => value.Descriptor.Identity.Kind == ConversationKind.Private);
        Assert.False(persistedGroup.Descriptor.IsCurrent);
        Assert.Equal(Start, persistedGroup.Descriptor.LastActivityUtc);
        Assert.True(persistedFriend.Descriptor.IsCurrent);
        Assert.Equal("我的合成备注", persistedFriend.Descriptor.Remark);
        Assert.All(reopened.GetConversations(), value => { Assert.Equal(0, value.Messages); Assert.Equal(0, value.UnreadMessages); Assert.Null(value.LastMessageUtc); });
    }

    [Fact]
    public void CompleteCatalogFailureRollsBackFlagsAndEarlierUpdatesWithoutDeletingHistory()
    {
        using var directory = new TestDirectory();
        using var archive = directory.Open();
        archive.BindAccount(Account);
        var original = new ConversationDescriptor(new ConversationRef(Account, ConversationKind.Group, Peer), "原目录");
        archive.UpsertConversations(Account, [original]);
        archive.Ingest([Envelope(original.Identity, "keep")]);
        using (var connection = directory.Connection())
            connection.Execute("CREATE TRIGGER synthetic_catalog_failure BEFORE INSERT ON conversations WHEN NEW.peer_id='333' BEGIN SELECT RAISE(ABORT,'synthetic failure'); END");
        Assert.Throws<IOException>(() => archive.UpsertConversations(Account,
            [new ConversationDescriptor(original.Identity, "不能部分保存"), new ConversationDescriptor(new ConversationRef(Account, ConversationKind.Private, "333"), "触发失败")], complete: true));
        var remaining = Assert.Single(archive.GetConversations());
        Assert.True(remaining.Descriptor.IsCurrent);
        Assert.Equal("原目录", remaining.Descriptor.DisplayName);
        Assert.Equal(1, remaining.Messages);
        Assert.Equal(new ArchiveCounts(1, 1), archive.Count());
    }

    [Fact]
    public void GroupAndFriendMessagesRoundTripSeparatelyAndRemainSearchableInSelectedScope()
    {
        using var directory = new TestDirectory();
        using var archive = directory.Open();
        archive.BindAccount(Account);
        var group = new ConversationRef(Account, ConversationKind.Group, Peer);
        var friend = new ConversationRef(Account, ConversationKind.Private, Peer);
        archive.Ingest([Envelope(group, "same-native", "群的合成课程"), Envelope(friend, "same-native", "好友的合成课程")]);
        var conversations = archive.GetConversations();
        Assert.Equal(2, conversations.Count);
        Assert.Single(archive.GetGroups());
        var privateMessage = Assert.Single(archive.GetConversationPage(friend.ScopeKey).Messages);
        Assert.Equal(friend, privateMessage.Conversation);
        Assert.Equal("好友的合成课程", privateMessage.VisibleText);
        Assert.Equal("群的合成课程", Assert.Single(archive.GetConversationPage(group.ScopeKey).Messages).VisibleText);
        var privateScope = new QueryScope([friend.ScopeKey], Start, Start.AddMinutes(1));
        Assert.Equal(privateMessage.MessageId, Assert.Single(archive.SearchCandidates(privateScope, "课程", 10)).MessageId);
        Assert.Equal(privateMessage.MessageId, Assert.Single(archive.ReadFullScope(privateScope)).MessageId);
    }

    [Fact]
    public void InboxWindowCountFollowsPageOrderThroughTimestampTiesAndStaysInItsConversation()
    {
        using var directory = new TestDirectory();
        using var archive = directory.Open();
        archive.BindAccount(Account);
        var friend = new ConversationRef(Account, ConversationKind.Private, Peer);
        var foreign = Envelope(new ConversationRef(Account, ConversationKind.Group, Peer), "foreign");
        archive.Ingest([.. Enumerable.Range(0, 7).Select(index => Envelope(friend, "tie" + index)), foreign]);
        var chronological = archive.GetConversationPage(friend.ScopeKey, null, 7).Messages;

        for (var index = 0; index < chronological.Count; index++)
            Assert.Equal((long?)(chronological.Count - index), archive.CountConversationMessagesFrom(friend.ScopeKey, chronological[index].MessageId));
        Assert.Null(archive.CountConversationMessagesFrom(friend.ScopeKey, foreign.Message.MessageId));
    }

    [Fact]
    public void PaginationHandlesTimestampTiesWithoutDuplicatesAndRejectsCrossConversationCursors()
    {
        using var directory = new TestDirectory();
        using var archive = directory.Open();
        archive.BindAccount(Account);
        var friend = new ConversationRef(Account, ConversationKind.Private, Peer);
        var envelopes = Enumerable.Range(0, 7).Select(index => Envelope(friend, "tie" + index)).ToArray();
        var foreign = Envelope(new ConversationRef(Account, ConversationKind.Group, Peer), "foreign");
        archive.Ingest([.. envelopes, foreign]);
        var seen = new List<CanonicalMessage>();
        string? cursor = null;
        do
        {
            var page = archive.GetConversationPage(friend.ScopeKey, cursor, 2);
            Assert.Equal(page.Messages.OrderBy(value => value.ServerTimestampUtc).ThenBy(value => value.MessageId, StringComparer.Ordinal), page.Messages);
            seen.AddRange(page.Messages);
            cursor = page.OlderCursor;
        } while (cursor is not null);
        Assert.Equal(7, seen.Count);
        Assert.Equal(7, seen.Select(value => value.MessageId).Distinct().Count());
        Assert.Equal(envelopes.Select(value => value.Message.MessageId).Order(StringComparer.Ordinal), seen.Select(value => value.MessageId).Order(StringComparer.Ordinal));
        Assert.Throws<ArgumentException>(() => archive.GetConversationPage(friend.ScopeKey, foreign.Message.MessageId));
        Assert.Throws<ArgumentException>(() => archive.GetConversationPage(friend.ScopeKey, "unknown"));
        Assert.Throws<ArgumentOutOfRangeException>(() => archive.GetConversationPage(friend.ScopeKey, count: 501));
    }

    [Fact]
    public void InboxPagingAfterReopenSeeksFromCursorAcrossTimestampTies()
    {
        using var directory = new TestDirectory();
        var group = new ConversationRef(Account, ConversationKind.Group, Peer);
        var timeline = Enumerable.Range(0, 12)
            .Select(index => Envelope(group, $"page{index}", at: Start.AddSeconds(index / 3))).ToArray();
        var ordered = timeline.Select(item => item.Message).OrderBy(item => item.ServerTimestampUtc)
            .ThenBy(item => item.MessageId, StringComparer.Ordinal).Select(item => item.MessageId).ToArray();
        using (var archive = directory.Open())
        {
            archive.BindAccount(Account);
            archive.Ingest(timeline);
            _ = archive.GetConversations(); // Also exercise the optional directory index.
            Assert.Equal(ordered[8], archive.GetConversationPage(group.ScopeKey, count: 4).OlderCursor);
        }

        using var reopened = directory.Open();
        var page = reopened.GetConversationPage(group.ScopeKey, ordered[8], 4);
        Assert.Equal(ordered[4..8], page.Messages.Select(message => message.MessageId));
        Assert.Equal(ordered[4], page.OlderCursor);
        Assert.Equal(8L, reopened.CountConversationMessagesFrom(group.ScopeKey, ordered[4]));
        Assert.Null(reopened.GetConversationPage(group.ScopeKey, page.OlderCursor, 4).OlderCursor);

        using var connection = directory.Connection();
        // A group-only seek walks every newer page again. Check the production SQL
        // on the pinned SQLite build without a timing threshold.
        foreach (var projection in new[] { "octet_length(payload)", "payload" })
        {
            var plan = connection.Query($"EXPLAIN QUERY PLAN SELECT {projection} " + EncryptedMessageArchive.OlderConversationPageSql,
                group.ScopeKey, Start.AddSeconds(2).UtcTicks, ordered[8], 4);
            Assert.Contains("(sent_ticks,id)<", Assert.Single(plan)[3]);
        }
        var countPlan = connection.Query("EXPLAIN QUERY PLAN " + EncryptedMessageArchive.ConversationCountFromSql,
            group.ScopeKey, Start.AddSeconds(1).UtcTicks, ordered[4]);
        Assert.Contains("sent_ticks", Assert.Single(countPlan)[3]);
    }

    [Fact]
    public void ExactInboxContextReadsNearestNeighborsWithAnOpaqueOlderCursor()
    {
        using var directory = new TestDirectory();
        using var archive = directory.Open();
        archive.BindAccount(Account);
        var friend = new ConversationRef(Account, ConversationKind.Private, Peer);
        var group = new ConversationRef(Account, ConversationKind.Group, Peer);
        var own = Enumerable.Range(0, 9).Select(index => Envelope(friend, "anchor" + index)).ToArray();
        archive.Ingest([.. own, Envelope(group, "foreign")]);
        var sorted = own.Select(item => item.Message.MessageId).Order(StringComparer.Ordinal).ToArray();

        var context = Assert.IsType<ArchiveConversationMessageContext>(
            archive.ReadConversationMessageContext(Account, null, sorted[4], neighbors: 2));
        Assert.Equal(friend.ScopeKey, context.ScopeKey);
        Assert.Equal(sorted[2..7], context.Page.Messages.Select(item => item.MessageId));
        Assert.Equal(sorted[2], context.Page.OlderCursor);
        Assert.Equal(sorted[..2], archive.GetConversationPage(friend.ScopeKey, context.Page.OlderCursor).Messages
            .Select(item => item.MessageId));
        Assert.Equal(own.Length, archive.GetConversations().Single(item => item.Descriptor.Identity == friend).UnreadMessages);
        Assert.Null(archive.ReadConversationMessageContext(Account, group.ScopeKey, sorted[4]));
        Assert.Null(archive.ReadConversationMessageContext(Account, friend.ScopeKey, "unknown"));
        Assert.Throws<InvalidOperationException>(() => archive.ReadConversationMessageContext("99999", null, sorted[4]));
    }

    [Fact]
    public void InboxBatchContextKeepsActualNeighborsAndFiltersCrossConversationSources()
    {
        using var directory = new TestDirectory();
        using var archive = directory.Open();
        archive.BindAccount(Account);
        var group = new ConversationRef(Account, ConversationKind.Group, Peer);
        var other = new ConversationRef(Account, ConversationKind.Group, "20003");
        var timeline = Enumerable.Range(0, 540)
            .Select(index => Envelope(group, $"message{index}", at: Start.AddSeconds(index))).ToArray();
        var foreign = Envelope(other, "message10", at: Start.AddSeconds(10));
        archive.Ingest(timeline[..500]);
        archive.Ingest([.. timeline[500..], foreign]);
        var ids = timeline.Select(item => item.Message.MessageId).ToArray();

        string[] requested = [ids[520], foreign.Message.MessageId, ids[480], ids[10], ids[520], "missing"];
        var context = Assert.IsType<ArchiveConversationMessageContext>(
            archive.ReadConversationMessageBatchContext(Account, group.ScopeKey, requested));
        Assert.Equal(new[] { ids[10], ids[480], ids[520] }, context.BatchMessageIds);
        Assert.Equal(ids[480], context.AnchorMessageId);
        Assert.Equal(ids[37..537], context.Page.Messages.Select(message => message.MessageId));
        Assert.Equal(ids[37], context.Page.OlderCursor);
        Assert.Contains(archive.GetConversationPage(group.ScopeKey, context.Page.OlderCursor).Messages,
            message => message.MessageId == ids[10]);

        var earlier = Assert.IsType<ArchiveConversationMessageContext>(
            archive.ReadConversationMessageBatchContext(Account, group.ScopeKey, requested, requestedAnchor: ids[10]));
        Assert.Equal(ids[10], earlier.AnchorMessageId);
        Assert.Equal(ids[..27], earlier.Page.Messages.Select(message => message.MessageId));
        Assert.Equal(timeline.Length, archive.GetConversations().Single(item => item.Descriptor.Identity == group).UnreadMessages);
        Assert.Null(archive.ReadConversationMessageBatchContext(Account, other.ScopeKey, [ids[10]]));
    }

    [Fact]
    public void PageByteGuardRunsBeforeInvalidPayloadDecode()
    {
        using var directory = new TestDirectory();
        using var archive = directory.Open();
        archive.BindAccount(Account);
        var group = new ConversationRef(Account, ConversationKind.Group, Peer);
        archive.UpsertConversations(Account, [new ConversationDescriptor(group, "合成目录")]);
        using (var connection = directory.Connection())
            connection.Execute("INSERT INTO messages VALUES('byte-limit',?,?,?,zeroblob(?),'x','synthetic')", group.ScopeKey, Peer, Start.UtcTicks, EncryptedMessageArchive.MaximumFullReadPayloadBytes + 1);
        Assert.Throws<FullScopeReadLimitException>(() => archive.GetConversationPage(group.ScopeKey));

        var recent = Envelope(group, "recent", at: Start.AddSeconds(1));
        archive.Ingest([recent]);
        var page = archive.GetConversationPage(group.ScopeKey, count: 1);
        Assert.Equal(recent.Message.MessageId, Assert.Single(page.Messages).MessageId);
        Assert.Equal(recent.Message.MessageId, page.OlderCursor);
        Assert.Throws<FullScopeReadLimitException>(() => archive.GetConversationPage(group.ScopeKey, page.OlderCursor, 1));
    }

    [Fact]
    public void LocalUnreadExcludesSentBySelfPersistsAndNeverMovesBackwards()
    {
        using var directory = new TestDirectory();
        var friend = new ConversationRef(Account, ConversationKind.Private, Peer);
        using (var archive = directory.Open())
        {
            archive.BindAccount(Account);
            archive.Ingest([Envelope(friend, "in-1", at: Start), Envelope(friend, "out", sender: Account, at: Start.AddMinutes(1)), Envelope(friend, "in-2", at: Start.AddMinutes(2))]);
            Assert.Equal(2, Assert.Single(archive.GetConversations()).UnreadMessages);
            archive.MarkConversationRead(friend.ScopeKey, Start);
            Assert.Equal(1, Assert.Single(archive.GetConversations()).UnreadMessages);
            archive.MarkConversationRead(friend.ScopeKey, Start.AddMinutes(-1));
            Assert.Equal(1, Assert.Single(archive.GetConversations()).UnreadMessages);
        }
        using var reopened = directory.Open();
        Assert.Equal(1, Assert.Single(reopened.GetConversations()).UnreadMessages);
        reopened.MarkConversationRead(friend.ScopeKey, Start.AddMinutes(2));
        Assert.Equal(0, Assert.Single(reopened.GetConversations()).UnreadMessages);
        Assert.Equal(new ArchiveCounts(3, 3), reopened.Count());
    }

    [Fact]
    public void MarkingReadReportsWhetherTheMarkerMovedSoAReopenedReadConversationWritesNothing()
    {
        using var directory = new TestDirectory();
        using var archive = directory.Open();
        archive.BindAccount(Account);
        var friend = new ConversationRef(Account, ConversationKind.Private, Peer);
        archive.Ingest([Envelope(friend, "in-1", at: Start), Envelope(friend, "in-2", at: Start.AddMinutes(2))]);
        Assert.True(archive.MarkConversationRead(friend.ScopeKey, Start));
        Assert.True(archive.MarkConversationRead(friend.ScopeKey, Start.AddMinutes(2)));
        // Opening the same newest page again, or an older position, leaves the marker unchanged.
        Assert.False(archive.MarkConversationRead(friend.ScopeKey, Start.AddMinutes(2)));
        Assert.False(archive.MarkConversationRead(friend.ScopeKey, Start.AddMinutes(1)));
        Assert.Equal(0, Assert.Single(archive.GetConversations()).UnreadMessages);
        archive.Ingest([Envelope(friend, "in-3", at: Start.AddMinutes(3))]);
        Assert.Equal(1, Assert.Single(archive.GetConversations()).UnreadMessages);
        Assert.True(archive.MarkConversationRead(friend.ScopeKey, Start.AddMinutes(3)));
        Assert.Equal(0, Assert.Single(archive.GetConversations()).UnreadMessages);
    }

    [Fact]
    public void SummarizedMarkCountsEveryMessageIsIndependentOfReadingAndNeverMovesBackwards()
    {
        using var directory = new TestDirectory();
        var friend = new ConversationRef(Account, ConversationKind.Private, Peer);
        using (var archive = directory.Open())
        {
            archive.BindAccount(Account);
            archive.Ingest([Envelope(friend, "in-1", at: Start), Envelope(friend, "out", sender: Account, at: Start.AddMinutes(1)), Envelope(friend, "in-2", at: Start.AddMinutes(2))]);
            // Own messages are summarized too, so they count; opening the conversation does not summarize it.
            Assert.Equal(3, Assert.Single(archive.GetConversations()).UnsummarizedMessages);
            archive.MarkConversationRead(friend.ScopeKey, Start.AddMinutes(2));
            Assert.Equal(3, Assert.Single(archive.GetConversations()).UnsummarizedMessages);
            archive.MarkConversationSummarized(friend.ScopeKey, Start.AddMinutes(1));
            Assert.Equal(1, Assert.Single(archive.GetConversations()).UnsummarizedMessages);
            archive.MarkConversationSummarized(friend.ScopeKey, Start);
            Assert.Equal(1, Assert.Single(archive.GetConversations()).UnsummarizedMessages);
            Assert.Equal(0, Assert.Single(archive.GetConversations()).UnreadMessages);
        }
        using var reopened = directory.Open();
        Assert.Equal(1, Assert.Single(reopened.GetConversations()).UnsummarizedMessages);
        reopened.MarkConversationSummarized(friend.ScopeKey, Start.AddMinutes(2));
        Assert.Equal(0, Assert.Single(reopened.GetConversations()).UnsummarizedMessages);
    }

    [Fact]
    public void CountedDirectoryReadsOnlyAnAdditiveCoveringIndex()
    {
        using var directory = new TestDirectory();
        var friend = new ConversationRef(Account, ConversationKind.Private, Peer);
        using var archive = directory.Open();
        archive.BindAccount(Account);
        archive.Ingest([Envelope(friend, "in", at: Start), Envelope(friend, "out", sender: Account, at: Start.AddMinutes(1))]);
        Assert.Equal(1, Assert.Single(archive.GetConversations()).UnreadMessages);
        using var connection = directory.Connection();
        // The unread count needs sender_id; without it in the index every directory read
        // decrypted the whole message table (14.5 s cold on a 121k-message archive).
        var plan = string.Join("\n", connection.Query("EXPLAIN QUERY PLAN SELECT c.account_id,c.kind,c.peer_id,c.display_name,c.remark,c.is_current,c.last_activity_ticks," +
            "count(m.id),coalesce(sum(CASE WHEN m.sender_id<>? AND m.sent_ticks>coalesce(r.through_ticks,0) THEN 1 ELSE 0 END),0),max(m.sent_ticks) " +
            "FROM conversations c LEFT JOIN messages m ON m.group_id=c.scope_key LEFT JOIN conversation_read r ON r.scope_key=c.scope_key " +
            "WHERE c.account_id=? GROUP BY c.scope_key ORDER BY coalesce(max(m.sent_ticks),c.last_activity_ticks,0) DESC,c.scope_key LIMIT ?",
            Account, Account, ConversationLimits.MaximumSelected + 1).Select(row => row[3]));
        Assert.Contains("COVERING INDEX message_scope_reader", plan);
        // Additive only: the original index stays.
        Assert.Single(connection.Query("SELECT 1 FROM sqlite_master WHERE type='index' AND name='message_scope'"));
    }

    [Fact]
    public void HistoryCheckpointsAreExactToConversationAndTimeWindowAndPersist()
    {
        using var directory = new TestDirectory();
        var friend = new ConversationRef(Account, ConversationKind.Private, Peer);
        var end = Start.AddDays(1);
        using (var archive = directory.Open())
        {
            archive.BindAccount(Account);
            archive.UpsertConversations(Account, [new ConversationDescriptor(friend, "合成好友")]);
            Assert.Null(archive.GetHistoryCheckpoint(friend.ScopeKey, Start, end));
            archive.SaveHistoryCheckpoint(friend.ScopeKey, Start, end, "provider-cursor-1", false, "paused");
        }
        using var reopened = directory.Open();
        Assert.Equal(new ArchiveHistoryCheckpoint("provider-cursor-1", false, "paused"), reopened.GetHistoryCheckpoint(friend.ScopeKey, Start, end));
        Assert.Null(reopened.GetHistoryCheckpoint(friend.ScopeKey, Start.AddTicks(1), end));
        Assert.Null(reopened.GetHistoryCheckpoint(Peer, Start, end));
        reopened.SaveHistoryCheckpoint(friend.ScopeKey, Start, end, null, true, "completed");
        Assert.Equal(new ArchiveHistoryCheckpoint(null, true, "completed"), reopened.GetHistoryCheckpoint(friend.ScopeKey, Start, end));
        Assert.Throws<InvalidOperationException>(() => reopened.SaveHistoryCheckpoint("qqdm:10002:20002", Start, end, null, true, "wrong-account"));
        Assert.Throws<ArgumentException>(() => reopened.SaveHistoryCheckpoint(friend.ScopeKey, Start, Start, null, false, "bad-window"));
    }

    [Fact]
    public void ResumableWindowsPersistAcrossLaterEndsWithoutMovingTheirExactCursorIdentity()
    {
        using var directory = new TestDirectory();
        var friend = new ConversationRef(Account, ConversationKind.Private, Peer);
        var group = new ConversationRef(Account, ConversationKind.Group, Peer);
        var oldEnd = Start.AddHours(2);
        using (var archive = directory.Open())
        {
            archive.BindAccount(Account);
            archive.UpsertConversations(Account, [new(friend, "合成好友"), new(group, "合成群")]);
            archive.SaveHistoryCheckpoint(friend.ScopeKey, Start, oldEnd, "saved-friend-cursor", false, "paused");
            archive.SaveHistoryCheckpoint(group.ScopeKey, Start, oldEnd, "saved-group-cursor", false, "paused");
        }

        using var reopened = directory.Open();
        Assert.Equal(new ArchiveResumableHistoryWindow(friend.ScopeKey, Start, oldEnd),
            Assert.Single(reopened.GetResumableHistoryWindows(friend.ScopeKey, Start, Start.AddHours(4))));
        Assert.Equal("saved-friend-cursor", reopened.GetHistoryCheckpoint(friend.ScopeKey, Start, oldEnd)!.OlderCursor);
        Assert.Null(reopened.GetHistoryCheckpoint(friend.ScopeKey, Start, Start.AddHours(4)));
        Assert.Null(reopened.GetHistoryCheckpoint(friend.ScopeKey, oldEnd, Start.AddHours(4)));
        Assert.Equal(new ArchiveResumableHistoryWindow(group.ScopeKey, Start, oldEnd),
            Assert.Single(reopened.GetResumableHistoryWindows(group.ScopeKey, Start, Start.AddHours(4))));
    }

    [Fact]
    public void ResumableMetadataExcludesCompletedMissingCursorAndPartiallyOverlappingWindows()
    {
        using var directory = new TestDirectory();
        using var archive = directory.Open();
        var friend = new ConversationRef(Account, ConversationKind.Private, Peer);
        archive.BindAccount(Account);
        archive.UpsertConversations(Account, [new(friend, "合成好友")]);
        archive.SaveHistoryCheckpoint(friend.ScopeKey, Start, Start.AddHours(1), "complete", true, "completed");
        archive.SaveHistoryCheckpoint(friend.ScopeKey, Start.AddHours(1), Start.AddHours(2), null, false, "no cursor");
        archive.SaveHistoryCheckpoint(friend.ScopeKey, Start.AddHours(2), Start.AddHours(3), "", false, "no cursor");
        archive.SaveHistoryCheckpoint(friend.ScopeKey, Start.AddHours(-1), Start.AddHours(1), "crosses start", false, "paused");
        archive.SaveHistoryCheckpoint(friend.ScopeKey, Start.AddHours(3), Start.AddHours(5), "crosses end", false, "paused");
        archive.SaveHistoryCheckpoint(friend.ScopeKey, Start, Start.AddHours(4), "exact", false, "paused");

        Assert.Equal(new ArchiveResumableHistoryWindow(friend.ScopeKey, Start, Start.AddHours(4)),
            Assert.Single(archive.GetResumableHistoryWindows(friend.ScopeKey, Start, Start.AddHours(4))));
        Assert.Throws<InvalidOperationException>(() => archive.GetResumableHistoryWindows("qqdm:10002:20002", Start, Start.AddHours(4)));
        Assert.Throws<InvalidOperationException>(() => archive.GetResumableHistoryWindows("30003", Start, Start.AddHours(4)));
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        Assert.ThrowsAny<OperationCanceledException>(() => archive.GetResumableHistoryWindows(friend.ScopeKey,
            Start, Start.AddHours(4), cancelled.Token));
    }

    [Fact]
    public void ResumableMetadataQueryIsBoundedAndRetainsNewerExactWindowsFirst()
    {
        using var directory = new TestDirectory();
        using var archive = directory.Open();
        var friend = new ConversationRef(Account, ConversationKind.Private, Peer);
        archive.BindAccount(Account);
        archive.UpsertConversations(Account, [new(friend, "合成好友")]);
        using (var connection = directory.Connection())
        {
            connection.Execute("BEGIN IMMEDIATE");
            for (var index = 0; index <= EncryptedMessageArchive.MaximumResumableHistoryWindows; index++)
                connection.Execute("INSERT INTO history_checkpoints VALUES(?,?,?,?,0,?)", friend.ScopeKey,
                    Start.AddSeconds(index).UtcTicks, Start.AddSeconds(index + 1).UtcTicks, "synthetic cursor", "paused");
            connection.Execute("COMMIT");
        }

        var windows = archive.GetResumableHistoryWindows(friend.ScopeKey, Start, Start.AddHours(1));

        Assert.Equal(EncryptedMessageArchive.MaximumResumableHistoryWindows, windows.Count);
        Assert.Equal(Start.AddSeconds(EncryptedMessageArchive.MaximumResumableHistoryWindows + 1), windows[0].EndUtc);
        Assert.DoesNotContain(windows, item => item.StartUtc == Start);
        Assert.Equal(new ArchiveCounts(0, 0), archive.Count());
    }

    [Fact]
    public void HistoryEntryPointPreservesIdentityTransactionsAndRejectsNonHistorySources()
    {
        using var directory = new TestDirectory();
        using var archive = directory.Open();
        archive.BindAccount(Account);
        var friend = new ConversationRef(Account, ConversationKind.Private, Peer);
        Assert.Throws<ArgumentException>(() => archive.IngestHistory([Envelope(friend, "not-history")]));
        Assert.Equal(new ArchiveCounts(0, 0), archive.Count());
        var history = Envelope(friend, "history", source: MessageSourceType.NapCatBackfill);
        Assert.Equal(new IngestionReport(1, 0, 1, 0), archive.IngestHistory([history]));
        Assert.Equal(new IngestionReport(0, 1, 0, 1), archive.IngestHistory([history]));
        Assert.Equal(history.Message.MessageId, Assert.Single(archive.GetConversationPage(friend.ScopeKey).Messages).MessageId);
        Assert.Throws<InvalidOperationException>(() => archive.IngestHistory([
            Envelope(new ConversationRef("10002", ConversationKind.Private, Peer), "wrong-history", source: MessageSourceType.NapCatBackfill)]));
        Assert.Equal(new ArchiveCounts(1, 1), archive.Count());
    }

    [Fact]
    public void DirectoryInputGuardsRejectOversizeDuplicatesAndInvalidNamesWithoutChangingPriorState()
    {
        using var directory = new TestDirectory();
        using var archive = directory.Open();
        archive.BindAccount(Account);
        var descriptor = new ConversationDescriptor(new ConversationRef(Account, ConversationKind.Group, Peer), "保留目录");
        archive.UpsertConversations(Account, [descriptor]);
        Assert.Throws<ArgumentException>(() => archive.UpsertConversations(Account, [descriptor, descriptor], complete: true));
        Assert.Throws<ArgumentException>(() => archive.UpsertConversations(Account, Enumerable.Repeat(descriptor, ConversationLimits.MaximumSelected + 1).ToArray(), complete: true));
        var oversized = Enumerable.Range(1, 3000).Select(index => new ConversationDescriptor(
            new ConversationRef(Account, ConversationKind.Private, (30000 + index).ToString(CultureInfo.InvariantCulture)),
            new string('群', 256), new string('友', 256))).ToArray();
        Assert.Throws<ArgumentException>(() => archive.UpsertConversations(Account, oversized, complete: true));
        Assert.Throws<ArgumentException>(() => new ConversationDescriptor(descriptor.Identity, "bad\nname"));
        Assert.Throws<ArgumentException>(() => new ConversationDescriptor(descriptor.Identity, new string('x', 257)));
        Assert.Equal(descriptor, Assert.Single(archive.GetConversations()).Descriptor);
    }

    [Fact]
    public void ExactHistoryReceiptIgnoresOtherWindowsAttemptsAndConversations()
    {
        using var directory = new TestDirectory();
        using var archive = directory.Open();
        archive.BindAccount(Account);
        var group = new ConversationRef(Account, ConversationKind.Group, "30003");
        var other = new ConversationRef(Account, ConversationKind.Group, "30004");
        archive.UpsertConversations(Account, [new(group, "合成群"), new(other, "其他群")]);
        var end = Start.AddHours(1);
        archive.RecordCoverage(group.ScopeKey, Start, end, "napcat-conversation-backfill", "只表示尝试");
        archive.RecordCoverageTimelineOutcome(group.ScopeKey, Start, end.AddTicks(1),
            ArchiveTimelineReceiptState.Paused, ArchiveTimelineReason.Incomplete);
        archive.RecordCoverageTimelineOutcome(other.ScopeKey, Start, end,
            ArchiveTimelineReceiptState.Failed, ArchiveTimelineReason.SourceTimeout);
        Assert.Null(archive.GetExactHistoryRequestReceipt(group.ScopeKey, Start, end));

        archive.RecordCoverageTimelineOutcome(group.ScopeKey, Start, end,
            ArchiveTimelineReceiptState.Paused, ArchiveTimelineReason.Incomplete);
        Assert.Equal(ArchiveTimelineReceiptState.Paused, archive.GetExactHistoryRequestReceipt(group.ScopeKey, Start, end)?.State);

        archive.RecordCoverage(group.ScopeKey, Start, end, EncryptedMessageArchive.TimelineFinishedKind,
            EncryptedMessageArchive.TimelineFinishedStatus);
        Assert.Equal(ArchiveTimelineReceiptState.Finished, archive.GetExactHistoryRequestReceipt(group.ScopeKey, Start, end)?.State);
        Assert.Equal(ArchiveTimelineReceiptState.Failed, archive.GetExactHistoryRequestReceipt(other.ScopeKey, Start, end)?.State);
    }

    [Fact]
    public void CoverageTimelineReadsOnlySelectedMetadataAndKeepsUnknownMiddleBuckets()
    {
        using var directory = new TestDirectory();
        using var archive = directory.Open();
        archive.BindAccount(Account);
        var friend = new ConversationRef(Account, ConversationKind.Private, Peer);
        var group = new ConversationRef(Account, ConversationKind.Group, "30003");
        archive.UpsertConversations(Account, [new(friend, "合成好友"), new(group, "合成群")]);
        archive.IngestHistory([Envelope(friend, "early", at: Start.AddMinutes(1), source: MessageSourceType.NapCatBackfill),
            Envelope(friend, "late", at: Start.AddHours(3.5), source: MessageSourceType.NapCatBackfill),
            Envelope(group, "not-selected", at: Start.AddHours(1), source: MessageSourceType.NapCatBackfill)]);
        archive.RecordCoverage(friend.ScopeKey, Start, Start.AddHours(1), EncryptedMessageArchive.TimelineFinishedKind,
            EncryptedMessageArchive.TimelineFinishedStatus);
        archive.RecordCoverageTimelineOutcome(friend.ScopeKey, Start.AddHours(2), Start.AddHours(3),
            ArchiveTimelineReceiptState.Paused, ArchiveTimelineReason.CursorRepeated);
        var result = archive.ReadCoverageTimeline(new([friend.ScopeKey], Start, Start.AddHours(4)), 4);
        Assert.Equal(Account, result.AccountId);
        Assert.Equal(friend.ScopeKey, Assert.Single(result.Conversations).ScopeKey);
        Assert.Equal(new[] { 0, 3 }, result.Buckets.OrderBy(item => item.Index).Select(item => item.Index));
        Assert.Equal(2, result.Buckets.Sum(item => item.Messages));
        Assert.Equal(2, result.Receipts.Count);
        Assert.Contains(result.Receipts, item => item.Reason == ArchiveTimelineReason.CursorRepeated && item.State == ArchiveTimelineReceiptState.Paused);
        Assert.Throws<InvalidOperationException>(() => archive.ReadCoverageTimeline(new(["qqdm:99999:20002"], Start, Start.AddHours(4))));
        Assert.Throws<ArgumentException>(() => archive.RecordCoverageTimelineOutcome(friend.ScopeKey, Start, Start.AddHours(1),
            ArchiveTimelineReceiptState.Finished, ArchiveTimelineReason.None));
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        Assert.ThrowsAny<OperationCanceledException>(() => archive.ReadCoverageTimeline(new([friend.ScopeKey], Start, Start.AddHours(4)), 4, cancelled.Token));
    }

    [Fact]
    public void ScopeChecksSpanBatchesAndRejectForeignOwnershipEvenWithoutMessages()
    {
        using var directory = new TestDirectory();
        using var archive = directory.Open();
        archive.BindAccount(Account);
        var entries = Enumerable.Range(30000, 204)
            .Select(id => new ConversationDescriptor(new ConversationRef(Account, ConversationKind.Group,
                id.ToString(CultureInfo.InvariantCulture)), "合成群")).ToArray();
        var friend = new ConversationRef(Account, ConversationKind.Private, Peer);
        archive.UpsertConversations(Account, [.. entries, new(friend, "合成好友")]);
        var scopes = entries.Select(item => item.Identity.ScopeKey).Append(friend.ScopeKey).ToArray();
        var end = Start.AddHours(1);
        archive.RecordCoverageTimelineOutcome(friend.ScopeKey, Start, end, ArchiveTimelineReceiptState.Paused,
            ArchiveTimelineReason.SourceTimeout);

        var timeline = archive.ReadCoverageTimeline(new(scopes, Start, end), includeMessageCounts: false);
        Assert.Equal(scopes.Length, timeline.Conversations.Count);
        Assert.Equal(friend.ScopeKey, Assert.Single(timeline.Receipts).ScopeKey);
        Assert.Empty(archive.ReadScopedMediaElements(new QueryScope([.. scopes, "39998"], Start, end), MessageElementKind.File));
        Assert.Equal(friend.ScopeKey, Assert.Single(archive.ListUnfinishedHistoryRequests(scopes, Start, 10)).ScopeKey);

        using (var connection = directory.Connection())
            connection.Execute("INSERT INTO conversations VALUES(?,?,?,?,?,NULL,1,NULL)", "39999", "10002",
                (int)ConversationKind.Group, "39999", "外部账号的群");
        string[] foreignGroup = [.. scopes, "39999"];
        Assert.Throws<InvalidOperationException>(() => archive.ReadCoverageTimeline(new(foreignGroup, Start, end)));
        Assert.Throws<InvalidOperationException>(() => archive.ReadScopedMediaElements(new(foreignGroup, Start, end), MessageElementKind.File));
        Assert.Throws<InvalidOperationException>(() => archive.ListUnfinishedHistoryRequests(foreignGroup, Start, 10));

        string[] foreignPrivate = [.. scopes, "qqdm:10002:20002"];
        Assert.Throws<InvalidOperationException>(() => archive.ReadCoverageTimeline(new(foreignPrivate, Start, end)));
        Assert.Throws<InvalidOperationException>(() => archive.ReadScopedMediaElements(new(foreignPrivate, Start, end), MessageElementKind.File));
        Assert.Throws<InvalidOperationException>(() => archive.ListUnfinishedHistoryRequests(foreignPrivate, Start, 10));
    }

    [Fact]
    public void StartupMessageBaselineUsesEarliestTimestampsForLegacyGroupsAndPrivateScopes()
    {
        using var directory = new TestDirectory();
        using var archive = directory.Open();
        var legacyStart = Start.AddDays(-8);
        archive.Ingest([Envelope(null, "legacy", scopeKey: Peer, at: legacyStart)]);
        archive.BindAccount(Account);
        var group = new ConversationRef(Account, ConversationKind.Group, Peer);
        var friend = new ConversationRef(Account, ConversationKind.Private, Peer);
        var empty = new ConversationRef(Account, ConversationKind.Group, "44444");
        archive.UpsertConversations(Account, [new(empty, "空会话", lastActivityUtc: Start)]);
        archive.Ingest([Envelope(group, "recent", at: Start),
            Envelope(friend, "last-private", at: Start.AddMinutes(2)),
            Envelope(friend, "first-private", at: Start.AddMinutes(1))]);

        var earliest = archive.ReadEarliestMessageTimes();
        Assert.Equal(2, earliest.Count);
        Assert.Equal(legacyStart, earliest[group.ScopeKey]);
        Assert.Equal(Start.AddMinutes(1), earliest[friend.ScopeKey]);
        Assert.False(earliest.ContainsKey(empty.ScopeKey));
    }

    [Fact]
    public void LibraryProvenanceUsesTheSourceMessageAndVerifiedConversation()
    {
        using var directory = new TestDirectory();
        using var archive = directory.Open();
        archive.BindAccount(Account);
        var group = new ConversationRef(Account, ConversationKind.Group, "30003");
        var friend = new ConversationRef(Account, ConversationKind.Private, Peer);
        archive.UpsertConversations(Account, [new(group, "合成群名"), new(friend, "合成好友名")]);
        var groupMessage = Envelope(group, "file-in-group", at: Start.AddMinutes(1));
        var privateMessage = Envelope(friend, "private-file", at: Start.AddMinutes(2));
        archive.Ingest([groupMessage, privateMessage]);
        var groupId = groupMessage.Message.Identity.MessageId;
        var privateId = privateMessage.Message.Identity.MessageId;

        var sources = archive.ReadLibrarySources(Account, [groupId, privateId, groupId, "missing-message"], default);
        Assert.Equal(2, sources.Count);
        Assert.Equal(new ArchiveLibrarySource(group.ScopeKey, "合成群名", Start.AddMinutes(1)), sources[groupId]);
        Assert.Equal(new ArchiveLibrarySource(friend.ScopeKey, "合成好友名", Start.AddMinutes(2)), sources[privateId]);
        Assert.Throws<InvalidOperationException>(() => archive.ReadLibrarySources("10002", [groupId], default));
    }

    private static SourceMessageEnvelope Envelope(ConversationRef? conversation, string nativeId, string text = "完全合成的正文",
        string? scopeKey = null, string sender = Peer, DateTimeOffset? at = null, MessageSourceType source = MessageSourceType.NapCatRealtime,
        string displayName = "合成会话")
    {
        scopeKey ??= conversation!.ScopeKey;
        var sent = at ?? Start;
        var observed = sent.AddHours(1);
        var identity = MessageIdentity.CreateStableNative(scopeKey, "napcat:" + nativeId);
        var message = new CanonicalMessage(identity, scopeKey, displayName, sender, "合成发送者", sent, observed, observed,
            [new MessageElement(0, MessageElementKind.Text, text)], conversation);
        var observation = new MessageObservation("synthetic-obs-" + identity.MessageId, identity.MessageId, source,
            "synthetic-conversation-batch", nativeId, Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(nativeId))).ToLowerInvariant(),
            "synthetic/v1", "synthetic/1", new SourceTimestampMetadata(sent.ToString("O", CultureInfo.InvariantCulture), SourceTimestampKind.Iso8601,
                SourceTimeZoneStatus.ExplicitOffset, originalUtcOffsetMinutes: 0, fractionalSecondDigits: 7), [], observed);
        return new SourceMessageEnvelope(message, observation);
    }

    private sealed class TestDirectory : IDisposable
    {
        private const string Parent = @"D:\QQ-AI-Assistant\Temp\encrypted-archive-tests";
        private readonly string _path = Path.Combine(Parent, Guid.NewGuid().ToString("N"));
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
            if (!string.Equals(Path.GetDirectoryName(resolved), Parent, StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException("Synthetic test directory escaped its D-drive parent.");
            ManagedPathGuard.ValidateExistingPathChain(FixedRuntimeLayout.CreateProduction(), resolved);
            if (Directory.Exists(resolved)) Directory.Delete(resolved, recursive: true);
        }
    }
}
