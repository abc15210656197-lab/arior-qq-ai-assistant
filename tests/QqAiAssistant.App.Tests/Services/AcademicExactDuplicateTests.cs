using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using QqAiAssistant.App.Services.AcademicWorkflow;
using QqAiAssistant.Contracts.Messages;
using QqAiAssistant.Platform.Windows.Storage;

namespace QqAiAssistant.App.Tests.Services;

public sealed class AcademicExactDuplicateTests
{
    private static readonly DateTimeOffset Start = new(2026, 11, 20, 2, 0, 0, TimeSpan.Zero);
    private const string Account = "71001";
    private const string Official = "71002";
    private const string Community = "71003";
    private const string InitialText = "无障碍设计座谈会公告。\n请到二楼报告厅。";
    private const string RevisedText = "无障碍设计座谈会改在四楼报告厅。";
    private const string Title = "无障碍设计座谈会";

    [Fact]
    public async Task CompleteTextIgnoresOnlyEdgeWhitespaceAndCrLf()
    {
        var source = Source("plain", 1);
        var first = await Fingerprint(Message(source, " \t" + InitialText.Replace("\n", "\r\n", StringComparison.Ordinal) + "  "));
        Assert.NotNull(first);
        Assert.Equal(first, await Fingerprint(Message(source, InitialText)));
        Assert.NotEqual(first, await Fingerprint(Message(source, InitialText.Replace("二楼", "二 楼", StringComparison.Ordinal))));
        Assert.NotEqual(first, await Fingerprint(Message(source, InitialText.Replace("。", "！", StringComparison.Ordinal))));
        Assert.Null(await Fingerprint(Message(source, InitialText, new MessageElement(1, MessageElementKind.ReplyReference, "引用"))));
        Assert.NotEqual(await Fingerprint(Message(source, InitialText, Link("https://school.example/a"))),
            await Fingerprint(Message(source, InitialText, Link("https://school.example/b"))));

        static MessageElement Link(string url) => new(1, MessageElementKind.Link, "报名链接", new Dictionary<string, string> { ["url"] = url });
    }

    [Fact]
    public async Task AttachmentProofMustBePresentForEveryPartAndMustMatchInOrder()
    {
        var source = Source("media", 1);
        var message = Message(source, InitialText, new(1, MessageElementKind.Image, "图片"), new(2, MessageElementKind.File, "文件"));
        var old = await Fingerprint(message, "photo", "document");
        Assert.NotNull(old);
        Assert.Equal(old, await Fingerprint(message, "photo", "document"));
        Assert.NotEqual(old, await Fingerprint(message, "photo", "different"));
        Assert.NotEqual(old, await Fingerprint(message, "document", "photo"));
        Assert.Null(await Fingerprint(message, "photo", null));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RepostingAnOldNoticeRecordsItAndKeepsTheEditedCardAndQueue(bool community)
    {
        using var fixture = new Fixture();
        var store = fixture.Store;
        var original = Source("original", 1);
        var revised = Source("revised", 2);
        var forwarded = Source("forwarded", 4, community);
        fixture.Process(original, new(Title, AcademicItemKind.Notice, InitialText, Details: "原安排"));
        fixture.Process(revised, new(Title, AcademicItemKind.Notice, RevisedText, Change: AcademicChange.Update, Details: "更改后的安排"));
        var current = Assert.Single(store.Snapshot().Items);
        Assert.Equal("更改后的安排", current.Value.Details);
        Assert.Equal(RevisedText, current.Value.Evidence);
        store.SetItemDisposition(current.Id, AcademicItemDisposition.Read);
        current = Assert.Single(store.Snapshot().Items);

        var jobs = Array.Empty<AcademicJob>();
        var before = store.Snapshot();
        if (community)
            Assert.True(store.RegisterCommunityWindow(before.CommunityAuthorizationVersion, before.CommunityThroughUtc!.Value,
                forwarded.SentAtUtc.AddMinutes(1), [forwarded], advanceCursor: true));
        else
        {
            Assert.True(store.Enqueue(forwarded));
            jobs = store.GetDueJobs(forwarded.SentAtUtc, 1).ToArray();
            Assert.Single(jobs);
        }

        // The archive map is independent from model summaries and carries each complete original.
        var originals = new[] { Message(original, InitialText), Message(revised, RevisedText), Message(forwarded, "\r\n" + InitialText + " \t") }
            .ToDictionary(message => message.MessageId, StringComparer.Ordinal);
        var catalog = fixture.Capture();
        var matches = await Match(catalog, new(forwarded, "本批原文预览"), originals);
        Assert.Equal(original, Assert.Single(matches).EarlierSource);
        var now = forwarded.SentAtUtc.AddMinutes(1);
        var applied = community ? store.ApplyCommunityExactDuplicates(catalog, matches, before.CommunityAuthorizationVersion, now)
            : store.ApplyOfficialExactDuplicates(catalog, matches, jobs, now);
        Assert.Single(applied);
        var run = AcademicProcessingLedgerBuilder.BuildExactDuplicates(community ? AcademicProcessingRunMode.Community :
            AcademicProcessingRunMode.Official, now, now, applied);
        Assert.Null(run.ModelId);
        Assert.Equal(AcademicProcessingEntryOutcome.Duplicate, Assert.Single(run.Entries).Outcome);
        store.RecordProcessingRun(run);

        store = fixture.Reopen();
        var unchanged = Assert.Single(store.Snapshot().Items);
        Assert.Equal(current.Id, unchanged.Id);
        Assert.Equal(current.Value, unchanged.Value);
        Assert.Equal(current.Status, unchanged.Status);
        Assert.Equal(current.Disposition, unchanged.Disposition);
        Assert.Equal(current.UpdatesSeenAtUtc, unchanged.UpdatesSeenAtUtc);
        Assert.Equal(current.Sources.Append(forwarded), unchanged.Sources);
        Assert.Equal(current.Sources, unchanged.ContentSources());
        Assert.Equal(current.PreviousValues!, unchanged.PreviousValues!.Skip(1));
        var repeat = Assert.Single(unchanged.PreviousValues!, revision => revision.IsExactDuplicate);
        Assert.Equal(original, repeat.ExactDuplicateOf);
        Assert.Equal(forwarded, repeat.FollowUp!.Current.Source);
        Assert.Equal(InitialText, repeat.FollowUp.Current.Quote);
        Assert.Equal(AcademicProcessingEntryOutcome.Duplicate, Assert.Single(Assert.Single(store.ReadProcessingLedger()).Entries).Outcome);
        if (community)
        {
            var attempt = Assert.IsType<AcademicCommunityAttempt>(store.ReadSourceAttemptState(forwarded));
            Assert.True(attempt.Succeeded);
            Assert.Equal(0, attempt.TotalAttempts);
            var scoped = Assert.Single(store.Snapshot(availableGroupIds: new HashSet<string> { Community }).Items);
            var scopedRepeat = Assert.Single(scoped.PreviousValues!);
            Assert.True(scopedRepeat.IsExactDuplicate);
            Assert.Null(scopedRepeat.ExactDuplicateOf);
        }
        else Assert.False(store.Enqueue(forwarded));
    }

    [Fact]
    public async Task SharedOldNoticeOrMissingArchiveProofDoesNotChooseACard()
    {
        using var fixture = new Fixture();
        var earlier = Source("shared", 1);
        var later = Source("forwarded", 2);
        Assert.True(fixture.Store.Enqueue(earlier));
        fixture.Store.Apply(Assert.Single(fixture.Store.GetDueJobs(earlier.SentAtUtc, 1)),
            [new(Title, AcademicItemKind.Notice, InitialText), new("准备问答环节", AcademicItemKind.Task, InitialText)], earlier.SentAtUtc);
        var originals = new[] { Message(earlier, InitialText), Message(later, InitialText) }
            .ToDictionary(message => message.MessageId, StringComparer.Ordinal);
        var catalog = fixture.Capture();
        Assert.Empty(await Match(catalog, new(later, InitialText), originals));
        var oneCard = catalog with { EligibleItems = [catalog.EligibleItems[0]] };
        Assert.Single(await Match(oneCard, new(later, InitialText), originals));
        originals.Remove(earlier.MessageId);
        Assert.Empty(await Match(oneCard, new(later, InitialText), originals));
        originals.Add(earlier.MessageId, Message(earlier, InitialText));
        Assert.Empty(await Match(oneCard, new(new AcademicSource(later.MessageId, "71004", "未授权群", later.SentAtUtc),
            InitialText), originals));
    }

    [Fact]
    public async Task WarmIndexReadsOnlyMatchingSourcesAndTracksItemChangesAndUndoRedo()
    {
        using var fixture = new Fixture();
        var relevant = Source("relevant", 1);
        var unrelated = Source("unrelated", 2);
        var incoming = Source("incoming", 5);
        fixture.Process(relevant, new(Title, AcademicItemKind.Notice, InitialText));
        fixture.Process(unrelated, new("其他活动", AcademicItemKind.Notice, RevisedText));
        var originals = new[] { Message(relevant, InitialText), Message(unrelated, RevisedText), Message(incoming, InitialText) }
            .ToDictionary(message => message.MessageId, StringComparer.Ordinal);
        var reads = new List<string>();

        Task<IReadOnlyList<AcademicExactDuplicateMatch>> Search() => AcademicWorkflowController.FindExactDuplicatesAsync(
            fixture.Capture(), [new(incoming, InitialText)], source =>
            {
                reads.Add(source.MessageId);
                return originals.GetValueOrDefault(source.MessageId);
            }, (message, text, token) => AcademicMessageFingerprint.CreateAsync(message, text,
                (_, _) => ValueTask.FromResult<string?>(null), token), default);

        Assert.Equal(relevant, Assert.Single(await Search()).EarlierSource);
        Assert.Contains(unrelated.MessageId, reads);
        reads.Clear();
        Assert.Equal(relevant, Assert.Single(await Search()).EarlierSource);
        Assert.DoesNotContain(unrelated.MessageId, reads);

        var target = fixture.Store.Snapshot().Items.Single(item => item.Sources.Contains(relevant));
        fixture.Store.RecordUserChange("delete", () => fixture.Store.DeleteUnrelatedItem(target.Id));
        Assert.Empty(await Search());
        Assert.Equal("delete", fixture.Store.Undo());
        Assert.Equal(relevant, Assert.Single(await Search()).EarlierSource);
        Assert.Equal("delete", fixture.Store.Redo());
        Assert.Empty(await Search());

        var added = Source("added-after-warmup", 3);
        const string secondTitle = "新增的安排";
        const string addedText = "新增的安排在原会场。";
        originals[added.MessageId] = Message(added, addedText);
        fixture.Process(added, new(secondTitle, AcademicItemKind.Notice, addedText));
        originals[incoming.MessageId] = Message(incoming, addedText);
        Assert.Equal(added, Assert.Single(await Search()).EarlierSource);

        var edited = Source("edited-after-warmup", 4);
        const string editedText = "新增的安排改到新会场。";
        originals[edited.MessageId] = Message(edited, editedText);
        fixture.Process(edited, new(secondTitle, AcademicItemKind.Notice, editedText, Change: AcademicChange.Update));
        originals[incoming.MessageId] = Message(incoming, editedText);
        Assert.Equal(edited, Assert.Single(await Search()).EarlierSource);
    }

    [Fact]
    public async Task WarmIndexRechecksRemovedOriginalsAndSeesNewlyAvailableAttachmentProof()
    {
        using var fixture = new Fixture();
        var relevant = Source("old-attachment", 1);
        var incoming = Source("new-attachment", 4);
        fixture.Process(relevant, new(Title, AcademicItemKind.Notice, InitialText));
        var image = new MessageElement(1, MessageElementKind.Image, "图");
        var originals = new[] { Message(relevant, InitialText, image), Message(incoming, InitialText, image) }
            .ToDictionary(message => message.MessageId, StringComparer.Ordinal);
        string? localProof = null;
        Task<IReadOnlyList<AcademicExactDuplicateMatch>> Search() => AcademicWorkflowController.FindExactDuplicatesAsync(
            fixture.Capture(), [new(incoming, InitialText)], source => originals.GetValueOrDefault(source.MessageId),
            (message, text, token) => AcademicMessageFingerprint.CreateAsync(message, text,
                (_, _) => ValueTask.FromResult(message.MessageId == incoming.MessageId ? "same-image-hash" : localProof), token), default);

        Assert.Empty(await Search());
        localProof = "same-image-hash";
        Assert.Equal(relevant, Assert.Single(await Search()).EarlierSource);
        originals.Remove(relevant.MessageId);
        Assert.Empty(await Search());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void OfficialBatchWritesItemsClarificationsKnowledgeLedgerFragmentsAndRetryUpdatesTogether(bool badFragment)
    {
        using var fixture = new Fixture();
        var accepted = Source("accepted", 1);
        var failing = Source("retry-one", 2);
        var nextFailure = Source("retry-two", 3);
        var now = Start.AddMinutes(4);
        var group = new HashSet<string> { Official };
        fixture.ArchiveOriginal(Message(accepted, InitialText));
        foreach (var source in new[] { accepted, failing, nextFailure }) Assert.True(fixture.Store.Enqueue(source));
        var attempts = fixture.Store.BeginOfficialAttempts(fixture.Store.GetDueJobs(now, 10), now)
            .ToDictionary(job => job.Source.MessageId);
        var extraction = new AcademicExtractionResult
        {
            [accepted.MessageId] = [new(Title, AcademicItemKind.Notice, InitialText)]
        };
        extraction.Clarifications.Add(new("topic", "subject", "座谈会", "是否报名？", "需要本人确认", accepted, InitialText));
        extraction.Knowledge.Add(new(accepted, AcademicKnowledgeKind.Place, false, "报告厅", "报告厅在二楼", InitialText, true));
        extraction.NewFragments[accepted.MessageId] = (InitialText, badFragment ? new string('a', 81) : "缺少报名时间");
        var notices = new[] { new AcademicNotice(accepted, InitialText), new(failing, "第一条"), new(nextFailure, "第二条") };
        var run = AcademicProcessingLedgerBuilder.BuildSucceeded(AcademicProcessingRunMode.Official, now, now,
            Official, accepted.GroupName, "test-model", notices, extraction);
        var revision = fixture.Revision();
        var saved = fixture.Store.ApplyOfficialBatch([(attempts[accepted.MessageId], extraction[accepted.MessageId])], now,
            new Dictionary<string, IReadOnlyList<AcademicItem>>(), notices,
            new([(attempts[failing.MessageId], "retry-one"), (attempts[nextFailure.MessageId], "retry-two")], extraction, group, run));

        Assert.Equal(accepted, Assert.Single(saved));
        Assert.Equal(revision + 1, fixture.Revision());
        var reopened = fixture.Reopen();
        Assert.Equal(accepted, Assert.Single(Assert.Single(reopened.Snapshot().Items).Sources));
        Assert.Equal(accepted, Assert.Single(reopened.ReadClarifications(group)).Source);
        Assert.Single(reopened.ReadKnowledgeCards(group));
        Assert.Equal(run.Id, Assert.Single(reopened.ReadProcessingLedger()).Id);
        Assert.Equal(badFragment ? 0 : 1, reopened.ReadOpenFragments(Official, now).Count);
        Assert.Equal(new[] { "retry-one", "retry-two" }, reopened.GetDueJobs(now.AddMinutes(1), 10)
            .OrderBy(job => job.Source.SentAtUtc).Select(job => job.RetryFeedback));
    }

    [Fact]
    public void ClarificationConflictRollsBackWorkflowStateAndPendingJobRows()
    {
        using var fixture = new Fixture();
        var archive = fixture.Archive;
        var start = archive.ReadAcademicWorkflowState(Account);
        var source = Source("rollback", 1);
        archive.WriteAcademicClarificationState(Account, null, "[]");

        Assert.Throws<InvalidOperationException>(() => archive.WriteAcademicWorkflowState(Account, start.State, "{}",
            [new(source.MessageId, source.SentAtUtc.UtcTicks, null)], [], new(null, "[{}]")));

        var final = archive.ReadAcademicWorkflowState(Account);
        Assert.Equal(start.State, final.State);
        Assert.Equal(start.Jobs, final.Jobs);
        Assert.Equal("[]", archive.ReadAcademicClarificationState(Account));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void OptionalModelKnowledgeCannotBlockAnOfficialBatchAtEitherStorageLimit(bool byteLimit)
    {
        using var fixture = new Fixture();
        var source = Source("capacity", 1);
        var now = source.SentAtUtc;
        var groups = new HashSet<string> { Official };
        AcademicCandidate candidate = new(Title, AcademicItemKind.Notice, InitialText);
        Assert.True(fixture.Store.Enqueue(source));

        var count = byteLimit ? 1600 : AcademicWorkflowStore.MaximumKnowledgeCards;
        int? targetBytes = null;
        if (byteLimit)
        {
            using var control = new Fixture();
            Assert.True(control.Store.Enqueue(source));
            control.SeedKnowledge(count, targetBytes: null);
            var before = Encoding.UTF8.GetByteCount(control.Archive.ReadAcademicWorkflowState(Account).State!);
            control.Store.Apply(Assert.Single(control.Store.GetDueJobs(now, 1)), [candidate], now);
            var after = Encoding.UTF8.GetByteCount(control.Archive.ReadAcademicWorkflowState(Account).State!);
            targetBytes = EncryptedMessageArchive.MaximumAcademicWorkflowBytes - (after - before) - 128;
        }
        fixture.SeedKnowledge(count, targetBytes);
        var originalIds = fixture.Store.ReadKnowledgeCards(groups).Select(card => card.Id).Order().ToArray();
        Assert.Equal(count, originalIds.Length);

        var extraction = new AcademicExtractionResult { [source.MessageId] = [candidate] };
        extraction.Knowledge.Add(new(source, AcademicKnowledgeKind.Place, false, "new-place", "这是模型附带的知识。", InitialText, true));
        var job = Assert.Single(fixture.Store.GetDueJobs(now, 1));
        var revision = fixture.Revision();
        Assert.Equal(source, Assert.Single(fixture.Store.ApplyOfficialBatch([(job, extraction[source.MessageId])], now,
            new Dictionary<string, IReadOnlyList<AcademicItem>>(), [new(source, InitialText)], new([], extraction, groups, null))));

        Assert.Equal(revision + 1, fixture.Revision());
        var reopened = fixture.Reopen();
        Assert.Equal(originalIds, reopened.ReadKnowledgeCards(groups).Select(card => card.Id).Order());
        Assert.Equal(Title, Assert.Single(reopened.Snapshot().Items).Value.Title);
        Assert.False(reopened.Enqueue(source));
        if (!byteLimit)
            Assert.Throws<InvalidOperationException>(() => reopened.SaveUserKnowledgeCard(null, AcademicKnowledgeKind.Place,
                "用户手动添加", "manual", Official, groups, now));
    }

    private static Task<IReadOnlyList<AcademicExactDuplicateMatch>> Match(AcademicExactDuplicateCatalog catalog, AcademicNotice notice,
        IReadOnlyDictionary<string, CanonicalMessage> originals) => AcademicWorkflowController.FindExactDuplicatesAsync(catalog, [notice],
            source => originals.GetValueOrDefault(source.MessageId), (message, text, token) =>
                AcademicMessageFingerprint.CreateAsync(message, text, (_, _) => ValueTask.FromResult<string?>(null), token), default);

    private static async Task<AcademicMessageFingerprint?> Fingerprint(CanonicalMessage message, params string?[] media) =>
        AcademicMessageFingerprint.NormalizedText(message) is { } text
            ? await AcademicMessageFingerprint.CreateAsync(message, text,
                (element, _) => ValueTask.FromResult(media.ElementAtOrDefault(element.Position - 1)), default)
            : null;

    private static AcademicSource Source(string id, int minutes, bool community = false)
    {
        var group = community ? Community : Official;
        return new(MessageIdentity.CreateStableNative(group, id).MessageId, group, community ? "同学交流" : "学院通知",
            Start.AddMinutes(minutes), IsCommunity: community);
    }

    private static CanonicalMessage Message(AcademicSource source, string text, params MessageElement[] supplements) => new(
        MessageIdentity.Restore(source.MessageId, source.MessageId, source.GroupId, MessageIdentityKind.StableNative),
        source.GroupId, source.GroupName, "71004", "发布者", source.SentAtUtc, source.SentAtUtc, source.SentAtUtc,
        [new MessageElement(0, MessageElementKind.Text, text), .. supplements],
        new ConversationRef(Account, ConversationKind.Group, source.GroupId));

    private sealed class Fixture : IDisposable
    {
        private readonly byte[] _key = RandomNumberGenerator.GetBytes(32);
        private readonly string _path = Path.Combine(@"D:\QQ-AI-Assistant\Temp", $"academic-exact-duplicate-{Guid.NewGuid():N}.db");
        private EncryptedMessageArchive? _archive;
        internal EncryptedMessageArchive Archive => _archive!;
        internal AcademicWorkflowStore Store { get; private set; } = null!;

        internal Fixture()
        {
            Reopen();
            Store.Enable([Official], Start);
            Store.SetCommunityScope([Community], Start);
        }

        internal AcademicWorkflowStore Reopen()
        {
            _archive?.Dispose();
            _archive = EncryptedMessageArchive.OpenForTests(_path, _key);
            _archive.BindAccount(Account);
            return Store = new(_archive, Account);
        }

        internal void Process(AcademicSource source, AcademicCandidate candidate)
        {
            Assert.True(Store.Enqueue(source));
            Store.Apply(Assert.Single(Store.GetDueJobs(source.SentAtUtc, 1)), [candidate], source.SentAtUtc);
        }

        internal long Revision()
        {
            using var state = JsonDocument.Parse(Archive.ReadAcademicWorkflowState(Account).State!);
            return state.RootElement.GetProperty("Revision").GetInt64();
        }

        internal void SeedKnowledge(int count, int? targetBytes)
        {
            var previous = Archive.ReadAcademicWorkflowState(Account).State!;
            var options = new JsonSerializerOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
            var state = JsonNode.Parse(previous)!.AsObject();
            var cards = Enumerable.Range(0, count).Select(i => new AcademicKnowledgeCard($"existing-{i:D4}",
                AcademicKnowledgeKind.Place, "x", Official, AcademicKnowledgeOrigin.Manual,
                AcademicKnowledgeStatus.UserWritten, Start, Start) { Key = $"place-{i:D4}" }).ToArray();
            state["KnowledgeCards"] = JsonSerializer.SerializeToNode(cards, options);
            if (targetBytes is { } desired)
            {
                var baseline = Encoding.UTF8.GetByteCount(state.ToJsonString(options));
                var remaining = desired - baseline;
                Assert.True(remaining > 0);
                for (var i = 0; i < cards.Length; i++)
                {
                    var extra = remaining / (cards.Length - i);
                    remaining -= extra;
                    cards[i] = cards[i] with { Text = "x" + new string('\u5b57', extra / 3) + new string('a', extra % 3) };
                    Assert.True(cards[i].IsValid);
                }
                state["KnowledgeCards"] = JsonSerializer.SerializeToNode(cards, options);
            }
            var payload = state.ToJsonString(options);
            if (targetBytes is { } expected) Assert.Equal(expected, Encoding.UTF8.GetByteCount(payload));
            Archive.WriteAcademicWorkflowState(Account, previous, payload, [], []);
            Reopen();
        }

        internal void ArchiveOriginal(CanonicalMessage message)
        {
            var sent = message.ServerTimestampUtc;
            var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(message.MessageId))).ToLowerInvariant();
            Archive.Ingest([new(message, new MessageObservation("academic-index-" + message.MessageId, message.MessageId,
                MessageSourceType.NapCatRealtime, "synthetic", message.MessageId, hash, "synthetic/v1", "synthetic/1",
                new(sent.ToString("O", System.Globalization.CultureInfo.InvariantCulture), SourceTimestampKind.Iso8601,
                    SourceTimeZoneStatus.ExplicitOffset, originalUtcOffsetMinutes: 0, fractionalSecondDigits: 7), [], sent))]);
        }

        internal AcademicExactDuplicateCatalog Capture() => Assert.IsType<AcademicExactDuplicateCatalog>(Store.CaptureExactDuplicateCatalog(
            new HashSet<string> { Official }, new HashSet<string> { Community }, preview: false));

        public void Dispose()
        {
            _archive?.Dispose();
            CryptographicOperations.ZeroMemory(_key);
            foreach (var suffix in new[] { "", "-wal", "-shm", "-journal" }) File.Delete(_path + suffix);
        }
    }
}
