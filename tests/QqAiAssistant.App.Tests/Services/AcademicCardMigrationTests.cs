using System.IO;
using System.Security.Cryptography;
using QqAiAssistant.App.Services;
using QqAiAssistant.App.Services.AcademicWorkflow;
using QqAiAssistant.App.Services.LocalAi;
using QqAiAssistant.Platform.Windows.Storage;

namespace QqAiAssistant.App.Tests.Services;

public sealed class AcademicCardMigrationTests
{
    private const string Account = "10001";
    private const string Group = "10002";
    private static readonly DateTimeOffset Seen = new(2026, 11, 27, 5, 0, 0, TimeSpan.Zero);
    private static readonly AcademicCandidate Candidate = new("图书资料讲座", AcademicItemKind.Event, "图书资料讲座。")
    { Details = "线上签到并带校园卡。" };

    [Fact]
    public void HistoricalForwardMatchesOnlyAnEarlierKnownExactSource()
    {
        var first = Source("first", 0);
        var missing = Source("unknown", 1);
        var genuine = Source("genuine", 2);
        var forward = Source("forward", 3);
        var sameSecond = Source("same-second", 0);
        var current = Candidate with { Location = "新馆" };
        var item = new AcademicItem("item", current, AcademicItemStatus.Active,
            [forward, genuine, first], PreviousValues: [Revision(forward), Revision(genuine), Revision(missing), Revision(sameSecond)])
        {
            Disposition = AcademicItemDisposition.Held,
            Participation = AcademicParticipationDecision.Participating
        };
        var input = AcademicCardMigration.Describe(item);
        var kindA = new AcademicMessageFingerprint("text-a", "attachment-a");
        var kindB = new AcademicMessageFingerprint("text-a", "attachment-b");
        var migrated = AcademicCardMigration.WithFingerprints(input,
            [kindA, kindA, null, kindB, kindA]);

        var revisions = migrated.PreviousValues!;
        Assert.Equal(first, revisions[0].ExactDuplicateOf);
        Assert.All(revisions.Skip(1), revision => Assert.Null(revision.ExactDuplicateOf));
        Assert.Same(current, migrated.Value);
        Assert.Equal(item.Disposition, migrated.Disposition);
        Assert.Equal(item.Participation, migrated.Participation);
        Assert.Equal(item.PreviousValues!.Select(revision => revision.ResultValue),
            revisions.Select(revision => revision.ResultValue));
        Assert.True(AcademicCardMigration.Describe(migrated).FingerprintsReady);
        Assert.DoesNotContain(forward, AcademicCardMigration.ModelSources(AcademicCardMigration.Describe(migrated)));
    }

    [Fact]
    public void UpdateTextMustUseItsOwnArchiveOriginalAndOnlyKnownAliases()
    {
        var first = Source("reused-private-id", 0);
        var followUp = Source("reused-private-id", 2);
        var item = new AcademicItem("item", Candidate, AcademicItemStatus.Active, [first, followUp],
            PreviousValues: [Revision(followUp)]);
        var request = AcademicCardMigration.CreateRequest(AcademicCardMigration.Describe(item),
            [new(first, "讲座时间为11月30日。"), new(followUp, "请携带校园卡。")], "synthetic", "low");
        Assert.DoesNotContain(first.MessageId, request.Request.Question, StringComparison.Ordinal);
        Assert.Equal(TokenAuditCallKind.AcademicCardMigration, TokenAuditEvents.Classify(request.Request));
        var valid = """
            {"card_text":{"headline":"资料讲座","key_points":["带校园卡"],"key_dates":[{"label":"讲座","date":"2026-11-30","quote":"讲座时间为11月30日","source_message_id":"m1"}]},
             "updates":[{"id":"u1","change":"请携带校园卡"}]}
            """;
        var result = AcademicCardMigration.Validate(request, new(valid, AiCompletionStatus.Completed, "stop"));
        var cardText = Assert.IsType<AcademicCardLayeredText>(result.CardText);
        Assert.Equal("资料讲座", cardText.Headline);
        Assert.Equal(first, Assert.Single(cardText.KeyDates).Evidence.Source);
        Assert.Equal("请携带校园卡", result.Changes[0]);

        var wrongDate = valid.Replace("请携带校园卡\"}]", "11月30日请带卡\"}]", StringComparison.Ordinal);
        Assert.Throws<InvalidDataException>(() => AcademicCardMigration.Validate(request,
            new(wrongDate, AiCompletionStatus.Completed, "stop")));
        var wrongAlias = valid.Replace("\"m1\"", "\"m2\"", StringComparison.Ordinal);
        Assert.Throws<InvalidDataException>(() => AcademicCardMigration.Validate(request,
            new(wrongAlias, AiCompletionStatus.Completed, "stop")));
    }

    [Fact]
    public void CompletedLayerCommitsOnceAcrossRestartAndStaleCardCannotBeOverwritten()
    {
        using var fixture = new Fixture();
        var store = fixture.Open();
        store.Enable([Group], Seen);
        var source = Source("legacy", 1);
        SaveSource(store, source, Candidate);
        store.StartCardMigration();
        var read = Assert.Single(store.ReadCardFingerprintWork());
        store.SaveCardFingerprintBatch([(read, [null])]);
        var scope = store.ReadCardMigrationScope([Group], []);
        Assert.Empty(store.ReadCardLayerWork(store.ReadCardMigrationScope([], []), Seen));
        var target = Assert.Single(store.ReadCardLayerWork(scope, Seen));

        store.SetItemDisposition(target.Item.Id, AcademicItemDisposition.Held);
        var patch = new AcademicCardPresentationPatch(new("图书讲座", ["带校园卡"], []), new Dictionary<int, string>());
        Assert.False(store.SaveCardLayerResult(scope, target, AcademicCardLayerOutcome.Completed, patch, Seen));
        target = Assert.Single(store.ReadCardLayerWork(scope, Seen));
        Assert.True(store.SaveCardLayerResult(scope, target, AcademicCardLayerOutcome.ResponseInvalid, null, Seen));

        store = fixture.Open();
        scope = store.ReadCardMigrationScope([Group], []);
        var failure = store.ReadCardMigrationProgress(scope, Seen);
        Assert.Equal(1, failure.Failed);
        Assert.Equal(1, failure.UncheckableSources);
        target = Assert.Single(store.ReadCardLayerWork(scope, Seen));
        Assert.True(store.SaveCardLayerResult(scope, target, AcademicCardLayerOutcome.Completed, patch, Seen));
        SaveSource(store, Source("new", 3), Candidate with { Title = "新通知", Evidence = "新通知。" });

        store = fixture.Open();
        scope = store.ReadCardMigrationScope([Group], []);
        Assert.Empty(store.ReadCardFingerprintWork());
        Assert.Empty(store.ReadCardLayerWork(scope, Seen));
        Assert.Equal(1, store.ReadCardMigrationProgress(scope, Seen).Written);
        var migrated = Assert.Single(store.Snapshot().Items, item => item.Id == target.Item.Id);
        Assert.Equal(target.Item.Value, migrated.Value with { LayeredText = null });
        Assert.Equal(new[] { "带校园卡" }, migrated.Value.LayeredText!.KeyPoints.ToArray());
        Assert.Equal(AcademicItemDisposition.Held, migrated.Disposition);
    }

    [Fact]
    public void RegistrationRemainsUnfinishedAfterDeadlineAndReadOnlyDatedCardsQualify()
    {
        var source = Source("registration", 1);
        var value = Candidate with
        {
            Date = new(2026, 11, 26),
            DateRole = AcademicDateRole.Deadline,
            Registration = new("资料讲座", new(new(2026, 11, 29), new(8, 30), new(11, 30), null, null,
                new(source, Candidate.Evidence)))
        };
        var item = new AcademicItem("registration", value, AcademicItemStatus.Active, [source])
        { Disposition = AcademicItemDisposition.Read };
        Assert.True(AcademicCardMigration.IsUnfinished(item, Seen));
        Assert.False(AcademicCardMigration.IsUnfinished(item, Seen.AddDays(3)));
        Assert.False(AcademicCardMigration.IsUnfinished(item with { Value = Candidate }, Seen));
        Assert.False(AcademicCardMigration.IsUnfinished(item with { Participation = AcademicParticipationDecision.Declined }, Seen));
        Assert.False(AcademicCardMigration.IsUnfinished(item with { IsManual = true }, Seen));
    }

    private static AcademicRevision Revision(AcademicSource source) => new(Candidate, source, source.SentAtUtc)
    {
        FollowUp = new(null, new(source, "请携带校园卡。"), null, null),
        ResultValue = Candidate with { Location = "保留地点" }
    };

    private static AcademicSource Source(string id, int minutes) => new(id, Group, "合成群", Seen.AddMinutes(minutes));

    private static void SaveSource(AcademicWorkflowStore store, AcademicSource source, AcademicCandidate value)
    {
        Assert.True(store.Enqueue(source));
        store.Apply(Assert.Single(store.GetDueJobs(source.SentAtUtc, 1)), [value], source.SentAtUtc);
    }

    private sealed class Fixture : IDisposable
    {
        private readonly string _path = Path.Combine(@"D:\QQ-AI-Assistant\Temp", "academic-card-migration-" + Guid.NewGuid().ToString("N") + ".db");
        private readonly byte[] _key = RandomNumberGenerator.GetBytes(32);
        private EncryptedMessageArchive? _archive;

        internal AcademicWorkflowStore Open()
        {
            _archive?.Dispose();
            _archive = EncryptedMessageArchive.OpenForTests(_path, _key);
            _archive.BindAccount(Account);
            return new(_archive, Account);
        }

        public void Dispose()
        {
            _archive?.Dispose();
            CryptographicOperations.ZeroMemory(_key);
            foreach (var suffix in new[] { "", "-wal", "-shm", "-journal" }) File.Delete(_path + suffix);
        }
    }
}
