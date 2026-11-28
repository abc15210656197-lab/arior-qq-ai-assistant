using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using QqAiAssistant.App.Presentation;
using QqAiAssistant.App.Services.AcademicWorkflow;
using QqAiAssistant.Platform.Windows.Storage;

namespace QqAiAssistant.App.Tests.Presentation;

public sealed class AcademicDrawerUpdateHistoryTests
{
    private static readonly DateTimeOffset Start = new(2026, 11, 25, 0, 0, 0, TimeSpan.Zero);
    private static readonly AcademicSource Original = Source(0);

    [Fact]
    public void SevenLegacySupplementsKeepTheirOwnVersionsAcrossAnOldStorageOrderAndSharedChangeTime()
    {
        var initial = Value(0);
        var firstRecheck = Value(1);
        var supplemented = Value(2) with
        {
            Registration = new("青年工作坊", new(new(2026, 12, 1), new(14, 0), new(15, 0), "教学楼", null,
                new(Original, "第一场活动")))
        };
        var latest = Value(3);
        var stored = Item(latest,
            Update(supplemented, 7, 9),
            new(initial, Original, Start.AddHours(1)), new(firstRecheck, Original, Start.AddHours(2)),
            Update(supplemented, 1, 3), Update(supplemented, 2, 4),
            Update(supplemented, 4, 5), Update(supplemented, 3, 5),
            Update(supplemented, 5, 6), Update(supplemented, 6, 7));
        // Persistence round-trips collection members into distinct backing instances.
        stored = JsonSerializer.Deserialize<AcademicItem>(JsonSerializer.Serialize(stored))!;

        var versions = AcademicCardUpdates.VersionsFor(stored);

        Assert.Equal(8, versions.Count);
        Assert.Equal(8, versions.Select(version => version.Key).Distinct().Count());
        Assert.Equal(Enumerable.Range(0, 8).Reverse(), versions.Select(version => int.Parse(version.Source!.MessageId)));
        Assert.Same(versions[0], Assert.Single(versions, version => version.IsLatest));
        Assert.Equal(latest.Title, versions[0].Snapshot?.Title);
        Assert.All(versions.Skip(1).Take(6), version =>
        {
            Assert.Equal(supplemented.Title, version.Snapshot?.Title);
            Assert.Equal("教学楼", Assert.Single(version.Snapshot!.Sessions).Location);
        });
        Assert.Same(versions[^1], Assert.Single(versions, version => version.IsOriginal));
        Assert.Equal(initial.Title, versions[^1].Snapshot?.Title);

        var updates = AcademicCardUpdates.ForItem(stored);
        Assert.Equal(7, updates.Count);
        Assert.All(updates, update =>
        {
            Assert.True(update.HasSnapshot);
            Assert.Null(update.SnapshotUnavailableMessage);
            Assert.NotEqual(update.CurrentEvidence.Quote, update.Summary);
            Assert.Contains(versions, version => version.Key == update.VersionKey);
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void LaterManualEditOrAppendedRecheckIsABoundaryForALegacyVersion(bool legacyAppend)
    {
        var supplement = Update(Value(0), 1, 1);
        var result = Value(1);
        var laterEdit = new AcademicRevision(result, null, Start.AddHours(2));
        var stored = Item(Value(2), legacyAppend ? [supplement, laterEdit] : [laterEdit, supplement]);

        var update = Assert.Single(AcademicCardUpdates.ForItem(stored));

        Assert.Equal(result.Title, update.Snapshot?.Title);
        Assert.NotEqual(stored.Value.Title, update.Snapshot?.Title);
    }

    [Fact]
    public void AnAmbiguousLegacyChangeTimeWithholdsOnlyAffectedVersions()
    {
        var initial = Value(0);
        var older = Update(initial, 1, 1);
        var ambiguous = Update(Value(1), 2, 3);
        var recheck = new AcademicRevision(Value(2), Original, ambiguous.ChangedAtUtc);
        var newest = Update(Value(3), 3, 6);
        var item = Item(Value(4), newest, ambiguous, older, recheck);

        var updates = AcademicCardUpdates.ForItem(item);

        Assert.True(updates[0].HasSnapshot);
        Assert.False(updates[1].HasSnapshot);
        Assert.NotNull(updates[1].SnapshotUnavailableMessage);
        Assert.False(updates[2].HasSnapshot);
        Assert.True(AcademicCardUpdates.VersionsFor(item)[^1].IsOriginal);
    }

    [Fact]
    public void SourcePublicationAndAppliedVersionRemainPairedWhenDeliveryIsOutOfOrder()
    {
        var first = Update(Value(0), message: 2, applied: 1) with { ResultValue = Value(1) };
        var second = Update(Value(1), message: 1, applied: 2) with { ResultValue = Value(2) };
        var item = Item(Value(3), second, first);

        var versions = AcademicCardUpdates.VersionsFor(item);

        Assert.Equal(Source(2).SentAtUtc, versions[0].PublishedAt);
        Assert.Equal(Value(1), versions[0].Value);
        Assert.False(versions[0].IsLatest);
        Assert.Equal(Source(1).SentAtUtc, versions[1].PublishedAt);
        Assert.Equal(Value(2), versions[1].Value);
        Assert.True(versions[1].IsLatest);
    }

    [Fact]
    public void SavedNoticesGiveTheirOwnHeadingsAndEvidenceToHistoricalCards()
    {
        const string eventTitle = "科研体验营";
        const string firstChange = "新增二维码，可扫码查询入选结果";
        const string secondChange = "补充现场签到要求";
        const string latestChange = "补充材料提交方式";
        var value = Value(0) with { Title = eventTitle, SubjectEvidence = new(Original, eventTitle) };
        var first = Update(value, message: 1, applied: 1) with { ChangeDescription = firstChange, ResultValue = value };
        var second = Update(value, message: 2, applied: 2);
        second = second with
        {
            FollowUp = second.FollowUp! with { Summary = $"  {secondChange}\r\n备注留在原文" },
            ResultValue = value
        };
        var latest = Update(value, message: 3, applied: 3) with { ChangeDescription = latestChange, ResultValue = value };
        var current = new AcademicDrawer.AcademicDrawerRow(Item(value, latest, second, first), null);

        Assert.Equal(eventTitle, current.CardTitle);
        Assert.Equal(latestChange, Assert.Single(Assert.Single(current.UpdateTimeline, entry => entry.IsCurrent).ChangeLines));
        var snapshots = current.UpdateTimeline.Where(entry => entry.ShowsSnapshot)
            .Select(entry => AcademicDrawer.CreateHistoricalVersionRow(current, entry.Version, entry.Changes)!).ToArray();
        Assert.Equal(new[] { secondChange, firstChange, eventTitle }, snapshots.Select(row => row.CardTitle));
        Assert.All(snapshots, snapshot => Assert.Equal(eventTitle, snapshot.Item.Value.Title));
        Assert.Equal(new[] { Source(2), Source(1), Original }, snapshots.Select(row => Assert.Single(row.TitleEvidenceBadge!.Excerpts).Source));
        Assert.Equal(Source(1), Assert.Single(snapshots[1].TitleEvidenceBadge!.Excerpts).Source);
    }

    [Theory]
    [InlineData(true, "地点 教学楼 → 活动室")]
    [InlineData(false, "科研体验营")]
    public void AHistoricalHeadingUsesASpecificFieldChangeOrFallsBackToTheEventName(bool relocated, string expected)
    {
        var value = Value(0) with { Title = "科研体验营", Location = "教学楼" };
        var edited = value with { Location = relocated ? "活动室" : value.Location, Details = "请提前到场" };
        var earlier = Update(value, message: 1, applied: 1);
        earlier = earlier with { ResultValue = edited, FollowUp = earlier.FollowUp! with { Summary = null } };
        var latest = Update(edited, message: 2, applied: 2) with { ResultValue = edited };
        var current = new AcademicDrawer.AcademicDrawerRow(Item(edited, latest, earlier), null);
        var entry = Assert.Single(current.UpdateTimeline, entry => entry.Version.Source == Source(1));

        var snapshot = AcademicDrawer.CreateHistoricalVersionRow(current, entry.Version, entry.Changes)!;

        Assert.Equal(expected, snapshot.CardTitle);
    }

    [Fact]
    public void ExactForwardingsPointToTheirMatchedNoticeWithoutChangingTheTimeline()
    {
        var initial = Value(0) with { Location = "教学楼" };
        var relocated = initial with { Location = "活动室" };
        var firstUpdate = Update(initial, message: 1, applied: 1);
        var supplement = Update(relocated, message: 3, applied: 3);
        var betweenUpdates = ExactRepeat(relocated, message: 2, applied: 4);
        var newestNotice = ExactRepeat(relocated, message: 4, applied: 5);
        var item = Item(relocated, newestNotice, betweenUpdates, supplement, firstUpdate);

        var versions = AcademicCardUpdates.VersionsFor(item);
        var (updates, repeats) = AcademicDrawer.AcademicDrawerRow.BuildTimeline(versions, Start.AddHours(3));

        Assert.Equal(new[] { Source(3), Source(1), Original }, updates.Select(entry => entry.Version.Source));
        var current = Assert.Single(updates, entry => entry.IsCurrent);
        Assert.Equal(AcademicChangeKind.Supplement, current.Kind);
        Assert.Equal("整理后的补充 3", Assert.Single(current.ChangeLines));
        Assert.Equal("地点 教学楼 → 活动室", Assert.Single(updates[1].ChangeLines));
        Assert.All(updates, update => Assert.False(update.IsUnseen));
        Assert.Equal(new[] { Source(4), Source(2) }, repeats.Select(entry => entry.OriginalSource));
        var earlierMessage = Assert.Single(updates[^1].OriginalEvidenceBadge.Excerpts);
        Assert.All(repeats, repeat =>
        {
            Assert.Equal($"与 {earlierMessage.Heading} 的消息一字不差", repeat.RepeatOf);
            Assert.Equal(Original, repeat.Version.ExactDuplicateOf);
            Assert.Equal(initial.Evidence, Assert.Single(repeat.OriginalEvidenceBadge.Excerpts).Quote);
            Assert.Null(repeat.Version.Snapshot);
            Assert.False(repeat.IsCurrent);
            Assert.False(repeat.IsUnseen);
        });
    }

    [Fact]
    public void A_picture_only_update_keeps_its_own_source_available_in_the_original_popup()
    {
        var newSource = Source(1);
        var version = new AcademicCardVersion("picture", null, newSource, null, false, false, new(newSource, ""));
        var entry = new AcademicTimelineEntry(version, [new(AcademicChangeKind.Supplement, "群里新增二维码")]);

        var excerpt = Assert.Single(entry.OriginalEvidenceBadge.Excerpts);

        Assert.Equal(newSource, excerpt.Source);
        Assert.True(excerpt.CanOpenOriginal);
        Assert.Equal("没有可显示的文字摘录。", excerpt.DisplayQuote);
    }

    [Fact]
    public void ExactForwardingAloneKeepsTheOriginalAsTheCurrentNotice()
    {
        var originalValue = Value(0);
        var duplicate = ExactRepeat(originalValue, message: 1, applied: 1);
        var item = Item(originalValue, duplicate) with { Sources = [Source(1), Original] };
        var row = new AcademicDrawer.AcademicDrawerRow(item, null);

        Assert.Equal(Original, Assert.Single(AcademicCardUpdates.ContentSources(item)));
        Assert.Equal(Original, AcademicDrawer.PublicationSource(item));
        Assert.Equal(Original.SentAtUtc, AcademicDrawer.DisplaySentTime(item));
        Assert.Equal(Original, row.LatestVersion?.Source);
        Assert.Null(row.LatestVersionSentAtLabel);
        Assert.Null(row.LatestVersionShortTime);
        Assert.True(row.HasUpdateTimeline);
        var original = Assert.Single(row.UpdateTimeline);
        Assert.Equal(AcademicChangeKind.FirstNotice, original.Kind);
        Assert.True(original.IsCurrent);
        Assert.Equal(Source(1), Assert.Single(row.RepeatedUpdates).OriginalSource);
        Assert.False(row.HasUnseenUpdates);
    }

    [Fact]
    public void AForwardingWithARestrictedMatchKeepsOnlyItsOwnVisibleOriginal()
    {
        var value = Value(0);
        var duplicate = ExactRepeat(value, message: 1, applied: 1) with
        {
            ExactDuplicateOf = null,
            IsDuplicateMatchRestricted = true
        };
        var item = Item(value, duplicate) with { Sources = [Source(1)], IsUpdateHistoryRestricted = true };
        var row = new AcademicDrawer.AcademicDrawerRow(item, null);

        Assert.Empty(row.UpdateTimeline);
        Assert.Null(row.LatestVersion);
        var repeat = Assert.Single(row.RepeatedUpdates);
        Assert.Equal("与较早的通知一字不差", repeat.RepeatOf);
        Assert.Equal(Source(1), repeat.OriginalSource);
        Assert.Null(repeat.Version.ExactDuplicateOf);
    }

    [Fact]
    public void FullHistoryLimitDoesNotClaimThatTheOldestRemainingUpdateWasTheOriginal()
    {
        var history = Enumerable.Range(1, AcademicWorkflowStore.MaximumRevisionsPerItem)
            .Reverse().Select(index => Update(Value(index - 1), index + 1, index + 1)).ToArray();

        Assert.DoesNotContain(AcademicCardUpdates.VersionsFor(Item(Value(50), history)), version => version.IsOriginal);
    }

    [Fact]
    public void AuthorizedStoreSnapshotDropsResultValuesAndSummaryContainingHiddenGroupMaterial()
    {
        const string account = "10001";
        var file = Path.Combine(@"D:\QQ-AI-Assistant\Temp", $"arior-card-history-{Guid.NewGuid():N}.db");
        try
        {
            using var archive = EncryptedMessageArchive.OpenForTests(file, RandomNumberGenerator.GetBytes(32));
            archive.BindAccount(account);
            var store = new AcademicWorkflowStore(archive, account);
            var hidden = Source(2) with { GroupId = "30002" };
            var result = Value(1) with { Location = "隐藏场地", LocationEvidence = new(hidden, "隐藏场地") };
            var revision = Update(Value(0), 1, 2) with { ResultValue = result };
            var both = new HashSet<string>([Original.GroupId, hidden.GroupId], StringComparer.Ordinal);
            store.Enable(both, Start);
            var (payload, _) = archive.ReadAcademicWorkflowState(account);
            var state = JsonNode.Parse(payload!)!.AsObject();
            state["Items"] = JsonSerializer.SerializeToNode(new[] { Item(Value(2), revision) });
            archive.WriteAcademicWorkflowState(account, payload, state.ToJsonString(), [], []);
            var reopened = new AcademicWorkflowStore(archive, account);

            var full = Assert.Single(reopened.Snapshot(false, both).Items);
            Assert.Equal("隐藏场地", Assert.Single(AcademicCardUpdates.ForItem(full)).Snapshot?.Location);

            var allowed = new HashSet<string>([Original.GroupId], StringComparer.Ordinal);
            var restricted = Assert.Single(reopened.Snapshot(false, allowed).Items);
            Assert.Null(Assert.Single(restricted.PreviousValues!).ResultValue);
            var update = Assert.Single(AcademicCardUpdates.ForItem(restricted));
            Assert.False(update.HasSnapshot);
            Assert.NotEqual(revision.FollowUp!.Summary, update.Summary);
            Assert.NotEqual(update.CurrentEvidence.Quote, update.Summary);
            Assert.Equal(Source(1), update.CurrentEvidence.Source);
            Assert.DoesNotContain(AcademicCardUpdates.VersionsFor(restricted), version => version.IsOriginal);
        }
        finally
        {
            File.Delete(file);
        }
    }

    private static AcademicSource Source(int id) => new(id.ToString(System.Globalization.CultureInfo.InvariantCulture),
        "30001", "工作坊群", Start.AddMinutes(id));

    private static AcademicCandidate Value(int version) => new($"工作坊第 {version} 版", AcademicItemKind.Task, "报名通知",
        Date: new(2026, 11, 28), Time: new(16, 0), Details: $"第 {version} 版的报名说明");

    private static AcademicRevision Update(AcademicCandidate prior, int message, int applied) =>
        new(prior, Original, Start.AddHours(applied))
        {
            FollowUp = new(new(Original, "原始通知"), new(Source(message), $"原消息 {message}"), $"整理后的补充 {message}", null)
        };

    private static AcademicRevision ExactRepeat(AcademicCandidate value, int message, int applied) =>
        new(value, Source(message), Start.AddHours(applied))
        {
            FollowUp = new(null, new(Source(message), value.Evidence), null, null),
            ExactDuplicateOf = Original,
            ResultValue = value
        };

    private static AcademicItem Item(AcademicCandidate current, params AcademicRevision[] history) => new("workshop", current,
        AcademicItemStatus.Active, [Original, .. history.Where(revision => revision.FollowUp is not null)
            .Select(revision => revision.FollowUp!.Current.Source)], PreviousValues: history);
}
