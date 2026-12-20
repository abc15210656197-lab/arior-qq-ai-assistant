using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using QqAiAssistant.App.Services.AcademicWorkflow;
using QqAiAssistant.Platform.Windows.Storage;

namespace QqAiAssistant.App.Tests.Services;

public sealed class AcademicCommunityAttemptTests
{
    private static readonly DateTimeOffset Sent = new(2026, 11, 28, 2, 0, 0, TimeSpan.Zero);
    private static AcademicSource Source(string id) => new(id, "10002", "合成普通群", Sent, IsCommunity: true);

    [Fact]
    public void AutomaticBudgetSurvivesRestartNewWindowsAndClearedHistory()
    {
        using var fixture = new Fixture();
        var store = fixture.Open();
        var source = Source("failed");
        Register(store, [source], Sent.AddMinutes(1));
        for (var attempt = 0; attempt < 3; attempt++)
        {
            var now = Sent.AddHours(attempt + 1);
            Assert.True(store.TryBeginCommunityAttempt(store.Snapshot().CommunityAuthorizationVersion, [source], now));
            store.FailCommunityAttempt([source], now);
            store.ClearProcessingLedger();
            store = fixture.Open();
        }
        Assert.Null(store.ReadDueCommunityAttempt(Sent.AddDays(1), new HashSet<string> { "10002" }));
        Assert.False(store.TryBeginCommunityAttempt(store.Snapshot().CommunityAuthorizationVersion, [source], Sent.AddDays(1)));

        var later = source with { MessageId = "new", SentAtUtc = Sent.AddHours(5) };
        Register(store, [later], Sent.AddHours(6));
        Assert.Equal(later, store.ReadDueCommunityAttempt(Sent.AddDays(1), new HashSet<string> { "10002" })!.Source);
        Assert.False(store.TryBeginCommunityAttempt(store.Snapshot().CommunityAuthorizationVersion, [source], Sent.AddDays(1)));
    }

    [Fact]
    public void ExhaustedSourceGetsExactlyOneAttemptPerManualClickIncludingAcrossRestart()
    {
        using var fixture = new Fixture();
        var store = fixture.Open();
        var source = Source("manual");
        Register(store, [source], Sent.AddMinutes(1));
        for (var attempt = 0; attempt < 3; attempt++)
        {
            var now = Sent.AddHours(attempt + 1);
            Assert.True(store.TryBeginCommunityAttempt(store.Snapshot().CommunityAuthorizationVersion, [source], now));
            store.FailCommunityAttempt([source], now);
        }
        var click = Sent.AddHours(4);
        Assert.Equal(1, store.QueueCommunityManualRetry(source.GroupId, source.GroupName, [(source.MessageId, Sent)], click));
        Assert.Equal(0, store.QueueCommunityManualRetry(source.GroupId, source.GroupName, [(source.MessageId, Sent)], click));
        store = fixture.Open();
        Assert.True(store.TryBeginCommunityAttempt(store.Snapshot().CommunityAuthorizationVersion, [source], click));
        store.FailCommunityAttempt([source], click);
        store = fixture.Open();
        Assert.Null(store.ReadDueCommunityAttempt(click.AddDays(1), new HashSet<string> { source.GroupId }));
        Assert.False(store.TryBeginCommunityAttempt(store.Snapshot().CommunityAuthorizationVersion, [source], click.AddDays(1)));
        Assert.Equal(1, store.QueueAllFailedCommunityRetries(click.AddDays(1)));
        Assert.True(store.TryBeginCommunityAttempt(store.Snapshot().CommunityAuthorizationVersion, [source], click.AddDays(1)));
        store.FailCommunityAttempt([source], click.AddDays(1));
        Assert.False(store.TryBeginCommunityAttempt(store.Snapshot().CommunityAuthorizationVersion, [source], click.AddDays(2)));
    }

    [Fact]
    public void CursorCanAdvancePastFailureWhileOtherSourcesAndEmptySuccessResumeIndependently()
    {
        using var fixture = new Fixture();
        var store = fixture.Open();
        var failed = Source("bad");
        var good = Source("good");
        var through = Sent.AddMinutes(1);
        Register(store, [failed, good], through);
        Assert.Equal(through, store.Snapshot().CommunityThroughUtc);
        Assert.True(store.TryBeginCommunityAttempt(store.Snapshot().CommunityAuthorizationVersion, [failed], through));
        store.FailCommunityAttempt([failed], through);
        store = fixture.Open();
        Assert.Equal(good, store.ReadDueCommunityAttempt(through, new HashSet<string> { good.GroupId })!.Source);
        Assert.True(store.TryBeginCommunityAttempt(store.Snapshot().CommunityAuthorizationVersion, [good], through));
        Assert.True(store.TryApplyCommunityRetryBatch(store.Snapshot().CommunityAuthorizationVersion, good.GroupId,
            through, [(good, Array.Empty<AcademicCandidate>())]));
        store = fixture.Open();
        Assert.Equal(1, store.ReadUnfinishedCommunityCount(through));
        Assert.False(store.TryBeginCommunityAttempt(store.Snapshot().CommunityAuthorizationVersion, [good], Sent.AddDays(1)));
        Assert.Equal(failed, store.ReadDueCommunityAttempt(Sent.AddDays(1), new HashSet<string> { good.GroupId })!.Source);
    }

    [Fact]
    public void InterruptedThirdAttemptRemainsExhaustedButCanBeManuallyRetried()
    {
        using var fixture = new Fixture();
        var store = fixture.Open();
        var source = Source("interrupted");
        Register(store, [source], Sent.AddMinutes(1));
        for (var attempt = 0; attempt < 3; attempt++)
        {
            Assert.True(store.TryBeginCommunityAttempt(store.Snapshot().CommunityAuthorizationVersion, [source], Sent.AddHours(attempt + 1)));
            if (attempt < 2) store.FailCommunityAttempt([source], Sent.AddHours(attempt + 1));
        }
        store = fixture.Open();
        Assert.Null(store.ReadDueCommunityAttempt(Sent.AddDays(1), new HashSet<string> { source.GroupId }));
        Assert.Equal(1, store.QueueCommunityManualRetry(source.GroupId, source.GroupName, [(source.MessageId, Sent)], Sent.AddDays(1)));
        Assert.True(store.TryBeginCommunityAttempt(store.Snapshot().CommunityAuthorizationVersion, [source], Sent.AddDays(1)));
        store.FailCommunityAttempt([source], Sent.AddDays(1));
        Assert.Null(store.ReadDueCommunityAttempt(Sent.AddDays(2), new HashSet<string> { source.GroupId }));
    }

    [Fact]
    public void RefundingAnOversizedBatchRestoresPreviousBudgetsRetryTimesAndConcurrentManualAction()
    {
        using var fixture = new Fixture();
        var store = fixture.Open();
        var older = Source("older");
        var queued = Source("queued");
        Register(store, [older, queued], Sent.AddMinutes(1));
        var authorization = store.Snapshot().CommunityAuthorizationVersion;
        for (var attempt = 0; attempt < 2; attempt++)
        {
            var failureTime = Sent.AddHours(attempt + 1);
            Assert.True(store.TryBeginCommunityAttempt(authorization, [older], failureTime));
            store.FailCommunityAttempt([older], failureTime);
        }
        var prior = store.ReadSourceAttemptState(older);
        var splitTime = Sent.AddHours(3);
        Assert.True(store.TryBeginCommunityAttempt(authorization, [older, queued], splitTime, out var previous));
        Assert.Equal(1, store.QueueCommunityManualRetry(queued.GroupId, queued.GroupName, [(queued.MessageId, Sent)], splitTime));
        store.RefundCommunityAttempts(previous);

        store = fixture.Open();
        Assert.Equal(prior, store.ReadSourceAttemptState(older));
        var manual = Assert.IsType<AcademicCommunityAttempt>(store.ReadSourceAttemptState(queued));
        Assert.True(manual.ManualQueued);
        Assert.True(manual.AutomaticClosed);
        Assert.False(manual.InFlight);
        Assert.Equal(0, manual.AutomaticAttempts);
        Assert.Equal(0L, manual.TotalAttempts);
        Assert.Equal(splitTime, manual.RetryAtUtc);
        Assert.True(store.TryBeginCommunityAttempt(authorization, [older, queued], splitTime, out previous));
        store.RefundCommunityAttempts(previous);
        store = fixture.Open();
        Assert.Equal(manual, store.ReadSourceAttemptState(queued));
        Assert.Equal(prior, store.ReadSourceAttemptState(older));
    }

    [Fact]
    public void ServiceHoldDoesNotConsumeQueuedManualTokenAndScopeStillApplies()
    {
        using var fixture = new Fixture();
        var store = fixture.Open();
        var source = Source("hold");
        Register(store, [source], Sent.AddMinutes(1));
        var now = DateTimeOffset.UtcNow;
        var until = now.AddHours(1);
        Assert.Equal(1, store.QueueCommunityManualRetry(source.GroupId, source.GroupName, [(source.MessageId, Sent)], now));
        store.ObserveAcademicServiceHold(until);
        Assert.Null(store.ReadDueCommunityAttempt(now, new HashSet<string> { source.GroupId }));
        Assert.False(store.TryBeginCommunityAttempt(store.Snapshot().CommunityAuthorizationVersion, [source], now));
        store = fixture.Open();
        Assert.True(store.ReadDueCommunityAttempt(until.AddSeconds(1), new HashSet<string> { source.GroupId })!.ManualQueued);
        Assert.True(store.TryBeginCommunityAttempt(store.Snapshot().CommunityAuthorizationVersion, [source], until.AddSeconds(1)));
        store.FailCommunityAttempt([source], until.AddSeconds(1));
        store.SetCommunityScope([], now);
        Assert.Null(store.ReadDueCommunityAttempt(until.AddDays(1), new HashSet<string> { source.GroupId }));
    }

    [Fact]
    public void MissingSourceClosesTheManualActionAndTheNextQueuedMessageCanRunAfterReopen()
    {
        using var fixture = new Fixture();
        var store = fixture.Open();
        var missing = Source("missing");
        var next = Source("present") with { SentAtUtc = Sent.AddSeconds(2) };
        var now = Sent.AddMinutes(2);
        var groups = new HashSet<string>(StringComparer.Ordinal) { missing.GroupId };
        Register(store, [missing, next], Sent.AddMinutes(1));
        Assert.Equal(1, store.QueueCommunityManualRetry(missing.GroupId, missing.GroupName,
            [(missing.MessageId, missing.SentAtUtc)], now));
        var queued = Assert.IsType<AcademicCommunityAttempt>(store.ReadDueCommunityAttempt(now, groups));
        Assert.Equal(missing, queued.Source);
        Assert.True(store.CloseMissingCommunityManualRetry(queued));
        Assert.False(store.CloseMissingCommunityManualRetry(queued));

        store = fixture.Open();
        var state = Assert.IsType<AcademicCommunityAttempt>(store.ReadSourceAttemptState(missing));
        Assert.False(state.ManualQueued);
        Assert.Equal(0, state.AutomaticAttempts);
        Assert.Equal(0, state.TotalAttempts);
        Assert.Equal(next, store.ReadDueCommunityAttempt(now, groups)!.Source);
        Assert.True(store.TryBeginCommunityAttempt(store.Snapshot().CommunityAuthorizationVersion, [next], now));
        Assert.Equal(1, store.QueueCommunityManualRetry(missing.GroupId, missing.GroupName,
            [(missing.MessageId, missing.SentAtUtc)], now));
        Assert.True(store.ReadDueCommunityAttempt(now, groups)!.ManualQueued);
        Assert.Equal(missing, store.ReadDueCommunityAttempt(now, groups)!.Source);
    }

    [Fact]
    public void HistoricalFailedAttemptsAreImportedOnceRatherThanResetByTheNewQueue()
    {
        using var fixture = new Fixture();
        var store = fixture.Open();
        var source = Source("legacy");
        for (var attempt = 0; attempt < 3; attempt++)
        {
            var started = Sent.AddHours(attempt + 1);
            store.RecordProcessingRun(AcademicProcessingLedgerBuilder.BuildFailed(AcademicProcessingRunMode.Community,
                started, started.AddMinutes(1), source.GroupId, source.GroupName, "synthetic",
                [new AcademicNotice(source, "合成消息")], new InvalidDataException("合成失败")));
        }
        Assert.Null(store.ReadDueCommunityAttempt(Sent.AddDays(1), new HashSet<string> { source.GroupId }));
        store.ClearProcessingLedger();
        store = fixture.Open();
        Assert.False(store.TryBeginCommunityAttempt(store.Snapshot().CommunityAuthorizationVersion, [source], Sent.AddDays(1)));
        Assert.Equal(1, store.QueueAllFailedCommunityRetries(Sent.AddDays(1)));
    }

    [Fact]
    public void ARecognizedHistoricalManualAttemptClosesAutomationWithoutInventingAutomaticUsage()
    {
        using var fixture = new Fixture();
        var store = fixture.Open();
        var source = Source("legacy-manual");
        store.RecordProcessingRun(AcademicProcessingLedgerBuilder.BuildFailed(AcademicProcessingRunMode.Community,
            Sent, Sent.AddMinutes(1), source.GroupId, source.GroupName, "synthetic",
            [new AcademicNotice(source, "合成消息")], new InvalidDataException("合成失败"), triggerReason: "手动重跑批次"));
        store = fixture.Open();
        var tracked = store.ReadSourceAttemptState(source)!;
        Assert.Equal(0, tracked.AutomaticAttempts);
        Assert.Equal(1, tracked.TotalAttempts);
        Assert.True(tracked.AutomaticClosed);
        Assert.Null(store.ReadDueCommunityAttempt(Sent.AddDays(1), new HashSet<string> { source.GroupId }));
    }

    [Fact]
    public void AManualClickCannotBypassTheSourcesOwnProviderRetryTime()
    {
        using var fixture = new Fixture();
        var store = fixture.Open();
        var source = Source("provider-barrier");
        Register(store, [source], Sent.AddMinutes(1));
        var until = Sent.AddDays(1);
        for (var attempt = 0; attempt < 3; attempt++)
        {
            var now = Sent.AddHours(attempt + 1);
            Assert.True(store.TryBeginCommunityAttempt(store.Snapshot().CommunityAuthorizationVersion, [source], now));
            store.FailCommunityAttempt([source], now, attempt == 2 ? until : null);
        }
        Assert.Equal(1, store.QueueCommunityManualRetry(source.GroupId, source.GroupName, [(source.MessageId, Sent)], Sent.AddHours(4)));
        store = fixture.Open();
        Assert.Null(store.ReadDueCommunityAttempt(until.AddSeconds(-1), new HashSet<string> { source.GroupId }));
        Assert.False(store.TryBeginCommunityAttempt(store.Snapshot().CommunityAuthorizationVersion, [source], until.AddSeconds(-1)));
        Assert.True(store.ReadDueCommunityAttempt(until, new HashSet<string> { source.GroupId })!.ManualQueued);
        Assert.True(store.TryBeginCommunityAttempt(store.Snapshot().CommunityAuthorizationVersion, [source], until));
        store.FailCommunityAttempt([source], until);
        Assert.Null(store.ReadDueCommunityAttempt(until.AddDays(1), new HashSet<string> { source.GroupId }));
    }

    [Fact]
    public void ManualOwnershipStopsUnusedAutomaticBudgetAndDoesNotStartBesideAnInFlightCall()
    {
        using var fixture = new Fixture();
        var store = fixture.Open();
        var source = Source("manual-ownership");
        Register(store, [source], Sent.AddMinutes(1));
        Assert.True(store.TryBeginCommunityAttempt(store.Snapshot().CommunityAuthorizationVersion, [source], Sent.AddHours(1)));
        Assert.Equal(1, store.QueueCommunityManualRetry(source.GroupId, source.GroupName, [(source.MessageId, Sent)], Sent.AddHours(1)));
        Assert.Null(store.ReadDueCommunityAttempt(Sent.AddHours(1), new HashSet<string> { source.GroupId }));
        Assert.False(store.TryBeginCommunityAttempt(store.Snapshot().CommunityAuthorizationVersion, [source], Sent.AddHours(1)));
        store.FailCommunityAttempt([source], Sent.AddHours(1));
        Assert.True(store.TryBeginCommunityAttempt(store.Snapshot().CommunityAuthorizationVersion, [source], Sent.AddHours(1)));
        Assert.Equal(0, store.QueueCommunityManualRetry(source.GroupId, source.GroupName, [(source.MessageId, Sent)], Sent.AddHours(1)));
        store.FailCommunityAttempt([source], Sent.AddHours(1));
        store = fixture.Open();
        Assert.Null(store.ReadDueCommunityAttempt(Sent.AddDays(1), new HashSet<string> { source.GroupId }));
        Assert.False(store.TryBeginCommunityAttempt(store.Snapshot().CommunityAuthorizationVersion, [source], Sent.AddDays(1)));
        Assert.Equal(1, store.QueueAllFailedCommunityRetries(Sent.AddDays(1)));
        var due = store.ReadDueCommunityAttempt(Sent.AddDays(1), new HashSet<string> { source.GroupId })!;
        Assert.Equal(1, due.AutomaticAttempts);
        Assert.Equal(2, due.TotalAttempts);
        Assert.True(due.AutomaticClosed);
    }

    [Fact]
    public void CompactStatePreservesSourceIdentityAndFlagsWithoutRepeatingGroupMetadata()
    {
        var options = new JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
        options.Converters.Add(new AcademicCommunityAttemptArrayConverter());
        var rows = Enumerable.Range(0, 1000).Select(index => new AcademicCommunityAttempt(
            Source("synthetic-" + index) with { PublisherKey = new string('A', 64) }, 3, 5,
            ManualQueued: true, InFlight: false, Succeeded: false, RetryAtUtc: Sent.AddHours(1), ReplacesEarlierResults: true,
            NotBeforeUtc: Sent.AddHours(1), AutomaticClosed: true)).ToArray();
        var json = JsonSerializer.Serialize(rows, options);
        Assert.Equal(1, json.Split("合成普通群").Length - 1);
        Assert.Equal(rows, JsonSerializer.Deserialize<AcademicCommunityAttempt[]>(json, options));
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<AcademicCommunityAttempt[]>("[[\"10002\",\"群\",[[\"x\",0,0,0,64,null]]]]", options));
    }

    private static void Register(AcademicWorkflowStore store, AcademicSource[] sources, DateTimeOffset through)
    {
        var snapshot = store.Snapshot();
        Assert.True(store.RegisterCommunityWindow(snapshot.CommunityAuthorizationVersion,
            snapshot.CommunityThroughUtc!.Value, through, sources, advanceCursor: true));
    }

    private sealed class Fixture : IDisposable
    {
        private readonly byte[] _key = RandomNumberGenerator.GetBytes(32);
        private readonly string _path = Path.Combine(@"D:\QQ-AI-Assistant\Temp", "community-attempts-" + Guid.NewGuid().ToString("N") + ".db");
        private EncryptedMessageArchive? _archive;
        internal AcademicWorkflowStore Open()
        {
            _archive?.Dispose();
            _archive = EncryptedMessageArchive.OpenForTests(_path, _key);
            _archive.BindAccount("10001");
            var store = new AcademicWorkflowStore(_archive, "10001");
            if (!store.Snapshot().Enabled)
            {
                store.Enable(["10009"], Sent);
                store.SetCommunityScope(["10002"], Sent);
            }
            return store;
        }
        public void Dispose()
        {
            _archive?.Dispose();
            CryptographicOperations.ZeroMemory(_key);
            foreach (var suffix in new[] { "", "-wal", "-shm", "-journal" }) File.Delete(_path + suffix);
        }
    }
}
