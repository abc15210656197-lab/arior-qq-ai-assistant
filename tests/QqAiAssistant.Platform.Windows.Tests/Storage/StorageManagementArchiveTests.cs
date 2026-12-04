using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using QqAiAssistant.Contracts.Messages;
using QqAiAssistant.Contracts.Sources;
using QqAiAssistant.Core.Storage;
using QqAiAssistant.Platform.Windows.Security;
using QqAiAssistant.Platform.Windows.Storage;

namespace QqAiAssistant.Platform.Windows.Tests.Storage;

/// <summary>Storage cleanup exercises disposable synthetic archives only, never the user's archive.</summary>
public sealed class StorageManagementArchiveTests
{
    private const string Account = "10001";
    private const string FirstGroup = "20001";
    private const string SecondGroup = "20002";
    private static readonly DateTimeOffset Cutoff = new(2026, 8, 20, 0, 0, 0, TimeSpan.Zero);

    [Fact]
    public void CleanupUsesExplicitConversationAndExclusiveCutoffAndCopiesCallerSelection()
    {
        using var fixture = new Fixture(); using var archive = fixture.Open(); archive.BindAccount(Account);
        var selected = Envelope("selected-old", FirstGroup, Cutoff.AddSeconds(-1));
        var boundary = Envelope("boundary", FirstGroup, Cutoff);
        var later = Envelope("later", FirstGroup, Cutoff.AddSeconds(1));
        var other = Envelope("other-old", SecondGroup, Cutoff.AddDays(-1));
        archive.Ingest([selected, boundary, later, other]);
        var mutableSelection = new[] { FirstGroup };
        var plan = archive.PreviewStorageDeletion(Account, mutableSelection, Cutoff, true, false);
        mutableSelection[0] = SecondGroup;

        Assert.Equal(1, plan.Messages);
        Assert.True(plan.LogicalBytes > 0);
        var result = archive.ExecuteStorageDeletion(plan);

        Assert.Equal(1, result.Messages);
        Assert.Equal(plan.LogicalBytes, result.LogicalBytes);
        Assert.Equal(new[] { boundary.Message.MessageId, later.Message.MessageId, other.Message.MessageId }.Order(),
            archive.SnapshotMessages().Select(message => message.MessageId).Order());
        Assert.Equal(Cutoff, archive.GetManuallyClearedBefore(FirstGroup));
        Assert.Null(archive.GetManuallyClearedBefore(SecondGroup));
    }

    [Fact]
    public void RetainedParsedAttachmentProtectsItsSourceAndContentByDefault()
    {
        using var fixture = new Fixture(); using var archive = fixture.Open(); archive.BindAccount(Account);
        var source = Envelope("source", FirstGroup, Cutoff.AddDays(-1));
        var removable = Envelope("removable", FirstGroup, Cutoff.AddDays(-1));
        archive.Ingest([source, removable]);
        var id = new string('A', 64);
        var manifest = Manifest(source.Message.MessageId);
        archive.SaveAttachment(Account, id, source.Message.MessageId, manifest, [new(1, "synthetic parsed text", 0, 21)]);
        var plan = archive.PreviewStorageDeletion(Account, [FirstGroup], Cutoff, true, false);

        Assert.Equal(1, plan.Messages);
        Assert.Equal(1, plan.ProtectedMessages);
        archive.ExecuteStorageDeletion(plan);

        Assert.Equal(source.Message.MessageId, Assert.Single(archive.SnapshotMessages()).MessageId);
        Assert.Equal("synthetic parsed text", Assert.Single(archive.ReadAttachmentUnits(Account, id)).Payload);
        Assert.Equal(manifest, archive.ReadAttachmentInfo(Account, id)!.Manifest);
    }

    [Fact]
    public void RetainedOriginalLibraryEntryStillProtectsSourceAfterParsedCacheWasCleared()
    {
        using var fixture = new Fixture(); using var archive = fixture.Open(); archive.BindAccount(Account);
        var source = Envelope("source", FirstGroup, Cutoff.AddDays(-1)); archive.Ingest([source]);
        var id = new string('A', 64); var blob = new string('B', 64); var manifest = Manifest(source.Message.MessageId);
        archive.SaveAttachment(Account, id, source.Message.MessageId, manifest, [new(1, "synthetic", 0, 9)]);
        archive.SaveLibraryAsset(Account, id, blob, 123, manifest, sourcePosition: 0);
        archive.ClearAttachmentTextCache(Account, id);

        var plan = archive.PreviewStorageDeletion(Account, [FirstGroup], Cutoff, true, false);
        Assert.Equal(0, plan.Messages);
        Assert.Equal(1, plan.ProtectedMessages);
        archive.ExecuteStorageDeletion(plan);

        Assert.Equal(source.Message.MessageId, Assert.Single(archive.SnapshotMessages()).MessageId);
        var retained = Assert.Single(archive.ReadLibraryAssets(Account));
        Assert.Equal(blob, retained.BlobId);
        Assert.Equal(0, retained.ParsedUnits);
    }

    [Fact]
    public void ManualRetentionPersistsAcrossReopenAndSuppressesHistoryAndRealtimeReplay()
    {
        using var fixture = new Fixture();
        var original = Envelope("original", FirstGroup, Cutoff.AddHours(-1));
        using (var archive = fixture.Open())
        {
            archive.BindAccount(Account); archive.Ingest([original]);
            archive.ExecuteStorageDeletion(archive.PreviewStorageDeletion(Account, [FirstGroup], Cutoff, true, false));
        }
        using var reopened = fixture.Open();

        var realtime = reopened.Ingest([Envelope("late-realtime", FirstGroup, Cutoff.AddMinutes(-1))]);
        var history = reopened.IngestHistory([Envelope("history-replay", FirstGroup, Cutoff.AddDays(-1), MessageSourceType.NapCatBackfill)]);
        var boundary = reopened.Ingest([Envelope("boundary", FirstGroup, Cutoff)]);

        Assert.Equal(1, realtime.SkippedByManualRetention);
        Assert.Equal(1, history.SkippedByManualRetention);
        Assert.Equal(0, boundary.SkippedByManualRetention);
        Assert.Equal(Cutoff, reopened.GetManuallyClearedBefore(FirstGroup));
        Assert.Equal(Cutoff, Assert.Single(reopened.SnapshotMessages()).ServerTimestampUtc);
    }

    [Fact]
    public void ExplicitRestoreAllowsReimportAndDoesNotRestoreOtherConversationMarkers()
    {
        using var fixture = new Fixture(); using var archive = fixture.Open(); archive.BindAccount(Account);
        archive.Ingest([Envelope("one", FirstGroup, Cutoff.AddDays(-1)), Envelope("two", SecondGroup, Cutoff.AddDays(-1))]);
        archive.ExecuteStorageDeletion(archive.PreviewStorageDeletion(Account, [FirstGroup, SecondGroup], Cutoff, true, false));

        archive.RestoreManuallyClearedRanges(Account, [FirstGroup]);
        var reimported = Envelope("reimported", FirstGroup, Cutoff.AddDays(-1), MessageSourceType.NapCatBackfill);
        var boundary = Envelope("boundary", SecondGroup, Cutoff, MessageSourceType.NapCatBackfill);
        var report = archive.IngestHistory([reimported,
            Envelope("excluded", SecondGroup, Cutoff.AddDays(-1), MessageSourceType.NapCatBackfill), boundary,
            Envelope("also-excluded", SecondGroup, Cutoff.AddTicks(-1), MessageSourceType.NapCatBackfill)]);

        Assert.Null(archive.GetManuallyClearedBefore(FirstGroup));
        Assert.Equal(Cutoff, archive.GetManuallyClearedBefore(SecondGroup));
        Assert.Equal(2, report.SkippedByManualRetention);
        Assert.Equal(2, report.NewMessages);
        Assert.Equal(new[] { reimported.Message.MessageId, boundary.Message.MessageId },
            archive.SnapshotMessages().Select(message => message.MessageId));
    }

    [Fact]
    public void NarrowerLaterCleanupCannotLowerAnExistingManualRetentionCutoff()
    {
        using var fixture = new Fixture(); using var archive = fixture.Open(); archive.BindAccount(Account);
        archive.Ingest([Envelope("one", FirstGroup, Cutoff.AddDays(-2))]);
        archive.ExecuteStorageDeletion(archive.PreviewStorageDeletion(Account, [FirstGroup], Cutoff, true, false));
        archive.ExecuteStorageDeletion(archive.PreviewStorageDeletion(Account, [FirstGroup], Cutoff.AddDays(-1), true, false));

        Assert.Equal(Cutoff, archive.GetManuallyClearedBefore(FirstGroup));
        Assert.Equal(1, archive.Ingest([Envelope("still-excluded", FirstGroup, Cutoff.AddHours(-1))]).SkippedByManualRetention);
    }

    [Fact]
    public void NewEligibleMessageInvalidatesPreviewWithoutDeletingAnything()
    {
        using var fixture = new Fixture(); using var archive = fixture.Open(); archive.BindAccount(Account);
        archive.Ingest([Envelope("one", FirstGroup, Cutoff.AddDays(-1))]);
        var plan = archive.PreviewStorageDeletion(Account, [FirstGroup], Cutoff, true, false);
        archive.Ingest([Envelope("two", FirstGroup, Cutoff.AddDays(-1))]);

        var error = Assert.Throws<ArchiveStoragePlanException>(() => archive.ExecuteStorageDeletion(plan));
        Assert.IsNotAssignableFrom<IOException>(error);
        Assert.Equal(2, archive.SnapshotMessages().Count);
        Assert.Null(archive.GetManuallyClearedBefore(FirstGroup));
    }

    [Fact]
    public void ReplacementWithSameCandidateCountInvalidatesPreviewByIdentity()
    {
        using var fixture = new Fixture(); using var archive = fixture.Open(); archive.BindAccount(Account);
        var original = Envelope("original", FirstGroup, Cutoff.AddDays(-1)); archive.Ingest([original]);
        var plan = archive.PreviewStorageDeletion(Account, [FirstGroup], Cutoff, true, false);
        using (var connection = fixture.OpenConnection())
        {
            connection.Execute("DELETE FROM observations WHERE message_id=?", original.Message.MessageId);
            connection.Execute("DELETE FROM messages WHERE id=?", original.Message.MessageId);
        }
        var replacement = Envelope("replaced", FirstGroup, Cutoff.AddDays(-1)); archive.Ingest([replacement]);

        Assert.Throws<ArchiveStoragePlanException>(() => archive.ValidateStorageDeletion(plan));
        Assert.Equal(replacement.Message.MessageId, Assert.Single(archive.SnapshotMessages()).MessageId);
    }

    [Fact]
    public void NewObservationInvalidatesPreviewEvenWhenMessageCountDoesNotChange()
    {
        using var fixture = new Fixture(); using var archive = fixture.Open(); archive.BindAccount(Account);
        var original = Envelope("one", FirstGroup, Cutoff.AddDays(-1)); archive.Ingest([original]);
        var plan = archive.PreviewStorageDeletion(Account, [FirstGroup], Cutoff, true, false);
        archive.Ingest([Envelope("one", FirstGroup, Cutoff.AddDays(-1), observationSuffix: "later")]);

        Assert.Throws<ArchiveStoragePlanException>(() => archive.ExecuteStorageDeletion(plan));
        Assert.Single(archive.SnapshotMessages());
    }

    [Fact]
    public void NewAttachmentReferenceInvalidatesPreviewBeforeItsSourceCanBeDeleted()
    {
        using var fixture = new Fixture(); using var archive = fixture.Open(); archive.BindAccount(Account);
        var source = Envelope("source", FirstGroup, Cutoff.AddDays(-1)); archive.Ingest([source]);
        var plan = archive.PreviewStorageDeletion(Account, [FirstGroup], Cutoff, true, false);
        archive.SaveAttachment(Account, new string('A', 64), source.Message.MessageId, Manifest(source.Message.MessageId), [new(1, "synthetic", 0, 9)]);

        Assert.Throws<ArchiveStoragePlanException>(() => archive.ExecuteStorageDeletion(plan));
        Assert.Single(archive.SnapshotMessages());
    }

    [Fact]
    public void ExecuteRemovesForeignKeyDependantsAndConflictMarkersBeforeMessage()
    {
        using var fixture = new Fixture(); using var archive = fixture.Open(); archive.BindAccount(Account);
        var source = Envelope("source", FirstGroup, Cutoff.AddDays(-1)); archive.Ingest([source]);
        using (var connection = fixture.OpenConnection())
        {
            connection.Execute("INSERT INTO unavailable_source_content VALUES(?,?,?)", source.Observation.ObservationId, source.Message.MessageId, Cutoff.UtcTicks);
            connection.Execute("INSERT INTO history_content_conflicts VALUES(?,?,?,?,?)", "synthetic-conflict", source.Message.MessageId, FirstGroup, source.Message.ServerTimestampUtc.UtcTicks, Cutoff.UtcTicks);
        }

        archive.ExecuteStorageDeletion(archive.PreviewStorageDeletion(Account, [FirstGroup], Cutoff, true, false));

        Assert.Empty(archive.SnapshotMessages());
        using var readback = fixture.OpenConnection();
        foreach (var table in new[] { "observations", "unavailable_source_content", "history_content_conflicts" })
            Assert.Equal("0", readback.Query($"SELECT count(*) FROM {table}")[0][0]);
        Assert.Empty(readback.Query("PRAGMA foreign_key_check"));
    }

    [Fact]
    public void PlanCannotBeReplayedOrExecutedAgainstAnotherArchive()
    {
        using var firstFixture = new Fixture(); using var secondFixture = new Fixture();
        using var first = firstFixture.Open(); using var second = secondFixture.Open();
        first.BindAccount(Account); second.BindAccount(Account);
        first.Ingest([Envelope("one", FirstGroup, Cutoff.AddDays(-1))]);
        second.Ingest([Envelope("one", FirstGroup, Cutoff.AddDays(-1))]);
        var plan = first.PreviewStorageDeletion(Account, [FirstGroup], Cutoff, true, false);

        Assert.Throws<ArchiveStoragePlanException>(() => second.ExecuteStorageDeletion(plan));
        Assert.Single(second.SnapshotMessages());
        first.ExecuteStorageDeletion(plan);
        Assert.Throws<ArchiveStoragePlanException>(() => first.ExecuteStorageDeletion(plan));
    }

    [Fact]
    public void CancellationDoesNotDeleteRowsOrPersistManualRetentionMarker()
    {
        using var fixture = new Fixture(); using var archive = fixture.Open(); archive.BindAccount(Account);
        archive.Ingest([Envelope("one", FirstGroup, Cutoff.AddDays(-1))]);
        var plan = archive.PreviewStorageDeletion(Account, [FirstGroup], Cutoff, true, false);
        using var cancelled = new CancellationTokenSource(); cancelled.Cancel();

        Assert.Throws<OperationCanceledException>(() => archive.ExecuteStorageDeletion(plan, cancelled.Token));
        Assert.Single(archive.SnapshotMessages());
        Assert.Null(archive.GetManuallyClearedBefore(FirstGroup));
        archive.ExecuteStorageDeletion(plan);
        Assert.Empty(archive.SnapshotMessages());
    }

    [Fact]
    public void ChatCleanupKeepsActiveAndBoundarySessionsAndDoesNotDeleteMessages()
    {
        using var fixture = new Fixture(); using var archive = fixture.Open(); archive.BindAccount(Account);
        archive.Ingest([Envelope("one", FirstGroup, Cutoff.AddDays(-1))]);
        var old = Guid.NewGuid().ToString("N"); var active = Guid.NewGuid().ToString("N"); var boundary = Guid.NewGuid().ToString("N");
        SaveChat(archive, old, Cutoff.AddDays(-1), "old");
        SaveChat(archive, active, Cutoff.AddDays(-1), "active");
        SaveChat(archive, boundary, Cutoff, "boundary");
        var plan = archive.PreviewStorageDeletion(Account, [], Cutoff, false, true, active);

        Assert.Equal(0, plan.Messages);
        Assert.Equal(1, plan.ChatTurns);
        archive.ExecuteStorageDeletion(plan);

        Assert.Equal(new[] { active, boundary }.Order(), archive.ListChatHistorySessions(Account).Select(session => session.SessionId).Order());
        Assert.Single(archive.SnapshotMessages());
        Assert.Null(archive.GetManuallyClearedBefore(FirstGroup));
    }

    [Fact]
    public void EditedChatAnswerWithSameLengthInvalidatesExactPreview()
    {
        using var fixture = new Fixture(); using var archive = fixture.Open(); archive.BindAccount(Account);
        var session = Guid.NewGuid().ToString("N"); var turn = Guid.NewGuid().ToString("N"); var at = Cutoff.AddDays(-1);
        archive.SaveChatHistoryTurn(Account, session, "synthetic", at, at, turn, "{\"answer\":\"first\"}");
        var plan = archive.PreviewStorageDeletion(Account, [], Cutoff, false, true);
        archive.SaveChatHistoryTurn(Account, session, "synthetic", at, at, turn, "{\"answer\":\"other\"}");

        Assert.Throws<ArchiveStoragePlanException>(() => archive.ExecuteStorageDeletion(plan));
        Assert.Equal("{\"answer\":\"other\"}", Assert.Single(archive.ReadChatHistoryTurns(Account, session).Turns).Payload);
    }

    [Fact]
    public void ForeignAccountAndPrivateConversationCannotPreviewOrRestore()
    {
        using var fixture = new Fixture(); using var archive = fixture.Open(); archive.BindAccount(Account);
        archive.Ingest([Envelope("one", FirstGroup, Cutoff.AddDays(-1))]);

        Assert.Throws<InvalidOperationException>(() => archive.PreviewStorageDeletion("10002", [FirstGroup], Cutoff, true, false));
        Assert.Throws<InvalidOperationException>(() => archive.ReadStorageMetadata("10002"));
        Assert.Throws<InvalidOperationException>(() => archive.RestoreManuallyClearedRanges("10002", [FirstGroup]));
        Assert.Throws<InvalidOperationException>(() => archive.PreviewStorageDeletion(Account, ["qqdm:10002:30001"], Cutoff, true, false));
        Assert.Single(archive.SnapshotMessages());
    }

    [Fact]
    public void FastStorageMetadataKeepsExactCountsAndDatesAndMarksUnknownLogicalSizes()
    {
        using var fixture = new Fixture(); using var archive = fixture.Open(); archive.BindAccount(Account);
        var older = Envelope("older", FirstGroup, Cutoff.AddDays(-2));
        var newer = Envelope("newer", FirstGroup, Cutoff.AddMinutes(1));
        var other = Envelope("other", SecondGroup, Cutoff.AddDays(-1));
        archive.Ingest([older, newer, other]);
        var id = new string('D', 64);
        archive.SaveAttachment(Account, id, older.Message.MessageId, Manifest(older.Message.MessageId), [new(1, "synthetic", 0, 9)]);
        var session = Guid.NewGuid().ToString("N"); var turn = Guid.NewGuid().ToString("N");
        const string chatPayload = "{\"answer\":\"synthetic 中文\"}";
        archive.SaveChatHistoryTurn(Account, session, "synthetic", Cutoff, Cutoff, turn, chatPayload);

        var metadata = archive.ReadStorageMetadata(Account);

        Assert.False(metadata.LogicalBytesComplete);
        var first = Assert.Single(metadata.Conversations, item => item.ScopeKey == FirstGroup);
        Assert.Equal(2, first.Messages);
        Assert.Equal(older.Message.ServerTimestampUtc, first.OldestUtc);
        Assert.Equal(newer.Message.ServerTimestampUtc, first.NewestUtc);
        Assert.Equal(1, Assert.Single(metadata.Conversations, item => item.ScopeKey == SecondGroup).Messages);
        Assert.Equal(1, metadata.ParsedUnits);
        Assert.Equal(1, metadata.ChatTurns);
        Assert.Equal(Encoding.UTF8.GetByteCount(chatPayload), metadata.ChatBytes);
        Assert.Equal(3, archive.SnapshotMessages().Count);
        Assert.Equal("synthetic", Assert.Single(archive.ReadAttachmentUnits(Account, id)).Payload);
    }

    [Fact]
    public void StorageMetadataEstimatesEachConversationsMessagesAndCountsItsRetainedOriginalsOnce()
    {
        using var fixture = new Fixture(); using var archive = fixture.Open(); archive.BindAccount(Account);
        var first = Envelope("with-file", FirstGroup, Cutoff.AddDays(-2));
        archive.Ingest([first, Envelope("plain", FirstGroup, Cutoff.AddDays(-1)), Envelope("other", SecondGroup, Cutoff.AddDays(-1))]);
        var blob = new string('B', 64); var manifest = Manifest(first.Message.MessageId);
        archive.SaveLibraryAsset(Account, new string('A', 64), blob, 4096, manifest, sourcePosition: 0);
        // A second library entry sharing the same original is one file on disk.
        archive.SaveLibraryAsset(Account, new string('C', 64), blob, 4096, manifest, sourcePosition: 0);
        // A local file without a source message belongs to no conversation.
        archive.SaveLibraryAsset(Account, new string('D', 64), new string('E', 64), 9999, JsonSerializer.Serialize(new { DisplayName = "local.txt" }));

        var metadata = archive.ReadStorageMetadata(Account);

        var withFile = Assert.Single(metadata.Conversations, item => item.ScopeKey == FirstGroup);
        var other = Assert.Single(metadata.Conversations, item => item.ScopeKey == SecondGroup);
        Assert.Equal(4096, withFile.FileBytes);
        Assert.Equal(0, other.FileBytes);
        Assert.True(withFile.MessageBytes > 0);
        Assert.True(other.MessageBytes > 0);
        Assert.True(withFile.MessageBytes > other.MessageBytes); // two stored messages against one
        Assert.Equal(3, archive.SnapshotMessages().Count);
    }

    [Fact]
    public void CancelledFastMetadataReadDoesNotAlterStoredHistory()
    {
        using var fixture = new Fixture(); using var archive = fixture.Open(); archive.BindAccount(Account);
        archive.Ingest([Envelope("retained", FirstGroup, Cutoff)]);
        using var cancellation = new CancellationTokenSource(); cancellation.Cancel();

        Assert.ThrowsAny<OperationCanceledException>(() => archive.ReadStorageMetadata(Account, cancellation.Token));
        Assert.Single(archive.SnapshotMessages());
    }

    private static string Manifest(string messageId) => JsonSerializer.Serialize(new { SourceMessageId = messageId, DisplayName = "synthetic.txt" });

    private static void SaveChat(EncryptedMessageArchive archive, string session, DateTimeOffset updated, string value) =>
        archive.SaveChatHistoryTurn(Account, session, "synthetic", updated.AddMinutes(-1), updated,
            Guid.NewGuid().ToString("N"), JsonSerializer.Serialize(new { Answer = value }));

    private static SourceMessageEnvelope Envelope(string nativeId, string peer, DateTimeOffset sent,
        MessageSourceType source = MessageSourceType.NapCatRealtime, string observationSuffix = "first")
    {
        var conversation = new ConversationRef(Account, ConversationKind.Group, peer);
        var message = new CanonicalMessage(MessageIdentity.CreateStableNative(conversation.ScopeKey, "synthetic-" + nativeId),
            conversation.ScopeKey, "合成测试群", "synthetic-sender", "合成发言人", sent, sent, sent,
            [new MessageElement(0, MessageElementKind.Text, "synthetic body " + nativeId)], conversation);
        var observationId = "synthetic-" + nativeId + "-" + observationSuffix;
        var observation = new MessageObservation(observationId, message.MessageId, source, "synthetic-batch", nativeId,
            Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(observationId))).ToLowerInvariant(), "synthetic/v1", "synthetic/1",
            new SourceTimestampMetadata(sent.ToString("O", CultureInfo.InvariantCulture), SourceTimestampKind.Iso8601,
                SourceTimeZoneStatus.ExplicitOffset, originalUtcOffsetMinutes: 0, fractionalSecondDigits: 7), [], sent);
        return new(message, observation);
    }

    private sealed class Fixture : IDisposable
    {
        private const string Parent = @"D:\QQ-AI-Assistant\Temp\storage-management-archive-tests";
        private readonly string _directory = Path.Combine(Parent, Guid.NewGuid().ToString("N"));
        private readonly byte[] _key = RandomNumberGenerator.GetBytes(32);
        internal Fixture()
        {
            ManagedPathGuard.ValidateExistingPathChain(FixedRuntimeLayout.CreateProduction(), _directory);
            Directory.CreateDirectory(_directory);
        }
        internal string DatabasePath => Path.Combine(_directory, "storage-management.db");
        internal EncryptedMessageArchive Open() => EncryptedMessageArchive.OpenForTests(DatabasePath, _key);
        internal EncryptedSqliteConnection OpenConnection() => new(DatabasePath, _key);
        public void Dispose()
        {
            CryptographicOperations.ZeroMemory(_key);
            var resolved = Path.GetFullPath(_directory);
            if (!string.Equals(Path.GetDirectoryName(resolved), Parent, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Synthetic test cleanup escaped its exact parent.");
            ManagedPathGuard.ValidateExistingPathChain(FixedRuntimeLayout.CreateProduction(), resolved);
            if (Directory.Exists(resolved)) Directory.Delete(resolved, recursive: true);
        }
    }
}
