using System.IO;
using System.Security.Cryptography;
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
        [new MessageElement(0, MessageElementKind.Text, text), .. supplements]);

    private sealed class Fixture : IDisposable
    {
        private readonly byte[] _key = RandomNumberGenerator.GetBytes(32);
        private readonly string _path = Path.Combine(@"D:\QQ-AI-Assistant\Temp", $"academic-exact-duplicate-{Guid.NewGuid():N}.db");
        private EncryptedMessageArchive? _archive;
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
