using System.Globalization;
using System.Runtime.CompilerServices;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using QqAiAssistant.App.Services;
using QqAiAssistant.App.Services.AcademicWorkflow;
using QqAiAssistant.App.Services.LocalAi;
using QqAiAssistant.Core.Storage;
using QqAiAssistant.Platform.Windows.Security;
using QqAiAssistant.Platform.Windows.Storage;
using Xunit.Abstractions;

namespace QqAiAssistant.App.Tests.Services;

public sealed class AcademicBlindShadowFactAttribute : FactAttribute
{
    public AcademicBlindShadowFactAttribute()
    {
        if (Environment.GetEnvironmentVariable("QQAI_ACADEMIC_BLIND_SHADOW") != "1")
            Skip = "Authorized read-only shadow extraction and optional Codex calls require explicit opt-in.";
    }
}

public sealed class AcademicBlindShadowTests(ITestOutputHelper output)
{
    private const string Flag = "QQAI_ACADEMIC_BLIND_SHADOW_";
    private const string Model = "gpt-6.1-terra";
    private const string Effort = "medium";
    private static readonly TimeSpan Beijing = TimeSpan.FromHours(8);

    [AcademicBlindShadowFact]
    public async Task ExtractAllAuthorizedOfficialTextForOneCalendarDay()
    {
        var lastDay = DateOnly.ParseExact(Environment.GetEnvironmentVariable(Flag + "DATE") ?? "",
            "yyyy-MM-dd", CultureInfo.InvariantCulture);
        var days = int.Parse(Environment.GetEnvironmentVariable(Flag + "DAYS") ?? "1", CultureInfo.InvariantCulture);
        Assert.InRange(days, 1, 7);
        var end = new DateTimeOffset(lastDay.AddDays(1).ToDateTime(TimeOnly.MinValue), Beijing);
        var start = end.AddDays(-days);
        var countOnly = Environment.GetEnvironmentVariable(Flag + "COUNT_ONLY") == "1";
        var freeze = Environment.GetEnvironmentVariable(Flag + "FREEZE") == "1";
        var parallelism = int.Parse(Environment.GetEnvironmentVariable(Flag + "PARALLELISM") ?? "2",
            CultureInfo.InvariantCulture);
        Assert.InRange(parallelism, 1, 3);
        var layout = FixedRuntimeLayout.CreateProduction();
        var destination = ManagedTempFile(layout, Environment.GetEnvironmentVariable(Flag + "OUTPUT"), ".json");
        var input = Environment.GetEnvironmentVariable(Flag + "INPUT") is { Length: > 0 } inputFile
            ? ManagedTempFile(layout, inputFile, ".dpapi") : null;
        Assert.False(freeze && (input is null || countOnly), "Freeze requires INPUT and cannot be combined with COUNT_ONLY.");
        foreach (var path in new[] { Path.Combine(layout.Database, "messages.db"), Path.Combine(layout.State, "archive-key.dpapi") })
        {
            ManagedPathGuard.ValidateExistingPathChain(layout, path);
            Assert.True(WindowsAcl.InspectManagedChild(path).IsAcceptable);
        }

        var protectedKey = File.ReadAllBytes(Path.Combine(layout.State, "archive-key.dpapi"));
        byte[]? key = null;
        try
        {
            key = WindowsProtectedSecret.Unprotect(protectedKey);
            using var connection = new EncryptedSqliteConnection(Path.Combine(layout.Database, "messages.db"), key, readOnly: true);
            var archive = Allocate<EncryptedMessageArchive>();
            SetField(archive, "_connection", connection);
            SetField(archive, "_sync", new Lock());
            var session = Allocate<LiveDesktopSession>();
            SetField(session, "_archive", archive);
            var account = archive.BoundAccountId ?? throw new InvalidOperationException("Archive is not bound.");
            var store = new AcademicWorkflowStore(archive, account);
            var snapshot = store.Snapshot(includeTimetableItems: false);
            Assert.False(snapshot.RequiresProviderAuthorization, "This account needs current Codex authorization.");
            Assert.NotNull(snapshot.EnabledAtUtc);
            var authorizedFrom = snapshot.EnabledAtUtc.Value.AddDays(-7);
            Assert.True(start >= authorizedFrom, "The whole requested window must be inside the authorized archive scope.");
            var grouping = new ConversationGroupingPreferences().Load(account);
            var names = connection.Query("SELECT scope_key,display_name FROM conversations WHERE account_id=?", account)
                .ToDictionary(row => row[0]!, row => row[1]!, StringComparer.Ordinal);
            var allowed = snapshot.GroupIds.Where(id => !grouping.BulkIgnoredGroupIds.Contains(id) && !id.StartsWith("qqdm:", StringComparison.Ordinal))
                .ToDictionary(id => id, id => names[id], StringComparer.Ordinal);
            Assert.NotEmpty(allowed);
            var ledger = snapshot.Items.SelectMany(item => item.Sources.Where(source => !source.IsCommunity)
                .Select(source => (source.MessageId, item))).ToLookup(row => row.MessageId, row => row.item, StringComparer.Ordinal);
            using var cancellation = new CancellationTokenSource(TimeSpan.FromMinutes(40));
            var token = cancellation.Token;
            var cursor = new AcademicArchiveRefresh(snapshot.AuthorizationVersion, start, end);
            var sources = new List<AcademicNotice>();
            int archivedRows = 0;
            while (true)
            {
                var page = session.ReadAcademicRefreshPage(account, allowed, cursor, 256, token);
                if (page.Count == 0) break;
                archivedRows += page.Count;
                foreach (var source in page)
                {
                    var message = session.ReadAcademicSource(account, source);
                    var text = AcademicNoticeContextSelector.PlainText(message);
                    if (!string.IsNullOrWhiteSpace(text)) sources.Add(new(source, text, message?.SenderDisplayName));
                }
                if (page.Count < 256) break;
                cursor = cursor with { AfterMessageId = page[^1].MessageId, AfterSentAtUtc = page[^1].SentAtUtc };
            }

            var frozen = !freeze && !countOnly && input is not null ? ReadFrozenInput(input) : null;
            var memory = countOnly ? null : frozen?.WorkspaceMemory ?? new AriorMemoryDocument().Read();
            var meta = new
            {
                ArchiveReadOnly = true, StartInclusiveBeijing = start, EndExclusiveBeijing = end, Days = days,
                Model, Effort, Parallelism = parallelism,
                OfficialGroups = allowed.Count, ArchivedRows = archivedRows, TextMessages = sources.Count,
                PreviouslyRepresentedSources = sources.Count(row => ledger.Contains(row.Source.MessageId)),
                SourceSetSha256 = SourceFingerprint(sources),
                ScopeGroupsSha256 = Hash(JsonSerializer.Serialize(allowed.OrderBy(group => group.Key, StringComparer.Ordinal))),
                WorkspaceMemorySha256 = memory is null ? null : Hash(memory)
            };
            output.WriteLine(JsonSerializer.Serialize(meta));
            var progressPath = Path.ChangeExtension(destination, ".scope.json");
            WriteNew(progressPath, meta);
            if (countOnly) return;

            var authorized = allowed.Keys.ToHashSet(StringComparer.Ordinal);
            var prepared = frozen?.Batches ?? sources.GroupBy(notice => notice.Source.GroupId, StringComparer.Ordinal)
                .SelectMany(group => Pack(group)).Select(Prepare).ToArray();
            var contextInputsSha256 = ContextFingerprint(prepared, memory!);
            if (frozen is not null)
            {
                Assert.True(frozen.Start == start && frozen.EndExclusive == end && frozen.AuthorizationVersion == snapshot.AuthorizationVersion &&
                    frozen.AuthorizedFrom == authorizedFrom && frozen.AccountSha256 == Hash(account) &&
                    frozen.ScopeGroupsSha256 == meta.ScopeGroupsSha256 && frozen.SourceSetSha256 == meta.SourceSetSha256 &&
                    SourceFingerprint(prepared.SelectMany(batch => batch.Notices)) == meta.SourceSetSha256,
                    "Frozen materials do not match the current authorized archive selection.");
                Assert.Equal(frozen.ContextInputsSha256, contextInputsSha256);
                Assert.All(prepared.SelectMany(batch => batch.Notices), notice =>
                    Assert.True((notice.RelatedContext ?? []).Count == 0 && (notice.Context ?? []).All(item =>
                        item.Source.GroupId == notice.Source.GroupId && item.Source.SentAtUtc >= authorizedFrom && item.Source.SentAtUtc < end),
                        "Frozen context is outside the same authorized group and time window."));
            }
            if (freeze)
            {
                WriteFrozenInput(input!, new FrozenInput(start, end, authorizedFrom, snapshot.AuthorizationVersion,
                    Hash(account), meta.ScopeGroupsSha256, meta.SourceSetSha256, contextInputsSha256, memory!, prepared));
                WriteNew(destination, new { Scope = meta, ContextInputsSha256 = contextInputsSha256, Batches = prepared.Length, ModelCalls = 0 });
                output.WriteLine(JsonSerializer.Serialize(new { ContextInputsSha256 = contextInputsSha256, Batches = prepared.Length, ModelCalls = 0 }));
                return;
            }

            var reports = new BatchReport[prepared.Length];
            await Parallel.ForEachAsync(Enumerable.Range(0, prepared.Length), new ParallelOptions
            {
                MaxDegreeOfParallelism = parallelism, CancellationToken = token
            }, async (index, stop) =>
            {
                var (notices, dynamic) = prepared[index];
                var client = new ShadowClient(notices);
                var extractor = new AcademicNoticeExtractor(client);
                try
                {
                    var result = await extractor.ExtractAsync(notices, stop, workspaceMemory: memory,
                        dynamicContextMemory: dynamic, modelId: Model, reasoningEffort: Effort);
                    reports[index] = new(index + 1, notices.Length, client.Bytes, Hash(dynamic ?? ""),
                        null, notices.Select(notice => new SourceReport(notice.Source.MessageId, notice.Source.SentAtUtc,
                            notice.Context?.Count ?? 0, ledger[notice.Source.MessageId].Select(ProjectSaved).ToArray(),
                            client.ScheduleFields.GetValueOrDefault(notice.Source.MessageId) ?? [],
                            result[notice.Source.MessageId].Select(ProjectCandidate).ToArray())).ToArray());
                }
                catch (Exception error) when (error is LocalAiException or InvalidDataException)
                {
                    var reason = error is LocalAiException local ? local.Code :
                        AcademicNoticeExtractor.RejectionReason(error)?.ToString() ?? "invalid_data";
                    reports[index] = new(index + 1, notices.Length, client.Bytes, Hash(dynamic ?? ""), reason,
                        notices.Select(notice => new SourceReport(notice.Source.MessageId, notice.Source.SentAtUtc,
                            notice.Context?.Count ?? 0, ledger[notice.Source.MessageId].Select(ProjectSaved).ToArray(),
                            client.ScheduleFields.GetValueOrDefault(notice.Source.MessageId) ?? [], [])).ToArray());
                    if (error is LocalAiException { Code: "rate_limited" or "authentication_failed" or "credential_unavailable" or "model_not_listed" })
                        await cancellation.CancelAsync();
                }
            }).ContinueWith(task =>
            {
                if (!task.IsCanceled) task.GetAwaiter().GetResult();
            }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);

            var finished = reports.OfType<BatchReport>().ToArray();
            var summary = new
            {
                ModelCalls = finished.Count(report => report.RequestBytes is not null),
                Batches = prepared.Length, SuccessfulBatches = finished.Count(report => report.Error is null),
                FailedBatches = finished.Count(report => report.Error is not null),
                SuccessfulSources = finished.Where(report => report.Error is null).Sum(report => report.Notices),
                ExtractedCandidates = finished.Sum(report => report.Sources.Sum(row => row.Candidates.Length)),
                PreviouslyUnrepresentedCandidateSources = finished.Sum(report => report.Sources.Count(row => row.Candidates.Length > 0 && row.Saved.Length == 0))
            };
            WriteNew(destination, new { Scope = meta, ContextInputsSha256 = contextInputsSha256, Summary = summary, Batches = finished });
            output.WriteLine(JsonSerializer.Serialize(new { ContextInputsSha256 = contextInputsSha256, Summary = summary }));
            Assert.True(summary.SuccessfulSources == sources.Count, "The shadow report contains incomplete or failed batches.");

            PreparedBatch Prepare(AcademicNotice[] batch)
            {
                var budget = AcademicNoticeExtractor.MaximumBatchCharacters -
                    Math.Min(batch.Sum(notice => notice.Text.Length), AcademicNoticeExtractor.MaximumBatchCharacters);
                for (var index = 0; index < batch.Length && budget > 0; index++)
                {
                    var notice = batch[index];
                    var anchor = session.ReadAcademicSource(account, notice.Source);
                    if (anchor is null) continue;
                    var context = session.ReadAcademicContextCandidates(account, anchor, authorizedFrom, end, token);
                    var bound = session.SelectAcademicContext(account, anchor, notice.Source.GroupName, context,
                        authorizedFrom, end, budget / (batch.Length - index), token);
                    batch[index] = notice with { Context = bound };
                    budget -= bound.Sum(item => item.Text.Length);
                }
                return new(batch, store.BuildDynamicMemoryPrompt(authorized, batch));
            }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(protectedKey);
            if (key is not null) CryptographicOperations.ZeroMemory(key);
        }
    }

    private static T Allocate<T>() where T : class => (T)RuntimeHelpers.GetUninitializedObject(typeof(T));

    private static void SetField<T>(object target, string field, T value) =>
        target.GetType().GetField(field, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(target, value);

    private static IEnumerable<AcademicNotice[]> Pack(IEnumerable<AcademicNotice> notices)
    {
        var batch = new List<AcademicNotice>();
        var characters = 0;
        foreach (var notice in notices)
        {
            if (batch.Count > 0 && (batch.Count == AcademicNoticeExtractor.MaximumBatchSize ||
                characters + notice.Text.Length > AcademicNoticeExtractor.MaximumBatchCharacters / 2))
            {
                yield return batch.ToArray();
                batch.Clear();
                characters = 0;
            }
            batch.Add(notice);
            characters += notice.Text.Length;
        }
        if (batch.Count > 0) yield return batch.ToArray();
    }

    private static string Hash(string text) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

    private static string SourceFingerprint(IEnumerable<AcademicNotice> notices) =>
        Hash(JsonSerializer.Serialize(notices.OrderBy(row => row.Source.SentAtUtc)
            .ThenBy(row => row.Source.MessageId, StringComparer.Ordinal)
            .Select(row => new { row.Source.MessageId, row.Source.GroupId, row.Source.SentAtUtc, row.SenderName, row.Text })));

    private static string ContextFingerprint(IReadOnlyList<PreparedBatch> batches, string workspaceMemory) =>
        Hash(JsonSerializer.Serialize(new
        {
            WorkspaceMemory = workspaceMemory,
            Batches = batches.Select(batch => new
            {
                batch.DynamicMemory,
                Notices = batch.Notices.Select(notice => new
                {
                    Anchor = Material(notice),
                    Context = (notice.Context ?? []).Select(Material),
                    RelatedContext = (notice.RelatedContext ?? []).Select(Material)
                })
            })
        }));

    private static object Material(AcademicNotice notice) => new
    {
        notice.Source, notice.SenderName, notice.Text, notice.IsExplicitReplyContext, notice.IsBackgroundOnlyContext,
        notice.IsHistoricalReferenceContext, notice.IsExpandedContext
    };

    private static void WriteNew(string path, object report)
    {
        using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read);
        JsonSerializer.Serialize(stream, report, new JsonSerializerOptions { WriteIndented = true });
    }

    private static string ManagedTempFile(FixedRuntimeLayout layout, string? path, string extension)
    {
        var file = Path.GetFullPath(path ?? "");
        Assert.True(file.StartsWith(layout.Temp.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar,
            StringComparison.OrdinalIgnoreCase) && Path.GetExtension(file) == extension,
            "Set a file path of the expected type inside Arior's managed Temp directory.");
        ManagedPathGuard.ValidateExistingPathChain(layout, file);
        Assert.True(WindowsAcl.InspectManagedChild(Path.GetDirectoryName(file)!).IsAcceptable);
        if (File.Exists(file)) Assert.True(WindowsAcl.InspectManagedChild(file).IsAcceptable);
        return file;
    }

    private static void WriteFrozenInput(string path, FrozenInput input)
    {
        var plaintext = JsonSerializer.SerializeToUtf8Bytes(input);
        byte[]? ciphertext = null;
        try
        {
            ciphertext = WindowsProtectedSecret.Protect(plaintext);
            using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            stream.Write(ciphertext);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plaintext);
            if (ciphertext is not null) CryptographicOperations.ZeroMemory(ciphertext);
        }
    }

    private static FrozenInput ReadFrozenInput(string path)
    {
        var ciphertext = File.ReadAllBytes(path);
        byte[]? plaintext = null;
        try
        {
            plaintext = WindowsProtectedSecret.Unprotect(ciphertext);
            return JsonSerializer.Deserialize<FrozenInput>(plaintext) ??
                throw new InvalidDataException("Frozen shadow input payload was empty.");
        }
        finally
        {
            CryptographicOperations.ZeroMemory(ciphertext);
            if (plaintext is not null) CryptographicOperations.ZeroMemory(plaintext);
        }
    }

    private static SavedReport ProjectSaved(AcademicItem item) =>
        new(item.Id, item.Status.ToString(), item.Value.Date, item.Value.Time, item.Value.EndTime);

    private static CandidateReport ProjectCandidate(AcademicCandidate candidate) =>
        new(candidate.DisplayTitle ?? candidate.Title, candidate.Kind.ToString(), candidate.Change.ToString(),
            candidate.Date, candidate.Time, candidate.EndTime, candidate.DateRole?.ToString(), candidate.NeedsReview,
            candidate.ReviewReasonOrigin == AcademicReviewReasonOrigin.Rule ? candidate.ReviewReason : null,
            candidate.ReviewReasonOrigin?.ToString());

    private sealed record SavedReport(string ItemId, string Status, DateOnly? Date, TimeOnly? Start, TimeOnly? End);
    private sealed record PreparedBatch(AcademicNotice[] Notices, string? DynamicMemory);
    private sealed record FrozenInput(DateTimeOffset Start, DateTimeOffset EndExclusive, DateTimeOffset AuthorizedFrom,
        long AuthorizationVersion, string AccountSha256, string ScopeGroupsSha256, string SourceSetSha256,
        string ContextInputsSha256, string WorkspaceMemory, PreparedBatch[] Batches);
    private sealed record CandidateReport(string Title, string Kind, string Change, DateOnly? Date, TimeOnly? Start,
        TimeOnly? End, string? DateRole, bool NeedsReview, string? ReviewReason, string? ReviewReasonOrigin);
    private sealed record ModelScheduleReport(string? Date, string? Time, string? EndTime, string? DateRole,
        bool DatePresent, bool TimePresent, bool EndTimePresent, bool DateQuotePresent, bool TimeQuotePresent,
        bool EndTimeQuotePresent, bool ScheduleSourcePresent, int? EvidenceOffset, int? EvidenceLength,
        int? DateQuoteOffset, int? TimeQuoteOffset, bool EvidenceCrossesClause);
    private sealed record SourceReport(string SourceId, DateTimeOffset SentAt, int ContextRows, SavedReport[] Saved,
        ModelScheduleReport[] ModelScheduleFields, CandidateReport[] Candidates);
    private sealed record BatchReport(int Batch, int Notices, long? RequestBytes, string DynamicMemorySha256, string? Error, SourceReport[] Sources);

    private sealed class ShadowClient(AcademicNotice[] notices) : ILocalAiClient
    {
        private readonly CodexCliAiClient _client = new();
        public long? Bytes { get; private set; }
        public Dictionary<string, ModelScheduleReport[]> ScheduleFields { get; } = new(StringComparer.Ordinal);
        public Task<IReadOnlyList<AiModel>> GetModelsAsync(CancellationToken token = default) => _client.GetModelsAsync(token);

        public async Task<AiCompletion> CompleteAsync(AiRequest request, CancellationToken token = default)
        {
            Bytes = _client.GetInputUtf8ByteUpperBound(request);
            var completion = await _client.CompleteAsync(request, token);
            CaptureScheduleFields(request, completion.Answer);
            return completion;
        }

        // Do not persist the model answer or its quotations. The extractor gets the same original completion.
        private void CaptureScheduleFields(AiRequest request, string answer)
        {
            var aliases = request.Evidence.Where(item => item.AcademicContextFor is null)
                .Select(item => item.MessageId).ToArray();
            if (aliases.Length != notices.Length) return;
            var originalByAlias = aliases.Zip(notices).ToDictionary(pair => pair.First, pair => pair.Second, StringComparer.Ordinal);
            try
            {
                using var json = JsonDocument.Parse(answer);
                if (json.RootElement.ValueKind != JsonValueKind.Array) return;
                foreach (var row in json.RootElement.EnumerateArray())
                {
                    if (ReadString(row, "source") is not { } alias ||
                        !originalByAlias.TryGetValue(alias, out var original) ||
                        !row.TryGetProperty("items", out var items) || items.ValueKind != JsonValueKind.Array) continue;
                    ScheduleFields.TryAdd(original.Source.MessageId,
                        items.EnumerateArray().Select(item => ReadScheduleFields(item, original.Text)).ToArray());
                }
            }
            catch (JsonException) { }
        }

        private static ModelScheduleReport ReadScheduleFields(JsonElement item, string original)
        {
            var date = ReadString(item, "date");
            var time = ReadString(item, "time");
            var endTime = ReadString(item, "end_time");
            var role = ReadString(item, "date_role");
            var evidence = ReadString(item, "evidence");
            var dateQuote = ReadString(item, "date_quote");
            var timeQuote = ReadString(item, "time_quote");
            return new(
                DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _) ? date : null,
                ReadClock(time), ReadClock(endTime),
                role is "start" or "deadline" or "unspecified" ? role : null,
                date is not null, time is not null, endTime is not null, dateQuote is not null,
                timeQuote is not null, ReadString(item, "end_time_quote") is not null,
                ReadString(item, "schedule_source") is not null, FindOffset(evidence), evidence?.Length,
                FindOffset(dateQuote), FindOffset(timeQuote), evidence?.IndexOfAny(['；', ';', '。', '\r', '\n']) >= 0);

            int? FindOffset(string? text) => text is null ? null : original.IndexOf(text, StringComparison.Ordinal);
        }

        private static string? ReadClock(string? text) => text == "24:00" ||
            TimeOnly.TryParseExact(text, "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out _) ? text : null;

        private static string? ReadString(JsonElement row, string field) =>
            row.ValueKind == JsonValueKind.Object && row.TryGetProperty(field, out var value) &&
                value.ValueKind == JsonValueKind.String && value.GetString() is { Length: > 0 } text ? text : null;
    }
}
