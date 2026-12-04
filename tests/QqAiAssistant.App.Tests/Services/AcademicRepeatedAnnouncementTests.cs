using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using QqAiAssistant.App.Presentation;
using QqAiAssistant.App.Services.AcademicWorkflow;
using QqAiAssistant.Contracts.Messages;
using QqAiAssistant.Platform.Windows.Storage;

namespace QqAiAssistant.App.Tests.Services;

public sealed class AcademicRepeatedAnnouncementTests
{
    private static readonly DateTimeOffset Start = new(2026, 11, 23, 2, 0, 0, TimeSpan.Zero);
    private const string Account = "72001";
    private const string School = "72002";
    private const string Class = "72003";
    private const string Title = "力学实验开放日";
    private const string Body = "力学实验开放日安排\n材料实验在11月25日14:00开放。\n因原教学楼停电，声学实验改至物理楼302，11月26日安排不变。\n欢迎参加！";
    private static readonly IReadOnlySet<string> Groups = new HashSet<string> { School, Class };

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void MatchedCrossGroupAnnouncementPreservesBothSourcesWithoutAddingRegistrationOrAnUpdate(bool face)
    {
        using var fixture = new Fixture();
        var item = fixture.AddFirst(archive: true, face);
        var source = Source(Class);
        fixture.Record(source, Repost(face));
        fixture.ProcessOfficialBatch(source, [Candidate() with
        {
            SameSavedItemId = item.Id,
            Registration = new(Title),
            ChangeDescription = "地点改至物理楼302"
        }]);

        fixture.Reopen();
        var stored = Assert.Single(fixture.Store.Snapshot().Items);
        Assert.Equal(item.Value, stored.Value);
        Assert.Equal(new[] { Source(School), source }, stored.Sources);
        var revision = Assert.Single(stored.PreviousValues!);
        Assert.Equal(Source(School), revision.ExactDuplicateOf);
        Assert.Equal(face ? AcademicRepostProof.SameTextWithUnverifiedFace : AcademicRepostProof.SameText, revision.RepostProof);
        var row = new AcademicDrawer.AcademicDrawerRow(stored, null);
        Assert.DoesNotContain(row.UpdateTimeline, entry => entry.Version.IsSupplement);
        Assert.False(row.HasUnseenUpdates);
        Assert.Equal("更新记录", row.UpdateCountLabel);
        var repeat = Assert.Single(row.RepeatedUpdates);
        Assert.Equal(source, repeat.OriginalSource);
        Assert.Equal(face ? "通知正文相同，末尾表情未核实" : "通知正文相同", Assert.Single(repeat.ChangeLines));
        var run = Assert.Single(fixture.Store.ReadProcessingLedger());
        Assert.Equal(0, run.CreatedCount);
        Assert.Equal(1, run.SkippedCount);
        Assert.Equal("test-model", run.ModelId);
        Assert.Equal(AcademicProcessingEntryOutcome.Duplicate, Assert.Single(run.Entries).Outcome);
    }

    [Fact]
    public void ANoticeThatAddsAnItemAsWellAsRepeatingOneStillRecordsItsNewItem()
    {
        using var fixture = new Fixture();
        var item = fixture.AddFirst(archive: true, face: false);
        var source = Source(Class);
        fixture.Record(source, Repost(face: false));
        fixture.ProcessOfficialBatch(source, [
            Candidate() with { SameSavedItemId = item.Id },
            Candidate() with { Title = "材料实验开放", Date = new DateOnly(2026, 11, 25), Location = null }
        ]);

        Assert.Equal(2, fixture.Store.Snapshot().Items.Count);
        var run = Assert.Single(fixture.Store.ReadProcessingLedger());
        Assert.Equal(1, run.CreatedCount);
        Assert.Equal(0, run.SkippedCount);
        Assert.Equal(AcademicProcessingEntryOutcome.Created, Assert.Single(run.Entries).Outcome);
    }

    [Theory]
    [InlineData("added-instruction")]
    [InlineData("private-mention")]
    [InlineData("unknown-component")]
    [InlineData("image")]
    [InlineData("release-next-day")]
    [InlineData("changed-schedule")]
    public void ChangedEvidenceRemainsAnUpdate(string difference)
    {
        using var fixture = new Fixture();
        var item = fixture.AddFirst(archive: true, face: false);
        var source = Source(Class, difference == "release-next-day");
        fixture.Record(source, difference switch
        {
            "added-instruction" => [new(0, MessageElementKind.Text, Body + "\n须在周三前填写安全承诺书。")],
            "private-mention" => [new(0, MessageElementKind.Mention, "@同学", new Dictionary<string, string> { ["target_id"] = "72005" }),
                new(1, MessageElementKind.Text, Body)],
            "unknown-component" => [new(0, MessageElementKind.Text, Body),
                new(1, MessageElementKind.Unknown, "[未解析消息段]", new Dictionary<string, string> { ["segment_type"] = "json" })],
            "image" => [new(0, MessageElementKind.Text, Body), new(1, MessageElementKind.Image, "[图片]")],
            "changed-schedule" => [new(0, MessageElementKind.Text, Body.Replace("302", "502", StringComparison.Ordinal))],
            _ => Repost(face: false)
        });
        var next = Candidate() with { SameSavedItemId = item.Id, OriginalDetails = "收到新信息，请核对原文。" };
        if (difference == "changed-schedule") next = next with { Location = "物理楼502" };
        fixture.Process(source, next);

        var stored = Assert.Single(fixture.Store.Snapshot().Items);
        Assert.Equal(2, stored.Sources.Count);
        var revision = Assert.Single(stored.PreviousValues!);
        Assert.False(revision.IsExactDuplicate);
        var projected = fixture.Store.ProjectRepeatedAnnouncements(fixture.Store.Snapshot(), Groups);
        Assert.False(Assert.Single(Assert.Single(projected.Items).PreviousValues!).IsExactDuplicate);
    }

    [Fact]
    public void VerifiedLegacyFollowUpProjectsOriginalRegistrationWithoutRewritingHistory()
    {
        using var fixture = new Fixture();
        var item = fixture.AddFirst(archive: false, face: true);
        var source = Source(Class);
        fixture.Process(source, Candidate() with { SameSavedItemId = item.Id, Registration = new(Title) });
        fixture.Record(Source(School), Original(face: true));
        fixture.Record(source, Repost(face: true));
        Assert.NotNull(Assert.Single(fixture.Store.Snapshot().Items).Value.Registration);
        var originalPayload = fixture.Archive.ReadAcademicWorkflowState(Account).State;

        var projected = Assert.Single(fixture.Store.ProjectRepeatedAnnouncements(fixture.Store.Snapshot(), Groups).Items);
        Assert.Null(projected.Value.Registration);
        Assert.Equal(AcademicRepostProof.SameTextWithUnverifiedFace, Assert.Single(projected.PreviousValues!).RepostProof);
        Assert.Equal(originalPayload, fixture.Archive.ReadAcademicWorkflowState(Account).State);

        var withUserChoice = fixture.Store.Snapshot();
        withUserChoice = withUserChoice with { Items = [Assert.Single(withUserChoice.Items) with
            { Participation = AcademicParticipationDecision.Participating }] };
        var protectedItem = Assert.Single(fixture.Store.ProjectRepeatedAnnouncements(withUserChoice, Groups).Items);
        Assert.NotNull(protectedItem.Value.Registration);
        Assert.Equal(AcademicParticipationDecision.Participating, protectedItem.Participation);
        var scoped = Assert.Single(fixture.Store.ProjectRepeatedAnnouncements(fixture.Store.Snapshot(), new HashSet<string> { Class }).Items);
        Assert.False(Assert.Single(scoped.PreviousValues!).IsExactDuplicate);
    }

    private static AcademicSource Source(string group, bool nextDay = false) =>
        new(MessageIdentity.CreateStableNative(group, "announcement").MessageId, group, group == School ? "学院" : "班群",
            group == School ? Start : Start.AddMinutes(8).AddDays(nextDay ? 1 : 0));

    private static AcademicCandidate Candidate() => new(Title, AcademicItemKind.Event, "声学实验改至物理楼302",
        Date: new DateOnly(2026, 11, 26), Time: new TimeOnly(14, 0), Location: "物理楼302", DateRole: AcademicDateRole.Start);

    private static MessageElement[] Original(bool face) =>
        [new(0, MessageElementKind.Mention, "@全体成员", new Dictionary<string, string> { ["target_id"] = QqMention.All }),
         new(1, MessageElementKind.Text, " " + Body.Replace('\n', '\r') + (face ? "[玫瑰]" : ""))];

    private static MessageElement[] Repost(bool face) => face
        ? [new(0, MessageElementKind.Text, "@全体成员 " + Body),
            new(1, MessageElementKind.Unknown, "[未解析消息段]", new Dictionary<string, string> { ["segment_type"] = "face" })]
        : [new(0, MessageElementKind.Text, "@全体成员 " + Body)];

    private sealed class Fixture : IDisposable
    {
        private readonly byte[] _key = RandomNumberGenerator.GetBytes(32);
        private readonly string _path = Path.Combine(@"D:\QQ-AI-Assistant\Temp", $"academic-repost-{Guid.NewGuid():N}.db");
        private EncryptedMessageArchive? _archive;
        internal EncryptedMessageArchive Archive => _archive!;
        internal AcademicWorkflowStore Store { get; private set; } = null!;

        internal Fixture()
        {
            Reopen();
            Store.Enable([School, Class], Start);
        }

        internal void Reopen()
        {
            _archive?.Dispose();
            _archive = EncryptedMessageArchive.OpenForTests(_path, _key);
            _archive.BindAccount(Account);
            Store = new(_archive, Account);
        }

        internal AcademicItem AddFirst(bool archive, bool face)
        {
            var source = Source(School);
            if (archive) Record(source, Original(face));
            Process(source, Candidate());
            return Assert.Single(Store.Snapshot().Items);
        }

        internal void Process(AcademicSource source, AcademicCandidate candidate)
        {
            Assert.True(Store.Enqueue(source));
            Store.Apply(Assert.Single(Store.GetDueJobs(source.SentAtUtc, 1)), [candidate], source.SentAtUtc);
        }

        internal void ProcessOfficialBatch(AcademicSource source, IReadOnlyList<AcademicCandidate> candidates)
        {
            var now = source.SentAtUtc;
            Assert.True(Store.Enqueue(source));
            var job = Assert.Single(Store.BeginOfficialAttempts(Store.GetDueJobs(now, 1), now));
            var extraction = new AcademicExtractionResult { [source.MessageId] = candidates };
            var notices = new[] { new AcademicNotice(source, Body) };
            var run = AcademicProcessingLedgerBuilder.BuildSucceeded(AcademicProcessingRunMode.Official, now, now,
                source.GroupId, source.GroupName, "test-model", notices, extraction);
            Assert.Equal(source, Assert.Single(Store.ApplyOfficialBatch([(job, candidates)], now,
                new Dictionary<string, IReadOnlyList<AcademicItem>>(), notices, new([], extraction, Groups, [run]))));
        }

        internal void Record(AcademicSource source, IReadOnlyList<MessageElement> elements)
        {
            var sent = source.SentAtUtc;
            var message = new CanonicalMessage(MessageIdentity.CreateStableNative(source.GroupId, "announcement"),
                source.GroupId, source.GroupName, "72004", "发布者", sent, sent, sent, elements,
                new ConversationRef(Account, ConversationKind.Group, source.GroupId));
            var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(message.MessageId))).ToLowerInvariant();
            Archive.Ingest([new(message, new MessageObservation("academic-repost-" + message.MessageId, message.MessageId,
                MessageSourceType.NapCatRealtime, "synthetic", message.MessageId, hash, "synthetic/v1", "synthetic/1",
                new(sent.ToString("O", CultureInfo.InvariantCulture), SourceTimestampKind.Iso8601,
                    SourceTimeZoneStatus.ExplicitOffset, originalUtcOffsetMinutes: 0, fractionalSecondDigits: 7), [], sent))]);
        }

        public void Dispose()
        {
            _archive?.Dispose();
            CryptographicOperations.ZeroMemory(_key);
            foreach (var suffix in new[] { "", "-wal", "-shm", "-journal" }) File.Delete(_path + suffix);
        }
    }
}
