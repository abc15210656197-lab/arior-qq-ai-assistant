using System.IO;
using System.Security.Cryptography;
using QqAiAssistant.App.Services.AcademicWorkflow;
using QqAiAssistant.Platform.Windows.Storage;

namespace QqAiAssistant.App.Tests.Services;

public sealed class AcademicQuietWindowTenMinuteTests
{
    private static readonly DateTimeOffset Arrived = new(2026, 11, 28, 4, 24, 0, TimeSpan.Zero);
    private static AcademicSource Source(string id, string group = "10002") => new(id, group, "合成群" + group, Arrived.AddDays(-1));

    [Fact]
    public void SingleMessageUsesExactlyTenMinutesWithoutReadingOrClassifyingItsText()
    {
        using var fixture = new Fixture();
        var store = fixture.Open();
        Assert.Equal(10, store.ReadLearningSnapshot().Settings.OfficialGroupQuietWindowMinutes);
        store.Enable(["10002"], Arrived.AddHours(-1));
        store.EnqueueBatch([Source("single")], receivedAtUtc: Arrived);
        Assert.Empty(Due(store, Arrived.AddMinutes(10).AddTicks(-1), out var deadline));
        Assert.Equal(Arrived.AddMinutes(10), deadline);
        Assert.Single(Due(store, Arrived.AddMinutes(10), out deadline));
        Assert.Null(deadline);
    }

    [Fact]
    public void NewMessageRestartsOnlyItsGroupsQuietPeriodFromTheLastLocalArrival()
    {
        using var fixture = new Fixture();
        var store = fixture.Open();
        store.Enable(["10002", "10003"], Arrived.AddHours(-1));
        store.EnqueueBatch([Source("a1"), Source("b1", "10003")], receivedAtUtc: Arrived);
        store.EnqueueBatch([Source("a2")], receivedAtUtc: Arrived.AddMinutes(9));
        var atTen = Due(store, Arrived.AddMinutes(10), out var deadline);
        Assert.Equal("b1", Assert.Single(atTen).Source.MessageId);
        Assert.Equal(Arrived.AddMinutes(19), deadline);
        Assert.Equal(3, Due(store, Arrived.AddMinutes(19), out _).Count);
    }

    [Fact]
    public void ExistingPersistedQueueRecalculatesWhenTheSettingChangesFromFifteenToTen()
    {
        using var fixture = new Fixture();
        var store = fixture.Open();
        store.Enable(["10002"], Arrived.AddHours(-1));
        store.SaveLearningInterval(AcademicLearningInterval.OfficialQuietWindow, 15);
        store.EnqueueBatch([Source("saved")], receivedAtUtc: Arrived);
        Assert.Empty(Due(store, Arrived.AddMinutes(6), out var oldDeadline));
        Assert.Equal(Arrived.AddMinutes(15), oldDeadline);
        store = fixture.Open();
        store.SaveLearningInterval(AcademicLearningInterval.OfficialQuietWindow, 10);
        store = fixture.Open();
        Assert.Empty(Due(store, Arrived.AddMinutes(6), out var deadline));
        Assert.Equal(Arrived.AddMinutes(10), deadline);
        Assert.Equal(Arrived, Assert.Single(store.GetDueJobs(Arrived.AddHours(1), 12)).ReceivedAtUtc);
        Assert.Single(Due(store, Arrived.AddMinutes(10), out _));
    }

    [Theory]
    [InlineData(5)]
    [InlineData(15)]
    [InlineData(30)]
    public void ExplicitCustomQuietWindowSurvivesRestartAndDoesNotChangeOtherIntervals(int quiet)
    {
        using var fixture = new Fixture();
        var store = fixture.Open();
        store.SaveLearningInterval(AcademicLearningInterval.OfficialQuietWindow, quiet);
        store.SaveLearningInterval(AcademicLearningInterval.OfficialQuietMaxAge, 30);
        store.SaveLearningInterval(AcademicLearningInterval.OfficialSummary, 5);
        store.SaveLearningInterval(AcademicLearningInterval.CommunitySummary, 60);
        var saved = fixture.Open().ReadLearningSnapshot().Settings;
        Assert.Equal(quiet, saved.OfficialGroupQuietWindowMinutes);
        Assert.Equal(30, saved.OfficialGroupMaxAgeMinutes);
        Assert.Equal(5, saved.OfficialSummaryDelayMinutes);
        Assert.Equal(60, saved.CommunitySummaryIntervalMinutes);
    }

    [Fact]
    public void ExistingMaxAgeCapAndExplicitFlushStillWork()
    {
        using var fixture = new Fixture();
        var store = fixture.Open();
        store.Enable(["10002"], Arrived.AddHours(-1));
        store.EnqueueBatch([Source("one")], receivedAtUtc: Arrived);
        store.EnqueueBatch([Source("two")], receivedAtUtc: Arrived.AddMinutes(15));
        Assert.Empty(Due(store, Arrived.AddMinutes(19), out var deadline));
        Assert.Equal(Arrived.AddMinutes(20), deadline);
        Assert.Equal(2, Due(store, Arrived.AddMinutes(20), out _).Count);
        Assert.Equal(2, store.GetDueJobsWithQuietWindow(Arrived.AddMinutes(16), 12, null,
            TimeSpan.FromMinutes(10), TimeSpan.FromMinutes(20), bypassQuietWindow: true, out _, out _, out _).Count);
    }

    private static IReadOnlyList<AcademicJob> Due(AcademicWorkflowStore store, DateTimeOffset now, out DateTimeOffset? deadline)
    {
        var settings = store.ReadLearningSnapshot().Settings;
        return store.GetDueJobsWithQuietWindow(now, 12, null, TimeSpan.FromMinutes(settings.OfficialGroupQuietWindowMinutes),
            TimeSpan.FromMinutes(settings.OfficialGroupMaxAgeMinutes), false, out deadline, out _, out _);
    }

    private sealed class Fixture : IDisposable
    {
        private readonly string _path = Path.Combine(Path.GetTempPath(), "quiet-ten-" + Guid.NewGuid().ToString("N") + ".db");
        private readonly byte[] _key = RandomNumberGenerator.GetBytes(32);
        private EncryptedMessageArchive? _archive;
        internal AcademicWorkflowStore Open()
        {
            _archive?.Dispose();
            _archive = EncryptedMessageArchive.OpenForTests(_path, _key);
            _archive.BindAccount("10001");
            return new(_archive, "10001");
        }
        public void Dispose()
        {
            _archive?.Dispose();
            CryptographicOperations.ZeroMemory(_key);
            foreach (var suffix in new[] { "", "-wal", "-shm", "-journal" }) File.Delete(_path + suffix);
        }
    }
}
