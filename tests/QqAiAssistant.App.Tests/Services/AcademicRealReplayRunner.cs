using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using QqAiAssistant.App.Presentation;
using QqAiAssistant.App.Services;
using QqAiAssistant.App.Services.AcademicWorkflow;
using QqAiAssistant.App.Services.Attachments;
using QqAiAssistant.App.Services.LocalAi;
using QqAiAssistant.Contracts.Messages;
using QqAiAssistant.Platform.Windows.Security;
using QqAiAssistant.Platform.Windows.Storage;
using QqAiAssistant.Search.Authorization;
using QqAiAssistant.Search.Catalog;
using Xunit.Abstractions;

namespace QqAiAssistant.App.Tests.Services;

public sealed class RealAcademicInventoryFactAttribute : FactAttribute
{
    public RealAcademicInventoryFactAttribute()
    {
        if (Environment.GetEnvironmentVariable("QQAI_RUN_REAL_ACADEMIC_INVENTORY") != "1")
            Skip = "Read-only real archive inventory requires explicit opt-in (QQAI_RUN_REAL_ACADEMIC_INVENTORY=1).";
    }
}

public sealed class RealAcademicReplayFactAttribute : FactAttribute
{
    public RealAcademicReplayFactAttribute()
    {
        if (Environment.GetEnvironmentVariable("QQAI_RUN_REAL_ACADEMIC_REPLAY") != "1")
            Skip = "Real archive model replay calls the configured model and requires explicit opt-in (QQAI_RUN_REAL_ACADEMIC_REPLAY=1).";
    }
}

/// <summary>
/// Read-only offline inventory (Mode 1, 0 model calls) and faithful real-archive slice replay runner (Mode 2)
/// operating strictly against an isolated snapshot copy under D:\QQ-AI-Assistant\Audit\.
/// </summary>
public sealed class AcademicRealReplayRunner(ITestOutputHelper output)
{
    private const string DefaultAuditRoot = @"D:\QQ-AI-Assistant\Audit\real-replay-20261206";
    private const string DefaultSnapshotRelative = "snapshot";
    private const int InventoryWindowDays = 14;
    private static readonly TimeSpan BeijingOffset = TimeSpan.FromHours(8);

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        PropertyNameCaseInsensitive = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        WriteIndented = true
    };

    private static readonly Regex ScheduleSignalRegex = new(
        @"(?:[0-9０-９]{1,2}\s*月\s*[0-9０-９]{1,2}[日号]?|(?:周|星期)[一二三四五六日天]|截止|截至|最晚|时间|地点|教室|报告厅|会议室|线上|腾讯会议|作业|实验报告|考试|测验|讲座|班会|通知)",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    private static readonly Regex RescheduleCancelRegex = new(
        @"(?:改期|改为|改到|改至|调整(?:为|到|至)?|变更|更正|推迟|延期|顺延|提前|取消|停办|不再举行|调课|补课|换到|换至)",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    private static readonly Regex RegistrationSignalRegex = new(
        @"(?:报名|问卷|表单|接龙|场次|选课|预约|登记|二维码|扫码|链接|点击下方|填写)",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    private static readonly Regex ChatNoiseRegex = new(
        @"^(?:收到|好的|好哒|谢谢|感谢|谢谢老师|老师好|辛苦了|哈哈+|ok|OK|1|\+1|嗯+|行|可以|明白|了解|棒|赞|牛|笑死|确实|是的|对|没问题|好滴|草|6+)[!！。.~～?？]*$",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    [RealAcademicInventoryFact]
    public async Task RunRealArchiveInventory()
    {
        var auditRoot = Environment.GetEnvironmentVariable("QQAI_REAL_REPLAY_AUDIT_ROOT") is { Length: > 0 } configuredRoot
            ? configuredRoot
            : DefaultAuditRoot;
        var snapshotDir = Environment.GetEnvironmentVariable("QQAI_REAL_REPLAY_SNAPSHOT_DIR") is { Length: > 0 } configuredSnap
            ? configuredSnap
            : Path.Combine(auditRoot, DefaultSnapshotRelative);

        Directory.CreateDirectory(auditRoot);
        using var reader = RealArchiveSnapshotReader.OpenReadOnly(snapshotDir);
        using var hydrated = reader.HydrateWorkflowStore(Path.Combine(auditRoot, "_tmp_inventory_" + Guid.NewGuid().ToString("N")));

        var workflow = hydrated.Store.Snapshot(includeTimetableItems: false);
        var officialIds = workflow.GroupIds.Order(StringComparer.Ordinal).ToArray();
        var communityIds = workflow.CommunityGroupIds.Order(StringComparer.Ordinal).ToArray();
        var allAuthorizedIds = officialIds.Concat(communityIds).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        var officialSet = officialIds.ToHashSet(StringComparer.Ordinal);
        var communitySet = communityIds.ToHashSet(StringComparer.Ordinal);
        var allAuthorizedSet = allAuthorizedIds.ToHashSet(StringComparer.Ordinal);

        Assert.NotEmpty(allAuthorizedIds);

        var tMaxUtc = reader.ReadMaxMessageUtc() ?? throw new InvalidDataException("Snapshot archive contains no messages.");
        var authMaxUtc = reader.ReadMaxMessageUtc(allAuthorizedIds);
        var windowStartUtc = tMaxUtc.AddDays(-InventoryWindowDays);
        var windowEndExclusiveUtc = tMaxUtc.AddTicks(1);

        var learning = hydrated.Store.ReadLearningSnapshot(allAuthorizedSet);
        var activeRelevanceRules = hydrated.Store.ReadActiveRelevanceRules(allAuthorizedSet);
        var groupBackgrounds = hydrated.Store.ReadGroupBackgrounds(allAuthorizedSet)
            .ToDictionary(bg => bg.GroupId, StringComparer.Ordinal);
        var groupNotes = hydrated.Store.ReadGroupBackgroundNotes(allAuthorizedSet);
        var groupRevisions = hydrated.Store.ReadGroupMemoryRevisions(allAuthorizedSet);
        var matchedRules = hydrated.MatchReadingRules(officialIds, communityIds);
        var unrelatedMap = AcademicNoticeRelevance.Classify(
            workflow, hydrated.Profile, new HashSet<string>(StringComparer.Ordinal),
            hydrated.WorkspaceMemory, communitySet, activeRelevanceRules);

        var messages14d = reader.ReadGroupMessages(allAuthorizedIds, windowStartUtc, windowEndExclusiveUtc);
        var messagesByGroup = messages14d
            .GroupBy(message => message.GroupId, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.OrderBy(m => m.ServerTimestampUtc).ThenBy(m => m.MessageId, StringComparer.Ordinal).ToArray(), StringComparer.Ordinal);

        // Assign deterministic anonymized tags (official first by message count desc, then community by message count desc).
        var orderedGroups = officialIds
            .OrderByDescending(id => messagesByGroup.GetValueOrDefault(id)?.Length ?? 0)
            .ThenBy(id => id, StringComparer.Ordinal)
            .Concat(communityIds
                .OrderByDescending(id => messagesByGroup.GetValueOrDefault(id)?.Length ?? 0)
                .ThenBy(id => id, StringComparer.Ordinal))
            .ToArray();
        var groupTags = orderedGroups.Select((id, index) => (id, tag: $"G{index + 1:00}"))
            .ToDictionary(pair => pair.id, pair => pair.tag, StringComparer.Ordinal);

        var groupRecords = new List<InventoryGroupRecord>();
        var allCandidates = new List<CandidateSlice>();

        foreach (var groupId in orderedGroups)
        {
            var isCommunity = communitySet.Contains(groupId);
            var messages = messagesByGroup.GetValueOrDefault(groupId) ?? [];
            var displayName = reader.ResolveGroupDisplayName(groupId, messages.LastOrDefault());
            var rule = matchedRules[groupId];
            var reading = rule.Options;
            var groupTag = groupTags[groupId];

            var stats = ComputeMessageStats(messages, reading);
            var groupItemsAll = workflow.Items
                .Where(item => item.Sources.Any(source => source.GroupId == groupId))
                .ToArray();
            var groupItems14d = groupItemsAll
                .Where(item => item.Sources.Any(source => source.GroupId == groupId &&
                    source.SentAtUtc >= windowStartUtc && source.SentAtUtc < windowEndExclusiveUtc))
                .ToArray();

            var activeRuleCount = activeRelevanceRules.Values.Count(r => r.GroupIds.Contains(groupId, StringComparer.Ordinal));
            var estimatedGroupBatches = EstimateBatches(messages, isCommunity, reading, learning.Settings);

            groupRecords.Add(new InventoryGroupRecord(
                GroupTag: groupTag,
                GroupId: groupId,
                GroupIdMasked: MaskGroupId(groupId),
                GroupName: displayName,
                GroupKind: isCommunity ? "community" : "official",
                RuleId: rule.Id,
                RuleName: rule.Name,
                ReadWebLinks: reading.ReadWebLinks,
                ReadImages: reading.ReadImages,
                ReadFiles: reading.ReadFiles,
                VerifyWithProgram: rule.VerifiesExtractionWithProgram,
                VerifyWithAi: rule.VerifiesExtractionWithAi,
                HasCustomInstructions: !string.IsNullOrWhiteSpace(rule.Instructions),
                Messages14d: stats.TotalMessages,
                ReadableMessages14d: stats.ReadableMessages,
                ImageOnlyMessages14d: stats.ImageOnlyMessages,
                LinkMessages14d: stats.LinkMessages,
                ImageMessages14d: stats.ImageMessages,
                FileMessages14d: stats.FileMessages,
                ReplyMessages14d: stats.ReplyMessages,
                ScheduleSignalMessages14d: stats.ScheduleSignalMessages,
                RescheduleCancelSignalMessages14d: stats.RescheduleCancelSignalMessages,
                RegistrationSignalMessages14d: stats.RegistrationSignalMessages,
                ShortNoiseMessages14d: stats.ShortNoiseMessages,
                EstimatedBatches14d: estimatedGroupBatches,
                ActiveDays14d: stats.ActiveDays,
                FirstMessageUtc: messages.FirstOrDefault()?.ServerTimestampUtc,
                LastMessageUtc: messages.LastOrDefault()?.ServerTimestampUtc,
                HasGroupBackground: groupBackgrounds.ContainsKey(groupId),
                HasUserGroupMemory: groupRevisions.ContainsKey(groupId),
                HasGroupNote: groupNotes.ContainsKey(groupId),
                ActiveLearnedRuleCount: activeRuleCount,
                CardsAllByStatus: CountCardsByStatus(groupItemsAll, unrelatedMap),
                Cards14dByStatus: CountCardsByStatus(groupItems14d, unrelatedMap)));

            if (messages.Length > 0)
            {
                allCandidates.AddRange(BuildCandidateSlicesForGroup(
                    groupId, groupTag, displayName, isCommunity, rule, messages,
                    groupItemsAll, learning.Settings, windowStartUtc, windowEndExclusiveUtc));
            }
        }

        var authorizedItemsAll = workflow.Items
            .Where(item => item.Sources.Any(source => allAuthorizedSet.Contains(source.GroupId)))
            .ToArray();
        var authorizedItems14d = authorizedItemsAll
            .Where(item => item.Sources.Any(source => allAuthorizedSet.Contains(source.GroupId) &&
                source.SentAtUtc >= windowStartUtc && source.SentAtUtc < windowEndExclusiveUtc))
            .ToArray();

        var totalCardsAll = CountCardsByStatus(authorizedItemsAll, unrelatedMap);
        var totalCards14d = CountCardsByStatus(authorizedItems14d, unrelatedMap);

        var (devSlices, holdoutSlices) = SelectStratifiedDevAndHoldoutSlices(allCandidates);
        VerifyDisjointSlices(devSlices, holdoutSlices);

        var inventoryReport = new InventoryReport(
            GeneratedAtUtc: DateTimeOffset.UtcNow,
            SnapshotDir: snapshotDir,
            AccountIdMasked: MaskGroupId(reader.AccountId),
            ArchiveMaxMessageUtc: tMaxUtc,
            AuthorizedMaxMessageUtc: authMaxUtc,
            WindowStartUtc: windowStartUtc,
            WindowEndUtc: tMaxUtc,
            WindowDays: InventoryWindowDays,
            OfficialGroupCount: officialIds.Length,
            CommunityGroupCount: communityIds.Length,
            TotalAuthorizedGroupCount: allAuthorizedIds.Length,
            ActiveGroupCount14d: groupRecords.Count(g => g.Messages14d > 0),
            TotalMessages14d: groupRecords.Sum(g => g.Messages14d),
            TotalReadableMessages14d: groupRecords.Sum(g => g.ReadableMessages14d),
            TotalLinkMessages14d: groupRecords.Sum(g => g.LinkMessages14d),
            TotalImageMessages14d: groupRecords.Sum(g => g.ImageMessages14d),
            TotalFileMessages14d: groupRecords.Sum(g => g.FileMessages14d),
            TotalReplyMessages14d: groupRecords.Sum(g => g.ReplyMessages14d),
            TotalEstimatedBatches14d: groupRecords.Sum(g => g.EstimatedBatches14d),
            HasWorkspaceMemory: !string.IsNullOrWhiteSpace(hydrated.WorkspaceMemory),
            ManualRejectRuleCount: learning.ManualRejectRules.Count,
            ActiveLearnedRuleCount: activeRelevanceRules.Count,
            OfficialQuietWindowMinutes: learning.Settings.OfficialGroupQuietWindowMinutes,
            OfficialMaxAgeMinutes: learning.Settings.OfficialGroupMaxAgeMinutes,
            CommunityIntervalMinutes: learning.Settings.CommunitySummaryIntervalMinutes,
            ExistingCardsAllAuthorized: totalCardsAll,
            ExistingCards14dAuthorized: totalCards14d,
            DevSliceCount: devSlices.Count,
            DevTotalMessages: devSlices.Sum(s => s.MessageCount),
            DevEstimatedBatches: devSlices.Sum(s => s.EstimatedBatches),
            HoldoutSliceCount: holdoutSlices.Count,
            HoldoutTotalMessages: holdoutSlices.Sum(s => s.MessageCount),
            HoldoutEstimatedBatches: holdoutSlices.Sum(s => s.EstimatedBatches),
            Groups: groupRecords.ToArray());

        var devFile = new RealReplaySliceFile(
            Schema: "real-academic-replay-slices/v1",
            Split: "dev",
            GeneratedAtUtc: DateTimeOffset.UtcNow,
            SnapshotDir: snapshotDir,
            WindowStartUtc: windowStartUtc,
            WindowEndUtc: tMaxUtc,
            SliceCount: devSlices.Count,
            TotalMessages: devSlices.Sum(s => s.MessageCount),
            TotalReadableMessages: devSlices.Sum(s => s.ReadableMessageCount),
            TotalEstimatedBatches: devSlices.Sum(s => s.EstimatedBatches),
            CoveredStrata: devSlices.SelectMany(s => s.Strata).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray(),
            Slices: devSlices.ToArray());

        var holdoutFile = new RealReplaySliceFile(
            Schema: "real-academic-replay-slices/v1",
            Split: "holdout",
            GeneratedAtUtc: DateTimeOffset.UtcNow,
            SnapshotDir: snapshotDir,
            WindowStartUtc: windowStartUtc,
            WindowEndUtc: tMaxUtc,
            SliceCount: holdoutSlices.Count,
            TotalMessages: holdoutSlices.Sum(s => s.MessageCount),
            TotalReadableMessages: holdoutSlices.Sum(s => s.ReadableMessageCount),
            TotalEstimatedBatches: holdoutSlices.Sum(s => s.EstimatedBatches),
            CoveredStrata: holdoutSlices.SelectMany(s => s.Strata).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray(),
            Slices: holdoutSlices.ToArray());

        var inventoryJsonPath = Path.Combine(auditRoot, "inventory.json");
        var inventoryMdPath = Path.Combine(auditRoot, "inventory-summary.md");
        var devPath = Path.Combine(auditRoot, "slices-dev.json");
        var holdoutPath = Path.Combine(auditRoot, "slices-holdout.json");

        await File.WriteAllTextAsync(inventoryJsonPath, JsonSerializer.Serialize(inventoryReport, JsonOptions), Encoding.UTF8);
        await File.WriteAllTextAsync(inventoryMdPath, BuildInventoryMarkdown(inventoryReport, devFile, holdoutFile), Encoding.UTF8);
        await File.WriteAllTextAsync(devPath, JsonSerializer.Serialize(devFile, JsonOptions), Encoding.UTF8);
        await File.WriteAllTextAsync(holdoutPath, JsonSerializer.Serialize(holdoutFile, JsonOptions), Encoding.UTF8);

        output.WriteLine($"Inventory complete: {allAuthorizedIds.Length} authorized groups ({officialIds.Length} official, {communityIds.Length} community), {inventoryReport.TotalMessages14d} messages in 14d.");
        output.WriteLine($"Dev slices: {devFile.SliceCount} slices, {devFile.TotalMessages} messages, ~{devFile.TotalEstimatedBatches} batches -> {devPath}");
        output.WriteLine($"Holdout slices: {holdoutFile.SliceCount} slices, {holdoutFile.TotalMessages} messages, ~{holdoutFile.TotalEstimatedBatches} batches -> {holdoutPath}");
        output.WriteLine($"Summary: {inventoryMdPath}");
    }

    [RealAcademicReplayFact]
    public async Task RunRealArchiveReplay()
    {
        var sliceFilePath = Environment.GetEnvironmentVariable("QQAI_REAL_REPLAY_SLICE_FILE");
        Assert.False(string.IsNullOrWhiteSpace(sliceFilePath), "QQAI_REAL_REPLAY_SLICE_FILE must point to slices-dev.json or slices-holdout.json.");
        Assert.True(File.Exists(sliceFilePath), $"Slice file not found: {sliceFilePath}");

        var sliceFile = JsonSerializer.Deserialize<RealReplaySliceFile>(
            await File.ReadAllTextAsync(sliceFilePath, Encoding.UTF8), JsonOptions)
            ?? throw new InvalidDataException("Empty real replay slice file.");

        var snapshotDir = Environment.GetEnvironmentVariable("QQAI_REAL_REPLAY_SNAPSHOT_DIR") is { Length: > 0 } configuredSnap
            ? configuredSnap
            : sliceFile.SnapshotDir;
        var outputDir = Environment.GetEnvironmentVariable("QQAI_REAL_REPLAY_OUTPUT") is { Length: > 0 } configuredOut
            ? configuredOut
            : Path.Combine(DefaultAuditRoot, $"replay-{sliceFile.Split}-{DateTime.Now:yyyyMMdd-HHmmss}");
        var sliceFilter = (Environment.GetEnvironmentVariable("QQAI_REAL_REPLAY_SLICE_IDS") ?? "")
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var modelId = Environment.GetEnvironmentVariable("QQAI_REAL_REPLAY_MODEL") is { Length: > 0 } configuredModel
            ? configuredModel
            : "gpt-6.1-terra";
        var effort = Environment.GetEnvironmentVariable("QQAI_REAL_REPLAY_EFFORT") is { Length: > 0 } configuredEffort
            ? configuredEffort
            : "medium";
        var reviewOverride = Environment.GetEnvironmentVariable("QQAI_REAL_REPLAY_REVIEW_SCHEDULES") switch
        {
            "1" => (bool?)true,
            "0" => false,
            _ => null
        };
        var offlineLinks = Environment.GetEnvironmentVariable("QQAI_REAL_REPLAY_OFFLINE_LINKS") == "1";

        var selectedSlices = sliceFile.Slices
            .Where(slice => sliceFilter.Count == 0 || sliceFilter.Contains(slice.SliceId))
            .ToArray();
        Assert.NotEmpty(selectedSlices);

        Directory.CreateDirectory(outputDir);
        using var reader = RealArchiveSnapshotReader.OpenReadOnly(snapshotDir);
        using var cts = new CancellationTokenSource(TimeSpan.FromHours(2));

        var results = new List<RealReplaySliceResult>();
        var totalWatch = Stopwatch.StartNew();
        foreach (var slice in selectedSlices)
        {
            var result = await RunSingleSliceAsync(
                reader, slice, outputDir, modelId, effort, reviewOverride, offlineLinks, cts.Token);
            results.Add(result);
            output.WriteLine($"{result.Id} ({result.GroupTag}/{result.GroupKind}): {result.Verdict} | batches={result.Batches.Length} calls={result.ModelCalls} in={result.InputTokens} out={result.OutputTokens} ms={result.DurationMs}" +
                (result.InfraError is { } error ? $" | error={error}" : ""));
        }
        totalWatch.Stop();

        await WriteReplayReportAsync(outputDir, sliceFilePath, snapshotDir, modelId, effort, reviewOverride, results, totalWatch.ElapsedMilliseconds, cts.Token);
        output.WriteLine($"Replay report: {Path.Combine(outputDir, "report.md")}");
    }

    private static async Task<RealReplaySliceResult> RunSingleSliceAsync(
        RealArchiveSnapshotReader reader,
        RealReplaySliceSpec slice,
        string outputDir,
        string modelId,
        string effort,
        bool? reviewOverride,
        bool offlineLinks,
        CancellationToken token)
    {
        var rawDir = Path.Combine(outputDir, "raw");
        Directory.CreateDirectory(rawDir);
        var sliceWatch = Stopwatch.StartNew();
        var recorder = new RecordingAiClient(new CodexCliAiClient(), rawDir, slice.SliceId);
        var tempDbPath = Path.Combine(outputDir, $"store-{slice.SliceId}-{Guid.NewGuid():N}.db");

        try
        {
            using var baselineHydrated = reader.HydrateWorkflowStore(Path.Combine(outputDir, $"_base-{slice.SliceId}-{Guid.NewGuid():N}"));
            var baselineWorkflow = baselineHydrated.Store.Snapshot(includeTimetableItems: false);
            var baselineCommunitySet = baselineWorkflow.CommunityGroupIds.ToHashSet(StringComparer.Ordinal);
            var baselineAuthorizedSet = baselineWorkflow.GroupIds.Concat(baselineWorkflow.CommunityGroupIds).ToHashSet(StringComparer.Ordinal);
            var baselineActiveRules = baselineHydrated.Store.ReadActiveRelevanceRules(baselineAuthorizedSet);
            var baselineUnrelated = AcademicNoticeRelevance.Classify(
                baselineWorkflow, baselineHydrated.Profile, new HashSet<string>(StringComparer.Ordinal),
                baselineHydrated.WorkspaceMemory, baselineCommunitySet, baselineActiveRules);
            var existingWindowCards = baselineWorkflow.Items
                .Where(item => item.Sources.Any(source =>
                    source.GroupId == slice.GroupId &&
                    source.SentAtUtc >= slice.StartUtc &&
                    source.SentAtUtc < slice.EndUtc))
                .Select(item => ToCardSnapshot(item, baselineUnrelated))
                .ToArray();

            using var isolated = reader.CreatePreWindowIsolatedStore(tempDbPath, slice.StartUtc);
            var store = isolated.Store;
            var initialSnapshot = store.Snapshot(includeTimetableItems: false);
            var officialIds = initialSnapshot.GroupIds.ToArray();
            var communityIds = initialSnapshot.CommunityGroupIds.ToArray();
            var officialSet = officialIds.ToHashSet(StringComparer.Ordinal);
            var communitySet = communityIds.ToHashSet(StringComparer.Ordinal);
            var authorizedSet = officialIds.Concat(communityIds).ToHashSet(StringComparer.Ordinal);
            var learning = store.ReadLearningSnapshot(authorizedSet);
            var matchedRules = isolated.MatchReadingRules(officialIds, communityIds);

            var isCommunity = string.Equals(slice.GroupKind, "community", StringComparison.OrdinalIgnoreCase) ||
                communitySet.Contains(slice.GroupId);
            var rule = matchedRules.GetValueOrDefault(slice.GroupId)
                ?? new AcademicReadingRule(
                    isCommunity ? "other" : "official",
                    isCommunity ? "其他群聊" : "官方通知",
                    isCommunity ? AcademicReadingMode.Community : AcademicReadingMode.Official,
                    "", [], []);
            var reading = rule.Options;
            var verifyProgram = rule.VerifiesExtractionWithProgram;
            var verifyAi = reviewOverride ?? rule.VerifiesExtractionWithAi;
            var advancedChecks = reading.Checks ?? AcademicRuleChecks.From(learning.Settings.Advanced);
            var effectiveAdvanced = learning.Settings.Advanced.WithChecks(advancedChecks);

            var authorizedFloor = initialSnapshot.EnabledAtUtc?.AddDays(-7) ?? slice.StartUtc.AddDays(-7);
            var lookbackStart = slice.StartUtc - TimeSpan.FromDays(Math.Max(7, Math.Ceiling(reading.MaximumBefore.TotalDays)));
            if (lookbackStart < authorizedFloor) lookbackStart = authorizedFloor;

            var groupMessagesWithLookback = reader.ReadGroupMessages([slice.GroupId], lookbackStart, slice.EndUtc);
            var groupName = reader.ResolveGroupDisplayName(slice.GroupId, groupMessagesWithLookback.LastOrDefault());
            var windowMessages = groupMessagesWithLookback
                .Where(message => message.ServerTimestampUtc >= slice.StartUtc && message.ServerTimestampUtc < slice.EndUtc)
                .OrderBy(message => message.ServerTimestampUtc)
                .ThenBy(message => message.MessageId, StringComparer.Ordinal)
                .ToArray();

            var replyStore = new ReadOnlySnapshotReplyStore(reader, slice.GroupId, groupMessagesWithLookback);
            using var offlineHttp = offlineLinks ? new HttpClient(new OfflineNotFoundHandler()) : null;
            var materials = offlineLinks
                ? new AcademicNoticeMaterialReader(new PublicWebService(offlineHttp!), (_, _) => Task.FromResult<string?>(null))
                : AcademicNoticeMaterialReader.Create();
            var extractor = new AcademicNoticeExtractor(recorder, materials, reviewSchedules: verifyAi);

            var preWindowItemIds = initialSnapshot.Items.Select(item => item.Id).ToHashSet(StringComparer.Ordinal);
            var preWindowVersions = initialSnapshot.Items.ToDictionary(
                item => item.Id,
                item => (item.PreviousValues?.Count ?? 0, item.Sources.Count, item.Status, item.Value.Date, item.Value.Time, item.Value.Location),
                StringComparer.Ordinal);

            var batchResults = new List<RealReplayBatchResult>();
            using var checksScope = AcademicNoticeExtractor.UseBatchOptions(effectiveAdvanced);

            if (isCommunity)
            {
                await RunCommunitySliceBatchesAsync(
                    store, extractor, recorder, replyStore, reader, isolated,
                    slice, groupName, rule, reading, learning.Settings,
                    groupMessagesWithLookback, authorizedFloor, authorizedSet, communitySet,
                    modelId, effort, verifyProgram, verifyAi, batchResults, token).ConfigureAwait(false);
            }
            else
            {
                await RunOfficialSliceBatchesAsync(
                    store, extractor, recorder, replyStore, reader, isolated,
                    slice, groupName, rule, reading, learning.Settings,
                    groupMessagesWithLookback, windowMessages, authorizedFloor, authorizedSet, communitySet,
                    modelId, effort, verifyProgram, verifyAi, batchResults, token).ConfigureAwait(false);
            }

            var finalSnapshot = store.Snapshot(includeTimetableItems: false);
            var finalActiveRules = store.ReadActiveRelevanceRules(authorizedSet);
            var finalUnrelated = AcademicNoticeRelevance.Classify(
                finalSnapshot, isolated.Profile, new HashSet<string>(StringComparer.Ordinal),
                isolated.WorkspaceMemory, communitySet, finalActiveRules);

            var finalCards = finalSnapshot.Items
                .Select(item => ToCardSnapshot(item, finalUnrelated))
                .ToArray();
            var windowMessageIdSet = windowMessages.Select(m => m.MessageId).ToHashSet(StringComparer.Ordinal);
            var windowNewOrUpdatedCards = finalSnapshot.Items
                .Where(item =>
                    !preWindowItemIds.Contains(item.Id) ||
                    item.Sources.Any(s => windowMessageIdSet.Contains(s.MessageId)) ||
                    (preWindowVersions.TryGetValue(item.Id, out var prev) &&
                        ((item.PreviousValues?.Count ?? 0) != prev.Item1 ||
                         item.Sources.Count != prev.Item2 ||
                         item.Status != prev.Item3 ||
                         item.Value.Date != prev.Item4 ||
                         item.Value.Time != prev.Item5 ||
                         item.Value.Location != prev.Item6)))
                .Select(item => ToCardSnapshot(item, finalUnrelated))
                .ToArray();

            var finalCalendar = BuildCalendarSpecs(finalSnapshot);
            sliceWatch.Stop();

            return new RealReplaySliceResult(
                Id: slice.SliceId,
                Category: $"{slice.GroupKind}:{slice.Strata.FirstOrDefault() ?? "general"}",
                Verdict: "succeeded",
                Grading: slice.Rationale,
                MustNot: [],
                GroupTag: slice.GroupTag,
                GroupName: groupName,
                GroupKind: slice.GroupKind,
                StartUtc: slice.StartUtc,
                EndUtc: slice.EndUtc,
                PreWindowCardCount: preWindowItemIds.Count,
                Batches: batchResults.ToArray(),
                FinalCards: finalCards,
                WindowNewOrUpdatedCards: windowNewOrUpdatedCards,
                ExistingSnapshotWindowCards: existingWindowCards,
                Calendar: finalCalendar,
                FinalChecks: [],
                InputTokens: recorder.InputTokens,
                CachedInputTokens: recorder.CachedInputTokens,
                OutputTokens: recorder.OutputTokens,
                ModelCalls: recorder.Calls,
                DurationMs: sliceWatch.ElapsedMilliseconds,
                InfraError: null);
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            sliceWatch.Stop();
            return new RealReplaySliceResult(
                Id: slice.SliceId,
                Category: $"{slice.GroupKind}:{slice.Strata.FirstOrDefault() ?? "general"}",
                Verdict: "error",
                Grading: slice.Rationale,
                MustNot: [],
                GroupTag: slice.GroupTag,
                GroupName: slice.GroupName,
                GroupKind: slice.GroupKind,
                StartUtc: slice.StartUtc,
                EndUtc: slice.EndUtc,
                PreWindowCardCount: 0,
                Batches: [],
                FinalCards: [],
                WindowNewOrUpdatedCards: [],
                ExistingSnapshotWindowCards: [],
                Calendar: [],
                FinalChecks: [],
                InputTokens: recorder.InputTokens,
                CachedInputTokens: recorder.CachedInputTokens,
                OutputTokens: recorder.OutputTokens,
                ModelCalls: recorder.Calls,
                DurationMs: sliceWatch.ElapsedMilliseconds,
                InfraError: $"{error.GetType().Name}: {error.Message}");
        }
        finally
        {
            foreach (var suffix in new[] { "", "-wal", "-shm" })
            {
                try { File.Delete(tempDbPath + suffix); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }
    }

    private static async Task RunOfficialSliceBatchesAsync(
        AcademicWorkflowStore store,
        AcademicNoticeExtractor extractor,
        RecordingAiClient recorder,
        ReadOnlySnapshotReplyStore replyStore,
        RealArchiveSnapshotReader reader,
        HydratedWorkflowContext isolated,
        RealReplaySliceSpec slice,
        string groupName,
        AcademicReadingRule rule,
        AcademicReadingOptions reading,
        AcademicLearningSettings settings,
        IReadOnlyList<CanonicalMessage> groupMessagesWithLookback,
        IReadOnlyList<CanonicalMessage> windowMessages,
        DateTimeOffset authorizedFloor,
        IReadOnlySet<string> authorizedSet,
        IReadOnlySet<string> communitySet,
        string modelId,
        string effort,
        bool verifyProgram,
        bool verifyAi,
        List<RealReplayBatchResult> batchResults,
        CancellationToken token)
    {
        var readableWindow = windowMessages.Where(message => IsReadableAcademicMessage(message, reading)).ToArray();
        var batches = PartitionOfficialBatches(readableWindow, settings);
        var lookupLimits = AcademicLookupLimits.From(reading);

        for (var index = 0; index < batches.Count; index++)
        {
            token.ThrowIfCancellationRequested();
            var batchMessages = batches[index];
            var batchAtUtc = batchMessages[^1].ServerTimestampUtc;
            recorder.Label = $"b{index + 1}";
            var batchWatch = Stopwatch.StartNew();
            var failures = new List<string>();

            var notices = new List<AcademicNotice>(batchMessages.Length);
            var availableBeforeBatch = groupMessagesWithLookback
                .Where(message => message.ServerTimestampUtc <= batchAtUtc)
                .ToArray();
            var contextBudget = AcademicNoticeExtractor.MaximumBatchCharacters -
                Math.Min(batchMessages.Sum(m => AcademicNoticeContextSelector.PlainText(m).Length), AcademicNoticeExtractor.MaximumBatchCharacters / 2);

            for (var i = 0; i < batchMessages.Length; i++)
            {
                var message = batchMessages[i];
                var notice = CreateNoticeFromCanonical(message, groupName, isCommunity: false, reading);
                var lookbackSpan = message.Elements.Any(e => e.Kind == MessageElementKind.ReplyReference)
                    ? (reading.Window.Before > AcademicNoticeContextSelector.BackgroundWindow ? reading.Window.Before : AcademicNoticeContextSelector.BackgroundWindow)
                    : AcademicNoticeContextSelector.InitialLookback(notice.Text, reading.Window);
                var ctxStart = message.ServerTimestampUtc - lookbackSpan;
                if (ctxStart < authorizedFloor) ctxStart = authorizedFloor;
                var ctxEnd = message.ServerTimestampUtc + reading.Window.After;
                if (ctxEnd > batchAtUtc.AddTicks(1)) ctxEnd = batchAtUtc.AddTicks(1);

                var neighbors = availableBeforeBatch
                    .Where(candidate => candidate.MessageId != message.MessageId &&
                        candidate.ServerTimestampUtc >= ctxStart &&
                        candidate.ServerTimestampUtc < ctxEnd)
                    .ToList();
                foreach (var replyId in LiveDesktopSession.AcademicReplyIds(message).Take(2))
                {
                    if (neighbors.All(n => n.MessageId != replyId) &&
                        replyStore.TryGetMessage(replyId, out var replied) &&
                        replied.ServerTimestampUtc >= authorizedFloor &&
                        replied.ServerTimestampUtc <= batchAtUtc)
                    {
                        neighbors.Add(replied);
                    }
                }
                var scope = new QueryScope([slice.GroupId], authorizedFloor, batchAtUtc.AddTicks(1), allowContext: true);
                var share = Math.Max(0, contextBudget / (batchMessages.Length - i));
                var selectedContext = AcademicReplyContext.Select(
                    message, groupName, neighbors, scope, replyStore, share, token.ThrowIfCancellationRequested, reading.Window);
                if (selectedContext.Count > 0)
                {
                    notice = notice with { Context = selectedContext };
                    contextBudget -= selectedContext.Sum(c => c.Text.Length);
                }
                notices.Add(notice);
            }

            var openFragments = store.ReadOpenFragments(slice.GroupId, batchAtUtc);
            if (openFragments.Count > 0)
            {
                for (var i = 0; i < notices.Count; i++)
                    notices[i] = notices[i] with { OpenFragments = openFragments };
            }

            var currentSnapshot = store.Snapshot(includeTimetableItems: false);
            var activeRules = store.ReadActiveRelevanceRules(authorizedSet);
            var autoUnrelatedIds = AcademicNoticeRelevance.Classify(
                currentSnapshot, isolated.Profile, new HashSet<string>(StringComparer.Ordinal),
                isolated.WorkspaceMemory, communitySet, activeRules).Keys.ToHashSet(StringComparer.Ordinal);

            store.AttachSavedItemComparisons(notices, authorizedSet, batchAtUtc, autoUnrelatedIds);
            var savedQuestions = store.ReadClarifications(authorizedSet)
                .Where(q => q.Status is AcademicClarificationStatus.Answered or AcademicClarificationStatus.Dismissed).ToArray();
            if (savedQuestions.Length > 0)
            {
                AcademicActivityClarificationRead.Attach(notices, (notice, _) =>
                    store.BuildActivityClarificationContext(notice, authorizedSet, savedQuestions: savedQuestions));
            }

            var rulePrompt = !string.IsNullOrWhiteSpace(rule.Instructions) && rule.Mode != AcademicReadingMode.Excluded
                ? AcademicWorkflowStore.BuildReadingRulesPrompt([(notices[0].Source, rule)])
                : null;
            var dynamicMemory = store.BuildDynamicMemoryPrompt(authorizedSet, notices, rulePrompt);

            IReadOnlyDictionary<string, IReadOnlyList<AcademicCandidate>>? extracted = null;
            try
            {
                extracted = await AcademicContextExpansion.RunAsync(
                    notices,
                    part => extractor.ExtractAsync(
                        part, token,
                        workspaceMemory: isolated.WorkspaceMemory,
                        dynamicContextMemory: dynamicMemory,
                        modelId: modelId,
                        reasoningEffort: effort,
                        acceptPartialResults: true,
                        verifyWithProgram: verifyProgram,
                        verifyWithAi: verifyAi),
                    (notice, request, ct) => ExpandFromSnapshotAsync(
                        store, reader, availableBeforeBatch, groupName, reading, authorizedFloor, batchAtUtc,
                        authorizedSet, autoUnrelatedIds, notice, request, ct),
                    token,
                    _ => lookupLimits).ConfigureAwait(false);
            }
            catch (Exception error) when (error is InvalidDataException or LocalAiException)
            {
                failures.Add($"{groupName} 第{index + 1}批整理失败：{error.Message}" +
                    (AcademicNoticeExtractor.RejectionReason(error) is { } reason ? $"（{reason}）" : ""));
            }

            if (extracted is not null)
            {
                if (extracted is AcademicExtractionResult extractionResult)
                {
                    foreach (var (messageId, failure) in extractionResult.Failures)
                        failures.Add($"{messageId} 未通过核对：{failure}");
                }
                var failedNotices = AcademicExtractionResult.FailedNotices(extracted);
                var applyRows = new List<(AcademicJob Job, IReadOnlyList<AcademicCandidate> Candidates)>();
                foreach (var notice in notices)
                {
                    if (failedNotices.ContainsKey(notice.Source.MessageId)) continue;
                    if (extracted.GetValueOrDefault(notice.Source.MessageId) is not { } candidates) continue;
                    store.Enqueue(notice.Source);
                    var job = store.GetDueJobs(batchAtUtc.AddMinutes(1), 64)
                        .FirstOrDefault(candidate => candidate.Source.MessageId == notice.Source.MessageId);
                    if (job is null)
                    {
                        failures.Add($"{notice.Source.MessageId} 没有进入整理队列");
                        continue;
                    }
                    applyRows.Add((job, candidates));
                }
                var modelItems = notices
                    .Select(notice => (
                        Id: notice.Source.MessageId,
                        Items: (IReadOnlyList<AcademicItem>)(notice.ExistingItems ?? [])
                            .Concat(notice.CatalogSavedItems)
                            .DistinctBy(item => item.Id, StringComparer.Ordinal)
                            .ToArray()))
                    .Where(entry => entry.Items.Count > 0)
                    .ToDictionary(entry => entry.Id, entry => entry.Items, StringComparer.Ordinal);
                if (applyRows.Count > 0)
                    store.ApplyBatch(applyRows, batchAtUtc, modelItems, notices);
            }

            var afterSnapshot = store.Snapshot(includeTimetableItems: false);
            var afterUnrelated = AcademicNoticeRelevance.Classify(
                afterSnapshot, isolated.Profile, new HashSet<string>(StringComparer.Ordinal),
                isolated.WorkspaceMemory, communitySet, store.ReadActiveRelevanceRules(authorizedSet));
            batchWatch.Stop();
            batchResults.Add(new RealReplayBatchResult(
                Index: index + 1,
                At: batchAtUtc,
                MessageIds: batchMessages.Select(m => m.MessageId).ToArray(),
                RawReplyPaths: recorder.TakeBatchPaths(),
                ExtractionFailures: failures.ToArray(),
                ActionNotes: [],
                Cards: afterSnapshot.Items.Select(item => ToCardSnapshot(item, afterUnrelated)).ToArray(),
                Calendar: BuildCalendarSpecs(afterSnapshot),
                Checks: [],
                DurationMs: batchWatch.ElapsedMilliseconds));
        }
    }

    private static async Task RunCommunitySliceBatchesAsync(
        AcademicWorkflowStore store,
        AcademicNoticeExtractor extractor,
        RecordingAiClient recorder,
        ReadOnlySnapshotReplyStore replyStore,
        RealArchiveSnapshotReader reader,
        HydratedWorkflowContext isolated,
        RealReplaySliceSpec slice,
        string groupName,
        AcademicReadingRule rule,
        AcademicReadingOptions reading,
        AcademicLearningSettings settings,
        IReadOnlyList<CanonicalMessage> groupMessagesWithLookback,
        DateTimeOffset authorizedFloor,
        IReadOnlySet<string> authorizedSet,
        IReadOnlySet<string> communitySet,
        string modelId,
        string effort,
        bool verifyProgram,
        bool verifyAi,
        List<RealReplayBatchResult> batchResults,
        CancellationToken token)
    {
        var intervalMinutes = Math.Max(30, settings.CommunitySummaryIntervalMinutes);
        var interval = TimeSpan.FromMinutes(intervalMinutes);
        var lookupLimits = AcademicLookupLimits.From(reading);
        var processedIds = new HashSet<string>(StringComparer.Ordinal);
        var batchIndex = 0;

        for (var tickStart = slice.StartUtc; tickStart < slice.EndUtc; tickStart = tickStart + interval)
        {
            var tickEnd = tickStart + interval;
            if (tickEnd > slice.EndUtc) tickEnd = slice.EndUtc;

            var transcriptStart = AcademicWorkflowController.CommunityTranscriptStart(tickStart, tickEnd, authorizedFloor);
            var tickMessages = groupMessagesWithLookback
                .Where(m => m.ServerTimestampUtc >= transcriptStart && m.ServerTimestampUtc < tickEnd)
                .OrderBy(m => m.ServerTimestampUtc)
                .ThenBy(m => m.MessageId, StringComparer.Ordinal)
                .ToArray();
            if (!tickMessages.Any(m => m.ServerTimestampUtc >= tickStart && IsReadableAcademicMessage(m, reading) && !processedIds.Contains(m.MessageId)))
                continue;

            var dict = tickMessages.ToDictionary(m => m.MessageId, StringComparer.Ordinal);
            var scope = new QueryScope([slice.GroupId], transcriptStart, tickEnd, allowContext: true);
            var replies = ScopedReplyEvidence.Resolve(dict, scope, replyStore, token.ThrowIfCancellationRequested);

            var tickNotices = tickMessages
                .Where(m => IsReadableAcademicMessage(m, reading))
                .Select(m => CreateNoticeFromCanonical(m, groupName, isCommunity: true, reading, replies.GetValueOrDefault(m.MessageId)))
                .ToArray();

            var planned = AcademicCommunityReadBatch.Plan(
                tickNotices, tickStart, processedIds, _ => reading.CommunityOverlapMessages).ToArray();

            foreach (var communityBatch in planned)
            {
                token.ThrowIfCancellationRequested();
                batchIndex++;
                recorder.Label = $"b{batchIndex}";
                var batchWatch = Stopwatch.StartNew();
                var failures = new List<string>();
                var list = communityBatch.Anchors.Select(notice => notice with { Context = null, ReadsWebLinks = reading.ReadWebLinks }).ToList();
                var originalTranscript = communityBatch.Transcript.Concat(list).ToArray();
                var batchAtUtc = list[^1].Source.SentAtUtc;

                var currentSnapshot = store.Snapshot(includeTimetableItems: false);
                var autoUnrelatedIds = AcademicNoticeRelevance.Classify(
                    currentSnapshot, isolated.Profile, new HashSet<string>(StringComparer.Ordinal),
                    isolated.WorkspaceMemory, communitySet, store.ReadActiveRelevanceRules(authorizedSet))
                    .Keys.ToHashSet(StringComparer.Ordinal);
                store.AttachSavedItemComparisons(list, authorizedSet, batchAtUtc, autoUnrelatedIds);

                var rulePrompt = !string.IsNullOrWhiteSpace(rule.Instructions) && rule.Mode != AcademicReadingMode.Excluded
                    ? AcademicWorkflowStore.BuildReadingRulesPrompt([(list[0].Source, rule)])
                    : null;
                var dynamicMemory = store.BuildDynamicMemoryPrompt(authorizedSet, list, rulePrompt);

                IReadOnlyDictionary<string, IReadOnlyList<AcademicCandidate>>? extracted = null;
                var availableBeforeBatch = groupMessagesWithLookback
                    .Where(m => m.ServerTimestampUtc <= batchAtUtc)
                    .ToArray();
                try
                {
                    extracted = await AcademicContextExpansion.RunAsync(
                        list,
                        part => extractor.ExtractCommunityChronologicalAsync(
                            part,
                            part.All(item => item.Context is null) ? originalTranscript : SupplementCommunityTranscript(part, originalTranscript),
                            token,
                            workspaceMemory: isolated.WorkspaceMemory,
                            dynamicContextMemory: dynamicMemory,
                            modelId: modelId,
                            reasoningEffort: effort,
                            verifyWithProgram: verifyProgram,
                            verifyWithAi: verifyAi),
                        (notice, request, ct) => ExpandFromSnapshotAsync(
                            store, reader, availableBeforeBatch, groupName, reading, authorizedFloor, batchAtUtc,
                            authorizedSet, autoUnrelatedIds, notice, request, ct),
                        token,
                        _ => lookupLimits).ConfigureAwait(false);
                }
                catch (Exception error) when (error is InvalidDataException or LocalAiException)
                {
                    failures.Add($"{groupName} 普通群第{batchIndex}批整理失败：{error.Message}" +
                        (AcademicNoticeExtractor.RejectionReason(error) is { } reason ? $"（{reason}）" : ""));
                }

                if (extracted is not null)
                {
                    for (var i = 0; i < list.Count; i++)
                    {
                        var notice = list[i];
                        if (AcademicExtractionResult.BoundContext(extracted, notice.Source.MessageId) is { } sources)
                        {
                            list[i] = notice with
                            {
                                Context = sources.Concat(notice.Context ?? [])
                                    .OrderBy(item => item.IsBackgroundOnlyContext)
                                    .DistinctBy(item => (item.Source.MessageId, item.LinkedMaterial))
                                    .ToArray()
                            };
                        }
                    }
                    if (extracted is AcademicExtractionResult communityResult)
                    {
                        foreach (var (messageId, failure) in communityResult.Failures)
                            failures.Add($"{messageId} 未通过核对：{failure}");
                    }
                    var rows = list.Select(notice => (
                        notice.Source,
                        (IReadOnlyList<AcademicCandidate>)(extracted.GetValueOrDefault(notice.Source.MessageId) ?? []))).ToArray();
                    if (!store.TryApplyCommunityRetryBatch(store.Snapshot(false).CommunityAuthorizationVersion, slice.GroupId, batchAtUtc.AddMinutes(1), rows, list))
                        failures.Add($"{groupName} 普通群第{batchIndex}批结果未能写入");
                }

                foreach (var anchor in list) processedIds.Add(anchor.Source.MessageId);

                var afterSnapshot = store.Snapshot(includeTimetableItems: false);
                var afterUnrelated = AcademicNoticeRelevance.Classify(
                    afterSnapshot, isolated.Profile, new HashSet<string>(StringComparer.Ordinal),
                    isolated.WorkspaceMemory, communitySet, store.ReadActiveRelevanceRules(authorizedSet));
                batchWatch.Stop();
                batchResults.Add(new RealReplayBatchResult(
                    Index: batchIndex,
                    At: batchAtUtc,
                    MessageIds: list.Select(n => n.Source.MessageId).ToArray(),
                    RawReplyPaths: recorder.TakeBatchPaths(),
                    ExtractionFailures: failures.ToArray(),
                    ActionNotes: [],
                    Cards: afterSnapshot.Items.Select(item => ToCardSnapshot(item, afterUnrelated)).ToArray(),
                    Calendar: BuildCalendarSpecs(afterSnapshot),
                    Checks: [],
                    DurationMs: batchWatch.ElapsedMilliseconds));
            }
        }
    }

    private static Task<AcademicNotice?> ExpandFromSnapshotAsync(
        AcademicWorkflowStore store,
        RealArchiveSnapshotReader reader,
        IReadOnlyList<CanonicalMessage> availableGroupMessages,
        string groupName,
        AcademicReadingOptions reading,
        DateTimeOffset authorizedFloor,
        DateTimeOffset batchAtUtc,
        IReadOnlySet<string> authorizedSet,
        IReadOnlySet<string> autoUnrelatedIds,
        AcademicNotice notice,
        AcademicContextExpansionRequest request,
        CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var updatedNotice = notice;
        string? itemCoverage = null;

        if (request.RequestedExpandItemIds.Count > 0)
        {
            var existingIds = notice.ExpandedSavedItems.Select(item => item.ItemId).ToHashSet(StringComparer.Ordinal);
            var resolved = store.ResolveSavedItemDetails(notice, request.RequestedExpandItemIds, authorizedSet, out var rejectedCount, autoUnrelatedIds);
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
            updatedNotice = store.SearchAdditionalSavedItems(updatedNotice, request.QueryTerms, authorizedSet, out var searchStatus, autoUnrelatedIds);
            return Task.FromResult<AcademicNotice?>(updatedNotice with { LookupStatus = itemCoverage + searchStatus });
        }

        if (!request.HasMessageLookup || request.RemainingMessages <= 0)
            return Task.FromResult<AcademicNotice?>(updatedNotice with { LookupStatus = itemCoverage });

        var earliest = reading.EarliestLookup(updatedNotice.Source.SentAtUtc, authorizedFloor);
        var sent = updatedNotice.Source.SentAtUtc;
        var bounds = request.Direction switch
        {
            AcademicLookupDirection.Later => AcademicLookupWindow.Later(reading, sent, request.Round, batchAtUtc, request.WindowMinutes),
            AcademicLookupDirection.Search => AcademicLookupWindow.Earlier(reading, sent, request.Round, earliest, request.WindowMinutes ?? reading.MaxMinutesBefore),
            _ => AcademicLookupWindow.Earlier(reading, sent, request.Round, earliest, request.WindowMinutes)
        };
        if (bounds is not { } interval)
            return Task.FromResult<AcademicNotice?>(updatedNotice with { LookupStatus = itemCoverage + "所请求方向在授权时间内没有可查询的区间。" });

        var existingContext = (updatedNotice.Context ?? [])
            .Select(item => item.Source.MessageId)
            .Append(updatedNotice.Source.MessageId)
            .ToHashSet(StringComparer.Ordinal);

        var pool = availableGroupMessages.Where(m =>
            m.GroupId == updatedNotice.Source.GroupId &&
            m.ServerTimestampUtc >= interval.Start &&
            m.ServerTimestampUtc < interval.End &&
            !existingContext.Contains(m.MessageId));

        IEnumerable<CanonicalMessage> ordered = request.Direction switch
        {
            AcademicLookupDirection.Earlier => pool.OrderByDescending(m => m.ServerTimestampUtc).ThenByDescending(m => m.MessageId, StringComparer.Ordinal),
            AcademicLookupDirection.Later => pool.OrderBy(m => m.ServerTimestampUtc).ThenBy(m => m.MessageId, StringComparer.Ordinal),
            _ => pool.Where(m =>
            {
                var text = AcademicNoticeContextSelector.PlainText(m);
                return !string.IsNullOrWhiteSpace(text) && (request.QueryTerms.Count == 0 ||
                    request.QueryTerms.Any(term => text.Contains(term, StringComparison.OrdinalIgnoreCase)));
            }).OrderByDescending(m => m.ServerTimestampUtc).ThenByDescending(m => m.MessageId, StringComparer.Ordinal)
        };

        var role = request.Direction switch
        {
            AcademicLookupDirection.Later => AcademicLookupRole.Later,
            AcademicLookupDirection.Search => AcademicLookupRole.Search,
            _ => AcademicLookupRole.Earlier
        };
        var added = ordered
            .Take(request.RemainingMessages)
            .OrderBy(m => m.ServerTimestampUtc)
            .ThenBy(m => m.MessageId, StringComparer.Ordinal)
            .Select(m =>
            {
                var source = LiveDesktopSession.ToAcademicSource(
                    new AcademicArchiveMessageIndex(m.MessageId, m.GroupId, m.ServerTimestampUtc, m.SenderId),
                    groupName) with { IsCommunity = updatedNotice.Source.IsCommunity };
                return new AcademicNotice(
                    source,
                    AcademicNoticeContextSelector.PlainText(m),
                    m.SenderDisplayName,
                    IsHistoricalReferenceContext: role != AcademicLookupRole.Later && AcademicHistoricalReference.NeedsLookup(updatedNotice.Text),
                    IsExpandedContext: role != AcademicLookupRole.Later)
                {
                    LookupRole = role,
                    ArchiveReplyIds = LiveDesktopSession.AcademicReplyIds(m).ToArray(),
                    QqMentions = AcademicNoticeContextSelector.MentionsOf(m),
                    LinkedUrls = AcademicNoticeMaterialReader.ArchivedUrls(m),
                    MediaReferences = AcademicNoticeContextSelector.MediaOf(m, source)
                };
            })
            .Where(item => !string.IsNullOrWhiteSpace(item.Text))
            .ToArray();

        if (added.Length > 0)
        {
            var mergedContext = (updatedNotice.Context ?? [])
                .Where(item => !item.IsBackgroundOnlyContext)
                .Concat(added)
                .Concat(updatedNotice.Context ?? [])
                .DistinctBy(item => item.Source.MessageId, StringComparer.Ordinal)
                .Take(AcademicReadingOptions.UnlimitedContextCap)
                .ToArray();
            updatedNotice = updatedNotice with { Context = mergedContext };
        }

        var coverage = (itemCoverage ?? "") +
            $"本轮允许查询 {interval.Start.ToOffset(BeijingOffset):yyyy-MM-dd HH:mm zzz} 至 {interval.End.ToOffset(BeijingOffset):yyyy-MM-dd HH:mm zzz}，补充 {added.Length} 条消息。";
        return Task.FromResult<AcademicNotice?>(updatedNotice with { LookupStatus = coverage });
    }

    private static IReadOnlyList<AcademicNotice> SupplementCommunityTranscript(
        IReadOnlyList<AcademicNotice> notices,
        IReadOnlyList<AcademicNotice> original)
    {
        var anchors = notices.Select(notice => notice.Source.MessageId).ToHashSet(StringComparer.Ordinal);
        var supplemental = notices.SelectMany(notice => notice.Context ?? [])
            .Where(item => item.Source.GroupId == notices[0].Source.GroupId && !anchors.Contains(item.Source.MessageId))
            .DistinctBy(item => item.Source.MessageId, StringComparer.Ordinal)
            .ToArray();
        var maximum = AcademicCommunityReadBatch.MaximumCombinedCharacters - notices.Sum(notice => notice.Text.Length);
        var count = 0;
        var seen = new HashSet<string>(anchors, StringComparer.Ordinal);
        return supplemental.Concat(original).Where(item =>
        {
            if (item.Text.Length > maximum - count || !seen.Add(item.Source.MessageId)) return false;
            count += item.Text.Length;
            return true;
        }).ToArray();
    }

    private static AcademicNotice CreateNoticeFromCanonical(
        CanonicalMessage message,
        string groupName,
        bool isCommunity,
        AcademicReadingOptions reading,
        IReadOnlyList<string>? resolvedReplyIds = null)
    {
        var source = LiveDesktopSession.ToAcademicSource(
            new AcademicArchiveMessageIndex(message.MessageId, message.GroupId, message.ServerTimestampUtc, message.SenderId),
            groupName) with { IsCommunity = isCommunity };
        return new AcademicNotice(source, AcademicNoticeContextSelector.PlainText(message), message.SenderDisplayName)
        {
            ArchiveReplyIds = resolvedReplyIds ?? LiveDesktopSession.AcademicReplyIds(message).ToArray(),
            QqMentions = AcademicNoticeContextSelector.MentionsOf(message),
            LinkedUrls = AcademicNoticeMaterialReader.ArchivedUrls(message),
            IsMaterialOnlyMessage = AcademicNoticeMaterialReader.IsOnlyMaterial(message),
            MediaReferences = AcademicNoticeContextSelector.MediaOf(message, source),
            ReadsWebLinks = reading.ReadWebLinks
        };
    }

    private static bool IsReadableAcademicMessage(CanonicalMessage message, AcademicReadingOptions reading)
    {
        var text = AcademicNoticeContextSelector.PlainText(message);
        if (!string.IsNullOrWhiteSpace(text)) return true;
        return reading.ReadImages && message.Elements.Any(element => element.Kind == MessageElementKind.Image);
    }

    private static List<CanonicalMessage[]> PartitionOfficialBatches(
        IReadOnlyList<CanonicalMessage> readableMessages,
        AcademicLearningSettings settings)
    {
        var batches = new List<CanonicalMessage[]>();
        if (readableMessages.Count == 0) return batches;

        var quietMinutes = settings.OfficialGroupQuietWindowMinutes > 0
            ? settings.OfficialGroupQuietWindowMinutes
            : AcademicLearningSettings.DefaultOfficialGroupQuietWindowMinutes;
        var maxAgeMinutes = settings.OfficialGroupMaxAgeMinutes > 0
            ? settings.OfficialGroupMaxAgeMinutes
            : AcademicLearningSettings.DefaultOfficialGroupMaxAgeMinutes;
        var quietSpan = TimeSpan.FromMinutes(quietMinutes);
        var maxAgeSpan = TimeSpan.FromMinutes(maxAgeMinutes);
        const int maxAnchorChars = AcademicNoticeExtractor.MaximumBatchCharacters / 2;

        var current = new List<CanonicalMessage>();
        var chars = 0;
        var batchStart = readableMessages[0].ServerTimestampUtc;
        var lastAt = batchStart;

        foreach (var message in readableMessages)
        {
            var len = AcademicNoticeContextSelector.PlainText(message).Length;
            var exceedsGap = current.Count > 0 && message.ServerTimestampUtc - lastAt > quietSpan;
            var exceedsAge = current.Count > 0 && message.ServerTimestampUtc - batchStart > maxAgeSpan;
            var exceedsSize = current.Count >= AcademicNoticeExtractor.MaximumBatchSize ||
                (current.Count > 0 && chars + len > maxAnchorChars);

            if (exceedsGap || exceedsAge || exceedsSize)
            {
                batches.Add(current.ToArray());
                current.Clear();
                chars = 0;
                batchStart = message.ServerTimestampUtc;
            }

            current.Add(message);
            chars += len;
            lastAt = message.ServerTimestampUtc;
        }
        if (current.Count > 0) batches.Add(current.ToArray());
        return batches;
    }

    private static int EstimateBatches(
        IReadOnlyList<CanonicalMessage> messages,
        bool isCommunity,
        AcademicReadingOptions reading,
        AcademicLearningSettings settings)
    {
        var readable = messages.Where(m => IsReadableAcademicMessage(m, reading)).ToArray();
        if (readable.Length == 0) return 0;

        if (!isCommunity)
            return PartitionOfficialBatches(readable, settings).Count;

        var interval = TimeSpan.FromMinutes(Math.Max(30, settings.CommunitySummaryIntervalMinutes));
        var start = readable[0].ServerTimestampUtc;
        var end = readable[^1].ServerTimestampUtc.AddTicks(1);
        var processed = new HashSet<string>(StringComparer.Ordinal);
        var count = 0;
        for (var cursor = start; cursor < end; cursor = cursor + interval)
        {
            var tickEnd = cursor + interval;
            var slice = readable.Where(m => m.ServerTimestampUtc >= cursor && m.ServerTimestampUtc < tickEnd && !processed.Contains(m.MessageId)).ToArray();
            if (slice.Length == 0) continue;
            var notices = slice.Select(m => CreateNoticeFromCanonical(m, "g", isCommunity: true, reading)).ToArray();
            var planned = AcademicCommunityReadBatch.Plan(notices, cursor, processed, _ => reading.CommunityOverlapMessages).ToArray();
            count += planned.Length;
            foreach (var m in slice) processed.Add(m.MessageId);
        }
        return count;
    }

    private static MessageWindowStats ComputeMessageStats(IReadOnlyList<CanonicalMessage> messages, AcademicReadingOptions reading)
    {
        var readable = 0;
        var imageOnly = 0;
        var links = 0;
        var images = 0;
        var files = 0;
        var replies = 0;
        var scheduleSignals = 0;
        var rescheduleCancel = 0;
        var registration = 0;
        var shortNoise = 0;
        var activeDays = new HashSet<DateOnly>();

        foreach (var message in messages)
        {
            activeDays.Add(DateOnly.FromDateTime(message.ServerTimestampUtc.ToOffset(BeijingOffset).DateTime));
            var text = AcademicNoticeContextSelector.PlainText(message);
            var hasText = !string.IsNullOrWhiteSpace(text);
            var hasImage = message.Elements.Any(e => e.Kind == MessageElementKind.Image);
            var hasFile = message.Elements.Any(e => e.Kind == MessageElementKind.File);
            var hasLink = message.Elements.Any(e => e.Kind == MessageElementKind.Link) ||
                AcademicNoticeMaterialReader.ContainsPublicUrl(text);
            var hasReply = message.Elements.Any(e => e.Kind == MessageElementKind.ReplyReference);

            if (hasText || (reading.ReadImages && hasImage)) readable++;
            if (!hasText && hasImage) imageOnly++;
            if (hasLink) links++;
            if (hasImage) images++;
            if (hasFile) files++;
            if (hasReply) replies++;

            if (hasText)
            {
                var trimmed = text.Trim();
                var hasSched = ScheduleSignalRegex.IsMatch(trimmed);
                if (hasSched) scheduleSignals++;
                if (RescheduleCancelRegex.IsMatch(trimmed)) rescheduleCancel++;
                if (RegistrationSignalRegex.IsMatch(trimmed)) registration++;
                if (ChatNoiseRegex.IsMatch(trimmed) || (trimmed.Length <= 12 && !hasSched && !hasLink && !hasImage && !hasFile))
                    shortNoise++;
            }
        }

        return new MessageWindowStats(
            TotalMessages: messages.Count,
            ReadableMessages: readable,
            ImageOnlyMessages: imageOnly,
            LinkMessages: links,
            ImageMessages: images,
            FileMessages: files,
            ReplyMessages: replies,
            ScheduleSignalMessages: scheduleSignals,
            RescheduleCancelSignalMessages: rescheduleCancel,
            RegistrationSignalMessages: registration,
            ShortNoiseMessages: shortNoise,
            ActiveDays: activeDays.Count);
    }

    private static List<CandidateSlice> BuildCandidateSlicesForGroup(
        string groupId,
        string groupTag,
        string groupName,
        bool isCommunity,
        AcademicReadingRule rule,
        IReadOnlyList<CanonicalMessage> messages,
        IReadOnlyList<AcademicItem> groupItemsAll,
        AcademicLearningSettings settings,
        DateTimeOffset windowStartUtc,
        DateTimeOffset windowEndExclusiveUtc)
    {
        var reading = rule.Options;
        var candidates = new List<CandidateSlice>();

        // Partition group messages by Beijing calendar day, splitting overly dense days (> 55 msgs)
        // into 4-hour sub-windows (and capping any single burst to ~55 msgs) so slice cost stays bounded.
        var byDay = messages
            .GroupBy(m => DateOnly.FromDateTime(m.ServerTimestampUtc.ToOffset(BeijingOffset).DateTime))
            .OrderBy(g => g.Key)
            .ToArray();

        foreach (var dayGroup in byDay)
        {
            var dayMessages = dayGroup.OrderBy(m => m.ServerTimestampUtc).ThenBy(m => m.MessageId, StringComparer.Ordinal).ToArray();
            if (dayMessages.Length <= 55)
            {
                if (dayMessages.Length >= (isCommunity ? 8 : 3))
                    AddCandidate(dayMessages);
            }
            else
            {
                // Split dense day into 4-hour blocks (0..5), or chunk into <= 50-message contiguous bursts.
                var blocks = dayMessages.GroupBy(m => m.ServerTimestampUtc.ToOffset(BeijingOffset).Hour / 4).OrderBy(g => g.Key);
                foreach (var block in blocks)
                {
                    var blockMsgs = block.ToArray();
                    if (blockMsgs.Length <= 55)
                    {
                        if (blockMsgs.Length >= 8) AddCandidate(blockMsgs);
                    }
                    else
                    {
                        foreach (var chunk in blockMsgs.Chunk(45))
                        {
                            if (chunk.Length >= 10) AddCandidate(chunk);
                        }
                    }
                }
            }
        }

        // For sparse official groups where single days have few messages, also build 2-day and 3-day windows
        // so updates/follow-ups across adjacent days can be captured in a single slice.
        if (!isCommunity && byDay.Length >= 2)
        {
            for (var i = 0; i < byDay.Length; i++)
            {
                var merged = new List<CanonicalMessage>(byDay[i]);
                for (var j = i + 1; j < byDay.Length && j <= i + 2; j++)
                {
                    if (byDay[j].Key.DayNumber - byDay[i].Key.DayNumber > 3) break;
                    if (merged.Count + byDay[j].Count() > 50) break;
                    merged.AddRange(byDay[j]);
                    if (merged.Count is >= 8 and <= 50)
                        AddCandidate(merged.OrderBy(m => m.ServerTimestampUtc).ThenBy(m => m.MessageId, StringComparer.Ordinal).ToArray());
                }
            }
        }

        // Deduplicate candidates with identical message ranges.
        return candidates
            .DistinctBy(c => (c.GroupId, c.StartUtc, c.EndUtc))
            .ToList();

        void AddCandidate(CanonicalMessage[] sliceMsgs)
        {
            if (sliceMsgs.Length == 0) return;
            var startUtc = sliceMsgs[0].ServerTimestampUtc;
            if (startUtc < windowStartUtc) startUtc = windowStartUtc;
            var endUtc = sliceMsgs[^1].ServerTimestampUtc.AddSeconds(1);
            if (endUtc > windowEndExclusiveUtc) endUtc = windowEndExclusiveUtc;

            var stats = ComputeMessageStats(sliceMsgs, reading);
            if (stats.ReadableMessages == 0) return;

            var estBatches = EstimateBatches(sliceMsgs, isCommunity, reading, settings);
            if (estBatches == 0) return;
            // Avoid giant single slices that blow up the batch budget on their own.
            if (estBatches > 8) return;

            var cardsInWindow = groupItemsAll.Count(item =>
                item.Sources.Any(s => s.GroupId == groupId && s.SentAtUtc >= startUtc && s.SentAtUtc < endUtc));
            var cardsBeforeWindow = groupItemsAll.Count(item =>
                item.Sources.Any(s => s.GroupId == groupId) &&
                item.Sources.All(s => s.SentAtUtc < startUtc));

            var strata = new List<string>();
            if (!isCommunity && (stats.ScheduleSignalMessages >= 2 || stats.RescheduleCancelSignalMessages >= 1 || cardsInWindow >= 1))
                strata.Add("official_notice_or_reschedule");
            if (isCommunity)
                strata.Add("community_group");
            if (stats.LinkMessages >= 1 || stats.RegistrationSignalMessages >= 2)
                strata.Add("has_links_or_registration");
            if (stats.ImageMessages >= 1 || stats.FileMessages >= 1)
                strata.Add("has_images_or_files");
            var noiseRatio = (double)stats.ShortNoiseMessages / Math.Max(1, stats.TotalMessages);
            if (stats.ShortNoiseMessages >= 5 || (stats.TotalMessages >= 12 && noiseRatio >= 0.30))
                strata.Add("has_chat_noise");
            if (stats.ReplyMessages >= 2 || stats.RescheduleCancelSignalMessages >= 1)
                strata.Add("has_replies_or_updates");

            if (strata.Count == 0)
                strata.Add(isCommunity ? "community_group" : "official_general");

            // Information density score favoring diverse signals, real card activity, and controllable size (12-45 msgs).
            var sizeFit = sliceMsgs.Length is >= 12 and <= 48 ? 14.0
                : sliceMsgs.Length is >= 8 and <= 55 ? 9.0
                : 4.0;
            var score =
                sizeFit +
                strata.Count * 6.0 +
                Math.Min(cardsInWindow, 5) * 4.5 +
                Math.Min(stats.RescheduleCancelSignalMessages, 4) * 4.0 +
                Math.Min(stats.LinkMessages, 4) * 3.0 +
                Math.Min(stats.RegistrationSignalMessages, 4) * 2.5 +
                Math.Min(stats.ImageMessages + stats.FileMessages, 4) * 2.5 +
                Math.Min(stats.ReplyMessages, 5) * 1.5 +
                Math.Min(stats.ScheduleSignalMessages, 6) * 1.5 +
                (cardsBeforeWindow > 0 ? 2.0 : 0.0) -
                Math.Max(0, estBatches - 4) * 1.5;

            var rationale = BuildSliceRationale(isCommunity, stats, cardsInWindow, estBatches, strata);
            candidates.Add(new CandidateSlice(
                GroupId: groupId,
                GroupTag: groupTag,
                GroupName: groupName,
                GroupKind: isCommunity ? "community" : "official",
                RuleId: rule.Id,
                RuleName: rule.Name,
                StartUtc: startUtc,
                EndUtc: endUtc,
                MessageCount: stats.TotalMessages,
                ReadableMessageCount: stats.ReadableMessages,
                EstimatedBatches: estBatches,
                Strata: strata.ToArray(),
                Stats: new RealReplaySliceStats(
                    LinkMessages: stats.LinkMessages,
                    ImageMessages: stats.ImageMessages,
                    FileMessages: stats.FileMessages,
                    ReplyMessages: stats.ReplyMessages,
                    ScheduleSignalMessages: stats.ScheduleSignalMessages,
                    RescheduleCancelSignalMessages: stats.RescheduleCancelSignalMessages,
                    RegistrationSignalMessages: stats.RegistrationSignalMessages,
                    ShortNoiseMessages: stats.ShortNoiseMessages,
                    ExistingCardsInWindow: cardsInWindow,
                    ExistingCardsBeforeWindow: cardsBeforeWindow),
                Score: score,
                Rationale: rationale));
        }
    }

    private static (List<RealReplaySliceSpec> Dev, List<RealReplaySliceSpec> Holdout) SelectStratifiedDevAndHoldoutSlices(
        List<CandidateSlice> candidates)
    {
        var requiredStrata = new[]
        {
            "official_notice_or_reschedule",
            "community_group",
            "has_links_or_registration",
            "has_images_or_files",
            "has_chat_noise"
        };

        var devPicked = new List<CandidateSlice>();
        var holdoutPicked = new List<CandidateSlice>();

        // 1) Pick 6-8 dev slices targeting ~150-300 messages and ~15-25 estimated batches, covering all 5 strata.
        PickSplit(
            targetMinSlices: 6,
            targetMaxSlices: 8,
            targetMinMessages: 160,
            targetMaxMessages: 300,
            targetMaxBatches: 25,
            candidates: candidates,
            alreadyUsed: [],
            requiredStrata: requiredStrata,
            picked: devPicked);

        // 2) Pick 4-6 holdout slices strictly non-overlapping with dev (>= 6h buffer on same group, preferring unused groups).
        PickSplit(
            targetMinSlices: 4,
            targetMaxSlices: 6,
            targetMinMessages: 100,
            targetMaxMessages: 240,
            targetMaxBatches: 20,
            candidates: candidates,
            alreadyUsed: devPicked,
            requiredStrata: requiredStrata,
            picked: holdoutPicked);

        var devSpecs = devPicked
            .OrderBy(s => s.GroupKind, StringComparer.Ordinal)
            .ThenBy(s => s.StartUtc)
            .Select((s, i) => ToSliceSpec($"DEV-{i + 1:00}", "dev", s))
            .ToList();
        var holdoutSpecs = holdoutPicked
            .OrderBy(s => s.GroupKind, StringComparer.Ordinal)
            .ThenBy(s => s.StartUtc)
            .Select((s, i) => ToSliceSpec($"HOLD-{i + 1:00}", "holdout", s))
            .ToList();

        return (devSpecs, holdoutSpecs);
    }

    private static void PickSplit(
        int targetMinSlices,
        int targetMaxSlices,
        int targetMinMessages,
        int targetMaxMessages,
        int targetMaxBatches,
        List<CandidateSlice> candidates,
        List<CandidateSlice> alreadyUsed,
        string[] requiredStrata,
        List<CandidateSlice> picked)
    {
        var usedGroupsOtherSplit = alreadyUsed.Select(c => c.GroupId).ToHashSet(StringComparer.Ordinal);
        var covered = new HashSet<string>(StringComparer.Ordinal);

        bool Conflicts(CandidateSlice candidate)
        {
            var buffer = TimeSpan.FromHours(6);
            foreach (var existing in alreadyUsed.Concat(picked))
            {
                if (existing.GroupId != candidate.GroupId) continue;
                if (candidate.StartUtc < existing.EndUtc + buffer && existing.StartUtc < candidate.EndUtc + buffer)
                    return true;
            }
            return false;
        }

        double AdjustedScore(CandidateSlice candidate, string? neededStratum)
        {
            var sameGroupInCurrent = picked.Count(p => p.GroupId == candidate.GroupId);
            var groupInOther = usedGroupsOtherSplit.Contains(candidate.GroupId);
            var newStrata = candidate.Strata.Count(s => !covered.Contains(s));
            var bonus =
                (neededStratum is not null && candidate.Strata.Contains(neededStratum, StringComparer.Ordinal) ? 25.0 : 0.0) +
                newStrata * 8.0 -
                sameGroupInCurrent * 14.0 -
                (groupInOther ? 6.0 : 0.0);
            return candidate.Score + bonus;
        }

        // First pass: satisfy each required stratum.
        foreach (var stratum in requiredStrata)
        {
            if (covered.Contains(stratum) || picked.Count >= targetMaxSlices) continue;
            var currentMsgs = picked.Sum(p => p.MessageCount);
            var currentBatches = picked.Sum(p => p.EstimatedBatches);
            var best = candidates
                .Where(c => !Conflicts(c) &&
                    c.Strata.Contains(stratum, StringComparer.Ordinal) &&
                    currentMsgs + c.MessageCount <= targetMaxMessages + 25 &&
                    currentBatches + c.EstimatedBatches <= targetMaxBatches + 3)
                .OrderByDescending(c => AdjustedScore(c, stratum))
                .FirstOrDefault();
            if (best is not null)
            {
                picked.Add(best);
                foreach (var s in best.Strata) covered.Add(s);
            }
        }

        // Second pass: fill up to targetMinSlices..targetMaxSlices while staying within message & batch budgets,
        // balancing official and community coverage.
        while (picked.Count < targetMaxSlices)
        {
            var currentMsgs = picked.Sum(p => p.MessageCount);
            var currentBatches = picked.Sum(p => p.EstimatedBatches);
            if (picked.Count >= targetMinSlices && currentMsgs >= targetMinMessages && currentBatches >= Math.Min(15, targetMaxBatches - 4))
                break;

            var officialCount = picked.Count(p => p.GroupKind == "official");
            var communityCount = picked.Count(p => p.GroupKind == "community");
            var preferKind = officialCount <= communityCount ? "official" : "community";

            var best = candidates
                .Where(c => !Conflicts(c) &&
                    currentMsgs + c.MessageCount <= targetMaxMessages &&
                    currentBatches + c.EstimatedBatches <= targetMaxBatches)
                .OrderByDescending(c => AdjustedScore(c, null) + (c.GroupKind == preferKind ? 5.0 : 0.0))
                .FirstOrDefault();

            if (best is null && picked.Count < targetMinSlices)
            {
                // Relax upper caps slightly if needed to reach minimum slice count.
                best = candidates
                    .Where(c => !Conflicts(c))
                    .OrderByDescending(c => AdjustedScore(c, null))
                    .FirstOrDefault();
            }

            if (best is null) break;
            picked.Add(best);
            foreach (var s in best.Strata) covered.Add(s);
        }
    }

    private static void VerifyDisjointSlices(IReadOnlyList<RealReplaySliceSpec> dev, IReadOnlyList<RealReplaySliceSpec> holdout)
    {
        foreach (var d in dev)
        {
            foreach (var h in holdout)
            {
                if (d.GroupId != h.GroupId) continue;
                var overlaps = d.StartUtc < h.EndUtc && h.StartUtc < d.EndUtc;
                if (overlaps)
                    throw new InvalidOperationException($"Dev slice {d.SliceId} overlaps holdout slice {h.SliceId} on group {d.GroupTag}.");
            }
        }
    }

    private static RealReplaySliceSpec ToSliceSpec(string sliceId, string split, CandidateSlice candidate) =>
        new(
            SliceId: sliceId,
            Split: split,
            GroupId: candidate.GroupId,
            GroupTag: candidate.GroupTag,
            GroupName: candidate.GroupName,
            GroupKind: candidate.GroupKind,
            RuleId: candidate.RuleId,
            RuleName: candidate.RuleName,
            StartUtc: candidate.StartUtc,
            EndUtc: candidate.EndUtc,
            StartBeijing: candidate.StartUtc.ToOffset(BeijingOffset).ToString("yyyy-MM-dd HH:mm:ss zzz", CultureInfo.InvariantCulture),
            EndBeijing: candidate.EndUtc.ToOffset(BeijingOffset).ToString("yyyy-MM-dd HH:mm:ss zzz", CultureInfo.InvariantCulture),
            MessageCount: candidate.MessageCount,
            ReadableMessageCount: candidate.ReadableMessageCount,
            EstimatedBatches: candidate.EstimatedBatches,
            Strata: candidate.Strata,
            Stats: candidate.Stats,
            Rationale: candidate.Rationale);

    private static string BuildSliceRationale(
        bool isCommunity,
        MessageWindowStats stats,
        int cardsInWindow,
        int estBatches,
        IReadOnlyList<string> strata)
    {
        var tags = new List<string> { isCommunity ? "普通群" : "官方群", $"{stats.TotalMessages}条消息/~{estBatches}批" };
        if (cardsInWindow > 0) tags.Add($"现存卡片{cardsInWindow}张");
        if (stats.RescheduleCancelSignalMessages > 0) tags.Add($"改期/取消线索{stats.RescheduleCancelSignalMessages}");
        if (stats.LinkMessages > 0) tags.Add($"含链接{stats.LinkMessages}");
        if (stats.RegistrationSignalMessages > 0) tags.Add($"报名线索{stats.RegistrationSignalMessages}");
        if (stats.ImageMessages > 0 || stats.FileMessages > 0) tags.Add($"图{stats.ImageMessages}/文件{stats.FileMessages}");
        if (stats.ShortNoiseMessages > 0) tags.Add($"短噪声{stats.ShortNoiseMessages}");
        return string.Join("，", tags) + $"（分层：{string.Join("/", strata)}）";
    }

    private static CardStatusCounts CountCardsByStatus(
        IReadOnlyList<AcademicItem> items,
        IReadOnlyDictionary<string, string> unrelatedMap)
    {
        var active = 0;
        var review = 0;
        var unrelated = 0;
        var cancelled = 0;
        var dismissed = 0;
        var preview = 0;
        foreach (var item in items)
        {
            switch (StatusOf(item, unrelatedMap))
            {
                case "active": active++; break;
                case "review": review++; break;
                case "unrelated": unrelated++; break;
                case "cancelled": cancelled++; break;
                case "dismissed": dismissed++; break;
                case "preview": preview++; break;
            }
        }
        return new CardStatusCounts(items.Count, active, review, unrelated, cancelled, dismissed, preview);
    }

    private static string StatusOf(AcademicItem item, IReadOnlyDictionary<string, string> unrelatedMap) =>
        unrelatedMap.ContainsKey(item.Id) ? "unrelated" : item.Status switch
        {
            AcademicItemStatus.Cancelled => "cancelled",
            AcademicItemStatus.Review => "review",
            AcademicItemStatus.Dismissed => "dismissed",
            AcademicItemStatus.Preview => "preview",
            _ => item.Value.NeedsReview ? "review" : "active"
        };

    private static RegressionCardSnapshot ToCardSnapshot(AcademicItem item, IReadOnlyDictionary<string, string> unrelatedMap) =>
        new(
            Id: item.Id,
            Ref: null,
            Title: item.Value.DisplayTitle ?? item.Value.Title,
            Kind: item.Value.Kind switch
            {
                AcademicItemKind.Event => "event",
                AcademicItemKind.Notice => "notice",
                _ => "task"
            },
            Date: item.Value.Date?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            Time: AcademicClockTime.Format(item.Value.Time),
            EndTime: AcademicClockTime.Format(item.Value.EndTime),
            DateRole: item.Value.DateRole switch
            {
                AcademicDateRole.Deadline => "deadline",
                AcademicDateRole.Start => "start",
                null => null,
                _ => item.Value.DateRole.Value.ToString().ToLowerInvariant()
            },
            Location: item.Value.Location,
            Status: StatusOf(item, unrelatedMap),
            HistoryCount: item.PreviousValues?.Count ?? 0,
            Details: item.Value.Details,
            CardText: item.Value.LayeredText is { } layered ? JsonSerializer.Serialize(layered, RegressionCaseReader.Options) : null,
            ReviewReason: item.Value.ReviewReason,
            UnrelatedReason: unrelatedMap.GetValueOrDefault(item.Id),
            Sessions: item.GetRegistrationSessions().Select(session => new RegressionSessionSpec(
                session.Title,
                session.Date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                AcademicClockTime.Format(session.Time),
                AcademicClockTime.Format(session.EndTime),
                session.Location)).ToArray(),
            SourceMessageIds: item.Sources.Select(source => source.MessageId).ToArray());

    private static RegressionCalendarSpec[] BuildCalendarSpecs(AcademicWorkflowSnapshot snapshot) =>
        snapshot.Items.SelectMany(item => item.GetCalendarItems().Select(calendar => new RegressionCalendarSpec(
            item.Id,
            calendar.Value.DisplayTitle ?? calendar.Value.Title,
            calendar.Value.Date?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            AcademicClockTime.Format(calendar.Value.Time)))).ToArray();

    private static string BuildInventoryMarkdown(
        InventoryReport report,
        RealReplaySliceFile devFile,
        RealReplaySliceFile holdoutFile)
    {
        var sb = new StringBuilder();
        sb.AppendLine("# 最近 14 天已授权学业群离线快照摸底摘要（0 模型消耗）").AppendLine();
        sb.AppendLine(CultureInfo.InvariantCulture, $"- 快照目录：`{report.SnapshotDir}`");
        sb.AppendLine(CultureInfo.InvariantCulture, $"- 账号（脱敏）：`{report.AccountIdMasked}`");
        sb.AppendLine(CultureInfo.InvariantCulture, $"- 库中最新消息时间 `T_max`：{report.ArchiveMaxMessageUtc.ToOffset(BeijingOffset):yyyy-MM-dd HH:mm:ss zzz}");
        sb.AppendLine(CultureInfo.InvariantCulture, $"- 统计窗口（14 天）：{report.WindowStartUtc.ToOffset(BeijingOffset):yyyy-MM-dd HH:mm:ss zzz} ～ {report.WindowEndUtc.ToOffset(BeijingOffset):yyyy-MM-dd HH:mm:ss zzz}");
        sb.AppendLine(CultureInfo.InvariantCulture, $"- 已授权学业群：共 **{report.TotalAuthorizedGroupCount}** 个（官方群 **{report.OfficialGroupCount}**，普通群 **{report.CommunityGroupCount}**；14 天内活跃 **{report.ActiveGroupCount14d}** 个）");
        sb.AppendLine(CultureInfo.InvariantCulture, $"- 14 天消息总量：**{report.TotalMessages14d}** 条（可读 **{report.TotalReadableMessages14d}**，含链接 **{report.TotalLinkMessages14d}**，含图片 **{report.TotalImageMessages14d}**，含文件 **{report.TotalFileMessages14d}**，含回复 **{report.TotalReplyMessages14d}**）");
        sb.AppendLine(CultureInfo.InvariantCulture, $"- 预估全量 14 天真实批次数：**~{report.TotalEstimatedBatches14d}** 批（官方静默窗 {report.OfficialQuietWindowMinutes}m / 上限 {report.OfficialMaxAgeMinutes}m；普通群周期 {report.CommunityIntervalMinutes}m）");
        sb.AppendLine(CultureInfo.InvariantCulture, $"- 个人记忆/规则状态：Arior-memory.md={(report.HasWorkspaceMemory ? "已加载" : "无")}，手动拒收规则 {report.ManualRejectRuleCount} 条，已生效学习规则 {report.ActiveLearnedRuleCount} 条");
        sb.AppendLine(CultureInfo.InvariantCulture, $"- 现有学业卡片（全量已授权群）：共 **{report.ExistingCardsAllAuthorized.Total}** 张（active {report.ExistingCardsAllAuthorized.Active} / review {report.ExistingCardsAllAuthorized.Review} / unrelated {report.ExistingCardsAllAuthorized.Unrelated} / cancelled {report.ExistingCardsAllAuthorized.Cancelled} / dismissed {report.ExistingCardsAllAuthorized.Dismissed} / preview {report.ExistingCardsAllAuthorized.Preview}）");
        sb.AppendLine(CultureInfo.InvariantCulture, $"- 现有学业卡片（来源落入近 14 天）：共 **{report.ExistingCards14dAuthorized.Total}** 张（active {report.ExistingCards14dAuthorized.Active} / review {report.ExistingCards14dAuthorized.Review} / unrelated {report.ExistingCards14dAuthorized.Unrelated} / cancelled {report.ExistingCards14dAuthorized.Cancelled} / dismissed {report.ExistingCards14dAuthorized.Dismissed} / preview {report.ExistingCards14dAuthorized.Preview}）");
        sb.AppendLine();

        sb.AppendLine("## 已授权群聊 14 天统计明细（脱敏标签，不含聊天原文）").AppendLine();
        sb.AppendLine("| 标签 | 类型 | 脱敏群号 | 群名 | 规则(网/图/文/程核/AI核) | 14天消息 | 链接/图/文件 | 回复/改期 | 预估批 | 14天卡片(act/rev/unr/can) | 背景/用户修订/规则 |");
        sb.AppendLine("|---|---|---|---|---|---:|---|---:|---:|---|---|");
        foreach (var g in report.Groups)
        {
            var flags = $"{(g.ReadWebLinks ? "网" : "-")}/{(g.ReadImages ? "图" : "-")}/{(g.ReadFiles ? "文" : "-")}/{(g.VerifyWithProgram ? "程" : "-")}/{(g.VerifyWithAi ? "AI" : "-")}";
            var cards = $"{g.Cards14dByStatus.Active}/{g.Cards14dByStatus.Review}/{g.Cards14dByStatus.Unrelated}/{g.Cards14dByStatus.Cancelled}";
            var mem = $"{(g.HasGroupBackground ? "有" : "-")}/{(g.HasUserGroupMemory || g.HasGroupNote ? "有" : "-")}/{g.ActiveLearnedRuleCount}";
            sb.AppendLine(CultureInfo.InvariantCulture,
                $"| {g.GroupTag} | {(g.GroupKind == "official" ? "官方" : "普通")} | `{g.GroupIdMasked}` | {SafeCell(g.GroupName)} | {SafeCell(g.RuleName)} ({flags}) | {g.Messages14d} | {g.LinkMessages14d}/{g.ImageMessages14d}/{g.FileMessages14d} | {g.ReplyMessages14d}/{g.RescheduleCancelSignalMessages14d} | {g.EstimatedBatches14d} | {cards} | {mem} |");
        }

        sb.AppendLine().AppendLine("## 开发回放集（`slices-dev.json`）").AppendLine();
        sb.AppendLine(CultureInfo.InvariantCulture,
            $"共 **{devFile.SliceCount}** 个窗口，总消息 **{devFile.TotalMessages}** 条（可读 {devFile.TotalReadableMessages}），预估模型批次数 **~{devFile.TotalEstimatedBatches}** 批；覆盖分层：{string.Join("、", devFile.CoveredStrata)}。").AppendLine();
        AppendSliceTable(sb, devFile.Slices);

        sb.AppendLine().AppendLine("## 盲测验收集（`slices-holdout.json`，与 dev 严格不重叠，封存供验收）").AppendLine();
        sb.AppendLine(CultureInfo.InvariantCulture,
            $"共 **{holdoutFile.SliceCount}** 个窗口，总消息 **{holdoutFile.TotalMessages}** 条（可读 {holdoutFile.TotalReadableMessages}），预估模型批次数 **~{holdoutFile.TotalEstimatedBatches}** 批；覆盖分层：{string.Join("、", holdoutFile.CoveredStrata)}。").AppendLine();
        AppendSliceTable(sb, holdoutFile.Slices);

        return sb.ToString();
    }

    private static void AppendSliceTable(StringBuilder sb, IReadOnlyList<RealReplaySliceSpec> slices)
    {
        sb.AppendLine("| 切片 | 群标签 | 类型 | 群名 | 北京时间窗 | 消息数 | 预估批 | 链接/图/文 | 现存卡(窗内/窗前) | 分层 |");
        sb.AppendLine("|---|---|---|---|---|---:|---:|---|---|---|");
        foreach (var s in slices)
        {
            var win = $"{s.StartUtc.ToOffset(BeijingOffset):MM-dd HH:mm} ~ {s.EndUtc.ToOffset(BeijingOffset):MM-dd HH:mm}";
            sb.AppendLine(CultureInfo.InvariantCulture,
                $"| {s.SliceId} | {s.GroupTag} | {(s.GroupKind == "official" ? "官方" : "普通")} | {SafeCell(s.GroupName)} | {win} | {s.MessageCount} | {s.EstimatedBatches} | {s.Stats.LinkMessages}/{s.Stats.ImageMessages}/{s.Stats.FileMessages} | {s.Stats.ExistingCardsInWindow}/{s.Stats.ExistingCardsBeforeWindow} | {string.Join(", ", s.Strata)} |");
        }
    }

    private static async Task WriteReplayReportAsync(
        string outputDir,
        string sliceFilePath,
        string snapshotDir,
        string modelId,
        string effort,
        bool? reviewOverride,
        IReadOnlyList<RealReplaySliceResult> results,
        long totalDurationMs,
        CancellationToken token)
    {
        var summary = new
        {
            mode = "real_replay",
            model = modelId,
            effort,
            review_schedules = reviewOverride,
            slice_file = sliceFilePath,
            snapshot_dir = snapshotDir,
            generated_at = DateTimeOffset.Now,
            total = results.Count,
            passed = results.Count(r => r.Verdict == "succeeded" && r.Batches.All(b => b.ExtractionFailures.Length == 0)),
            failed = 0,
            needs_review = results.Count(r => r.Verdict == "succeeded" && r.Batches.Any(b => b.ExtractionFailures.Length > 0)),
            errors = results.Count(r => r.Verdict == "error"),
            total_input_tokens = results.Sum(r => r.InputTokens),
            total_cached_input_tokens = results.Sum(r => r.CachedInputTokens),
            total_output_tokens = results.Sum(r => r.OutputTokens),
            total_model_calls = results.Sum(r => r.ModelCalls),
            total_duration_ms = totalDurationMs,
            cases = results
        };
        await File.WriteAllTextAsync(Path.Combine(outputDir, "result.json"),
            JsonSerializer.Serialize(summary, JsonOptions), Encoding.UTF8, token).ConfigureAwait(false);

        var sb = new StringBuilder();
        sb.AppendLine("# 真实学业归档离线回放报告").AppendLine();
        sb.AppendLine(CultureInfo.InvariantCulture,
            $"模型 `{modelId}` · 思考 `{effort}` · 独立复核 `{(reviewOverride is null ? "按群规则默认" : reviewOverride.Value ? "强制开" : "强制关")}`");
        sb.AppendLine(CultureInfo.InvariantCulture,
            $"共 {results.Count} 个切片：成功 {results.Count(r => r.Verdict == "succeeded")}，出错 {results.Count(r => r.Verdict == "error")} · 模型调用 {results.Sum(r => r.ModelCalls)} 次 · Token 输入 {results.Sum(r => r.InputTokens):N0}（缓存 {results.Sum(r => r.CachedInputTokens):N0}）/ 输出 {results.Sum(r => r.OutputTokens):N0} · 总耗时 {totalDurationMs / 1000.0:F1}s").AppendLine();
        sb.AppendLine("| 切片 | 群 | 类型 | 状态 | 批次 | 模型调用 | 新增/更新卡 | 快照原有窗内卡 | Token(in/out) | 耗时(s) |");
        sb.AppendLine("|---|---|---|---|---:|---:|---:|---:|---|---:|");
        foreach (var r in results)
        {
            sb.AppendLine(CultureInfo.InvariantCulture,
                $"| {r.Id} | {r.GroupTag} {SafeCell(r.GroupName)} | {r.GroupKind} | {r.Verdict} | {r.Batches.Length} | {r.ModelCalls} | {r.WindowNewOrUpdatedCards.Length} | {r.ExistingSnapshotWindowCards.Length} | {r.InputTokens:N0}/{r.OutputTokens:N0} | {r.DurationMs / 1000.0:F1} |");
        }
        sb.AppendLine();
        foreach (var r in results)
        {
            sb.AppendLine(CultureInfo.InvariantCulture, $"## {r.Id} · {r.GroupTag} {SafeCell(r.GroupName)}（{r.GroupKind}）");
            if (r.InfraError is { Length: > 0 } err)
                sb.AppendLine(CultureInfo.InvariantCulture, $"- 错误：{err}");
            sb.AppendLine(CultureInfo.InvariantCulture,
                $"- 窗口：{r.StartUtc.ToOffset(BeijingOffset):yyyy-MM-dd HH:mm} ～ {r.EndUtc.ToOffset(BeijingOffset):yyyy-MM-dd HH:mm} · 窗前旧卡 {r.PreWindowCardCount} 张");
            sb.AppendLine("### 回放新增/更新卡片");
            if (r.WindowNewOrUpdatedCards.Length == 0)
                sb.AppendLine("- （无）");
            foreach (var card in r.WindowNewOrUpdatedCards)
            {
                sb.AppendLine(
                    $"- [{card.Status}] {card.Title} · {card.Kind} · {card.Date ?? "无日期"} {card.Time ?? ""} · {card.DateRole ?? "-"} · {card.Location ?? "无地点"} · 历史 {card.HistoryCount}" +
                    (card.Sessions.Length == 0 ? "" : $" · 场次 {card.Sessions.Length}") +
                    (card.UnrelatedReason is { } ur ? $" · 无关：{ur}" : "") +
                    (card.ReviewReason is { } rr ? $" · 待核对：{rr}" : ""));
            }
            var fails = r.Batches.SelectMany(b => b.ExtractionFailures).ToArray();
            if (fails.Length > 0)
            {
                sb.AppendLine("### 核验/提取失败记录");
                foreach (var fail in fails) sb.AppendLine($"- {fail}");
            }
            sb.AppendLine();
        }
        await File.WriteAllTextAsync(Path.Combine(outputDir, "report.md"), sb.ToString(), Encoding.UTF8, token).ConfigureAwait(false);
    }

    private static string MaskGroupId(string id)
    {
        if (string.IsNullOrEmpty(id)) return "***";
        return id.Length <= 4 ? new string('*', id.Length) : new string('*', id.Length - 4) + id[^4..];
    }

    private static string SafeCell(string? value) =>
        (value ?? "").Replace("|", "／", StringComparison.Ordinal).Replace("\r", " ", StringComparison.Ordinal).Replace("\n", " ", StringComparison.Ordinal);

    // -------------------------------------------------------------------------
    // Strictly read-only snapshot reader & isolated state hydrator
    // -------------------------------------------------------------------------

    private sealed class RealArchiveSnapshotReader : IDisposable
    {
        private readonly EncryptedSqliteConnection _connection;
        private readonly string _snapshotDir;
        private readonly Dictionary<string, ConversationMeta> _conversations;
        private readonly ConversationGroupingState? _grouping;

        internal string AccountId { get; }
        internal string WorkspaceMemory { get; }

        private RealArchiveSnapshotReader(
            EncryptedSqliteConnection connection,
            string snapshotDir,
            string accountId,
            string workspaceMemory,
            Dictionary<string, ConversationMeta> conversations,
            ConversationGroupingState? grouping)
        {
            _connection = connection;
            _snapshotDir = snapshotDir;
            AccountId = accountId;
            WorkspaceMemory = workspaceMemory;
            _conversations = conversations;
            _grouping = grouping;
        }

        internal static RealArchiveSnapshotReader OpenReadOnly(string snapshotDir)
        {
            var dbPath = Path.Combine(snapshotDir, "Database", "messages.db");
            var keyPath = Path.Combine(snapshotDir, "State", "archive-key.dpapi");
            if (!File.Exists(dbPath))
                throw new FileNotFoundException("Snapshot database not found.", dbPath);
            if (!File.Exists(keyPath))
                throw new FileNotFoundException("Snapshot archive key not found.", keyPath);

            var protectedKey = File.ReadAllBytes(keyPath);
            byte[]? key = null;
            EncryptedSqliteConnection? connection = null;
            try
            {
                key = WindowsProtectedSecret.Unprotect(protectedKey);
                connection = new EncryptedSqliteConnection(dbPath, key, readOnly: true);
            }
            catch
            {
                connection?.Dispose();
                throw;
            }
            finally
            {
                if (key is not null) CryptographicOperations.ZeroMemory(key);
            }

            try
            {
                var accountId = connection.Query("SELECT account_id FROM archive_account WHERE singleton=1").FirstOrDefault()?[0]
                    ?? throw new InvalidDataException("Snapshot archive has no bound QQ account.");

                var conversations = new Dictionary<string, ConversationMeta>(StringComparer.Ordinal);
                foreach (var row in connection.Query(
                    "SELECT scope_key, kind, peer_id, display_name, remark, is_current FROM conversations WHERE account_id=?",
                    accountId))
                {
                    if (row[0] is { } scopeKey)
                    {
                        conversations[scopeKey] = new ConversationMeta(
                            scopeKey,
                            (ConversationKind)long.Parse(row[1]!, CultureInfo.InvariantCulture),
                            row[2] ?? scopeKey,
                            row[3] ?? scopeKey,
                            row[4],
                            row[5] == "1");
                    }
                }

                var memoryPath = Path.Combine(snapshotDir, "State", "Arior-memory.md");
                var workspaceMemory = File.Exists(memoryPath)
                    ? AriorMemoryDocument.Decode(File.ReadAllBytes(memoryPath))
                    : string.Empty;

                ConversationGroupingState? grouping = null;
                var digest = ConversationGroupingPreferences.AccountDigest(accountId);
                var groupingPath = Path.Combine(snapshotDir, "State", $"conversation-grouping-{digest}.dpapi");
                if (File.Exists(groupingPath))
                {
                    var protectedGrouping = File.ReadAllBytes(groupingPath);
                    byte[]? plaintext = null;
                    try
                    {
                        plaintext = WindowsProtectedSecret.Unprotect(protectedGrouping);
                        grouping = ConversationGroupingPreferences.Decode(accountId, plaintext);
                    }
                    finally
                    {
                        if (plaintext is not null) CryptographicOperations.ZeroMemory(plaintext);
                    }
                }

                return new RealArchiveSnapshotReader(connection, snapshotDir, accountId, workspaceMemory, conversations, grouping);
            }
            catch
            {
                connection.Dispose();
                throw;
            }
        }

        internal DateTimeOffset? ReadMaxMessageUtc(IReadOnlyCollection<string>? groupIds = null)
        {
            string? raw;
            if (groupIds is null || groupIds.Count == 0)
            {
                raw = _connection.Query("SELECT max(sent_ticks) FROM messages").FirstOrDefault()?[0];
            }
            else
            {
                var groups = groupIds.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
                var placeholders = string.Join(',', groups.Select(_ => "?"));
                raw = _connection.Query($"SELECT max(sent_ticks) FROM messages WHERE group_id IN ({placeholders})",
                    groups.Cast<object?>().ToArray()).FirstOrDefault()?[0];
            }
            return raw is null ? null : new DateTimeOffset(long.Parse(raw, CultureInfo.InvariantCulture), TimeSpan.Zero);
        }

        internal IReadOnlyList<CanonicalMessage> ReadGroupMessages(
            IReadOnlyCollection<string> groupIds,
            DateTimeOffset startUtcInclusive,
            DateTimeOffset endUtcExclusive)
        {
            var groups = groupIds.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
            if (groups.Length == 0) return [];
            var placeholders = string.Join(',', groups.Select(_ => "?"));
            var args = new List<object?>(groups.Length + 2);
            args.AddRange(groups);
            args.Add(startUtcInclusive.UtcTicks);
            args.Add(endUtcExclusive.UtcTicks);
            var rows = _connection.Query(
                $"SELECT payload FROM messages WHERE group_id IN ({placeholders}) AND sent_ticks>=? AND sent_ticks<? ORDER BY sent_ticks, id",
                args.ToArray());
            var result = new List<CanonicalMessage>(rows.Count);
            foreach (var row in rows)
            {
                if (row[0] is { } payload)
                    result.Add(StoredMessageCodec.Decode(payload));
            }
            return result;
        }

        internal CanonicalMessage? ReadMessageById(string groupId, string messageId)
        {
            var row = _connection.Query(
                "SELECT payload FROM messages WHERE id=? AND group_id=? LIMIT 1",
                messageId, groupId).FirstOrDefault();
            return row?[0] is { } payload ? StoredMessageCodec.Decode(payload) : null;
        }

        internal string? ReadSnowLumaExternalId(string messageId)
        {
            var row = _connection.Query(
                $"SELECT json_extract(payload,'$.ExternalId') FROM observations WHERE message_id=? AND source IN ({(int)MessageSourceType.SnowLumaRealtime},{(int)MessageSourceType.SnowLumaBackfill}) AND json_valid(payload) LIMIT 1",
                messageId).FirstOrDefault();
            return row?[0];
        }

        internal string ResolveGroupDisplayName(string groupId, CanonicalMessage? fallbackMessage = null)
        {
            if (_conversations.TryGetValue(groupId, out var meta))
            {
                if (!string.IsNullOrWhiteSpace(meta.Remark)) return meta.Remark;
                if (!string.IsNullOrWhiteSpace(meta.DisplayName)) return meta.DisplayName;
            }
            if (!string.IsNullOrWhiteSpace(fallbackMessage?.GroupDisplayName))
                return fallbackMessage.GroupDisplayName;
            return MaskGroupId(groupId);
        }

        internal HydratedWorkflowContext HydrateWorkflowStore(string tempDir)
        {
            Directory.CreateDirectory(tempDir);
            var dbPath = Path.Combine(tempDir, "state.db");
            return HydrateCore(dbPath, tempDir, cutoffBeforeUtc: null);
        }

        internal HydratedWorkflowContext CreatePreWindowIsolatedStore(string dbPath, DateTimeOffset sliceStartUtc) =>
            HydrateCore(dbPath, deleteDirectoryOnDispose: null, cutoffBeforeUtc: sliceStartUtc);

        private HydratedWorkflowContext HydrateCore(string dbPath, string? deleteDirectoryOnDispose, DateTimeOffset? cutoffBeforeUtc)
        {
            var key = RandomNumberGenerator.GetBytes(32);
            EncryptedMessageArchive? archive = null;
            try
            {
                archive = EncryptedMessageArchive.OpenForTests(dbPath, key);
                archive.BindAccount(AccountId);

                var workflowKey = "academic-workflow/v1:" + AccountId;
                var workflowPayload = ReadAppState(workflowKey)
                    ?? throw new InvalidDataException("Snapshot archive contains no academic workflow state.");

                if (cutoffBeforeUtc is { } cutoff)
                    workflowPayload = PruneWorkflowStateBeforeCutoff(workflowPayload, cutoff);

                archive.WriteAcademicWorkflowState(AccountId, null, workflowPayload, [], []);

                var clarificationKey = "academic-clarifications/v1:" + AccountId;
                if (ReadAppState(clarificationKey) is { } clarPayload)
                {
                    if (cutoffBeforeUtc is { } cutoff2)
                        clarPayload = PruneClarificationsBeforeCutoff(clarPayload, cutoff2);
                    archive.WriteAcademicClarificationState(AccountId, null, clarPayload);
                }

                // Copy group background summaries, last-complete, user notes, and user memory revisions.
                var bgPrefix = "group-background/v1:" + AccountId + ":";
                var bgRows = _connection.Query(
                    "SELECT name, payload FROM app_state WHERE substr(name,1,length(?))=?",
                    bgPrefix, bgPrefix);
                foreach (var row in bgRows)
                {
                    var name = row[0];
                    var payload = row[1];
                    if (name is null || payload is null || !name.StartsWith(bgPrefix, StringComparison.Ordinal)) continue;
                    var sep = name.IndexOf(':', bgPrefix.Length);
                    if (sep < 0) continue;
                    var groupId = name[bgPrefix.Length..sep];
                    var doc = name[(sep + 1)..];
                    if (doc is not ("summary" or "last-complete" or "note" or "user-memory")) continue;
                    archive.WriteGroupBackgroundDocuments(AccountId, groupId, doc, null,
                        new Dictionary<string, string> { [doc] = payload });
                }

                var store = new AcademicWorkflowStore(archive, AccountId);
                if (cutoffBeforeUtc is not null)
                    store.SelectProviderRecipient(useQwen: false, authorizeExistingScope: true);

                var profile = PersonalMemoryPolicy.ForRelevance(WorkspaceMemory);
                return new HydratedWorkflowContext(archive, store, profile, WorkspaceMemory, _grouping, this, dbPath, deleteDirectoryOnDispose);
            }
            catch
            {
                archive?.Dispose();
                throw;
            }
            finally
            {
                CryptographicOperations.ZeroMemory(key);
            }
        }

        private string? ReadAppState(string name) =>
            _connection.Query("SELECT payload FROM app_state WHERE name=?", name).FirstOrDefault()?[0];

        private static string PruneWorkflowStateBeforeCutoff(string payload, DateTimeOffset cutoffUtc)
        {
            var root = JsonNode.Parse(payload)?.AsObject()
                ?? throw new InvalidDataException("Invalid academic workflow JSON.");

            root["Enabled"] = true;
            root["Recipient"] = "openai-codex";
            root["PreviewSeeded"] = true;
            root["PreviewConfirmed"] = true;
            root["CommunityThroughUtc"] = cutoffUtc.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);
            root["ProcessingLedger"] = null;
            root["ArchiveRefresh"] = null;
            root["ArchiveReconciliation"] = null;
            root["Resummary"] = null;
            root["CommunityAttempts"] = null;

            if (root["Items"] is JsonArray items)
            {
                var kept = new JsonArray();
                foreach (var node in items)
                {
                    if (node is not JsonObject itemObj) continue;
                    if (itemObj["Sources"] is not JsonArray sources || sources.Count == 0)
                    {
                        kept.Add(itemObj.DeepClone());
                        continue;
                    }
                    var allBeforeCutoff = true;
                    foreach (var srcNode in sources)
                    {
                        var sentStr = srcNode?["SentAtUtc"]?.GetValue<string>();
                        if (DateTimeOffset.TryParse(sentStr, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var sentAt) &&
                            sentAt >= cutoffUtc)
                        {
                            allBeforeCutoff = false;
                            break;
                        }
                    }
                    if (allBeforeCutoff) kept.Add(itemObj.DeepClone());
                }
                root["Items"] = kept;
            }

            if (root["OpenFragments"] is JsonArray fragments)
            {
                var keptFragments = new JsonArray();
                foreach (var node in fragments)
                {
                    if (node is not JsonObject fragObj) continue;
                    var createdStr = fragObj["CreatedAtUtc"]?.GetValue<string>() ?? fragObj["Source"]?["SentAtUtc"]?.GetValue<string>();
                    if (DateTimeOffset.TryParse(createdStr, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var at) && at < cutoffUtc)
                        keptFragments.Add(fragObj.DeepClone());
                }
                root["OpenFragments"] = keptFragments;
            }

            return root.ToJsonString(new JsonSerializerOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
        }

        private static string PruneClarificationsBeforeCutoff(string payload, DateTimeOffset cutoffUtc)
        {
            try
            {
                if (JsonNode.Parse(payload) is not JsonArray arr) return payload;
                var kept = new JsonArray();
                foreach (var node in arr)
                {
                    if (node is not JsonObject obj) continue;
                    var atStr = obj["UpdatedAtUtc"]?.GetValue<string>() ?? obj["Source"]?["SentAtUtc"]?.GetValue<string>();
                    if (!DateTimeOffset.TryParse(atStr, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var at) || at < cutoffUtc)
                        kept.Add(obj.DeepClone());
                }
                return kept.ToJsonString(new JsonSerializerOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
            }
            catch (JsonException)
            {
                return payload;
            }
        }

        public void Dispose() => _connection.Dispose();
    }

    private sealed class HydratedWorkflowContext(
        EncryptedMessageArchive archive,
        AcademicWorkflowStore store,
        AcademicProfile profile,
        string workspaceMemory,
        ConversationGroupingState? grouping,
        RealArchiveSnapshotReader reader,
        string dbPath,
        string? deleteDirectoryOnDispose) : IDisposable
    {
        internal AcademicWorkflowStore Store { get; } = store;
        internal AcademicProfile Profile { get; } = profile;
        internal string WorkspaceMemory { get; } = workspaceMemory;

        internal Dictionary<string, AcademicReadingRule> MatchReadingRules(
            IReadOnlyList<string> officialIds,
            IReadOnlyList<string> communityIds)
        {
            var rules = Store.ReadReadingRules();
            var candidates = new List<AcademicReadingCandidate>();
            foreach (var id in officialIds)
            {
                var category = grouping?.Assignments.GetValueOrDefault(id) ?? "academic";
                candidates.Add(new AcademicReadingCandidate(
                    new AcademicDrawerGroup(id, reader.ResolveGroupDisplayName(id)),
                    category,
                    CanReadOfficial: true,
                    CanReadCommunity: false));
            }
            foreach (var id in communityIds)
            {
                var category = grouping?.Assignments.GetValueOrDefault(id) ?? "unclassified";
                candidates.Add(new AcademicReadingCandidate(
                    new AcademicDrawerGroup(id, reader.ResolveGroupDisplayName(id)),
                    category,
                    CanReadOfficial: false,
                    CanReadCommunity: true));
            }
            return AcademicReadingRule.Match(rules, candidates);
        }

        public void Dispose()
        {
            archive.Dispose();
            if (deleteDirectoryOnDispose is not null)
            {
                try { Directory.Delete(deleteDirectoryOnDispose, recursive: true); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
            else
            {
                foreach (var suffix in new[] { "", "-wal", "-shm" })
                {
                    try { File.Delete(dbPath + suffix); }
                    catch (IOException) { }
                    catch (UnauthorizedAccessException) { }
                }
            }
        }
    }

    private sealed class ReadOnlySnapshotReplyStore(
        RealArchiveSnapshotReader reader,
        string groupId,
        IReadOnlyList<CanonicalMessage> preloadedMessages)
        : IMessageQueryStore, IAcademicReplyArchive, IScopedNativeMessageReferenceStore
    {
        private readonly Dictionary<string, CanonicalMessage> _byId = preloadedMessages
            .DistinctBy(m => m.MessageId, StringComparer.Ordinal)
            .ToDictionary(m => m.MessageId, StringComparer.Ordinal);

        internal bool TryGetMessage(string messageId, out CanonicalMessage message)
        {
            if (_byId.TryGetValue(messageId, out message!)) return true;
            if (reader.ReadMessageById(groupId, messageId) is { } loaded)
            {
                _byId[messageId] = loaded;
                message = loaded;
                return true;
            }
            message = null!;
            return false;
        }

        public IReadOnlyList<CanonicalMessage> SnapshotMessages() => _byId.Values.ToArray();

        public string? ReadScopedNativeMessageReference(QueryScope scope, string messageId, bool snowLuma)
        {
            if (!snowLuma || !TryGetMessage(messageId, out var message) || !scope.Contains(message.GroupId, message.ServerTimestampUtc))
                return null;
            return reader.ReadSnowLumaExternalId(messageId);
        }

        public IReadOnlyList<CanonicalMessage> ReadAcademicReplyTargets(QueryScope scope, CanonicalMessage anchor)
        {
            if (!scope.AllowContext || !scope.Contains(anchor.GroupId, anchor.ServerTimestampUtc)) return [];
            var result = new List<CanonicalMessage>();
            foreach (var replyId in LiveDesktopSession.AcademicReplyIds(anchor).Take(2))
            {
                if (replyId == anchor.MessageId) continue;
                if (TryGetMessage(replyId, out var target) &&
                    target.GroupId == anchor.GroupId &&
                    target.Conversation == anchor.Conversation &&
                    scope.Contains(target.GroupId, target.ServerTimestampUtc) &&
                    target.ServerTimestampUtc <= anchor.ServerTimestampUtc &&
                    result.All(existing => existing.MessageId != target.MessageId))
                {
                    result.Add(target);
                }
            }
            return result;
        }
    }

    private sealed class OfflineNotFoundHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
    }

    private sealed class RecordingAiClient(ILocalAiClient inner, string directory, string sliceId) : ILocalAiClient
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
            lock (_paths)
            {
                var paths = _paths.ToArray();
                _paths.Clear();
                return paths;
            }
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
                var path = Path.Combine(directory, $"{sliceId}-{Label}-{++_sequence:00}-{kind}.txt");
                File.WriteAllText(path, completion.Answer ?? "", Encoding.UTF8);
                _paths.Add(path);
            }
            return completion;
        }
    }

    // -------------------------------------------------------------------------
    // Data records (inventory, slices, replay results)
    // -------------------------------------------------------------------------

    private sealed record ConversationMeta(string ScopeKey, ConversationKind Kind, string PeerId, string DisplayName, string? Remark, bool IsCurrent);

    private sealed record MessageWindowStats(
        int TotalMessages, int ReadableMessages, int ImageOnlyMessages,
        int LinkMessages, int ImageMessages, int FileMessages, int ReplyMessages,
        int ScheduleSignalMessages, int RescheduleCancelSignalMessages, int RegistrationSignalMessages,
        int ShortNoiseMessages, int ActiveDays);

    private sealed record CardStatusCounts(
        int Total, int Active, int Review, int Unrelated, int Cancelled, int Dismissed, int Preview);

    private sealed record InventoryGroupRecord(
        string GroupTag, string GroupId, string GroupIdMasked, string GroupName, string GroupKind,
        string RuleId, string RuleName, bool ReadWebLinks, bool ReadImages, bool ReadFiles,
        bool VerifyWithProgram, bool VerifyWithAi, bool HasCustomInstructions,
        int Messages14d, int ReadableMessages14d, int ImageOnlyMessages14d,
        int LinkMessages14d, int ImageMessages14d, int FileMessages14d, int ReplyMessages14d,
        int ScheduleSignalMessages14d, int RescheduleCancelSignalMessages14d, int RegistrationSignalMessages14d,
        int ShortNoiseMessages14d, int EstimatedBatches14d, int ActiveDays14d,
        DateTimeOffset? FirstMessageUtc, DateTimeOffset? LastMessageUtc,
        bool HasGroupBackground, bool HasUserGroupMemory, bool HasGroupNote, int ActiveLearnedRuleCount,
        CardStatusCounts CardsAllByStatus, CardStatusCounts Cards14dByStatus);

    private sealed record InventoryReport(
        DateTimeOffset GeneratedAtUtc, string SnapshotDir, string AccountIdMasked,
        DateTimeOffset ArchiveMaxMessageUtc, DateTimeOffset? AuthorizedMaxMessageUtc,
        DateTimeOffset WindowStartUtc, DateTimeOffset WindowEndUtc, int WindowDays,
        int OfficialGroupCount, int CommunityGroupCount, int TotalAuthorizedGroupCount, int ActiveGroupCount14d,
        int TotalMessages14d, int TotalReadableMessages14d, int TotalLinkMessages14d,
        int TotalImageMessages14d, int TotalFileMessages14d, int TotalReplyMessages14d,
        int TotalEstimatedBatches14d, bool HasWorkspaceMemory, int ManualRejectRuleCount, int ActiveLearnedRuleCount,
        int OfficialQuietWindowMinutes, int OfficialMaxAgeMinutes, int CommunityIntervalMinutes,
        CardStatusCounts ExistingCardsAllAuthorized, CardStatusCounts ExistingCards14dAuthorized,
        int DevSliceCount, int DevTotalMessages, int DevEstimatedBatches,
        int HoldoutSliceCount, int HoldoutTotalMessages, int HoldoutEstimatedBatches,
        InventoryGroupRecord[] Groups);

    private sealed record RealReplaySliceStats(
        int LinkMessages, int ImageMessages, int FileMessages, int ReplyMessages,
        int ScheduleSignalMessages, int RescheduleCancelSignalMessages, int RegistrationSignalMessages,
        int ShortNoiseMessages, int ExistingCardsInWindow, int ExistingCardsBeforeWindow);

    private sealed record RealReplaySliceSpec(
        string SliceId, string Split, string GroupId, string GroupTag, string GroupName, string GroupKind,
        string RuleId, string RuleName, DateTimeOffset StartUtc, DateTimeOffset EndUtc,
        string StartBeijing, string EndBeijing,
        int MessageCount, int ReadableMessageCount, int EstimatedBatches,
        string[] Strata, RealReplaySliceStats Stats, string Rationale);

    private sealed record RealReplaySliceFile(
        string Schema, string Split, DateTimeOffset GeneratedAtUtc, string SnapshotDir,
        DateTimeOffset WindowStartUtc, DateTimeOffset WindowEndUtc,
        int SliceCount, int TotalMessages, int TotalReadableMessages, int TotalEstimatedBatches,
        string[] CoveredStrata, RealReplaySliceSpec[] Slices);

    private sealed record CandidateSlice(
        string GroupId, string GroupTag, string GroupName, string GroupKind,
        string RuleId, string RuleName, DateTimeOffset StartUtc, DateTimeOffset EndUtc,
        int MessageCount, int ReadableMessageCount, int EstimatedBatches,
        string[] Strata, RealReplaySliceStats Stats, double Score, string Rationale);

    private sealed record RealReplayBatchResult(
        int Index, DateTimeOffset At, string[] MessageIds, string[] RawReplyPaths,
        string[] ExtractionFailures, string[] ActionNotes,
        RegressionCardSnapshot[] Cards, RegressionCalendarSpec[] Calendar, RegressionCheck[] Checks,
        long DurationMs);

    private sealed record RealReplaySliceResult(
        string Id, string Category, string Verdict, string? Grading, string[] MustNot,
        string GroupTag, string GroupName, string GroupKind, DateTimeOffset StartUtc, DateTimeOffset EndUtc,
        int PreWindowCardCount,
        RealReplayBatchResult[] Batches,
        RegressionCardSnapshot[] FinalCards,
        RegressionCardSnapshot[] WindowNewOrUpdatedCards,
        RegressionCardSnapshot[] ExistingSnapshotWindowCards,
        RegressionCalendarSpec[] Calendar,
        RegressionCheck[] FinalChecks,
        long InputTokens, long CachedInputTokens, long OutputTokens, int ModelCalls, long DurationMs,
        string? InfraError);
}
