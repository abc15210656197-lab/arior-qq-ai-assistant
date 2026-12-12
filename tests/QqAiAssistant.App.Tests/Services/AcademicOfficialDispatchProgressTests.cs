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
using QqAiAssistant.App.Services.LocalAi;
using QqAiAssistant.Contracts.Messages;
using QqAiAssistant.Contracts.Sources;
using QqAiAssistant.Core.Storage;
using QqAiAssistant.Platform.Windows.Storage;

namespace QqAiAssistant.App.Tests.Services;

public sealed class AcademicOfficialDispatchProgressTests
{
    private const string Account = "10001";
    private const BindingFlags InstancePrivate = BindingFlags.Instance | BindingFlags.NonPublic;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FullPageWithAnIsolatedMiddleGroupDrainsAcrossRestart(bool manualRetry)
    {
        const int limit = AcademicNoticeExtractor.MaximumBatchSize;
        var now = DateTimeOffset.UtcNow;
        var arrival = now.AddMinutes(-20);
        var groups = new HashSet<string>(["20001", "20002", "20003"], StringComparer.Ordinal);
        var path = Path.Combine(@"D:\QQ-AI-Assistant\Temp", $"official-dispatch-{Guid.NewGuid():N}.db");
        var key = RandomNumberGenerator.GetBytes(32);
        try
        {
            using var archive = EncryptedMessageArchive.OpenForTests(path, key);
            archive.BindAccount(Account);
            // A, B and (limit - 1) C notices in one wave. B cannot share a model request
            // with A or C, and the final C notice is just beyond the first queue page.
            var messages = Enumerable.Range(1, limit + 1).Select(i => Envelope(i, arrival)).ToArray();
            archive.Ingest(messages);
            var seed = new AcademicWorkflowStore(archive, Account);
            seed.Enable(groups, now.AddDays(-1));
            seed.SeedPreview([], seed.Snapshot(false).AuthorizationVersion);
            seed.ConfirmPreview();
            if (!manualRetry)
                seed.SaveReadingRules([new("custom", "独立规则", AcademicReadingMode.Official, "只读课程通知。", [], ["20002"]),
                    .. AcademicReadingRule.Defaults()], groups, new HashSet<string>(), now);
            seed.EnqueueBatch(messages.Select(item => new AcademicSource(item.Message.MessageId,
                item.Message.GroupId, item.Message.GroupId, item.Message.ServerTimestampUtc)).ToArray(), receivedAtUtc: arrival);
            var sealedAt = arrival.AddMinutes(10);
            var page = seed.AdvanceOfficialQuietWindow(sealedAt, limit, groups, false).DueJobs;
            Assert.Equal(limit, page.Count);
            Assert.Equal("20002", page[1].Source.GroupId);
            if (manualRetry)
            {
                var attempt = Assert.Single(seed.BeginOfficialAttempts([page[1]], sealedAt));
                seed.FinishOfficialAttempts([attempt], sealedAt);
                seed.RetryPending(sealedAt.AddMinutes(1));
            }

            using var lifetime = new CancellationTokenSource();
            var session = CreateSession(archive, lifetime);
            var model = new RecordingModel();
            await using var controller = new AcademicWorkflowController(session, model, _ => Task.CompletedTask,
                readWorkspaceMemory: () => null, deferBackgroundWorkers: true);
            controller.SetContext(Account, groups.Select(id => new AcademicDrawerGroup(id, id)).ToArray());
            var process = typeof(AcademicWorkflowController).GetMethod("ProcessAsync", InstancePrivate)!;
            using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            Task<bool> Pass() => Assert.IsAssignableFrom<Task<bool>>(process.Invoke(controller, [stop.Token])).WaitAsync(stop.Token);

            Assert.True(await Pass());
            Assert.Equal(limit - 1, Assert.Single(model.Batches).Length);
            Assert.Equal(2, controller.GetScheduleSnapshot().Workflow!.Pending);
            Assert.True(await Pass());
            Assert.True(await Pass());
            Assert.False(await Pass());
            Assert.Equal(0, new AcademicWorkflowStore(archive, Account).Snapshot(false).Pending);
            Assert.Equal(3, model.Batches.Count);
            Assert.StartsWith("[02]", Assert.Single(model.Batches[1]), StringComparison.Ordinal);
            var order = model.Batches.SelectMany(batch => batch).Select(text => text[..4]);
            Assert.Equal(Enumerable.Range(1, limit).Where(i => i != 2).Append(2).Append(limit + 1)
                .Select(i => $"[{i:D2}]"), order);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
            foreach (var suffix in new[] { "", "-wal", "-shm", "-journal" }) File.Delete(path + suffix);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BackfillStartingDuringModelPreparationPausesOnlyNaturalDispatch(bool manualFlush)
    {
        const string group = "20001";
        var now = DateTimeOffset.UtcNow;
        var arrival = now.AddMinutes(manualFlush ? -2 : -20);
        var path = Path.Combine(@"D:\QQ-AI-Assistant\Temp", $"official-backfill-{Guid.NewGuid():N}.db");
        var key = RandomNumberGenerator.GetBytes(32);
        try
        {
            using var archive = EncryptedMessageArchive.OpenForTests(path, key);
            archive.BindAccount(Account);
            var message = Envelope(1, arrival);
            archive.Ingest([message]);
            var seed = new AcademicWorkflowStore(archive, Account);
            seed.Enable([group], now.AddDays(-1));
            seed.SeedPreview([], seed.Snapshot(false).AuthorizationVersion);
            seed.ConfirmPreview();
            seed.EnqueueBatch([new(message.Message.MessageId, group, group, message.Message.ServerTimestampUtc)],
                receivedAtUtc: arrival);

            using var lifetime = new CancellationTokenSource();
            var session = CreateSession(archive, lifetime);
            var model = new RecordingModel(session.BeginStartupBackfillRun);
            await using var controller = new AcademicWorkflowController(session, model, _ => Task.CompletedTask,
                readWorkspaceMemory: () => null, deferBackgroundWorkers: true);
            controller.SetContext(Account, [new AcademicDrawerGroup(group, group)]);
            if (manualFlush) await controller.FlushQuietWindowAsync();
            var process = typeof(AcademicWorkflowController).GetMethod("ProcessAsync", InstancePrivate)!;
            using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            Task<bool> Pass() => Assert.IsAssignableFrom<Task<bool>>(process.Invoke(controller, [stop.Token])).WaitAsync(stop.Token);

            Assert.Equal(manualFlush, await Pass());
            Assert.True(session.IsStartupBackfillRunning);
            if (manualFlush)
                Assert.Single(model.Batches);
            else
            {
                Assert.Empty(model.Batches);
                Assert.Equal(1, controller.GetScheduleSnapshot().Workflow!.Pending);
                Assert.Empty(controller.GetScheduleSnapshot().ProcessingLedger);
            }
            // A wake while the first page is still pending must return to waiting, not spin.
            Assert.False(await Pass());
            session.EndStartupBackfillRun();
            Assert.Equal(!manualFlush, await Pass());
            Assert.Single(Assert.Single(model.Batches));
            Assert.Equal(0, controller.GetScheduleSnapshot().Workflow!.Pending);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
            foreach (var suffix in new[] { "", "-wal", "-shm", "-journal" }) File.Delete(path + suffix);
        }
    }

    private static LiveDesktopSession CreateSession(EncryptedMessageArchive archive, CancellationTokenSource lifetime)
    {
        lifetime.Cancel();
        var session = (LiveDesktopSession)RuntimeHelpers.GetUninitializedObject(typeof(LiveDesktopSession));
        typeof(LiveDesktopSession).GetField("_archive", InstancePrivate)!.SetValue(session, archive);
        var publicationLock = typeof(LiveDesktopSession).GetField("_catalogPublicationLock", InstancePrivate)!;
        publicationLock.SetValue(session, Activator.CreateInstance(publicationLock.FieldType));
        typeof(LiveDesktopSession).GetField("_dispatch", InstancePrivate)!.SetValue(session, new Action<Action>(action => action()));
        typeof(LiveDesktopSession).GetField("_lifetime", InstancePrivate)!.SetValue(session, lifetime);
        return session;
    }

    private static SourceMessageEnvelope Envelope(int index, DateTimeOffset arrival)
    {
        var group = index switch { 1 => "20001", 2 => "20002", _ => "20003" };
        var native = $"academic-{index:D2}";
        var conversation = new ConversationRef(Account, ConversationKind.Group, group);
        var identity = MessageIdentity.CreateStableNative(conversation.ScopeKey, "napcat:" + native);
        var sent = arrival.AddMinutes(-5).AddSeconds(index);
        var message = new CanonicalMessage(identity, conversation.ScopeKey, group, "30003", "合成发送者",
            sent, arrival, arrival, [new MessageElement(0, MessageElementKind.Text, $"[{index:D2}] 合成课程通知。")], conversation);
        var observation = new MessageObservation("obs-" + identity.MessageId, identity.MessageId, MessageSourceType.NapCatRealtime,
            "synthetic-batch", native, Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(native))),
            "synthetic/v1", "synthetic/1", new SourceTimestampMetadata(sent.ToString("O", CultureInfo.InvariantCulture),
                SourceTimestampKind.Iso8601, SourceTimeZoneStatus.ExplicitOffset, 0, 7), [], arrival);
        return new(message, observation);
    }

    private sealed class RecordingModel(Action? onPrepare = null) : ILocalAiClient
    {
        internal List<string[]> Batches { get; } = [];

        public Task<IReadOnlyList<AiModel>> GetModelsAsync(CancellationToken cancellationToken = default)
        {
            onPrepare?.Invoke();
            return Task.FromResult<IReadOnlyList<AiModel>>(CodexCliAiClient.SupportedModelIds.Select(id => new AiModel(id)).ToArray());
        }

        public Task<AiCompletion> CompleteAsync(AiRequest request, CancellationToken cancellationToken = default)
        {
            var notices = request.Evidence.Where(item => item.AcademicContextFor is null).ToArray();
            Batches.Add(notices.Select(item => item.Text).ToArray());
            var reply = JsonSerializer.Serialize(notices.Select(item =>
                new { source = item.MessageId, disposition = "background", items = Array.Empty<object>() }));
            return Task.FromResult(new AiCompletion(reply, AiCompletionStatus.Completed, "stop"));
        }
    }
}
