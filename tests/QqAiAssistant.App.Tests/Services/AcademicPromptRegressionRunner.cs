using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using QqAiAssistant.App.Services;
using QqAiAssistant.App.Services.AcademicWorkflow;
using QqAiAssistant.App.Services.LocalAi;
using QqAiAssistant.Platform.Windows.Storage;

namespace QqAiAssistant.App.Tests.Services;

// The regression set format is documented in tests/Fixtures/AcademicPromptRegression (drafts in D:\Temp\qqdiag\regression-format.md).
// Every case is synthetic. The runner feeds each batch through the real extractor and store, then compares the cards.

internal sealed record RegressionCase(
    string Id, string? Category, string? Origin, RegressionProfile? Profile,
    RegressionRule[]? LearnedRules, RegressionRule[]? RejectRules, RegressionCardSpec[]? SavedItems,
    RegressionBatch[] Batches, RegressionExpect? ExpectFinal, string? Grading);

internal sealed record RegressionProfile(string? Cohort, string? College, string? Gender, string? Class, string[]? Courses);

internal sealed record RegressionRule(string Id, string? Group, string Text);

internal sealed record RegressionLink(string Url, string? Title, string? Text, bool Reachable = true);

internal sealed record RegressionMessage(string Id, string Group, string? GroupKind, string? Sender, string? SenderId,
    DateTimeOffset At, string Text, string? ReplyTo, RegressionLink[]? Links);

internal sealed record RegressionAction(string Type, string Ref, string? Session);

internal sealed record RegressionBatch(DateTimeOffset At, RegressionMessage[] Messages, RegressionExpect? Expect,
    RegressionAction[]? Actions);

internal sealed record RegressionExpect(RegressionCardSpec[]? Cards, string[]? MustNot, RegressionCalendarSpec[]? Calendar);

internal sealed record RegressionSessionSpec(string? Name, string? Date, string? Time, string? EndTime, string? Location);

internal sealed record RegressionCalendarSpec(string Ref, string? Session, string? Date, string? Time);

internal sealed record RegressionCardSpec(string Ref, string? Disposition, string? Change, string? Kind, string? Date,
    string? Time, string? DateRole, string? Location, string? Status, int? HistoryCount,
    RegressionSessionSpec[]? Sessions, int? SessionCount, string? SourceText, string? SourceGroup, string? Title,
    string? EndTime = null, bool NoDate = false);

internal sealed record RegressionCheck(string Scope, string? Ref, string Field, string? Expected, string? Actual, string Verdict,
    string? Note = null);

internal sealed record RegressionCardSnapshot(string Id, string? Ref, string Title, string Kind, string? Date, string? Time,
    string? EndTime, string? DateRole, string? Location, string Status, int HistoryCount, string? Details, string? CardText,
    string? ReviewReason, string? UnrelatedReason, RegressionSessionSpec[] Sessions, string[] SourceMessageIds)
{
    public RegressionHistory[] History { get; init; } = [];
    public string? Disposition { get; init; }
    public int PendingScheduleCount { get; init; }
}

internal sealed record RegressionHistory(string Title, string? Date, string? Time, string? Location,
    string? Details, string? SourceId, DateTimeOffset ChangedAtUtc, bool DuplicateSource);

internal sealed record RegressionBatchResult(int Index, DateTimeOffset At, string[] RawReplyPaths, string[] ExtractionFailures,
    string[] ActionNotes, RegressionCardSnapshot[] Cards, RegressionCalendarSpec[] Calendar, RegressionCheck[] Checks);

internal sealed record RegressionCaseResult(string Id, string? Category, string Verdict, string? Grading, string[] MustNot,
    RegressionBatchResult[] Batches, RegressionCardSnapshot[] FinalCards, RegressionCheck[] FinalChecks,
    long InputTokens, long CachedInputTokens, long OutputTokens, int ModelCalls, string? InfraError);

internal sealed record RegressionRunOptions(string ModelId, string ReasoningEffort, bool ReviewSchedules, string OutputDirectory, bool UseOfficialClock = false);

internal static class RegressionCaseReader
{
    internal static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        PropertyNameCaseInsensitive = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        WriteIndented = true
    };

    /// <summary>Format problems that make a case unusable: duplicate ids, empty batches, messages sent after their batch.</summary>
    internal static IReadOnlyList<string> Validate(IReadOnlyList<RegressionCase> cases)
    {
        var problems = new List<string>();
        foreach (var duplicate in cases.GroupBy(testCase => testCase.Id, StringComparer.Ordinal).Where(group => group.Count() > 1))
            problems.Add($"{duplicate.Key}: id 重复");
        foreach (var testCase in cases)
        {
            if (testCase.Batches is not { Length: > 0 }) { problems.Add($"{testCase.Id}: 没有 batches"); continue; }
            if (string.IsNullOrWhiteSpace(testCase.Origin)) problems.Add($"{testCase.Id}: 缺 origin");
            var messageIds = new HashSet<string>(StringComparer.Ordinal);
            DateTimeOffset? previous = null;
            foreach (var (batch, index) in testCase.Batches.Select((batch, index) => (batch, index + 1)))
            {
                if (previous is { } last && batch.At < last) problems.Add($"{testCase.Id} 第{index}批: 批次时间早于上一批");
                previous = batch.At;
                foreach (var message in batch.Messages ?? [])
                {
                    if (!messageIds.Add(message.Id)) problems.Add($"{testCase.Id}: 消息 id {message.Id} 重复");
                    if (message.At > batch.At) problems.Add($"{testCase.Id} 第{index}批: 消息 {message.Id} 晚于批次时间");
                    if (message.ReplyTo is { } reply && !messageIds.Contains(reply)) problems.Add($"{testCase.Id}: {message.Id} 回复的 {reply} 不在此前消息里");
                    if (message.GroupKind is not (null or "official" or "community")) problems.Add($"{testCase.Id}: group_kind {message.GroupKind} 无效");
                }
                foreach (var card in batch.Expect?.Cards ?? [])
                    if (card.Disposition is not (null or "card" or "unrelated" or "background" or "review"))
                        problems.Add($"{testCase.Id} 第{index}批: disposition {card.Disposition} 无效");
                foreach (var action in batch.Actions ?? [])
                    if (action.Type is not ("participate" or "choose_session" or "place_on_calendar"))
                        problems.Add($"{testCase.Id} 第{index}批: 动作 {action.Type} 无效");
            }
        }
        return problems;
    }

    internal static IReadOnlyList<RegressionCase> ReadLines(string text) =>
        text.Split('\n').Select(line => line.Trim()).Where(line => line.Length != 0 && !line.StartsWith("//", StringComparison.Ordinal))
            .Select(line => JsonSerializer.Deserialize<RegressionCase>(line, Options)
                ?? throw new InvalidDataException("Empty regression case line."))
            .ToArray();
}

/// <summary>
/// Runs synthetic regression cases through the real academic extractor and workflow store, batch by batch, and compares
/// the resulting cards with each case's expectations. Model output is saved verbatim; nothing here reads a real archive.
/// </summary>
internal sealed class AcademicPromptRegressionRunner(Func<ILocalAiClient> createClient, RegressionRunOptions options)
{
    private const string Account = "20269999";
    private static readonly TimeSpan Beijing = TimeSpan.FromHours(8);

    internal async Task<RegressionCaseResult> RunCaseAsync(RegressionCase testCase, CancellationToken token)
    {
        var raw = Path.Combine(options.OutputDirectory, "raw");
        Directory.CreateDirectory(raw);
        var recorder = new RecordingClient(createClient(), raw, testCase.Id);
        var dbPath = Path.Combine(options.OutputDirectory, $"store-{testCase.Id}-{Guid.NewGuid():N}.db");
        try
        {
            using var archive = EncryptedMessageArchive.OpenForTests(dbPath, RandomNumberGenerator.GetBytes(32));
            archive.BindAccount(Account);
            var result = await new CaseRun(testCase, archive, recorder, options).RunAsync(token).ConfigureAwait(false);
            return result with
            {
                InputTokens = recorder.InputTokens, CachedInputTokens = recorder.CachedInputTokens,
                OutputTokens = recorder.OutputTokens, ModelCalls = recorder.Calls
            };
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            return new(testCase.Id, testCase.Category, "error", testCase.Grading, testCase.ExpectFinal?.MustNot ?? [], [], [], [],
                recorder.InputTokens, recorder.CachedInputTokens, recorder.OutputTokens, recorder.Calls,
                $"{error.GetType().Name}: {error.Message}");
        }
        finally
        {
            foreach (var suffix in new[] { "", "-wal", "-shm" })
                try { File.Delete(dbPath + suffix); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    internal static async Task WriteReportAsync(string directory, IReadOnlyList<RegressionCaseResult> results,
        RegressionRunOptions options, CancellationToken token)
    {
        Directory.CreateDirectory(directory);
        var summary = new
        {
            model = options.ModelId, effort = options.ReasoningEffort, review_schedules = options.ReviewSchedules,
            official_clock = options.UseOfficialClock,
            generated_at = DateTimeOffset.Now, total = results.Count,
            passed = results.Count(result => result.Verdict == "pass"),
            failed = results.Count(result => result.Verdict == "fail"),
            needs_review = results.Count(result => result.Verdict == "manual"),
            errors = results.Count(result => result.Verdict == "error"),
            cases = results
        };
        await File.WriteAllTextAsync(Path.Combine(directory, "result.json"),
            JsonSerializer.Serialize(summary, RegressionCaseReader.Options), Encoding.UTF8, token).ConfigureAwait(false);
        await File.WriteAllTextAsync(Path.Combine(directory, "report.md"), BuildMarkdown(results, options), Encoding.UTF8, token)
            .ConfigureAwait(false);
    }

    internal static string BuildMarkdown(IReadOnlyList<RegressionCaseResult> results, RegressionRunOptions options)
    {
        var text = new StringBuilder();
        text.AppendLine("# 学业整理回归测试结果").AppendLine();
        text.AppendLine(CultureInfo.InvariantCulture, $"模型 {options.ModelId} · 思考 {options.ReasoningEffort} · 独立复核 {(options.ReviewSchedules ? "开" : "关")}");
        text.AppendLine(CultureInfo.InvariantCulture,
            $"共 {results.Count} 题：通过 {results.Count(r => r.Verdict == "pass")}，失败 {results.Count(r => r.Verdict == "fail")}，" +
            $"待人工 {results.Count(r => r.Verdict == "manual")}，运行出错 {results.Count(r => r.Verdict == "error")}。").AppendLine();
        text.AppendLine("结论说明：通过＝自动检查全过且没有待人工项；待人工＝自动检查全过，但有 must_not、正文或无法模拟的步骤要人看；失败＝至少一项自动检查不符。").AppendLine();
        text.AppendLine("| 题号 | 类别 | 结论 | 失败点 | 待人工 |").AppendLine("|---|---|---|---|---|");
        foreach (var result in results)
        {
            var checks = result.Batches.SelectMany(batch => batch.Checks).Concat(result.FinalChecks).ToArray();
            var failed = result.InfraError ?? string.Join("；", checks.Where(check => check.Verdict == "fail")
                .Select(check => $"{check.Scope} {check.Ref} {check.Field}：应为 {check.Expected ?? "—"}，实际 {check.Actual ?? "—"}"));
            var manual = string.Join("；", checks.Where(check => check.Verdict == "manual").Select(check => $"{check.Scope} {check.Field}"));
            text.AppendLine(CultureInfo.InvariantCulture,
                $"| {result.Id} | {result.Category} | {Label(result.Verdict)} | {Cell(failed)} | {Cell(manual)} |");
        }
        text.AppendLine().AppendLine("## 每题最终卡片").AppendLine();
        foreach (var result in results)
        {
            text.AppendLine(CultureInfo.InvariantCulture, $"### {result.Id}（{Label(result.Verdict)}）");
            if (result.Grading is { Length: > 0 } grading) text.AppendLine(CultureInfo.InvariantCulture, $"判分：{grading}");
            foreach (var card in result.FinalCards)
                text.AppendLine(
                    $"- [{card.Ref ?? "未对应"}] {card.Title} · {card.Kind} · {card.Date} {card.Time} · {card.DateRole} · {card.Location} · {card.Status} · 更新记录 {card.HistoryCount}" +
                    (card.Sessions.Length == 0 ? "" : $" · 场次 {card.Sessions.Length}") +
                    (card.UnrelatedReason is { } reason ? $" · 无关理由：{reason}" : "") +
                    (card.ReviewReason is { } review ? $" · 待核对：{review}" : ""));
            foreach (var note in result.Batches.SelectMany(batch => batch.ActionNotes.Concat(batch.ExtractionFailures)))
                text.AppendLine(CultureInfo.InvariantCulture, $"- 备注：{note}");
            text.AppendLine();
        }
        return text.ToString();

        static string Label(string verdict) => verdict switch
        {
            "pass" => "通过", "fail" => "失败", "manual" => "待人工", _ => "运行出错"
        };

        static string Cell(string value) => value.Replace("|", "／", StringComparison.Ordinal).Replace("\n", " ", StringComparison.Ordinal);
    }

    private sealed class CaseRun(RegressionCase testCase, EncryptedMessageArchive archive, RecordingClient client,
        RegressionRunOptions options)
    {
        private readonly AcademicWorkflowStore _store = new(archive, Account);
        private readonly Dictionary<string, string> _groupIds = new(StringComparer.Ordinal);
        private readonly HashSet<string> _community = new(StringComparer.Ordinal);
        private readonly Dictionary<string, string> _rejectRuleIds = new(StringComparer.Ordinal);
        private readonly Dictionary<string, string> _refs = new(StringComparer.Ordinal);
        private readonly List<RegressionMessage> _arrived = [];
        private readonly Dictionary<string, AcademicSource> _sources = new(StringComparer.Ordinal);
        private AcademicProfile _profile = null!;
        private string _workspaceMemory = "";
        private Dictionary<string, AcademicLearnedMemory> _learned = new(StringComparer.Ordinal);

        internal async Task<RegressionCaseResult> RunAsync(CancellationToken token)
        {
            Setup();
            var pages = testCase.Batches.SelectMany(batch => batch.Messages).SelectMany(message => message.Links ?? [])
                .GroupBy(link => link.Url, StringComparer.Ordinal).ToDictionary(group => group.Key, group => group.First(), StringComparer.Ordinal);
            using var http = new HttpClient(new PageHandler(pages));
            var materials = new AcademicNoticeMaterialReader(new PublicWebService(http), (_, _) => Task.FromResult<string?>(null));
            var extractor = new AcademicNoticeExtractor(client, materials, reviewSchedules: options.ReviewSchedules);

            var plan = options.UseOfficialClock
                ? LocalPromptReplayClock.Rebatch(testCase.Batches, _groupIds)
                : testCase.Batches;
            var batches = new List<RegressionBatchResult>();
            for (var index = 0; index < plan.Length; index++)
            {
                token.ThrowIfCancellationRequested();
                var batch = plan[index];
                client.Label = $"b{index + 1}";
                var before = _store.Snapshot().Items.ToDictionary(item => item.Id, StringComparer.Ordinal);
                var failures = await ProcessBatchAsync(extractor, batch, token).ConfigureAwait(false);
                var after = _store.Snapshot();
                var newIds = after.Items.Where(item => !before.ContainsKey(item.Id)).Select(item => item.Id).ToHashSet(StringComparer.Ordinal);
                var checks = new List<RegressionCheck>();
                var scope = $"第{index + 1}批";
                AssignRefs(batch.Expect?.Cards ?? [], after, batch.Messages);
                var actionNotes = RunActions(batch.Actions ?? [], scope, checks);
                after = _store.Snapshot();
                CompareCards(scope, batch.Expect?.Cards ?? [], after, before, newIds, batch.Messages, checks);
                CompareCalendar(scope, batch.Expect?.Calendar, after, checks);
                foreach (var rule in batch.Expect?.MustNot ?? [])
                    checks.Add(MustNotCheck(scope, rule, after));
                batches.Add(new(index + 1, batch.At, client.TakeBatchPaths(), failures, actionNotes, Snapshot(after),
                    CalendarOf(after), checks.ToArray()));
            }

            var final = _store.Snapshot();
            var finalChecks = new List<RegressionCheck>();
            if (testCase.ExpectFinal is { } expectFinal)
            {
                AssignRefs(expectFinal.Cards ?? [], final, []);
                CompareCards("最终", expectFinal.Cards ?? [], final, null, new HashSet<string>(StringComparer.Ordinal), [], finalChecks);
                CompareCalendar("最终", expectFinal.Calendar, final, finalChecks);
                foreach (var rule in expectFinal.MustNot ?? []) finalChecks.Add(MustNotCheck("最终", rule, final));
            }
            if (!string.IsNullOrWhiteSpace(testCase.Grading))
                finalChecks.Add(new("最终", null, "grading", testCase.Grading, null, "manual", "判分口径由人工确认"));

            if (!batches.Any(b => b.Checks.Length != 0) && !finalChecks.Any(c => c.Field != "grading"))
                finalChecks.Add(new("最终", null, "unchecked", "至少一项可核实的检查", null, "manual", "没有可判定的条件"));
            var all = batches.SelectMany(batch => batch.Checks).Concat(finalChecks).ToArray();
            // A missing response is not evidence that the message was correctly ignored.
            var errors = batches.SelectMany(b => b.ExtractionFailures).ToArray();
            var verdict = errors.Length > 0 ? "error" :
                all.Any(check => check.Verdict == "fail") ? "fail" :
                all.Any(check => check.Verdict == "manual" && check.Field != "grading") ? "manual" : "pass";
            return new(testCase.Id, testCase.Category, verdict, testCase.Grading,
                testCase.Batches.SelectMany(batch => batch.Expect?.MustNot ?? []).Concat(testCase.ExpectFinal?.MustNot ?? []).ToArray(),
                batches.ToArray(), Snapshot(final), finalChecks.ToArray(), 0, 0, 0, 0,
                errors.Length == 0 ? null : string.Join("；", errors));
        }

        private void Setup()
        {
            var messages = testCase.Batches.SelectMany(batch => batch.Messages).ToArray();
            foreach (var message in messages)
            {
                if (_groupIds.ContainsKey(message.Group)) continue;
                var community = string.Equals(message.GroupKind, "community", StringComparison.OrdinalIgnoreCase);
                // Live group ids are digits only, for ordinary groups too.
                var id = ((community ? 92000 : 91000) + _groupIds.Count + 1).ToString(CultureInfo.InvariantCulture);
                _groupIds[message.Group] = id;
                if (community) _community.Add(id);
            }
            foreach (var saved in testCase.SavedItems ?? [])
                if (saved.SourceGroup is { } group && !_groupIds.ContainsKey(group))
                    _groupIds[group] = (91000 + _groupIds.Count + 1).ToString(CultureInfo.InvariantCulture);

            var earliest = messages.Select(message => message.At).DefaultIfEmpty(testCase.Batches[0].At).Min().AddDays(-20);
            var official = _groupIds.Values.Where(id => !_community.Contains(id)).ToArray();
            // The workflow is enabled through official groups; a case with only ordinary groups gets one unused official group.
            _store.Enable(official.Length == 0 ? ["90999"] : official, earliest.ToUniversalTime());
            if (_community.Count != 0)
                _store.SetCommunityScope(_community.ToArray(), earliest.AddDays(7).ToUniversalTime());

            var profile = testCase.Profile ?? new RegressionProfile(null, null, null, null, null);
            _profile = new AcademicProfile(null, "某大学", profile.College, profile.Cohort, profile.Class,
                (profile.Courses ?? []).Select(course => new AcademicProfileCourse(course)).ToArray(), Gender: profile.Gender,
                IsCourseListComplete: profile.Courses is { Length: > 0 });
            _workspaceMemory = "# 个人背景\n" +
                $"- {profile.Cohort} 本科生，{profile.Gender}生，{profile.College}，{profile.Class}。\n" +
                $"- 本学期在修课程：{string.Join("、", profile.Courses ?? [])}。\n";

            foreach (var rule in testCase.RejectRules ?? [])
                _rejectRuleIds[rule.Id] = _store.AddManualRejectRule(rule.Text, earliest.ToUniversalTime()).Id;
            _learned = (testCase.LearnedRules ?? []).Where(rule => rule.Group is { } group && _groupIds.ContainsKey(group))
                .ToDictionary(rule => rule.Id, rule => new AcademicLearnedMemory(rule.Id, rule.Text.Length > 40 ? rule.Text[..40] : rule.Text,
                    rule.Text, "relevance_rule", [], [_groupIds[rule.Group!]], earliest.ToUniversalTime()), StringComparer.Ordinal);

            var savedIndex = 0;
            foreach (var saved in testCase.SavedItems ?? [])
            {
                var group = saved.SourceGroup ?? _groupIds.Keys.First();
                var at = earliest.AddDays(10).AddMinutes(savedIndex);
                var source = new AcademicSource($"saved-{++savedIndex}", _groupIds[group], group, at.ToUniversalTime(),
                    PublisherKey: PublisherKey("saved"));
                _store.Enqueue(source);
                var job = _store.GetDueJobs(at.ToUniversalTime(), 64).Single(candidate => candidate.Source.MessageId == source.MessageId);
                _store.Apply(job, [new AcademicCandidate(saved.Title ?? saved.Ref, ParseKind(saved.Kind), saved.SourceText ?? saved.Ref,
                    Date: ParseDate(saved.Date), Time: ParseTime(saved.Time), Location: saved.Location, DateRole: ParseRole(saved.DateRole))],
                    at.ToUniversalTime());
                _refs[saved.Ref] = _store.Snapshot().Items.Single(item => item.Sources.Any(s => s.MessageId == source.MessageId)).Id;
            }
        }

        private async Task<string[]> ProcessBatchAsync(AcademicNoticeExtractor extractor, RegressionBatch batch, CancellationToken token)
        {
            var failures = new List<string>();
            var at = batch.At.ToUniversalTime();
            var notices = new List<AcademicNotice>();
            foreach (var message in batch.Messages.OrderBy(message => message.At))
            {
                notices.Add(NoticeFor(message));
                _arrived.Add(message);
            }
            var authorized = _groupIds.Values.ToHashSet(StringComparer.Ordinal);
            var autoUnrelatedIds = Unrelated(_store.Snapshot()).Keys.ToHashSet(StringComparer.Ordinal);
            var scheduled = new Dictionary<string, AcademicJob>(StringComparer.Ordinal);
            if (options.UseOfficialClock)
            {
                foreach (var notice in notices)
                    if (_store.EnqueueBatch([notice.Source], receivedAtUtc: notice.Source.SentAtUtc) != 1)
                        throw new InvalidDataException("An official receipt could not be enqueued.");
                var queue = _store.AdvanceOfficialQuietWindow(at, AcademicNoticeExtractor.MaximumBatchSize, authorized, false);
                var dispatch = AcademicWorkflowController.SelectOfficialDispatch(queue.DueJobs, _ => true);
                var jobs = _store.BeginOfficialAttempts(dispatch, at);
                if (jobs.Length != notices.Count) throw new InvalidDataException("Dispatch plan changed at replay time.");
                scheduled = jobs.ToDictionary(job => job.Source.MessageId, StringComparer.Ordinal);
                notices = jobs.Select(j => notices.Single(n => n.Source.MessageId == j.Source.MessageId)).ToList();
            }
            foreach (var group in notices.GroupBy(notice => options.UseOfficialClock ? "" : notice.Source.GroupId, StringComparer.Ordinal))
            {
                var list = group.ToList();
                var community = _community.Contains(group.Key);
                _store.AttachSavedItemComparisons(list, authorized, at, autoUnrelatedIds);
                var dynamic = DynamicMemory(authorized, list);
                var lookupLimits = AcademicLookupLimits.From(community ? AcademicReadingOptions.CommunityDefaults : AcademicReadingOptions.OfficialDefaults);
                IReadOnlyDictionary<string, IReadOnlyList<AcademicCandidate>> extracted;
                if (community)
                {
                    // The live community reading is chronological: the batch plus the group's earlier messages as transcript.
                    var batchIds = list.Select(notice => notice.Source.MessageId).ToHashSet(StringComparer.Ordinal);
                    list = list.Select(notice => notice with { Context = null }).ToList();
                    var transcript = _arrived.Where(prior => _groupIds[prior.Group] == group.Key && !batchIds.Contains(prior.Id))
                        .OrderByDescending(prior => prior.At).Take(AcademicReadingOptions.DefaultCommunityOverlapMessages).Reverse()
                        .Select(prior => new AcademicNotice(_sources[prior.Id], prior.Text, prior.Sender)
                        {
                            ArchiveReplyIds = prior.ReplyTo is { } reply ? [reply] : [],
                            LinkedUrls = (prior.Links ?? []).Select(link => link.Url).ToArray()
                        }).ToArray();
                    _store.AttachSavedItemComparisons(list, authorized, at, autoUnrelatedIds);
                    try
                    {
                        extracted = await AcademicContextExpansion.RunAsync(list,
                            part => extractor.ExtractCommunityChronologicalAsync(part,
                                part.All(item => item.Context is null) ? transcript : SupplementCommunityTranscript(part, transcript),
                                token, _workspaceMemory, dynamic, options.ModelId, options.ReasoningEffort,
                                verifyWithProgram: true, verifyWithAi: options.ReviewSchedules),
                            (notice, request, ct) => ExpandAsync(notice, request, authorized, autoUnrelatedIds, ct),
                            token, _ => lookupLimits).ConfigureAwait(false);
                    }
                    catch (Exception error) when (error is InvalidDataException or LocalAiException)
                    {
                        failures.Add($"{group.First().Source.GroupName} 整理失败：{error.Message}" +
                            (AcademicNoticeExtractor.RejectionReason(error) is { } rule ? $"（{rule}）" : ""));
                        continue;
                    }
                    // Mirror AcademicWorkflowController.ExtractCommunityReadingAsync: reattach bound transcript sources
                    // before TryApplyCommunityRetryBatch checks IsBoundCommunityScheduleEvidence.
                    for (var index = 0; index < list.Count; index++)
                    {
                        var notice = list[index];
                        if (AcademicExtractionResult.BoundContext(extracted, notice.Source.MessageId) is { } sources)
                            list[index] = notice with
                            {
                                Context = sources.Concat(notice.Context ?? [])
                                    .OrderBy(item => item.IsBackgroundOnlyContext)
                                    .DistinctBy(item => (item.Source.MessageId, item.LinkedMaterial)).ToArray()
                            };
                    }
                    if (extracted is AcademicExtractionResult communityResult)
                        foreach (var (messageId, failure) in communityResult.Failures) failures.Add($"{messageId} 未通过核对：{failure}");
                    var rows = list.Select(notice => (notice.Source,
                        (IReadOnlyList<AcademicCandidate>)(extracted.GetValueOrDefault(notice.Source.MessageId) ?? []))).ToArray();
                    if (!_store.TryApplyCommunityRetryBatch(_store.Snapshot().CommunityAuthorizationVersion, group.Key, at.AddMinutes(1), rows, list))
                        failures.Add($"{group.First().Source.GroupName} 普通群结果未能写入");
                    continue;
                }
                try
                {
                    extracted = await AcademicContextExpansion.RunAsync(list,
                        part => extractor.ExtractAsync(part, token, workspaceMemory: _workspaceMemory, dynamicContextMemory: dynamic,
                            modelId: options.ModelId, reasoningEffort: options.ReasoningEffort, acceptPartialResults: true,
                            verifyWithProgram: true, verifyWithAi: options.ReviewSchedules,
                            useQueueForRepair: options.UseOfficialClock, allowMultipleOfficialGroups: options.UseOfficialClock),
                        (notice, request, ct) => ExpandAsync(notice, request, authorized, autoUnrelatedIds, ct),
                        token, _ => lookupLimits).ConfigureAwait(false);
                }
                catch (Exception error) when (error is InvalidDataException or LocalAiException)
                {
                    failures.Add($"{group.First().Source.GroupName} 整理失败：{error.Message}" +
                        (AcademicNoticeExtractor.RejectionReason(error) is { } rule ? $"（{rule}）" : ""));
                    continue;
                }
                if (extracted is AcademicExtractionResult result)
                    foreach (var (messageId, failure) in result.Failures) failures.Add($"{messageId} 未通过核对：{failure}");

                {
                    // As AcademicWorkflowController.Apply does: one batch, with the saved items each notice showed the model,
                    // so an update can be bound to the card the model named.
                    var failedNotices = AcademicExtractionResult.FailedNotices(extracted);
                    var results = new List<(AcademicJob Job, IReadOnlyList<AcademicCandidate> Candidates)>();
                    foreach (var notice in list)
                    {
                        if (failedNotices.ContainsKey(notice.Source.MessageId)) continue;
                        if (extracted.GetValueOrDefault(notice.Source.MessageId) is not { } candidates)
                        {
                            failures.Add($"{notice.Source.MessageId} 缺少处理结果");
                            continue;
                        }
                        if (options.UseOfficialClock)
                        {
                            results.Add((scheduled[notice.Source.MessageId], candidates));
                            continue;
                        }
                        _store.Enqueue(notice.Source);
                        var job = _store.GetDueJobs(at.AddMinutes(1), 64).FirstOrDefault(candidate => candidate.Source.MessageId == notice.Source.MessageId);
                        if (job is null) { failures.Add($"{notice.Source.MessageId} 没有进入整理队列"); continue; }
                        results.Add((job, candidates));
                    }
                    var modelItems = list.Select(notice => (Id: notice.Source.MessageId,
                            Items: (IReadOnlyList<AcademicItem>)(notice.ExistingItems ?? []).Concat(notice.CatalogSavedItems)
                                .DistinctBy(item => item.Id, StringComparer.Ordinal).ToArray()))
                        .Where(entry => entry.Items.Count > 0)
                        .ToDictionary(entry => entry.Id, entry => entry.Items, StringComparer.Ordinal);
                    if (options.UseOfficialClock)
                    {
                        if (results.Count != list.Count)
                            throw new InvalidDataException("Incomplete official extraction, cannot advance the replay.");
                        var accepted = _store.ApplyOfficialBatch(results, at, modelItems, list,
                            new([], extracted, authorized, []));
                        if (accepted.Count != results.Count)
                            throw new InvalidDataException("Not all official results were saved.");
                    }
                    else if (results.Count != 0) _store.ApplyBatch(results, at, modelItems, list);
                }
            }
            return failures.ToArray();
        }

        private Task<AcademicNotice?> ExpandAsync(AcademicNotice notice, AcademicContextExpansionRequest request,
            IReadOnlySet<string> authorized, IReadOnlySet<string> autoUnrelatedIds, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            var updatedNotice = notice;
            string? itemCoverage = null;
            if (request.RequestedExpandItemIds.Count > 0)
            {
                var existingIds = notice.ExpandedSavedItems.Select(item => item.ItemId).ToHashSet(StringComparer.Ordinal);
                var resolved = _store.ResolveSavedItemDetails(notice, request.RequestedExpandItemIds, authorized, out var rejectedCount, autoUnrelatedIds);
                var mergedDetails = notice.ExpandedSavedItems.Concat(resolved)
                    .DistinctBy(item => item.ItemId, StringComparer.Ordinal)
                    .Take(AcademicExtractionWire.MaximumExpandedSavedItemsPerNotice)
                    .ToArray();
                var newlyExpanded = mergedDetails.Count(item => !existingIds.Contains(item.ItemId));
                itemCoverage = newlyExpanded > 0
                    ? $"本轮已展开 {newlyExpanded} 项已存事项的完整详情（见 expanded_saved_items）。"
                    : resolved.Length > 0
                        ? "所请求的已存事项详情此前已展开（见 expanded_saved_items）。"
                        : "未找到可展开的已存事项详情。";
                if (rejectedCount > 0)
                    itemCoverage += $"另有 {rejectedCount} 个请求的事项编号未在当前授权目录中找到。";
                updatedNotice = notice with { ExpandedSavedItems = mergedDetails };
            }
            if (request.Direction == AcademicLookupDirection.SavedItems)
            {
                updatedNotice = _store.SearchAdditionalSavedItems(updatedNotice, request.QueryTerms, authorized, out var searchStatus, autoUnrelatedIds);
                return Task.FromResult<AcademicNotice?>(updatedNotice with { LookupStatus = itemCoverage + searchStatus });
            }
            if (!request.HasMessageLookup || request.RemainingMessages <= 0)
                return Task.FromResult<AcademicNotice?>(updatedNotice with { LookupStatus = itemCoverage });

            var existingContext = (updatedNotice.Context ?? []).Select(item => item.Source.MessageId).ToHashSet(StringComparer.Ordinal);
            existingContext.Add(updatedNotice.Source.MessageId);
            var candidates = _arrived.Where(prior => _groupIds[prior.Group] == updatedNotice.Source.GroupId && !existingContext.Contains(prior.Id));
            candidates = request.Direction switch
            {
                AcademicLookupDirection.Earlier => candidates.Where(prior => prior.At <= updatedNotice.Source.SentAtUtc).OrderByDescending(prior => prior.At),
                AcademicLookupDirection.Later => candidates.Where(prior => prior.At >= updatedNotice.Source.SentAtUtc).OrderBy(prior => prior.At),
                _ => candidates.Where(prior => request.QueryTerms.Count == 0 ||
                    request.QueryTerms.Any(term => prior.Text.Contains(term, StringComparison.OrdinalIgnoreCase))).OrderByDescending(prior => prior.At)
            };
            var added = candidates.Take(request.RemainingMessages)
                .OrderBy(prior => prior.At)
                .Select(prior => new AcademicNotice(_sources[prior.Id], prior.Text, prior.Sender,
                    IsExplicitReplyContext: false, IsBackgroundOnlyContext: false)
                {
                    ArchiveReplyIds = prior.ReplyTo is { } reply ? [reply] : [],
                    LinkedUrls = (prior.Links ?? []).Select(link => link.Url).ToArray()
                }).ToArray();
            if (added.Length > 0)
                updatedNotice = updatedNotice with { Context = (updatedNotice.Context ?? []).Concat(added).ToArray() };
            return Task.FromResult<AcademicNotice?>(updatedNotice with { LookupStatus = itemCoverage });
        }

        private static IReadOnlyList<AcademicNotice> SupplementCommunityTranscript(IReadOnlyList<AcademicNotice> notices,
            IReadOnlyList<AcademicNotice> original)
        {
            var anchors = notices.Select(notice => notice.Source.MessageId).ToHashSet(StringComparer.Ordinal);
            var supplemental = notices.SelectMany(notice => notice.Context ?? [])
                .Where(item => item.Source.GroupId == notices[0].Source.GroupId && !anchors.Contains(item.Source.MessageId))
                .DistinctBy(item => item.Source.MessageId, StringComparer.Ordinal).ToArray();
            var seen = new HashSet<string>(anchors, StringComparer.Ordinal);
            return supplemental.Concat(original).Where(item => seen.Add(item.Source.MessageId)).ToArray();
        }

        private AcademicNotice NoticeFor(RegressionMessage message)
        {
            var groupId = _groupIds[message.Group];
            var community = _community.Contains(groupId);
            var source = new AcademicSource(message.Id, groupId, message.Group, message.At.ToUniversalTime(),
                PublisherKey: PublisherKey(message.SenderId ?? message.Sender ?? "unknown"), IsCommunity: community);
            _sources[message.Id] = source;
            // Context follows the app's shape: the reply target is explicit context; other recent messages of the group are background.
            var context = _arrived.Where(prior => prior.Group == message.Group && prior.At <= message.At)
                .OrderByDescending(prior => prior.At).Take(8).Reverse()
                .Select(prior => new AcademicNotice(_sources[prior.Id], prior.Text, prior.Sender,
                    IsExplicitReplyContext: prior.Id == message.ReplyTo, IsBackgroundOnlyContext: prior.Id != message.ReplyTo)
                {
                    LinkedUrls = (prior.Links ?? []).Select(link => link.Url).ToArray(),
                    // As in the app, only the reply target carries its pages over to the new message.
                    LinkedMaterialAnchorId = prior.Id == message.ReplyTo ? message.Id : null
                })
                .ToArray();
            return new AcademicNotice(source, message.Text, message.Sender, Context: context.Length == 0 ? null : context)
            {
                ArchiveReplyIds = message.ReplyTo is { } reply ? [reply] : [],
                LinkedUrls = (message.Links ?? []).Select(link => link.Url).ToArray()
            };
        }

        private string? DynamicMemory(IReadOnlySet<string> authorized, IReadOnlyList<AcademicNotice> notices)
        {
            var stored = _store.BuildDynamicMemoryPrompt(authorized, notices);
            var groups = notices.Select(notice => notice.Source.GroupId).ToHashSet(StringComparer.Ordinal);
            var rules = _learned.Values.Where(rule => rule.GroupIds.All(groups.Contains)).ToArray();
            if (rules.Length == 0) return stored;
            // Same wording and line shape as AcademicWorkflowStore.BuildRelevanceRulesPrompt.
            var learned = new StringBuilder("relevance_rule 是根据用户明确处理过的反馈形成的已启用规则，用于判断同群未来的新事项是否归入「与我无关」。" +
                "只在注明的群和具体条件吻合时参考，原文、用户已确认资料和当前待办优先。规则不改变日期、地点、事实、适用对象或读取范围，" +
                "不能删除候选事项、屏蔽群聊或推断身份。原文证据核验、冲突、时间核对和变更限制照常生效。\n");
            foreach (var rule in rules)
                learned.Append(JsonSerializer.Serialize(new
                {
                    kind = rule.Kind, id = rule.Id, topic = rule.Topic, summary = rule.Summary,
                    group_ids = rule.GroupIds.Select(AcademicExtractionWire.BackgroundGroupId), updated_at_utc = rule.UpdatedAtUtc
                }, new JsonSerializerOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping })).Append('\n');
            return string.IsNullOrWhiteSpace(stored) ? learned.ToString() : stored + "\n" + learned;
        }

        private string[] RunActions(IReadOnlyList<RegressionAction> actions, string scope, List<RegressionCheck> checks)
        {
            var notes = new List<string>();
            void Unable(RegressionAction action, string reason)
            {
                notes.Add(reason);
                checks.Add(new(scope, action.Ref, "action", action.Type, null, "manual", reason));
            }
            foreach (var action in actions)
            {
                if (!_refs.TryGetValue(action.Ref, out var id) || _store.Snapshot().Items.FirstOrDefault(item => item.Id == id) is not { } item)
                {
                    Unable(action, $"动作 {action.Type}（{action.Ref}）无法执行：没有找到对应卡片");
                    continue;
                }
                try
                {
                    switch (action.Type)
                    {
                        case "participate":
                            _store.SetParticipation(id, true);
                            notes.Add($"已报名 {action.Ref}（SetParticipation）");
                            break;
                        case "choose_session":
                            var sessions = item.GetRegistrationSessions();
                            // Only visible labels can drive the action. A future expectation must never choose a slot.
                            var match = UniqueSession(sessions, action.Session);
                            if (match is null)
                            {
                                Unable(action, $"选场 {action.Session}（{action.Ref}）缺少唯一对应的场次");
                                break;
                            }
                            _store.SetRegistrationSession(id, match, true);
                            notes.Add($"已选 {action.Ref} {action.Session}（SetRegistrationSession）");
                            break;
                        case "place_on_calendar":
                            if (item.GetDisposition() == AcademicItemDisposition.Held)
                                notes.Add($"加入周历（{action.Ref}）：报名后卡片已在周历，应用里没有另外的加入操作，未再调用");
                            else
                            {
                                _store.SetItemDisposition(id, AcademicItemDisposition.Held);
                                notes.Add($"已加入周历 {action.Ref}（SetItemDisposition Held）");
                            }
                            break;
                        default:
                            Unable(action, $"动作 {action.Type} 无对应的应用方法，未模拟");
                            break;
                    }
                }
                catch (InvalidOperationException error)
                {
                    Unable(action, $"动作 {action.Type}（{action.Ref}）被应用拒绝：{error.Message}");
                }
            }
            return notes.ToArray();
        }

        private static AcademicRegistrationSession? UniqueSession(
            IEnumerable<AcademicRegistrationSession> sessions, string? name)
        {
            if (string.IsNullOrWhiteSpace(name)) return null;
            var matches = sessions.Where(s => Normalize(s.Title) == Normalize(name)).Take(2).ToArray();
            return matches is [var match] ? match : null;
        }

        private void AssignRefs(IReadOnlyList<RegressionCardSpec> cards, AcademicWorkflowSnapshot snapshot, IReadOnlyList<RegressionMessage> messages)
        {
            var batchIds = messages.Select(message => message.Id).ToHashSet(StringComparer.Ordinal);
            foreach (var card in cards.Where(card => card.Disposition != "background"))
            {
                if (_refs.ContainsKey(card.Ref)) continue; // A disappearing id must not silently rebind to a new card.
                var taken = _refs.Values.ToHashSet(StringComparer.Ordinal);
                var best = snapshot.Items.Where(item => !taken.Contains(item.Id))
                    .Select(item => (Item: item, Score: Score(item, card, batchIds)))
                    .Where(row => row.Score > 0).OrderByDescending(row => row.Score).FirstOrDefault();
                if (best.Item is not null) _refs[card.Ref] = best.Item.Id;
            }
        }

        private static int Score(AcademicItem item, RegressionCardSpec card, IReadOnlySet<string> batchIds)
        {
            var score = item.Sources.Any(source => batchIds.Contains(source.MessageId)) ? 2 : 0;
            var title = Normalize(item.Value.DisplayTitle ?? item.Value.Title);
            var reference = Normalize(card.Ref);
            if (title.Contains(reference, StringComparison.Ordinal) || reference.Contains(title, StringComparison.Ordinal)) score += 4;
            else score += reference.Count(character => char.IsLetterOrDigit(character) && title.Contains(character)) >= Math.Max(2, reference.Length / 2) ? 2 : 0;
            return score;
        }

        private void CompareCards(string scope, IReadOnlyList<RegressionCardSpec> cards, AcademicWorkflowSnapshot snapshot,
            IReadOnlyDictionary<string, AcademicItem>? before, IReadOnlySet<string> newIds, IReadOnlyList<RegressionMessage> messages,
            List<RegressionCheck> checks)
        {
            var unrelated = Unrelated(snapshot);
            var batchIds = messages.Select(message => message.Id).ToHashSet(StringComparer.Ordinal);
            if (before is not null && cards.Count > 0)
            {
                // Check new cards from this batch, never penalize unrelated pre-existing cards.
                var bound = _refs.Values.ToHashSet(StringComparer.Ordinal);
                foreach (var extra in snapshot.Items.Where(i => newIds.Contains(i.Id) && !bound.Contains(i.Id) &&
                             i.Sources.Any(source => batchIds.Contains(source.MessageId))))
                    checks.Add(new(scope, null, "extra_card", "无未匹配新卡", extra.Value.DisplayTitle ?? extra.Value.Title, "fail"));
            }
            foreach (var card in cards)
            {
                if (card.Disposition == "background")
                {
                    if (before is null)
                    {
                        checks.Add(new(scope, card.Ref, "disposition", "background", null, "manual",
                            "最终快照无法判断哪一批没有建卡，请核对该批处理前后的变化"));
                        continue;
                    }
                    var assigned = _refs.Values.ToHashSet(StringComparer.Ordinal);
                    var stray = snapshot.Items.Where(item => newIds.Contains(item.Id) && !assigned.Contains(item.Id) &&
                        item.Sources.Any(source => batchIds.Contains(source.MessageId))).ToArray();
                    checks.Add(new(scope, card.Ref, "disposition", "background",
                        stray.Length == 0 ? "background" : string.Join("、", stray.Select(item => item.Value.DisplayTitle ?? item.Value.Title)),
                        stray.Length == 0 ? "pass" : "fail"));
                    continue;
                }
                var item = _refs.TryGetValue(card.Ref, out var id) ? snapshot.Items.FirstOrDefault(candidate => candidate.Id == id) : null;
                if (item is null)
                {
                    checks.Add(new(scope, card.Ref, "card", "存在", "没有找到对应卡片", "fail"));
                    continue;
                }
                var status = StatusOf(item, unrelated);
                if (card.Disposition is { } disposition)
                {
                    var actual = status switch { "unrelated" => "unrelated", "review" => "review", "cancelled" => "cancelled", _ => "card" };
                    checks.Add(Check(scope, card.Ref, "disposition", disposition, actual));
                }
                if (card.Change is { } change && before is not null)
                    checks.Add(Check(scope, card.Ref, "change", change, ChangeOf(item, before, newIds)));
                if (card.Title is { } title)
                    checks.Add(Check(scope, card.Ref, "title", Normalize(title),
                        Normalize(item.Value.DisplayTitle ?? item.Value.Title)));
                if (card.NoDate)
                    checks.Add(Check(scope, card.Ref, "no_date", "true", (item.Value.Date is null).ToString()));
                Field(checks, scope, card.Ref, "end_time", card.EndTime, Clock(item.Value.EndTime));
                Field(checks, scope, card.Ref, "kind", card.Kind, KindName(item.Value.Kind));
                Field(checks, scope, card.Ref, "date", card.Date, item.Value.Date?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
                Field(checks, scope, card.Ref, "time", card.Time, Clock(item.Value.Time));
                Field(checks, scope, card.Ref, "date_role", card.DateRole, RoleName(item.Value.DateRole));
                if (card.Location is { } location)
                    checks.Add(new(scope, card.Ref, "location", location, item.Value.Location,
                        item.Value.Location is { } actualLocation && Normalize(actualLocation) == Normalize(location) ? "pass" : "fail"));
                Field(checks, scope, card.Ref, "status", card.Status, status);
                if (card.HistoryCount is { } history)
                    checks.Add(Check(scope, card.Ref, "history_count", history.ToString(CultureInfo.InvariantCulture),
                        (item.PreviousValues?.Count ?? 0).ToString(CultureInfo.InvariantCulture)));
                var sessions = item.GetRegistrationSessions();
                var sessionCount = card.SessionCount ?? card.Sessions?.Length;
                if (sessionCount is { } count)
                    checks.Add(Check(scope, card.Ref, "session_count", count.ToString(CultureInfo.InvariantCulture),
                        sessions.Count.ToString(CultureInfo.InvariantCulture)));
                var used = new HashSet<string>(StringComparer.Ordinal);
                foreach (var expected in card.Sessions ?? [])
                {
                    var candidates = sessions.Where(session => ParseDate(expected.Date) == session.Date &&
                        (expected.Time is null || ParseTime(expected.Time) == session.Time)).ToArray();
                    var match = candidates is [var only] ? only : UniqueSession(candidates, expected.Name);
                    var label = $"session {expected.Name}";
                    if (match is null || !used.Add(item.RegistrationSessionId(match)))
                    {
                        checks.Add(new(scope, card.Ref, label, $"{expected.Date} {expected.Time}", "缺少唯一对应的场次", "fail"));
                        continue;
                    }
                    var problems = new List<string>();
                    if (expected.EndTime is { } end && ParseTime(end) != match.EndTime) problems.Add($"结束 {Clock(match.EndTime)}");
                    if (expected.Location is { } place && (match.Location is null ||
                        Normalize(match.Location) != Normalize(place))) problems.Add($"地点 {match.Location}");
                    checks.Add(new(scope, card.Ref, label, $"{expected.Date} {expected.Time}-{expected.EndTime} {expected.Location}",
                        $"{match.Date:yyyy-MM-dd} {Clock(match.Time)}-{Clock(match.EndTime)} {match.Location}",
                        problems.Count == 0 ? "pass" : "fail", problems.Count == 0 ? null : string.Join("，", problems)));
                }
            }
        }

        private void CompareCalendar(string scope, IReadOnlyList<RegressionCalendarSpec>? expected, AcademicWorkflowSnapshot snapshot,
            List<RegressionCheck> checks)
        {
            if (expected is null) return;
            if (expected.Count == 0)
            {
                var unexpected = snapshot.Items.SelectMany(item => item.GetCalendarItems()
                    .Where(entry => entry.RegistrationItemId == item.Id)).ToArray();
                checks.Add(new(scope, null, "calendar 场次数", "0", unexpected.Length.ToString(CultureInfo.InvariantCulture),
                    unexpected.Length == 0 ? "pass" : "fail"));
                return;
            }
            foreach (var group in expected.GroupBy(entry => entry.Ref, StringComparer.Ordinal))
            {
                if (!_refs.TryGetValue(group.Key, out var id) || snapshot.Items.FirstOrDefault(item => item.Id == id) is not { } item)
                {
                    checks.Add(new(scope, group.Key, "calendar", "存在", "没有找到对应卡片", "fail"));
                    continue;
                }
                var entries = item.GetCalendarItems().ToArray();
                var remaining = entries.Where(c => c.RegistrationItemId == item.Id).ToList();
                foreach (var entry in group)
                {
                    var possible = item.GetRegistrationSessions().Where(s => ParseDate(entry.Date) == s.Date &&
                        (entry.Time is null || ParseTime(entry.Time) == s.Time)).ToArray();
                    var matched = possible is [var only] ? only : UniqueSession(possible, entry.Session);
                    var candidate = remaining.FirstOrDefault(calendar => ParseDate(entry.Date) == calendar.Value.Date &&
                        (entry.Time is null || ParseTime(entry.Time) == calendar.Value.Time) &&
                        (possible.Length == 1 || Normalize(calendar.Value.Title) == Normalize(entry.Session)));
                    var found = matched is not null && item.IsRegistrationSessionSelected(matched) &&
                        candidate is not null && remaining.Remove(candidate);
                    checks.Add(new(scope, group.Key, $"calendar {entry.Session}", $"{entry.Date} {entry.Time}",
                        string.Join("、", entries.Select(calendar => $"{calendar.Value.Date:yyyy-MM-dd} {Clock(calendar.Value.Time)}")),
                        found ? "pass" : "fail"));
                }
                // Expected entries name sessions. The card's own entry (e.g. its registration deadline) is reported, not scored.
                var extra = remaining.ToArray();
                var own = entries.Where(calendar => calendar.RegistrationItemId != item.Id).ToArray();
                checks.Add(new(scope, group.Key, "calendar 多余条目", "无",
                    extra.Length == 0 ? "无" : string.Join("、", extra.Select(calendar => $"{calendar.Value.Date:yyyy-MM-dd} {Clock(calendar.Value.Time)}")),
                    extra.Length == 0 ? "pass" : "fail",
                    own.Length == 0 ? null : "卡片本身也在周历上：" +
                        string.Join("、", own.Select(calendar => $"{calendar.Value.Date:yyyy-MM-dd} {Clock(calendar.Value.Time)}"))));
            }
        }

        private RegressionCheck MustNotCheck(string scope, string rule, AcademicWorkflowSnapshot snapshot)
        {
            // Simple aids only; the verdict for must_not stays with a person.
            var hints = new List<string>();
            var date = Regex.Match(rule, @"(\d{1,2})\s*月\s*(\d{1,2})\s*日");
            if (rule.Contains("写成", StringComparison.Ordinal) && date.Success)
            {
                var month = int.Parse(date.Groups[1].Value, CultureInfo.InvariantCulture);
                var day = int.Parse(date.Groups[2].Value, CultureInfo.InvariantCulture);
                foreach (var item in snapshot.Items.Where(item => item.Value.Date is { } d && d.Month == month && d.Day == day))
                    hints.Add($"卡片「{item.Value.DisplayTitle ?? item.Value.Title}」的日期是 {item.Value.Date:yyyy-MM-dd}");
            }
            if (rule.Contains("新建", StringComparison.Ordinal) || rule.Contains("另建", StringComparison.Ordinal) ||
                rule.Contains("两张", StringComparison.Ordinal))
            {
                var duplicates = snapshot.Items.GroupBy(item => Normalize(item.Value.DisplayTitle ?? item.Value.Title))
                    .Where(group => group.Count() > 1).Select(group => group.Key).ToArray();
                if (duplicates.Length != 0) hints.Add("同名卡片：" + string.Join("、", duplicates));
                if (_refs.Count != 0 && snapshot.Items.Count > _refs.Count)
                    hints.Add($"卡片数 {snapshot.Items.Count} 多于期望对应的 {_refs.Count} 张");
            }
            return new(scope, null, "must_not", rule, hints.Count == 0 ? null : string.Join("；", hints), "manual",
                hints.Count == 0 ? "未发现可疑项，需人工确认" : "可疑，需人工确认");
        }

        private IReadOnlyDictionary<string, string> Unrelated(AcademicWorkflowSnapshot snapshot) =>
            AcademicNoticeRelevance.Classify(snapshot, _profile, new HashSet<string>(StringComparer.Ordinal), _workspaceMemory,
                _community, _learned);

        private static string StatusOf(AcademicItem item, IReadOnlyDictionary<string, string> unrelated) =>
            unrelated.ContainsKey(item.Id) ? "unrelated" : item.Status switch
            {
                AcademicItemStatus.Cancelled => "cancelled",
                AcademicItemStatus.Review => "review",
                AcademicItemStatus.Dismissed => "dismissed",
                AcademicItemStatus.Preview => "preview",
                _ => item.Value.NeedsReview ? "review" : "active"
            };

        private static string ChangeOf(AcademicItem item, IReadOnlyDictionary<string, AcademicItem> before, IReadOnlySet<string> newIds)
        {
            if (newIds.Contains(item.Id)) return "create";
            if (!before.TryGetValue(item.Id, out var old)) return "create";
            if (item.Status == AcademicItemStatus.Cancelled && old.Status != AcademicItemStatus.Cancelled) return "cancel";
            var changed = (item.PreviousValues?.Count ?? 0) > (old.PreviousValues?.Count ?? 0) ||
                item.Value.Date != old.Value.Date || item.Value.Time != old.Value.Time || item.Value.Location != old.Value.Location ||
                !item.GetRegistrationSessions().Select(SessionKey).SequenceEqual(old.GetRegistrationSessions().Select(SessionKey));
            return changed ? "update" : "none";

            static string SessionKey(AcademicRegistrationSession session) => $"{session.Date}|{session.Time}|{session.EndTime}|{session.Location}";
        }

        private RegressionCardSnapshot[] Snapshot(AcademicWorkflowSnapshot snapshot)
        {
            var unrelated = Unrelated(snapshot);
            var refs = _refs.ToDictionary(pair => pair.Value, pair => pair.Key, StringComparer.Ordinal);
            return snapshot.Items.Select(item => new RegressionCardSnapshot(item.Id, refs.GetValueOrDefault(item.Id),
                item.Value.DisplayTitle ?? item.Value.Title, KindName(item.Value.Kind),
                item.Value.Date?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), Clock(item.Value.Time), Clock(item.Value.EndTime),
                RoleName(item.Value.DateRole), item.Value.Location, StatusOf(item, unrelated), item.PreviousValues?.Count ?? 0,
                item.Value.Details, item.Value.LayeredText is { } layered ? JsonSerializer.Serialize(layered, RegressionCaseReader.Options) : null,
                item.Value.ReviewReason, unrelated.GetValueOrDefault(item.Id),
                item.GetRegistrationSessions().Select(session => new RegressionSessionSpec(session.Title,
                    session.Date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), Clock(session.Time), Clock(session.EndTime), session.Location)).ToArray(),
                item.Sources.Select(source => source.MessageId).ToArray())
            {
                Disposition = item.GetDisposition().ToString(),
                PendingScheduleCount = item.Value.ScheduleProposals?.Length ?? 0,
                History = (item.PreviousValues ?? []).Select(r => new RegressionHistory(
                    r.Value.DisplayTitle ?? r.Value.Title, r.Value.Date?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                    Clock(r.Value.Time), r.Value.Location, r.Value.Details, r.Source?.MessageId, r.ChangedAtUtc,
                    r.ExactDuplicateOf is not null || r.RepostProof != AcademicRepostProof.None)).ToArray()
            }).ToArray();
        }

        private RegressionCalendarSpec[] CalendarOf(AcademicWorkflowSnapshot snapshot)
        {
            var refs = _refs.ToDictionary(pair => pair.Value, pair => pair.Key, StringComparer.Ordinal);
            return snapshot.Items.SelectMany(item => item.GetCalendarItems().Select(calendar => new RegressionCalendarSpec(
                refs.GetValueOrDefault(item.Id) ?? item.Id, calendar.Value.DisplayTitle ?? calendar.Value.Title,
                calendar.Value.Date?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), Clock(calendar.Value.Time)))).ToArray();
        }

        private static void Field(List<RegressionCheck> checks, string scope, string reference, string field, string? expected, string? actual)
        {
            if (expected is not null) checks.Add(Check(scope, reference, field, expected, actual));
        }

        private static RegressionCheck Check(string scope, string reference, string field, string expected, string? actual) =>
            new(scope, reference, field, expected, actual, string.Equals(expected, actual, StringComparison.OrdinalIgnoreCase) ? "pass" : "fail");
    }

    private static string PublisherKey(string sender) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("regression-pub:" + sender)));

    private static string Normalize(string? value) => value is null ? "" :
        string.Concat(value.Normalize(NormalizationForm.FormKC).Where(character => !char.IsWhiteSpace(character) && character is not ('·' or '（' or '）' or '(' or ')')))
            .ToLowerInvariant();

    private static AcademicItemKind ParseKind(string? kind) => kind switch
    {
        "event" => AcademicItemKind.Event, "notice" => AcademicItemKind.Notice, _ => AcademicItemKind.Task
    };

    private static AcademicDateRole? ParseRole(string? role) => role switch
    {
        "deadline" => AcademicDateRole.Deadline, "start" => AcademicDateRole.Start, _ => null
    };

    private static DateOnly? ParseDate(string? value) =>
        DateOnly.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date) ? date : null;

    private static TimeOnly? ParseTime(string? value) =>
        value is "24:00" ? AcademicClockTime.EndOfDay :
        TimeOnly.TryParseExact(value, "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var time) ? time : null;

    private static string? Clock(TimeOnly? value) => value is null ? null : AcademicClockTime.Format(value);

    private static string KindName(AcademicItemKind kind) => kind switch
    {
        AcademicItemKind.Event => "event", AcademicItemKind.Notice => "notice", _ => "task"
    };

    private static string? RoleName(AcademicDateRole? role) => role switch
    {
        AcademicDateRole.Deadline => "deadline", AcademicDateRole.Start => "start", null => null,
        _ => role.Value.ToString().ToLowerInvariant()
    };

    /// <summary>Serves each case's synthetic pages; nothing leaves the machine. An unreachable link answers 404.</summary>
    private sealed class PageHandler(IReadOnlyDictionary<string, RegressionLink> pages) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var url = request.RequestUri!.AbsoluteUri;
            if (!pages.TryGetValue(url, out var page) && !pages.TryGetValue(url.TrimEnd('/'), out page) || !page.Reachable)
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
            var html = $"<html><head><title>{WebUtility.HtmlEncode(page.Title ?? "")}</title></head><body><div id=\"js_content\"><p>" +
                WebUtility.HtmlEncode(page.Text ?? "") + "</p></div></body></html>";
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(html, Encoding.UTF8, "text/html")
            });
        }
    }

    /// <summary>Saves every model reply under the output directory and sums the provider-reported usage.</summary>
    private sealed class RecordingClient(ILocalAiClient inner, string directory, string caseId) : ILocalAiClient
    {
        private readonly List<string> _paths = [];
        private int _sequence;
        internal string Label { get; set; } = "b1";
        internal long InputTokens { get; private set; }
        internal long CachedInputTokens { get; private set; }
        internal long OutputTokens { get; private set; }
        internal int Calls { get; private set; }

        internal string[] TakeBatchPaths()
        {
            var paths = _paths.ToArray();
            _paths.Clear();
            return paths;
        }

        public Task<IReadOnlyList<AiModel>> GetModelsAsync(CancellationToken cancellationToken = default) =>
            inner.GetModelsAsync(cancellationToken);

        public async Task<AiCompletion> CompleteAsync(AiRequest request, CancellationToken cancellationToken = default)
        {
            var completion = await inner.CompleteAsync(request, cancellationToken).ConfigureAwait(false);
            lock (_paths)
            {
                Calls++;
                InputTokens += completion.Usage?.InputTokens ?? 0;
                CachedInputTokens += completion.Usage?.CachedInputTokens ?? 0;
                OutputTokens += completion.Usage?.OutputTokens ?? 0;
                var kind = TokenAuditEvents.Classify(request);
                var path = Path.Combine(directory, $"{caseId}-{Label}-{++_sequence:00}-{kind}.txt");
                File.WriteAllText(path, completion.Answer ?? "", Encoding.UTF8);
                _paths.Add(path);
            }
            return completion;
        }
    }
}
