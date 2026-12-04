using System.Globalization;
using System.Security.Cryptography;
using QqAiAssistant.Contracts.Messages;
using QqAiAssistant.Contracts.Sources;
using QqAiAssistant.Core.Storage;
using QqAiAssistant.Platform.Windows.Storage;
using QqAiAssistant.Search.Authorization;
using QqAiAssistant.Search.Catalog;

namespace QqAiAssistant.Platform.Windows.Tests.Storage;

/// <summary>Only synthetic encrypted archives and source envelopes; no live QQ or protected production key.</summary>
public sealed class UnavailableSourceContentTests
{
    private const string Account = "10001";
    private const string Peer = "20002";
    private static readonly DateTimeOffset Sent = new(2026, 10, 14, 0, 0, 0, TimeSpan.Zero);
    private static readonly ConversationRef Group = new(Account, ConversationKind.Group, Peer);

    [Theory]
    [InlineData(ConversationKind.Group)]
    [InlineData(ConversationKind.Private)]
    public void ExactUnavailableHistoryAddsObservationAndFlagWithoutRevalidatingOrReplacingAnyOriginalColumn(ConversationKind kind)
    {
        using var directory = new TestDirectory();
        var conversation = new ConversationRef(Account, kind, Peer);
        var original = Envelope(conversation: conversation);
        var unavailable = Envelope(empty: true, observationId: "empty", source: MessageSourceType.NapCatBackfill,
            conversation: conversation, observed: Sent.AddHours(4));
        string[] before;
        using (var archive = directory.Open())
        {
            archive.Ingest([original]);
            using (var connection = directory.Connection()) before = MessageRows(connection);
            var report = archive.IngestHistory([unavailable]);
            Assert.Equal(new IngestionReport(0, 1, 1, 0) { RetainedUnavailableObservations = 1 }, report);
            Assert.Equal(new ArchiveCounts(1, 2), archive.Count());
            var stored = Assert.Single(archive.SnapshotMessages());
            Assert.Equal(original.Message.FirstObservedAtUtc, stored.FirstObservedAtUtc);
            Assert.Equal(original.Message.LastObservedAtUtc, stored.LastObservedAtUtc);
            Assert.Equal(original.Message.Elements[0].Text, stored.Elements[0].Text);
            Assert.Equal(new[] { original.Message.MessageId }, archive.GetMessagesWithUnavailableSourceContent(Scope(conversation)));
            var replay = archive.IngestHistory([unavailable]);
            Assert.Equal(new IngestionReport(0, 1, 0, 1), replay);
            Assert.Equal(0, replay.RetainedUnavailableObservations);
            using var check = directory.Connection();
            Assert.Equal(before, MessageRows(check));
            Assert.Equal("1", Assert.Single(check.Query("SELECT count(*) FROM unavailable_source_content"))[0]);
            Assert.Equal(new[] { "observation_id", "message_id", "observed_ticks" },
                check.Query("PRAGMA table_info(unavailable_source_content)").Select(row => row[1]));
        }
        using var reopened = directory.Open();
        Assert.Equal(new[] { original.Message.MessageId }, reopened.GetMessagesWithUnavailableSourceContent(Scope(conversation)));
        using var reopenedConnection = directory.Connection();
        Assert.Equal(before, MessageRows(reopenedConnection));
    }

    [Theory]
    [InlineData("realtime")]
    [InlineData("import")]
    [InlineData("schema")]
    [InlineData("parser")]
    [InlineData("warnings-missing")]
    [InlineData("warning-code")]
    [InlineData("warning-field")]
    [InlineData("warning-count")]
    [InlineData("warnings-extra")]
    [InlineData("attributes")]
    [InlineData("text-suffix")]
    [InlineData("text-kind")]
    [InlineData("two-elements")]
    [InlineData("unparsed")]
    [InlineData("forward")]
    [InlineData("external-id")]
    [InlineData("external-missing")]
    [InlineData("source-time")]
    [InlineData("source-milliseconds")]
    [InlineData("source-iso")]
    [InlineData("sender")]
    [InlineData("server-time")]
    [InlineData("observed-time")]
    public void EveryNarrowEligibilityGuardRejectsWithoutAFlagOrAnyPartialWrite(string change)
    {
        using var directory = new TestDirectory();
        using var archive = directory.Open();
        archive.Ingest([Envelope()]);
        var incoming = MutatedUnavailable(change);
        using var connection = directory.Connection();
        var before = MessageRows(connection);
        var preceding = Envelope(observationId: "preceding", nativeId: "99", source: MessageSourceType.NapCatBackfill);
        Assert.ThrowsAny<InvalidOperationException>(() => archive.Ingest([preceding, incoming]));
        Assert.Equal(new ArchiveCounts(1, 1), archive.Count());
        Assert.Equal(before, MessageRows(connection));
        Assert.Empty(archive.GetMessagesWithUnavailableSourceContent(Scope(Group)));
        Assert.Equal("0", Assert.Single(connection.Query("SELECT count(*) FROM unavailable_source_content"))[0]);
    }

    [Fact]
    public void EmptyOriginalCannotBePromotedAndRichOriginalStillRejectsARealContentChange()
    {
        using var directory = new TestDirectory();
        using var archive = directory.Open();
        archive.Ingest([Envelope(empty: true)]);
        Assert.Throws<MessageIdentityConflictException>(() => archive.IngestHistory([
            Envelope(observationId: "new-rich", source: MessageSourceType.NapCatBackfill)]));
        Assert.Empty(archive.GetMessagesWithUnavailableSourceContent(Scope(Group)));
        archive.Ingest([Envelope(nativeId: "43", observationId: "other-rich")]);
        Assert.Throws<MessageIdentityConflictException>(() => archive.IngestHistory([
            Envelope(nativeId: "43", observationId: "changed-rich", source: MessageSourceType.NapCatBackfill,
                elements: [new MessageElement(0, MessageElementKind.Text, "different synthetic original")])]));
        Assert.Equal(new ArchiveCounts(2, 2), archive.Count());
    }

    [Fact]
    public void NoPriorNapCatObservationCannotAuthorizeUnavailableRetention()
    {
        using var directory = new TestDirectory();
        using var archive = directory.Open();
        archive.Ingest([Envelope(source: MessageSourceType.UserImport)]);
        Assert.Throws<MessageIdentityConflictException>(() => archive.IngestHistory([
            Envelope(empty: true, observationId: "empty", source: MessageSourceType.NapCatBackfill)]));
        Assert.Equal(new ArchiveCounts(1, 1), archive.Count());
        Assert.Empty(archive.GetMessagesWithUnavailableSourceContent(Scope(Group)));
    }

    [Fact]
    public void HeuristicIdentityAndMissingLegacyConversationNeverUseTheUnavailableBranch()
    {
        using var directory = new TestDirectory(bind: false);
        var rich = Envelope();
        var legacy = new CanonicalMessage(rich.Message.Identity, Group.ScopeKey, "Synthetic group", rich.Message.SenderId,
            "Synthetic sender", Sent, Sent.AddHours(1), Sent.AddHours(1), rich.Message.Elements);
        using var archive = directory.Open();
        archive.Ingest([new SourceMessageEnvelope(legacy, rich.Observation)]);
        archive.BindAccount(Account);
        Assert.Throws<MessageIdentityConflictException>(() => archive.IngestHistory([
            Envelope(empty: true, observationId: "legacy-empty", source: MessageSourceType.NapCatBackfill)]));
        var heuristic = MessageIdentity.CreateAmbiguousHeuristic(Group.ScopeKey, "30003", Sent,
            rich.Message.Elements, "synthetic-occurrence");
        archive.Ingest([Envelope(observationId: "heuristic-rich", identity: heuristic)]);
        Assert.Throws<MessageIdentityConflictException>(() => archive.IngestHistory([
            Envelope(empty: true, observationId: "heuristic-empty", source: MessageSourceType.NapCatBackfill, identity: heuristic)]));
        Assert.Empty(archive.GetMessagesWithUnavailableSourceContent(Scope(Group)));
    }

    [Fact]
    public void DifferentAccountIsRejectedBeforeUnavailableRetention()
    {
        using var directory = new TestDirectory();
        using var archive = directory.Open();
        archive.Ingest([Envelope()]);
        Assert.Throws<InvalidOperationException>(() => archive.IngestHistory([
            Envelope(empty: true, observationId: "foreign", source: MessageSourceType.NapCatBackfill,
                conversation: new ConversationRef("10002", ConversationKind.Group, Peer))]));
        Assert.Equal(new ArchiveCounts(1, 1), archive.Count());
    }

    [Fact]
    public void LaterBatchConflictRollsBackUnavailableObservationAndFlagTogether()
    {
        using var directory = new TestDirectory();
        using var archive = directory.Open();
        var original = Envelope();
        archive.Ingest([original]);
        Assert.Throws<MessageIdentityConflictException>(() => archive.IngestHistory([
            Envelope(empty: true, observationId: "uncommitted-empty", source: MessageSourceType.NapCatBackfill),
            Envelope(observationId: "real-conflict", source: MessageSourceType.NapCatBackfill,
                elements: [new MessageElement(0, MessageElementKind.Text, "different source original")])]));
        Assert.Equal(new ArchiveCounts(1, 1), archive.Count());
        Assert.Empty(archive.GetMessagesWithUnavailableSourceContent(Scope(Group)));
        Assert.Equal(original.Message.LastObservedAtUtc, Assert.Single(archive.SnapshotMessages()).LastObservedAtUtc);
    }

    [Fact]
    public void ObservationIdConflictStillRollsBackAndDoesNotCreateAFlag()
    {
        using var directory = new TestDirectory();
        using var archive = directory.Open();
        archive.Ingest([Envelope(observationId: "same-observation")]);
        Assert.Throws<MessageIdentityConflictException>(() => archive.IngestHistory([
            Envelope(empty: true, observationId: "same-observation", source: MessageSourceType.NapCatBackfill)]));
        Assert.Equal(new ArchiveCounts(1, 1), archive.Count());
        Assert.Empty(archive.GetMessagesWithUnavailableSourceContent(Scope(Group)));
    }

    [Fact]
    public void AvailabilityQueryUsesPreciseHalfOpenConversationScopeCancellationAndDoesNotDecodePayload()
    {
        using var directory = new TestDirectory();
        using var archive = directory.Open();
        var friend = new ConversationRef(Account, ConversationKind.Private, Peer);
        foreach (var conversation in new[] { Group, friend })
        {
            archive.Ingest([Envelope(conversation: conversation, observationId: "original-" + conversation.Kind)]);
            archive.IngestHistory([Envelope(empty: true, observationId: "empty-" + conversation.Kind,
                source: MessageSourceType.NapCatBackfill, conversation: conversation)]);
        }
        Assert.Single(archive.GetMessagesWithUnavailableSourceContent(new QueryScope([Group.ScopeKey], Sent, Sent.AddTicks(1))));
        Assert.Empty(archive.GetMessagesWithUnavailableSourceContent(new QueryScope([Group.ScopeKey], Sent.AddDays(-1), Sent)));
        Assert.Empty(archive.GetMessagesWithUnavailableSourceContent(new QueryScope([Group.ScopeKey], Sent.AddTicks(1), Sent.AddDays(1))));
        Assert.Equal(2, archive.GetMessagesWithUnavailableSourceContent(new QueryScope([Group.ScopeKey, friend.ScopeKey], Sent, Sent.AddDays(1))).Count);
        Assert.Throws<OperationCanceledException>(() => archive.GetMessagesWithUnavailableSourceContent(Scope(Group), new CancellationToken(true)));
        using (var connection = directory.Connection()) connection.Execute("UPDATE messages SET payload=?", "deliberately-invalid-synthetic-json");
        Assert.Single(archive.GetMessagesWithUnavailableSourceContent(Scope(Group)));
        archive.Dispose();
        Assert.Throws<ObjectDisposedException>(() => archive.GetMessagesWithUnavailableSourceContent(Scope(Group)));
    }

    [Fact]
    public void HistoricalUnavailableFlagIsNotSilentlyClearedByLaterSuccessfulContentObservation()
    {
        using var directory = new TestDirectory();
        using var archive = directory.Open();
        archive.Ingest([Envelope()]);
        archive.IngestHistory([Envelope(empty: true, observationId: "empty", source: MessageSourceType.NapCatBackfill)]);
        archive.IngestHistory([Envelope(observationId: "confirmed-again", source: MessageSourceType.NapCatBackfill, observed: Sent.AddHours(5))]);
        Assert.Single(archive.GetMessagesWithUnavailableSourceContent(Scope(Group)));
        Assert.Equal(Sent.AddHours(5), Assert.Single(archive.SnapshotMessages()).LastObservedAtUtc);
    }

    [Fact]
    public void PriorVerifiedBackfillContentAlsoAuthorizesNarrowRetention()
    {
        using var directory = new TestDirectory();
        using var archive = directory.Open();
        archive.IngestHistory([Envelope(source: MessageSourceType.NapCatBackfill)]);
        var report = archive.IngestHistory([
            Envelope(empty: true, observationId: "later-empty", source: MessageSourceType.NapCatBackfill)]);
        Assert.Equal(1, report.RetainedUnavailableObservations);
        Assert.Single(archive.GetMessagesWithUnavailableSourceContent(Scope(Group)));
    }

    [Fact]
    public void SelectionMaterialRevisionMovesOnlyForCommittedChangesInThatConversation()
    {
        using var directory = new TestDirectory();
        using var archive = directory.Open();
        var other = new ConversationRef(Account, ConversationKind.Group, "20003");
        var selectedScope = Scope(Group);
        var otherScope = Scope(other);
        long SelectedRevision() => archive.ReadSelectionMaterialRevision(selectedScope, verifyExternalWrites: true);
        long OtherRevision() => archive.ReadSelectionMaterialRevision(otherScope, verifyExternalWrites: true);
        var original = Envelope();
        var backfill = Envelope(observationId: "backfill", nativeId: "43", externalId: "43", source: MessageSourceType.NapCatBackfill);
        var unavailable = Envelope(empty: true, observationId: "unavailable", source: MessageSourceType.NapCatBackfill);
        var conflict = Envelope(observationId: "conflict", nativeId: "43", externalId: "43", source: MessageSourceType.NapCatBackfill,
            elements: [new(0, MessageElementKind.Text, "合成冲突正文")]);
        archive.Ingest([original]);
        var originalRevision = SelectedRevision();
        var hints = 0;
        archive.SelectionMaterialChanged += () => hints++;

        archive.Ingest([Envelope(observationId: "other", conversation: other)]);
        var otherRevision = OtherRevision();
        Assert.True(otherRevision > originalRevision);
        archive.Ingest([original]);
        archive.RecordCoverage(Group.ScopeKey, Sent, Sent.AddDays(1), "test", "synthetic");
        Assert.Equal(originalRevision, SelectedRevision());
        Assert.Equal(1, hints);

        archive.IngestHistory([backfill]);
        var backfillRevision = SelectedRevision();
        Assert.True(backfillRevision > originalRevision);
        var rolledBack = Envelope(observationId: "rolled-back", nativeId: "44", externalId: "44", source: MessageSourceType.NapCatBackfill);
        Assert.Throws<MessageIdentityConflictException>(() => archive.IngestHistory([rolledBack, conflict]));
        Assert.Equal(backfillRevision, SelectedRevision());

        archive.IngestHistory([unavailable]);
        var unavailableRevision = SelectedRevision();
        Assert.True(unavailableRevision > backfillRevision);
        archive.IngestHistory([unavailable]);
        Assert.Equal(unavailableRevision, SelectedRevision());
        archive.RecordHistoryContentConflict(conflict);
        var conflictRevision = SelectedRevision();
        Assert.True(conflictRevision > unavailableRevision);
        archive.RecordHistoryContentConflict(conflict);
        Assert.Equal(conflictRevision, SelectedRevision());

        var plan = archive.PreviewStorageDeletion(Account, [Group.ScopeKey], Sent.AddHours(1), true, false);
        Assert.Equal(2, archive.ExecuteStorageDeletion(plan).Messages);
        Assert.True(SelectedRevision() > conflictRevision);
        Assert.Equal(otherRevision, OtherRevision());
        Assert.Equal(5, hints);
    }

    [Fact]
    public void SelectionMaterialRevisionConservativelyInvalidatesAfterASeparateConnectionWrites()
    {
        using var directory = new TestDirectory();
        using var archive = directory.Open();
        var selectedScope = Scope(Group);
        var original = archive.ReadSelectionMaterialRevision(selectedScope, verifyExternalWrites: true);
        using (var other = directory.Open())
            other.Ingest([Envelope(conversation: new ConversationRef(Account, ConversationKind.Group, "20003"))]);

        Assert.Equal(original, archive.ReadSelectionMaterialRevision(selectedScope));
        var afterWrite = archive.ReadSelectionMaterialRevision(selectedScope, verifyExternalWrites: true);
        Assert.True(afterWrite > original);
        Assert.Equal(afterWrite, archive.ReadSelectionMaterialRevision(selectedScope, verifyExternalWrites: true));
    }

    [Fact]
    public void AdditiveReopenDoesNotMigrateAnyOriginalAndQueryPlansUseTheMessageSourceAndAvailabilityIndexes()
    {
        using var directory = new TestDirectory();
        using (var archive = directory.Open()) archive.Ingest([Envelope()]);
        string[] before;
        using (var connection = directory.Connection())
        {
            before = MessageRows(connection);
            connection.Execute("DROP TABLE unavailable_source_content");
            connection.Execute("DROP INDEX observation_message_source");
        }
        using (var archive = directory.Open()) Assert.Equal(new ArchiveCounts(1, 1), archive.Count());
        using var check = directory.Connection();
        Assert.Equal(before, MessageRows(check));
        Assert.Equal("1", Assert.Single(check.Query("SELECT version FROM archive_version"))[0]);
        var priorPlan = string.Join('\n', check.Query("EXPLAIN QUERY PLAN SELECT 1 FROM observations WHERE message_id=? AND source IN (?,?) LIMIT 1",
            Envelope().Message.MessageId, (int)MessageSourceType.NapCatRealtime, (int)MessageSourceType.NapCatBackfill).Select(row => string.Join('|', row)));
        Assert.Contains("observation_message_source", priorPlan, StringComparison.Ordinal);
        Assert.DoesNotContain("SCAN observations", priorPlan, StringComparison.OrdinalIgnoreCase);
        var availabilityPlan = string.Join('\n', check.Query("EXPLAIN QUERY PLAN SELECT id FROM messages WHERE group_id=? AND sent_ticks>=? AND sent_ticks<? " +
            "AND EXISTS(SELECT 1 FROM unavailable_source_content WHERE message_id=messages.id)", Group.ScopeKey, Sent.UtcTicks, Sent.AddDays(1).UtcTicks)
            .Select(row => string.Join('|', row)));
        Assert.Contains("message_scope", availabilityPlan, StringComparison.Ordinal);
        Assert.Contains("unavailable_source_message", availabilityPlan, StringComparison.Ordinal);
    }

    private static SourceMessageEnvelope MutatedUnavailable(string change)
    {
        var source = change == "realtime" ? MessageSourceType.NapCatRealtime :
            change == "import" ? MessageSourceType.UserImport : MessageSourceType.NapCatBackfill;
        IReadOnlyList<ParserWarning>? warnings = change switch
        {
            "warnings-missing" => [],
            "warning-code" => [new(ParserWarningCode.UnsupportedMetadataOmitted, "message")],
            "warning-field" => [new(ParserWarningCode.UnknownElementOmitted, "message.data")],
            "warning-count" => [new(ParserWarningCode.UnknownElementOmitted, "message", 2)],
            "warnings-extra" => [new(ParserWarningCode.UnknownElementOmitted, "message"), new(ParserWarningCode.UnsupportedMetadataOmitted, "message.data")],
            _ => null
        };
        IReadOnlyList<MessageElement>? elements = change switch
        {
            "attributes" => [new(0, MessageElementKind.Unknown, "[空消息]", new Dictionary<string, string> { ["file"] = "synthetic" })],
            "text-suffix" => [new(0, MessageElementKind.Unknown, "[空消息] ")],
            "text-kind" => [new(0, MessageElementKind.Text, "[空消息]")],
            "two-elements" => [new(0, MessageElementKind.Unknown, "[空消息]"), new(1, MessageElementKind.Text, "extra")],
            "unparsed" => [new(0, MessageElementKind.Unknown, "[未解析消息段]")],
            "forward" => [new(0, MessageElementKind.Unknown, "[合并转发]")],
            _ => null
        };
        var sourceTime = change switch
        {
            "source-time" => UnixTime(Sent.AddSeconds(1)),
            "source-milliseconds" => new SourceTimestampMetadata(Sent.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture),
                SourceTimestampKind.UnixMilliseconds, SourceTimeZoneStatus.Absent, null, 0),
            "source-iso" => new SourceTimestampMetadata(Sent.ToString("O", CultureInfo.InvariantCulture),
                SourceTimestampKind.Iso8601, SourceTimeZoneStatus.ExplicitOffset, 0, 7),
            _ => null
        };
        var incoming = Envelope(empty: true, observationId: "mutated-empty", source: source, elements: elements, warnings: warnings,
            schema: change == "schema" ? "other-schema/v1" : "onebot11-napcat/v1",
            parser: change == "parser" ? "other-parser/v1" : "qqai-onebot/v1",
            externalId: change == "external-missing" ? null : change == "external-id" ? "43" : "42", sourceTime: sourceTime,
            sender: change == "sender" ? "30004" : "30003", sent: change == "server-time" ? Sent.AddSeconds(1) : Sent);
        if (change != "observed-time") return incoming;
        var message = incoming.Message;
        return new SourceMessageEnvelope(new CanonicalMessage(message.Identity, message.GroupId, message.GroupDisplayName,
            message.SenderId, message.SenderDisplayName, message.ServerTimestampUtc, message.FirstObservedAtUtc.AddSeconds(-1),
            message.LastObservedAtUtc, message.Elements, message.Conversation), incoming.Observation);
    }

    private static SourceMessageEnvelope Envelope(bool empty = false, string observationId = "original", string nativeId = "42",
        MessageSourceType source = MessageSourceType.NapCatRealtime, ConversationRef? conversation = null,
        DateTimeOffset? observed = null, DateTimeOffset? sent = null, IReadOnlyList<MessageElement>? elements = null,
        IReadOnlyList<ParserWarning>? warnings = null, string schema = "onebot11-napcat/v1", string parser = "qqai-onebot/v1",
        string? externalId = "42", SourceTimestampMetadata? sourceTime = null, string sender = "30003", MessageIdentity? identity = null)
    {
        conversation ??= Group;
        var time = sent ?? Sent;
        var observedAt = observed ?? Sent.AddHours(empty ? 2 : 1);
        elements ??= empty ? [new MessageElement(0, MessageElementKind.Unknown, "[空消息]")] :
            [new MessageElement(0, MessageElementKind.Image, "[图片]", new Dictionary<string, string>
            { ["file"] = "synthetic-image.png", ["url"] = "https://synthetic.invalid/image" })];
        identity ??= MessageIdentity.CreateStableNative(conversation.ScopeKey, "napcat:" + nativeId);
        var message = new CanonicalMessage(identity, conversation.ScopeKey, "Synthetic conversation", sender, "Synthetic sender",
            time, observedAt, observedAt, elements, conversation);
        var observation = new MessageObservation("synthetic-" + observationId, message.MessageId, source, "synthetic-batch-" + observationId,
            externalId, new string('a', 64), schema, parser, sourceTime ?? UnixTime(time),
            warnings ?? (empty ? [new ParserWarning(ParserWarningCode.UnknownElementOmitted, "message")] : []), observedAt);
        return new SourceMessageEnvelope(message, observation);
    }

    private static SourceTimestampMetadata UnixTime(DateTimeOffset time) => new(time.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture),
        SourceTimestampKind.UnixSeconds, SourceTimeZoneStatus.Absent, null, 0);
    private static QueryScope Scope(ConversationRef conversation) => new([conversation.ScopeKey], Sent, Sent.AddDays(1));
    private static string[] MessageRows(EncryptedSqliteConnection connection) => connection.Query(
        "SELECT id,group_id,sender_id,sent_ticks,payload,search_text,content_hash FROM messages ORDER BY id")
        .Select(row => System.Text.Json.JsonSerializer.Serialize(row)).ToArray();

    private sealed class TestDirectory : IDisposable
    {
        private const string Parent = @"D:\QQ-AI-Assistant\Temp\unavailable-source-tests";
        private readonly string _directory = Path.Combine(Parent, Guid.NewGuid().ToString("N"));
        private readonly byte[] _key = RandomNumberGenerator.GetBytes(32);
        internal TestDirectory(bool bind = true)
        {
            ManagedPathGuard.ValidateExistingPathChain(FixedRuntimeLayout.CreateProduction(), _directory);
            Directory.CreateDirectory(_directory);
            if (bind) { using var archive = Open(); archive.BindAccount(Account); }
        }
        private string DatabasePath => Path.Combine(_directory, "messages.db");
        internal EncryptedMessageArchive Open() => EncryptedMessageArchive.OpenForTests(DatabasePath, _key);
        internal EncryptedSqliteConnection Connection() => new(DatabasePath, _key);
        public void Dispose()
        {
            CryptographicOperations.ZeroMemory(_key);
            var resolved = Path.GetFullPath(_directory);
            if (!string.Equals(Path.GetDirectoryName(resolved), Parent, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Synthetic availability test directory escaped its exact D-drive parent.");
            ManagedPathGuard.ValidateExistingPathChain(FixedRuntimeLayout.CreateProduction(), resolved);
            if (Directory.Exists(resolved)) Directory.Delete(resolved, recursive: true);
        }
    }
}
