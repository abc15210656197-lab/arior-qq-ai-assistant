using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using QqAiAssistant.App.Services.AcademicWorkflow;
using QqAiAssistant.Platform.Windows.Security;
using QqAiAssistant.Platform.Windows.Storage;
using Xunit.Abstractions;

namespace QqAiAssistant.App.Tests.Services;

public sealed class AcademicCommunityDiagnosticFactAttribute : FactAttribute
{
    public AcademicCommunityDiagnosticFactAttribute()
    {
        if (Environment.GetEnvironmentVariable("QQAI_RUN_COMMUNITY_DIAGNOSTIC") != "1")
            Skip = "Read-only aggregate inspection of the user's academic workflow requires explicit opt-in.";
    }
}

public sealed class AcademicCommitmentDiagnosticFactAttribute : FactAttribute
{
    public AcademicCommitmentDiagnosticFactAttribute()
    {
        if (Environment.GetEnvironmentVariable("QQAI_RUN_ACADEMIC_COMMITMENT_DIAGNOSTIC") != "1")
            Skip = "Exact-source inspection of saved academic commitment items requires explicit opt-in.";
    }
}

public sealed class AcademicCommunityLiveDiagnosticTests(ITestOutputHelper output)
{
    [AcademicCommunityDiagnosticFact]
    public void ReportCommunityCoverageWithoutReadingMessageBodiesOrCallingAModel() => InspectWorkflow((connection, state, items) =>
    {
            var groups = state.GetProperty("CommunityGroupIds").EnumerateArray().Select(item => item.GetString()!).ToArray();
            var officialGroups = state.GetProperty("GroupIds").GetArrayLength();
            var cursor = state.TryGetProperty("CommunityThroughUtc", out var cursorValue) && cursorValue.ValueKind == JsonValueKind.String
                ? cursorValue.GetDateTimeOffset() : (DateTimeOffset?)null;
            var now = DateTimeOffset.UtcNow;
            long Count(DateTimeOffset from, DateTimeOffset to) => groups.Sum(group => long.Parse(connection.Query(
                "SELECT count(*) FROM messages WHERE group_id=? AND sent_ticks>=? AND sent_ticks<?", group,
                from.UtcTicks, to.UtcTicks).Single()[0]!, CultureInfo.InvariantCulture));
            var community = items.Where(item => item.Sources.Count > 0 && item.Sources.All(source => source.IsCommunity)).ToArray();
            output.WriteLine(JsonSerializer.Serialize(new
            {
                ArchiveReadOnly = true,
                Enabled = state.GetProperty("Enabled").GetBoolean(),
                OfficialGroups = officialGroups,
                CommunityGroups = groups.Length,
                CommunityCursorBeijing = cursor?.ToOffset(TimeSpan.FromHours(8)),
                NowBeijing = now.ToOffset(TimeSpan.FromHours(8)),
                ArchivedCommunityMessagesLast3Hours = Count(now.AddHours(-3), now),
                ArchivedCommunityMessagesLast7Days = Count(now.AddDays(-7), now),
                ArchivedMessagesSinceCursor = cursor is { } through ? Count(through, now) : 0,
                SavedCommunityItems = community.Length,
                CommunityReviewItems = community.Count(item => item.Status == AcademicItemStatus.Review),
                CommunityDismissedItems = community.Count(item => item.Status == AcademicItemStatus.Dismissed),
                OfficialItemsWithCommunityCorroboration = items.Count(item => item.Sources.Any(source => source.IsCommunity) &&
                    item.Sources.Any(source => !source.IsCommunity)),
                TotalItems = items.Length,
                ModelCalled = false
            }));
    });

    [AcademicCommitmentDiagnosticFact]
    public void ReportSavedCommitmentTimesAndTheEffectOfReadOnlyGroundedRepair()
    {
        try
        {
            InspectWorkflow((connection, state, items) =>
            {
                var groups = state.GetProperty("GroupIds").EnumerateArray().Select(item => item.GetString()!)
                    .ToHashSet(StringComparer.Ordinal);
                var sent = new DateTimeOffset(2026, 11, 2, 21, 9, 41, TimeSpan.FromHours(8));
                var matched = items.Where(item => item.Value.Kind == AcademicItemKind.Task &&
                    (item.Value.Title.Contains("承诺书", StringComparison.Ordinal) ||
                     item.Value.Evidence.Contains("承诺书", StringComparison.Ordinal)) &&
                    item.Sources.Any(source => !source.IsCommunity && groups.Contains(source.GroupId))).ToArray();
                output.WriteLine(JsonSerializer.Serialize(new { ArchiveReadOnly = true, SavedCommitmentItems = matched.Length,
                    SavedItemsCitingReportedNotice = matched.Count(item => item.Sources.Any(source => source.SentAtUtc == sent)),
                    ModelCalled = false, ArchiveChanged = false }));

                foreach (var (item, index) in matched.Select((item, index) => (item, index)))
                {
                    var eligible = !item.IsManual && !item.IsCompleted && item.Value.Change != AcademicChange.Cancel &&
                        item.Status is AcademicItemStatus.Active or AcademicItemStatus.Review or AcademicItemStatus.Preview &&
                        (item.Value.Time is null || item.Value.EndTime is null || item.Value.Title == "待核对的学业事项");
                    var sourceCount = 0;
                    var quotesMatched = 0;
                    var repairs = new List<AcademicCandidate>();
                    foreach (var source in item.Sources.Where(source => !source.IsCommunity && groups.Contains(source.GroupId)))
                    {
                        var raw = connection.Query("SELECT payload FROM messages WHERE id=? AND group_id=? AND sent_ticks=?",
                            source.MessageId, source.GroupId, source.SentAtUtc.UtcTicks).SingleOrDefault()?[0];
                        if (raw is null) continue;
                        sourceCount++;
                        var text = AcademicNoticeContextSelector.PlainText(StoredMessageCodec.Decode(raw));
                        if (!text.Contains(item.Value.Evidence, StringComparison.Ordinal)) continue;
                        quotesMatched++;
                        if (!eligible) continue;
                        var recovered = AcademicNoticeExtractor.RecoverGroundedSchedule(item.Value, new(source, text));
                        if (recovered != item.Value) repairs.Add(recovered);
                    }
                    var compatible = repairs.DistinctBy(candidate => (candidate.Date, candidate.Time, candidate.EndTime,
                        candidate.Title, candidate.DisplayTitle, candidate.ScheduleWording)).ToArray();
                    var after = compatible is [var exact] ? exact : item.Value;
                    output.WriteLine(JsonSerializer.Serialize(new
                    {
                        Item = index + 1, Status = item.Status.ToString(), Eligible = eligible,
                        CitesReportedNotice = item.Sources.Any(source => source.SentAtUtc == sent),
                        ExactSourcesFound = sourceCount, SavedQuoteMatches = quotesMatched,
                        Before = new { item.Value.Date, item.Value.Time, item.Value.EndTime },
                        After = new { after.Date, after.Time, after.EndTime },
                        ConflictingRepairs = compatible.Length > 1
                    }));
                }
            });
        }
        catch (Exception error)
        {
            throw new Xunit.Sdk.XunitException("Saved commitment schedule diagnostic failed; category=" + error.GetType().Name + ".");
        }
    }

    private static void InspectWorkflow(Action<EncryptedSqliteConnection, JsonElement, AcademicItem[]> inspect)
    {
        var runtime = WindowsStorageProbe.RunForManagedApplication(AppContext.BaseDirectory);
        var database = Path.Combine(runtime.Database, "messages.db");
        var keyPath = Path.Combine(runtime.State, "archive-key.dpapi");
        foreach (var path in new[] { database, keyPath })
        {
            ManagedPathGuard.ValidateExistingPathChain(runtime.Layout, path);
            Assert.True(WindowsAcl.InspectManagedChild(path).IsAcceptable);
        }
        var protectedKey = File.ReadAllBytes(keyPath);
        byte[]? key = null;
        try
        {
            key = WindowsProtectedSecret.Unprotect(protectedKey);
            using var connection = new EncryptedSqliteConnection(database, key, readOnly: true);
            var account = connection.Query("SELECT account_id FROM archive_account WHERE singleton=1").Single()[0]!;
            var payload = connection.Query("SELECT payload FROM app_state WHERE name=?", "academic-workflow/v1:" + account).Single()[0]!;
            using var document = JsonDocument.Parse(payload);
            var state = document.RootElement;
            inspect(connection, state, state.GetProperty("Items").Deserialize<AcademicItem[]>()!);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(protectedKey);
            if (key is not null) CryptographicOperations.ZeroMemory(key);
        }
    }
}
