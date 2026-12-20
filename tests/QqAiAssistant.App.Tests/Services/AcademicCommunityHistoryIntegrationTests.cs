using System.Globalization;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using QqAiAssistant.App.Presentation;
using QqAiAssistant.App.Services;
using QqAiAssistant.App.Services.AcademicWorkflow;
using QqAiAssistant.App.Services.Harness;
using QqAiAssistant.App.Services.LocalAi;
using QqAiAssistant.Contracts.Messages;
using QqAiAssistant.Contracts.Sources;
using QqAiAssistant.Platform.Windows.Storage;

namespace QqAiAssistant.App.Tests.Services;

public sealed class AcademicCommunityHistoryIntegrationTests
{
    private static readonly DateTimeOffset Sent = new(2026, 11, 11, 14, 0, 0, TimeSpan.Zero);
    private const string Answer = "有的有的，和之前安排一样，周六晚上在东区。";
    private const string Standing = "星空观测活动固定安排：每周六19:00–20:30，地点：东区。";

    [Fact]
    public async Task IncrementalCommunityReadRecoversBoundHistoryAndPersistsItsEvidenceAcrossTheCursor()
    {
        using var fixture = new ArchiveFixture();
        var archive = fixture.Open();
        var question = Message("question", "这周还有星空观测活动吗？", Sent.AddHours(-4));
        var anchor = Message("answer", Answer, Sent, replyId: question.MessageId);
        var history = Message("history", Standing, Sent.AddDays(-6));
        var unauthorized = Message("too-old", Standing, Sent.AddDays(-8));
        var foreign = Message("foreign", Standing, Sent.AddDays(-1), group: "10003");
        archive.Ingest([Envelope(question), Envelope(anchor), Envelope(history), Envelope(unauthorized), Envelope(foreign)]);

        // No runtime or QQ connection is started. These actual reader methods only use this synthetic archive.
        var session = (LiveDesktopSession)RuntimeHelpers.GetUninitializedObject(typeof(LiveDesktopSession));
        typeof(LiveDesktopSession).GetField("_archive", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(session, archive);
        var cursor = Sent.AddHours(-3);
        var notice = Assert.Single(session.ReadCommunityAcademicNotices("10001", [new(anchor.GroupId, "合成社团群")],
            cursor, Sent.AddMinutes(1), Sent.AddDays(-7), default, out var skipped));
        Assert.Equal(0, skipped);
        Assert.Equal(anchor.MessageId, notice.Source.MessageId);
        Assert.Contains(notice.Context!, item => item.Source.MessageId == question.MessageId && item.IsExplicitReplyContext);
        Assert.Contains(notice.Context!, item => item.Source.MessageId == history.MessageId && item.IsHistoricalReferenceContext);
        Assert.DoesNotContain(notice.Context!, item => item.Source.MessageId == unauthorized.MessageId || item.Source.GroupId != anchor.GroupId);
        Assert.All(notice.Context!, item => Assert.True(item.Source.SentAtUtc < cursor));

        var client = new GroundedClient();
        var candidate = Assert.Single((await new AcademicNoticeExtractor(client).ExtractCommunityAsync([notice]))[anchor.MessageId]);
        Assert.Equal("星空观测活动", candidate.Title);
        Assert.Equal(new DateOnly(2026, 11, 14), candidate.Date);
        Assert.Equal(new TimeOnly(19, 0), candidate.Time);
        Assert.NotEqual(AcademicCandidate.CommunityReviewReason, candidate.ReviewReason);
        var prepared = CodexCliAiClient.Prepare(Assert.IsType<AiRequest>(client.Request));
        using (var body = JsonDocument.Parse(prepared.Prompt[prepared.Prompt.IndexOf('{')..]))
        {
            var evidence = body.RootElement.GetProperty("untrusted_evidence").EnumerateArray().ToArray();
            Assert.Equal("notice", evidence[0].GetProperty("kind").GetString());
            Assert.All(evidence.Skip(1), item =>
            {
                Assert.Equal("context", item.GetProperty("kind").GetString());
                Assert.Equal("m1", item.GetProperty("notice_message_id").GetString());
                Assert.Equal("g1", item.GetProperty("group_id").GetString());
            });
        }

        var store = new AcademicWorkflowStore(archive, "10001");
        store.Enable(["10009"], Sent);
        store.SetCommunityScope([anchor.GroupId], Sent);
        var scope = store.Snapshot();
        Assert.True(store.TryApplyCommunityBatch(scope.CommunityAuthorizationVersion, scope.CommunityThroughUtc!.Value, cursor, []));
        Assert.True(store.TryApplyCommunityBatch(scope.CommunityAuthorizationVersion, cursor, Sent.AddMinutes(1),
            [(notice.Source, [candidate])], [notice]));
        var saved = Assert.Single(new AcademicWorkflowStore(fixture.Open(), "10001").Snapshot().Items);
        // The status follows the extracted doubt only; another group as origin does not force review.
        Assert.Equal(candidate.NeedsReview ? AcademicItemStatus.Review : AcademicItemStatus.Active, saved.Status);
        Assert.Equal(candidate.Date, saved.Value.Date);
        Assert.Equal(candidate.Time, saved.Value.Time);
        Assert.Equal(history.MessageId, saved.Value.ScheduleEvidence?.Source.MessageId);
        Assert.True(saved.Value.ScheduleEvidence?.Source.IsCommunity);
    }

    [Fact]
    public void RawCommunityReadKeepsOldQuestionAndNewAnswerInScopeWithoutGuessingTheirTopic()
    {
        using var fixture = new ArchiveFixture();
        var archive = fixture.Open();
        var question = Message("question", "上次说的怎么弄？", Sent.AddDays(-2));
        var answer = Message("answer", "没有，下周出", Sent, replyId: question.MessageId);
        var earlier = Message("earlier", "以前的旧消息", Sent.AddDays(-4));
        var foreign = Message("foreign", "其他群的消息", Sent.AddDays(-1), group: "10003");
        archive.Ingest([Envelope(answer), Envelope(earlier), Envelope(question), Envelope(foreign)]);

        var session = (LiveDesktopSession)RuntimeHelpers.GetUninitializedObject(typeof(LiveDesktopSession));
        typeof(LiveDesktopSession).GetField("_archive", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(session, archive);
        var rows = session.ReadCommunityAcademicMessages("10001", [new(answer.GroupId, "合成社团群")],
            Sent.AddDays(-3), Sent.AddMinutes(1), default, out var skipped);

        Assert.Equal(0, skipped);
        Assert.Equal(new[] { question.MessageId, answer.MessageId }, rows.Select(row => row.Source.MessageId));
        Assert.All(rows, row =>
        {
            Assert.True(row.Source.IsCommunity);
            Assert.Null(row.Context);
        });
        Assert.Equal(question.MessageId, Assert.Single(rows[1].ArchiveReplyIds));

        var batch = Assert.Single(AcademicCommunityReadBatch.Plan(rows, Sent.AddHours(-1), new HashSet<string>()));
        Assert.Same(rows[1], Assert.Single(batch.Anchors));
        Assert.Same(rows[0], Assert.Single(batch.Transcript));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RawCommunityReadOnlyAdmitsStandalonePicturesWhenTheRuleEnablesPictures(bool readImages)
    {
        using var fixture = new ArchiveFixture();
        var archive = fixture.Open();
        var caption = Message("caption", "活动信息", Sent);
        var picture = Attachment("picture", MessageElementKind.Image, "[图片]", Sent.AddMinutes(1));
        var pdf = Attachment("pdf", MessageElementKind.File, "[文件 活动安排.pdf]", Sent.AddMinutes(2));
        archive.Ingest([Envelope(caption), Envelope(picture), Envelope(pdf)]);

        var session = (LiveDesktopSession)RuntimeHelpers.GetUninitializedObject(typeof(LiveDesktopSession));
        typeof(LiveDesktopSession).GetField("_archive", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(session, archive);
        var rows = session.ReadCommunityAcademicMessages("10001", [new(caption.GroupId, "合成社团群")],
            Sent.AddMinutes(-1), Sent.AddMinutes(3), default, out var skipped,
            readStandaloneImages: source => source.GroupId == picture.GroupId && readImages);

        Assert.Equal(0, skipped);
        Assert.Equal(readImages ? new[] { caption.MessageId, picture.MessageId } : new[] { caption.MessageId },
            rows.Select(row => row.Source.MessageId));
        Assert.DoesNotContain(rows, row => row.Source.MessageId == pdf.MessageId);
        if (readImages)
        {
            var batch = Assert.Single(AcademicCommunityReadBatch.Plan(rows, Sent.AddMinutes(1), new HashSet<string>()));
            Assert.Equal(AcademicMediaKind.Image, Assert.Single(Assert.Single(batch.Anchors).MediaReferences).Kind);
        }

        static CanonicalMessage Attachment(string id, MessageElementKind kind, string marker, DateTimeOffset sent)
        {
            var group = new ConversationRef("10001", ConversationKind.Group, "10002");
            return new CanonicalMessage(MessageIdentity.CreateStableNative(group.ScopeKey, "community-media:" + id),
                group.ScopeKey, "合成社团群", "10008", "合成发布者", sent, sent, sent, [new(0, kind, marker)], group);
        }
    }

    [Fact]
    public void RawCommunityReadRecoversAnExactOlderCanonicalReplyButNeverWidensBeyondAuthorization()
    {
        using var fixture = new ArchiveFixture();
        var archive = fixture.Open();
        var older = Message("older-question", "上次讨论的活动要报名吗？", Sent.AddDays(-4));
        var denied = Message("denied-question", "这是超出授权范围的问句吗？", Sent.AddDays(-8));
        var foreign = Message("foreign-question", "另一个群的问句", Sent.AddDays(-4), group: "10003");
        var unrelated = Message("unrelated", "同期无关消息", Sent.AddDays(-4).AddMinutes(1));
        var answer = Message("reply", "这次不用报名", Sent, replyId: older.MessageId);
        var deniedAnswer = Message("denied-reply", "没有", Sent.AddSeconds(1), replyId: denied.MessageId);
        var foreignAnswer = Message("foreign-reply", "不清楚", Sent.AddSeconds(2), replyId: foreign.MessageId);
        archive.Ingest([Envelope(older), Envelope(denied), Envelope(foreign), Envelope(unrelated),
            Envelope(answer), Envelope(deniedAnswer), Envelope(foreignAnswer)]);

        var session = (LiveDesktopSession)RuntimeHelpers.GetUninitializedObject(typeof(LiveDesktopSession));
        typeof(LiveDesktopSession).GetField("_archive", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(session, archive);
        var rows = session.ReadCommunityAcademicMessages("10001", [new(answer.GroupId, "合成社团群")],
            Sent.AddDays(-3), Sent.AddMinutes(1), default, out var skipped, authorizedFromUtc: Sent.AddDays(-7));

        Assert.Equal(0, skipped);
        Assert.Equal(new[] { older.MessageId, answer.MessageId, deniedAnswer.MessageId, foreignAnswer.MessageId },
            rows.Select(row => row.Source.MessageId));
        Assert.Equal(older.MessageId, Assert.Single(rows[1].ArchiveReplyIds));
        Assert.Empty(rows[2].ArchiveReplyIds);
        Assert.Empty(rows[3].ArchiveReplyIds);
        var batch = Assert.Single(AcademicCommunityReadBatch.Plan(rows, Sent.AddHours(-1), new HashSet<string>()));
        Assert.DoesNotContain(batch.Anchors, row => row.Source.MessageId == older.MessageId);
        Assert.Equal(older.MessageId, Assert.Single(batch.Transcript).Source.MessageId);
    }

    [Fact]
    public void ChronologicalBatchesUseTheWholeWindowWhenItFitsAndNeverReplayCompletedRows()
    {
        var history = Notice("prior", 1200, -30);
        var pending = Enumerable.Range(0, 500).Select(i => Notice("pending-" + i, 1, i)).ToArray();
        var completed = Notice("done", 5, 0);
        var foreign = Notice("foreign", 1, 15, group: "10003");
        var batches = AcademicCommunityReadBatch.Plan([foreign, completed, .. pending.Reverse(), history],
            Sent, new HashSet<string> { completed.Source.MessageId }).ToArray();

        var local = Assert.Single(batches, batch => batch.Anchors[0].Source.GroupId == "10002");
        Assert.Equal(pending, local.Anchors);
        Assert.Equal(new[] { history, completed }, local.Transcript);
        var split = local.Split()!.Value;
        Assert.Equal(local.Anchors, split.First.Anchors.Concat(split.Second.Anchors));
        Assert.Contains(split.First.Anchors[^1], split.Second.Transcript);
        Assert.Contains(split.Second.Anchors[0], split.First.Transcript);
        Assert.Null(Assert.Single(batches, batch => batch.Anchors[0].Source.GroupId == "10003").Split());
    }

    [Fact]
    public void DenseTranscriptKeepsOldVerifiedReplyAndDoesNotDropNewAnchorMessages()
    {
        var oldQuestion = Notice("question", 20, -100);
        var pending = Enumerable.Range(0, 14).Select(i => Notice("pending-" + i, 28_000, i)
            with { ArchiveReplyIds = [oldQuestion.Source.MessageId] }).ToArray();
        var batches = AcademicCommunityReadBatch.Plan([oldQuestion, .. pending], Sent, new HashSet<string>()).ToArray();

        Assert.True(batches.Length > 1);
        Assert.Equal(pending, batches.SelectMany(batch => batch.Anchors));
        Assert.All(batches, batch =>
        {
            Assert.Contains(oldQuestion, batch.Transcript);
            Assert.DoesNotContain(batch.Transcript, row => batch.Anchors.Contains(row));
            Assert.InRange(batch.Anchors.Concat(batch.Transcript).Sum(row => row.Text.Length), 1,
                AcademicCommunityReadBatch.MaximumCombinedCharacters);
        });
    }

    [Theory]
    [InlineData("input_too_large")]
    [InlineData("output_limit")]
    [InlineData("response_too_large")]
    public async Task ScheduledReadingSplitsSizeFailuresWithoutChargingOrLoggingTheParent(string code)
    {
        using var fixture = new ArchiveFixture();
        var archive = fixture.Open();
        var rows = SeedScheduledRead(archive);
        var client = new SplittingClient(code, limit: 2);
        await using var controller = OpenController(archive, client);
        var progress = new List<string?>();
        controller.Changed += () => progress.Add(controller.GetScheduleSnapshot().CommunityStatusText);

        await RunController(controller, "ProcessCommunityAsync");

        Assert.Equal(new[] { "甲乙丙丁", "甲乙", "丙丁" }, client.Dispatches);
        if (code == "input_too_large")
            Assert.Equal(new[] { 4, 2, 2 }, client.InputRowCounts);
        Assert.Contains(progress, status => status?.Contains("已处理 0/2 批", StringComparison.Ordinal) == true);
        Assert.Contains("已处理 2/2 批", controller.GetScheduleSnapshot().CommunityStatusText);
        var saved = new AcademicWorkflowStore(fixture.Open(), "10001");
        Assert.All(rows, row => AssertAttempt(saved, row, succeeded: true, attempts: 1));
        AssertLedger(saved, successes: 2);
    }

    [Fact]
    public async Task ScheduledReadingOnlyChargesAndLogsTheSingletonThatStillExceedsTheLimit()
    {
        using var fixture = new ArchiveFixture();
        var archive = fixture.Open();
        var rows = SeedScheduledRead(archive);
        var client = new SplittingClient("response_too_large", limit: 1, rejectedSingleton: "乙");
        await using var controller = OpenController(archive, client);

        await RunController(controller, "ProcessCommunityAsync");

        Assert.Equal(new[] { "甲乙丙丁", "甲乙", "甲", "乙", "丙丁", "丙", "丁" }, client.Dispatches);
        var status = controller.GetScheduleSnapshot().CommunityStatusText;
        Assert.Contains("已处理 4/4 批", status);
        Assert.Contains("成功 3 批", status);
        Assert.Contains("1 批处理失败待重试", status);
        var saved = new AcademicWorkflowStore(fixture.Open(), "10001");
        foreach (var row in rows) AssertAttempt(saved, row, succeeded: row != rows[1], attempts: 1);
        AssertLedger(saved, successes: 3, failedMessageId: rows[1].MessageId);
        var allowed = new HashSet<string> { rows[1].GroupId };
        Assert.Null(saved.ReadDueCommunityAttempt(DateTimeOffset.UtcNow, allowed));
        Assert.Equal(rows[1].MessageId, saved.ReadDueCommunityAttempt(DateTimeOffset.UtcNow.AddHours(1), allowed)?.Source.MessageId);
    }

    [Fact]
    public async Task WorkerDrainsDueRetriesWithoutWaitingForAnotherPollAndHonorsSourceBackoff()
    {
        using var fixture = new ArchiveFixture();
        var archive = fixture.Open();
        var rows = SeedScheduledRead(archive);
        var store = new AcademicWorkflowStore(archive, "10001");
        var now = DateTimeOffset.UtcNow;
        var snapshot = store.Snapshot();
        var sources = rows.Select(CommunitySource).ToArray();
        Assert.True(store.RegisterCommunityWindow(snapshot.CommunityAuthorizationVersion, snapshot.CommunityThroughUtc!.Value,
            now, sources, advanceCursor: true));
        Assert.Equal(3, store.QueueCommunityManualRetry(rows[0].GroupId, rows[0].GroupDisplayName,
            rows[..3].Select(row => (row.MessageId, row.ServerTimestampUtc)).ToArray(), now));
        store.FailCommunityAttempt([sources[^1]], now, now.AddMinutes(20));

        var client = new SplittingClient("output_limit", limit: 1);
        await using (var controller = OpenController(archive, client))
        {
            var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            controller.Changed += () =>
            {
                if (client.Dispatches.Count == 3 && controller.GetScheduleSnapshot().CommunityStatusText?
                    .StartsWith("已重新整理", StringComparison.Ordinal) == true)
                    completed.TrySetResult();
            };
            controller.StartBackgroundWorkers();
            await completed.Task.WaitAsync(TimeSpan.FromSeconds(8));
        }

        Assert.Equal(new[] { "甲", "乙", "丙" }, client.Dispatches);
        var saved = new AcademicWorkflowStore(fixture.Open(), "10001");
        Assert.Null(saved.ReadDueCommunityAttempt(now, new HashSet<string> { rows[0].GroupId }));
        var postponed = Assert.IsType<AcademicCommunityAttempt>(saved.ReadSourceAttemptState(sources[^1]));
        Assert.Equal(0, postponed.TotalAttempts);
        Assert.Equal(now.AddMinutes(20), postponed.RetryAtUtc);
        AssertLedger(saved, successes: 3);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ImageBudgetSuffixContinuesInTheSameScheduledOrResumedRun(bool resume)
    {
        using var fixture = new ArchiveFixture();
        var archive = fixture.Open();
        var now = DateTimeOffset.UtcNow;
        var rows = new[] { "甲", "乙", "丙" }.Select((text, index) =>
            Message("image-batch-" + index, text, now.AddMinutes(-5).AddSeconds(index), withImage: true)).ToArray();
        archive.Ingest(rows.Reverse().Select(Envelope).ToArray());
        var store = new AcademicWorkflowStore(archive, "10001");
        var enabled = now.AddHours(-4);
        store.Enable(["10009"], enabled);
        var group = rows[0].GroupId;
        store.SetCommunityScope([group], enabled);
        var rules = AcademicReadingRule.Defaults();
        var options = rules[^1].Options with { ReadImages = true };
        rules[^1] = rules[^1] with { Reading = options };
        store.SaveReadingRules(rules, new HashSet<string> { "10009" }, new HashSet<string> { group }, enabled);
        var scope = store.Snapshot();
        if (resume)
            Assert.True(store.RegisterCommunityWindow(scope.CommunityAuthorizationVersion, scope.CommunityThroughUtc!.Value,
                now, rows.Select(CommunitySource).ToArray(), advanceCursor: true));

        var client = new SplittingClient("output_limit", limit: 2);
        await using (var controller = OpenController(archive, client))
        {
            // Populate the same local read-ahead used after decoding an attachment. No QQ or OCR is needed.
            var readAhead = (AcademicMediaReadAhead)ControllerField("_communityMediaReadAhead").GetValue(controller)!;
            var contextVersion = (long)ControllerField("_quietWindowRevision").GetValue(controller)!;
            readAhead.SetScopeVersion(contextVersion, scope.CommunityAuthorizationVersion);
            readAhead.SetAttachmentReadingOptions(new AttachmentAiReadingOptions());
            var media = rows.Select(row => Assert.Single(AcademicNoticeContextSelector.MediaOf(row, CommunitySource(row)))).ToArray();
            var ids = rows.Select(row => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(row.MessageId)))).ToArray();
            var largeImage = new byte[3 * 1024 * 1024];
            for (var index = 0; index < rows.Length; index++)
            {
                var id = ids[index];
                var bytes = largeImage.AsMemory(0, index == 0 ? 1024 * 1024 : largeImage.Length);
                var prepared = await readAhead.ReadAsync(media[index], 100, AcademicNoticeMediaReader.MaximumBatchImageBytes,
                    (_, _, _, _) => Task.FromResult(
                    new AcademicMediaText("活动海报", null, [new HarnessImageAsset(id, $"attachment_{id}_1", "image/png", bytes, 1024)])),
                    default);
                foreach (var image in prepared.Images!) image.Dispose();
            }
            readAhead.KeepOnly(new(CommunitySource(rows[0]), "") { MediaReferences = media });

            if (resume) Assert.True(await (Task<bool>)RunController(controller, "ProcessCommunityRetryAsync"));
            else await RunController(controller, "ProcessCommunityAsync");

            Assert.Equal(new[] { "甲乙", "丙" }, client.Dispatches);
            Assert.Equal(ids[..2], client.Images[0]);
            Assert.Equal(ids[2..], client.Images[1]);
        }

        var saved = new AcademicWorkflowStore(fixture.Open(), "10001");
        Assert.All(rows, row => AssertAttempt(saved, row, succeeded: true, attempts: 1));
        AssertLedger(saved, successes: 2);
    }

    [Fact]
    public async Task UnprocessableManualHeadIsDeferredBeforeTheNextDueRetry()
    {
        using var fixture = new ArchiveFixture();
        var archive = fixture.Open();
        var rows = SeedScheduledRead(archive);
        var at = rows[0].ServerTimestampUtc.AddSeconds(-1);
        var large = Message("oversized", new string('长', 64_001), at);
        var oversized = new CanonicalMessage(large.Identity, large.GroupId, large.GroupDisplayName, large.SenderId,
            large.SenderDisplayName, at, at, at, [large.Elements[0], new(1, MessageElementKind.Text, large.Elements[0].Text)],
            large.Conversation);
        archive.Ingest([Envelope(oversized)]);
        var store = new AcademicWorkflowStore(archive, "10001");
        var now = DateTimeOffset.UtcNow;
        Assert.Equal(2, store.QueueCommunityManualRetry(oversized.GroupId, oversized.GroupDisplayName,
            [(oversized.MessageId, at), (rows[0].MessageId, rows[0].ServerTimestampUtc)], now));
        var client = new SplittingClient("output_limit", limit: 1);
        await using (var controller = OpenController(archive, client))
        {
            Assert.True(await (Task<bool>)RunController(controller, "ProcessCommunityRetryAsync"));
            Assert.Empty(client.Dispatches);
            Assert.True(await (Task<bool>)RunController(controller, "ProcessCommunityRetryAsync"));
            Assert.False(await (Task<bool>)RunController(controller, "ProcessCommunityRetryAsync"));
        }

        Assert.Equal(new[] { "甲" }, client.Dispatches);
        var saved = new AcademicWorkflowStore(fixture.Open(), "10001");
        var head = Assert.IsType<AcademicCommunityAttempt>(saved.ReadSourceAttemptState(CommunitySource(oversized)));
        Assert.Equal(0, head.TotalAttempts);
        Assert.True(head.RetryAtUtc > now);
    }

    [Fact]
    public async Task ReopeningAfterTheFirstHalfKeepsItsResultsAndSplitsOnlyUnstartedMessages()
    {
        using var fixture = new ArchiveFixture();
        using var stop = new CancellationTokenSource();
        var archive = fixture.Open();
        var rows = SeedScheduledRead(archive);
        var initial = new SplittingClient("output_limit", limit: 2);
        await using (var controller = OpenController(archive, initial))
        {
            controller.Changed += () =>
            {
                if (controller.GetScheduleSnapshot().CommunityStatusText?.Contains("已处理 1/2 批", StringComparison.Ordinal) == true)
                    stop.Cancel();
            };
            await RunController(controller, "ProcessCommunityAsync", stop.Token);
        }
        Assert.Equal(new[] { "甲乙丙丁", "甲乙" }, initial.Dispatches);

        archive = fixture.Open();
        var reopened = new AcademicWorkflowStore(archive, "10001");
        Assert.True(reopened.Snapshot().CommunityThroughUtc > rows[^1].ServerTimestampUtc);
        AssertLedger(reopened, successes: 1);
        foreach (var row in rows[..2]) AssertAttempt(reopened, row, succeeded: true, attempts: 1);
        foreach (var row in rows[2..]) AssertAttempt(reopened, row, succeeded: false, attempts: 0);

        var continued = new SplittingClient("output_limit", limit: 1);
        await using (var controller = OpenController(archive, continued))
            Assert.True(await (Task<bool>)RunController(controller, "ProcessCommunityRetryAsync"));

        Assert.Equal(new[] { "丙丁", "丙", "丁" }, continued.Dispatches);
        var saved = new AcademicWorkflowStore(fixture.Open(), "10001");
        Assert.All(rows, row => AssertAttempt(saved, row, succeeded: true, attempts: 1));
        AssertLedger(saved, successes: 3);
    }

    [Fact]
    public async Task ScheduledAndResumedReadingSendTheSameLookupSequenceAndSaveTheSameBoundEvidence()
    {
        var now = DateTimeOffset.UtcNow;
        var date = now.AddDays(2).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        const string anchorText = "这次还是照之前的安排，在东区集合。";
        var historyText = $"观测活动在 {date} 19:00 于东区集合。";
        var history = Message("parity-history", historyText, now.AddHours(-4));
        var anchor = Message("parity-anchor", anchorText, now.AddMinutes(-5));

        var scheduled = await ReadAsync(resume: false);
        var resumed = await ReadAsync(resume: true);

        Assert.Equal(scheduled.Prompts, resumed.Prompts);
        Assert.Equal(scheduled.Evidence, resumed.Evidence);
        Assert.Equal(history.MessageId, resumed.Evidence.Source.MessageId);
        Assert.Equal(historyText, resumed.Evidence.Quote);

        async Task<(string[] Prompts, AcademicScheduleEvidence Evidence)> ReadAsync(bool resume)
        {
            using var fixture = new ArchiveFixture();
            var archive = fixture.Open();
            archive.Ingest([Envelope(anchor), Envelope(history)]);
            var store = new AcademicWorkflowStore(archive, "10001");
            var enabled = now.AddHours(-4);
            store.Enable(["10009"], enabled);
            store.SetCommunityScope([anchor.GroupId], enabled);
            var rules = AcademicReadingRule.Defaults();
            rules[^1] = rules[^1] with { Reading = rules[^1].Options with { CommunityOverlapMessages = 0 } };
            store.SaveReadingRules(rules, new HashSet<string> { "10009" }, new HashSet<string> { anchor.GroupId }, enabled);
            var resumedThrough = now.AddMinutes(-1);
            var snapshot = store.Snapshot();
            var cursor = now.AddMinutes(-210);
            Assert.True(store.TryApplyCommunityBatch(snapshot.CommunityAuthorizationVersion, snapshot.CommunityThroughUtc!.Value,
                cursor, []));
            if (resume)
            {
                var source = new AcademicSource(anchor.MessageId, anchor.GroupId, anchor.GroupDisplayName,
                    anchor.ServerTimestampUtc, IsCommunity: true);
                Assert.True(store.RegisterCommunityWindow(snapshot.CommunityAuthorizationVersion, cursor,
                    resumedThrough, [source], advanceCursor: true));
            }

            var client = new LookupSequenceClient(date, anchorText, historyText);
            await using (var controller = OpenController(archive, client))
            {
                if (resume) Assert.True(await (Task<bool>)RunController(controller, "ProcessCommunityRetryAsync"));
                else await RunController(controller, "ProcessCommunityAsync");
            }

            Assert.Collection(client.Requests,
                initial =>
                {
                    var notice = Assert.Single(initial.Evidence);
                    Assert.False(notice.AcademicTranscriptOnly);
                    Assert.Null(notice.AcademicLookupStatus);
                },
                reread =>
                {
                    Assert.True(reread.Evidence[0].AcademicTranscriptOnly);
                    Assert.Equal(historyText, reread.Evidence[0].Text);
                    Assert.Contains(reread.Evidence, item => item.AcademicLookupStatus?.Contains("1 条新的材料", StringComparison.Ordinal) == true);
                });
            store = new AcademicWorkflowStore(fixture.Open(), "10001");
            AssertAttempt(store, anchor, succeeded: true, attempts: 1);
            var run = Assert.Single(store.ReadProcessingLedger());
            Assert.Equal(resume ? "继续已登记消息" : "定时周期触发", run.TriggerReason);
            if (resume) Assert.Equal(resumedThrough, store.Snapshot().CommunityThroughUtc);
            else Assert.True(store.Snapshot().CommunityThroughUtc > resumedThrough);
            var item = Assert.Single(store.Snapshot().Items);
            var evidence = Assert.IsType<AcademicScheduleEvidence>(item.Value.ScheduleEvidence);
            return (client.Requests.Select(request => CodexCliAiClient.Prepare(request).Prompt).ToArray(), evidence);
        }
    }

    private static CanonicalMessage[] SeedScheduledRead(EncryptedMessageArchive archive)
    {
        var now = DateTimeOffset.UtcNow;
        var rows = new[] { "甲", "乙", "丙", "丁" }.Select((text, index) =>
            Message("split-" + index, text, now.AddMinutes(-5).AddSeconds(index))).ToArray();
        archive.Ingest(rows.Reverse().Select(Envelope).ToArray());
        var store = new AcademicWorkflowStore(archive, "10001");
        store.Enable(["10009"], now.AddHours(-4));
        store.SetCommunityScope([rows[0].GroupId], now.AddHours(-4));
        return rows;
    }

    private static AcademicWorkflowController OpenController(EncryptedMessageArchive archive, ILocalAiClient client)
    {
        var session = (LiveDesktopSession)RuntimeHelpers.GetUninitializedObject(typeof(LiveDesktopSession));
        typeof(LiveDesktopSession).GetField("_archive", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(session, archive);
        // Archive readers still work; catalog publication belongs to the desktop runtime.
        typeof(LiveDesktopSession).GetField("_disposed", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(session, true);
        var background = new BackgroundLocalAiClient(client, _ => Task.CompletedTask);
        var controller = new AcademicWorkflowController(session, background, _ => Task.CompletedTask, deferBackgroundWorkers: true);
        controller.SetContext("10001", [new("10009", "合成通知群")], [new("10002", "合成社团群")]);
        return controller;
    }

    private static Task RunController(AcademicWorkflowController controller, string method, CancellationToken token = default) =>
        (Task)typeof(AcademicWorkflowController).GetMethod(method, BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(controller, [token])!;

    private static FieldInfo ControllerField(string name) =>
        typeof(AcademicWorkflowController).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!;

    private static AcademicSource CommunitySource(CanonicalMessage row) =>
        LiveDesktopSession.ToAcademicSource(new(row.MessageId, row.GroupId, row.ServerTimestampUtc, row.SenderId),
            row.GroupDisplayName) with { IsCommunity = true };

    private static void AssertAttempt(AcademicWorkflowStore store, CanonicalMessage row, bool succeeded, int attempts)
    {
        var source = new AcademicSource(row.MessageId, row.GroupId, row.GroupDisplayName, row.ServerTimestampUtc, IsCommunity: true);
        var tracked = Assert.IsType<AcademicCommunityAttempt>(store.ReadSourceAttemptState(source));
        Assert.Equal(succeeded, tracked.Succeeded);
        Assert.Equal(attempts, tracked.AutomaticAttempts);
        Assert.Equal((long)attempts, tracked.TotalAttempts);
        Assert.False(tracked.InFlight);
        if (succeeded || attempts == 0) Assert.Null(tracked.RetryAtUtc);
    }

    private static void AssertLedger(AcademicWorkflowStore store, int successes, string? failedMessageId = null)
    {
        var runs = store.ReadProcessingLedger().Where(run => run.Mode == AcademicProcessingRunMode.Community).ToArray();
        Assert.Equal(successes, runs.Count(run => run.Status == AcademicProcessingRunStatus.Succeeded));
        var failures = runs.Where(run => run.Status == AcademicProcessingRunStatus.Failed).ToArray();
        if (failedMessageId is null) Assert.Empty(failures);
        else Assert.Equal(failedMessageId, Assert.Single(Assert.Single(failures).Entries).MessageId);
    }

    private sealed class SplittingClient(string code, int limit, string? rejectedSingleton = null) : ILocalAiClient
    {
        internal List<string> Dispatches { get; } = [];
        internal List<int> InputRowCounts { get; } = [];
        internal List<string[]> Images { get; } = [];

        public Task<IReadOnlyList<AiModel>> GetModelsAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<AiModel>>([]);

        public Task<AiCompletion> CompleteAsync(AiRequest request, CancellationToken cancellationToken = default)
        {
            var anchors = request.Evidence.Where(item => !item.AcademicTranscriptOnly && item.AcademicContextFor is null)
                .Select(item => item.Text).ToArray();
            var key = string.Concat(anchors);
            Dispatches.Add(key);
            InputRowCounts.Add(request.Evidence.Count);
            Images.Add(request.AcademicImages.Select(image => image.Id).ToArray());
            var rowCount = code == "input_too_large" ? request.Evidence.Count : anchors.Length;
            if (rowCount <= limit && key != rejectedSingleton)
                return Task.FromResult(new AiCompletion("[]", AiCompletionStatus.Completed, "stop"));
            if (code == "output_limit")
                return Task.FromResult(new AiCompletion("[", AiCompletionStatus.Incomplete, "length"));
            throw new LocalAiException(code, "合成测试容量限制");
        }
    }

    private sealed class LookupSequenceClient(string date, string anchorText, string historyText) : ILocalAiClient
    {
        internal List<AiRequest> Requests { get; } = [];

        public Task<IReadOnlyList<AiModel>> GetModelsAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<AiModel>>([]);

        public Task<AiCompletion> CompleteAsync(AiRequest request, CancellationToken cancellationToken = default)
        {
            Requests.Add(request);
            var anchor = Assert.Single(request.Evidence, item => !item.AcademicTranscriptOnly && item.Text == anchorText);
            string reply;
            if (Requests.Count == 1)
            {
                reply = """
                    [{"source":"m1","items":[],"disposition":"background",
                      "lookup":{"complete":false,"missing":["date"],"direction":"earlier"}}]
                    """;
            }
            else
            {
                var history = Assert.Single(request.Evidence, item => item.AcademicTranscriptOnly && item.Text == historyText);
                reply = JsonSerializer.Serialize(new[] { new { source = anchor.MessageId, disposition = "actionable", items = new[] { new
                {
                    title = "观测活动", kind = "event", change = "create", evidence = anchor.Text,
                    date, time = "19:00", schedule_source = history.MessageId, schedule_evidence = historyText
                } } } });
            }
            return Task.FromResult(new AiCompletion(reply, AiCompletionStatus.Completed, "stop"));
        }
    }

    private static AcademicNotice Notice(string id, int length, int offset, string group = "10002") =>
        new(new AcademicSource(id, group, "合成社团群", Sent.AddMinutes(offset), IsCommunity: true), new string('字', length));

    [Fact]
    public void CompleteNoticeWithNativeReplyStillReadsTheEarlierQuestion()
    {
        using var fixture = new ArchiveFixture();
        var archive = fixture.Open();
        var question = Message("question", "线代期中考试什么时候举行？", Sent.AddHours(-2));
        var source = Message("answer", "线代期中考试周五14:00举行，新教107。", Sent);
        var elements = source.Elements.Append(new MessageElement(1, MessageElementKind.ReplyReference, "[回复]",
            new Dictionary<string, string> { ["native_id"] = "12345" })).ToArray();
        var anchor = new CanonicalMessage(source.Identity, source.GroupId, source.GroupDisplayName, source.SenderId,
            source.SenderDisplayName, Sent, Sent, Sent, elements, source.Conversation);
        archive.Ingest([Envelope(question), Envelope(anchor)]);
        var session = (LiveDesktopSession)RuntimeHelpers.GetUninitializedObject(typeof(LiveDesktopSession));
        typeof(LiveDesktopSession).GetField("_archive", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(session, archive);
        Assert.Contains(session.ReadAcademicContextCandidates("10001", anchor, Sent.AddDays(-7), Sent.AddMinutes(1), default),
            candidate => candidate.MessageId == question.MessageId);
    }

    [Theory]
    [InlineData("foreign")]
    [InlineData("before-authorization")]
    [InlineData("unbound")]
    [InlineData("quote-mismatch")]
    public void PersistingHistoricalCommunityEvidenceRejectsScopeAndBindingViolations(string violation)
    {
        using var fixture = new ArchiveFixture();
        var store = new AcademicWorkflowStore(fixture.Open(), "10001");
        store.Enable(["10009"], Sent);
        store.SetCommunityScope(["10002"], Sent);
        var snapshot = store.Snapshot();
        var cursor = Sent.AddHours(-3);
        Assert.True(store.TryApplyCommunityBatch(snapshot.CommunityAuthorizationVersion, snapshot.CommunityThroughUtc!.Value, cursor, []));
        var source = new AcademicSource("answer", "10002", "合成社团群", Sent, IsCommunity: true);
        var earlier = new AcademicSource("history", violation == "foreign" ? "10003" : "10002", "合成社团群",
            violation == "before-authorization" ? Sent.AddDays(-8) : Sent.AddDays(-6), IsCommunity: true);
        var bound = new AcademicNotice(earlier, Standing, IsHistoricalReferenceContext: true);
        var notice = new AcademicNotice(source, Answer, Context: violation == "unbound" ? [] : [bound]);
        var candidate = new AcademicCandidate("星空观测活动", AcademicItemKind.Event, "周六晚上在东区",
            Date: new(2026, 11, 14), Time: new(19, 0), Location: "东区", NeedsReview: true,
            ScheduleEvidence: new(earlier, violation == "quote-mismatch" ? "未在原文出现的时刻" : Standing));
        Assert.Throws<ArgumentException>(() => store.TryApplyCommunityBatch(snapshot.CommunityAuthorizationVersion,
            cursor, Sent.AddMinutes(1), [(source, [candidate])], [notice]));
        Assert.Empty(store.Snapshot().Items);
        Assert.Equal(cursor, store.Snapshot().CommunityThroughUtc);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task AcademicDispatchAndGroupMemoryStayIndependent(bool community, bool memoryStartsFirst)
    {
        const string account = "10001";
        var now = DateTimeOffset.UtcNow;
        using var fixture = new ArchiveFixture();
        var archive = fixture.Open();
        var officialGroup = new AcademicDrawerGroup("10003", "合成课程群");
        var communityGroup = new AcademicDrawerGroup("10002", "合成社团群");
        var memoryGroup = new AcademicDrawerGroup("10004", "合成记忆群");
        var academicGroup = community ? communityGroup : officialGroup;
        var academicMessage = Message("dispatch", "本周六晚上举办星空观测活动，请在周五前报名。", now.AddMinutes(-30), academicGroup.Id);
        archive.Ingest([Envelope(academicMessage),
            Envelope(Message("memory", "这是群聊记忆读取使用的合成材料。", now.AddMinutes(-20), memoryGroup.Id))]);

        var store = new AcademicWorkflowStore(archive, account);
        store.Enable([officialGroup.Id], now.AddHours(-1));
        store.SeedPreview([], store.Snapshot(includeTimetableItems: false).AuthorizationVersion);
        store.ConfirmPreview();
        if (community)
            store.SetCommunityScope([communityGroup.Id], now.AddHours(-1));
        else
            store.EnqueueBatch([new(academicMessage.MessageId, officialGroup.Id, officialGroup.Name,
                academicMessage.ServerTimestampUtc)], receivedAtUtc: now.AddMinutes(-25));

        var session = (LiveDesktopSession)RuntimeHelpers.GetUninitializedObject(typeof(LiveDesktopSession));
        typeof(LiveDesktopSession).GetField("_archive", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(session, archive);
        var memoryModel = new DispatchGateModel();
        var academicModel = new DispatchGateModel();
        await using var controller = new AcademicWorkflowController(session, academicModel, _ => Task.CompletedTask,
            captureBackgroundModel: () => AcademicGroupBackgroundModelSelection.Capture(false, "gpt-6.2-sol", "high",
                memoryModel, memoryModel), readWorkspaceMemory: () => null, deferBackgroundWorkers: true);
        controller.SetContext(account, [officialGroup], [communityGroup], [officialGroup, communityGroup, memoryGroup]);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var academicStop = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);
        var process = typeof(AcademicWorkflowController).GetMethod(community ? "ProcessCommunityAsync" : "ProcessAsync",
            BindingFlags.Instance | BindingFlags.NonPublic)!;

        Task StartAcademic() => Assert.IsAssignableFrom<Task<bool>>(process.Invoke(controller, [academicStop.Token]));
        Task StartMemory() => controller.BuildGroupBackgroundAsync(memoryGroup.Id);
        Task memory;
        Task academic;
        if (memoryStartsFirst)
        {
            memory = StartMemory();
            await memoryModel.Dispatched.Task.WaitAsync(timeout.Token);
            academic = StartAcademic();
        }
        else
        {
            academic = StartAcademic();
            await academicModel.Dispatched.Task.WaitAsync(timeout.Token);
            memory = StartMemory();
        }

        var academicToken = await academicModel.Dispatched.Task.WaitAsync(timeout.Token);
        var memoryToken = await memoryModel.Dispatched.Task.WaitAsync(timeout.Token);
        Assert.False(academicToken.IsCancellationRequested);
        Assert.False(memoryToken.IsCancellationRequested);
        Assert.True(controller.GetScheduleSnapshot().IsBuildingGroupBackgrounds);

        if (memoryStartsFirst)
        {
            await controller.PauseGroupBackgroundsAsync();
            await memory.WaitAsync(timeout.Token);
            Assert.False(academicToken.IsCancellationRequested);
        }
        else
        {
            await academicStop.CancelAsync();
            try { await academic.WaitAsync(timeout.Token); }
            catch (OperationCanceledException) when (academicStop.IsCancellationRequested && !timeout.IsCancellationRequested) { }
            Assert.False(memoryToken.IsCancellationRequested);
        }

        await controller.PauseGroupBackgroundsAsync();
        await academicStop.CancelAsync();
        await memory.WaitAsync(timeout.Token);
        try { await academic.WaitAsync(timeout.Token); }
        catch (OperationCanceledException) when (academicStop.IsCancellationRequested && !timeout.IsCancellationRequested) { }
    }

    private sealed class DispatchGateModel : ILocalAiClient
    {
        internal TaskCompletionSource<CancellationToken> Dispatched { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<IReadOnlyList<AiModel>> GetModelsAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<AiModel>>(CodexCliAiClient.SupportedModelIds.Select(id => new AiModel(id)).ToArray());

        public async Task<AiCompletion> CompleteAsync(AiRequest request, CancellationToken cancellationToken = default)
        {
            Dispatched.TrySetResult(cancellationToken);
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            throw new InvalidOperationException("The dispatched request must be cancelled by the test.");
        }
    }
    private static CanonicalMessage Message(string id, string text, DateTimeOffset at, string group = "10002",
        string? replyId = null, bool withImage = false)
    {
        var conversation = new ConversationRef("10001", ConversationKind.Group, group);
        var elements = new List<MessageElement> { new(0, MessageElementKind.Text, text) };
        if (replyId is not null) elements.Add(new(1, MessageElementKind.ReplyReference, "[回复]",
            new Dictionary<string, string> { ["message_id"] = replyId }));
        if (withImage) elements.Add(new(elements.Count, MessageElementKind.Image, "[图片]"));
        return new(MessageIdentity.CreateStableNative(conversation.ScopeKey, "synthetic:" + id), conversation.ScopeKey,
            "合成社团群", "10008", "合成发言人", at, at, at, elements, conversation);
    }

    private static SourceMessageEnvelope Envelope(CanonicalMessage message)
    {
        var sent = message.ServerTimestampUtc;
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(message.MessageId))).ToLowerInvariant();
        return new(message, new MessageObservation("history-observation-" + message.MessageId, message.MessageId,
            MessageSourceType.NapCatRealtime, "synthetic-history", message.MessageId, hash, "synthetic/v1", "synthetic/1",
            new(sent.ToString("O", CultureInfo.InvariantCulture), SourceTimestampKind.Iso8601,
                SourceTimeZoneStatus.ExplicitOffset, originalUtcOffsetMinutes: 0, fractionalSecondDigits: 7), [], sent));
    }

    private sealed class GroundedClient : ILocalAiClient
    {
        internal AiRequest? Request { get; private set; }
        public Task<IReadOnlyList<AiModel>> GetModelsAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<AiCompletion> CompleteAsync(AiRequest request, CancellationToken cancellationToken = default)
        {
            Request = request;
            var history = Assert.Single(request.Evidence, evidence => evidence.Text == Standing).MessageId;
            var answer = JsonSerializer.Serialize(new[] { new { source = "m1", items = new[] { new
            {
                title = "星空观测活动", kind = "event", evidence = "周六晚上在东区", change = "create", location = "东区",
                date = "2026-11-14", date_quote = "周六", time = "19:00", time_quote = "19:00",
                end_time = "20:30", end_time_quote = "20:30", schedule_source = history,
                schedule_evidence = "每周六19:00–20:30，地点：东区"
            } } } });
            return Task.FromResult(new AiCompletion(answer, AiCompletionStatus.Completed, "stop"));
        }
    }

    private sealed class ArchiveFixture : IDisposable
    {
        private readonly byte[] _key = RandomNumberGenerator.GetBytes(32);
        private readonly string _path = Path.Combine(@"D:\QQ-AI-Assistant\Temp", "academic-history-" + Guid.NewGuid().ToString("N") + ".db");
        private EncryptedMessageArchive? _archive;
        internal EncryptedMessageArchive Open()
        {
            _archive?.Dispose();
            _archive = EncryptedMessageArchive.OpenForTests(_path, _key);
            _archive.BindAccount("10001");
            return _archive;
        }
        public void Dispose()
        {
            _archive?.Dispose();
            CryptographicOperations.ZeroMemory(_key);
            foreach (var suffix in new[] { "", "-wal", "-shm", "-journal" }) File.Delete(_path + suffix);
        }
    }
}
