using System.Globalization;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using QqAiAssistant.App.Services;
using QqAiAssistant.App.Services.Attachments;
using QqAiAssistant.Contracts.Messages;
using QqAiAssistant.Contracts.Sources;
using QqAiAssistant.Core.Storage;
using QqAiAssistant.Platform.Windows.Storage;
using QqAiAssistant.Search.Authorization;

namespace QqAiAssistant.App.Tests.Services;

/// <summary>Real encrypted stores and parser in a disposable synthetic root; no live user cleanup.</summary>
public sealed class StorageManagementServiceTests
{
    private const string Account = "10001";
    private const string Group = "20001";
    private const string Text = "SYNTHETIC_STORAGE_MANAGEMENT_ONLY_56ec2\n中文资料😀";
    private static readonly DateTimeOffset Old = new(2026, 8, 19, 0, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task SnapshotAndPreviewNeverDeleteAndDoNotDoubleCountLogicalDatabaseBytes()
    {
        using var fixture = new Fixture();
        var source = fixture.Input("synthetic.txt", Text);
        var info = await fixture.Workspace.ImportLocalAsync(source);
        var snapshot = await fixture.Service.ReadSnapshotAsync();
        var plan = await fixture.Service.PreviewCleanupAsync(Selection(StorageCleanupContent.ManagedFiles));

        Assert.True(snapshot.PhysicalTotalBytes > 0);
        Assert.Equal(snapshot.PhysicalCategories.Sum(item => item.Bytes), snapshot.PhysicalTotalBytes);
        Assert.False(snapshot.LogicalBytesComplete);
        Assert.False(Assert.Single(snapshot.LogicalCategories, item => item.Id == "parsed").IsComplete);
        Assert.Equal(1, plan.Files);
        Assert.True(plan.PhysicalFileBytes > 0);
        Assert.True(plan.LogicalDatabaseBytes > 0);
        Assert.Equal(Text, Assert.Single(fixture.Workspace.ReadEvidence([info.Id])).Text);
        Assert.True(fixture.Originals.TotalStoredBytes() > 0);
        Assert.Equal(Text, File.ReadAllText(source));
    }

    [Fact]
    public async Task PreviewDeepCopiesSelectionsAndProtectsTheSelectedAttachment()
    {
        using var fixture = new Fixture();
        fixture.Archive.Ingest([Envelope("source")]);
        var first = await fixture.Workspace.ImportLocalAsync(fixture.Input("first.txt", Text));
        var secondSource = fixture.Input("second.txt", Text + " second");
        var second = await fixture.Workspace.ImportLocalAsync(secondSource);
        var groups = new[] { Group }; var protectedAssets = new[] { first.Id };
        var selection = new StorageCleanupSelection(DateTimeOffset.UtcNow, groups,
            StorageCleanupContent.ManagedFiles, protectedAssets);
        var plan = await fixture.Service.PreviewCleanupAsync(selection);
        groups[0] = "99999"; protectedAssets[0] = second.Id;

        Assert.Equal(Group, Assert.Single(plan.Selection.ConversationIds));
        Assert.Equal(first.Id, Assert.Single(plan.Selection.ProtectedAssetIds!));
        Assert.Throws<NotSupportedException>(() => ((IList<string>)plan.Selection.ConversationIds)[0] = "99999");
        Assert.Throws<NotSupportedException>(() => ((IList<string>)plan.Selection.ProtectedAssetIds!)[0] = second.Id);
        Assert.Equal(1, plan.Files);
        await fixture.Service.ExecuteCleanupAsync(plan.Id);

        Assert.Equal(first.Id, Assert.Single(fixture.Archive.ReadLibraryAssets(Account)).Id);
        Assert.Equal(Text, Assert.Single(fixture.Workspace.ReadEvidence([first.Id])).Text);
        Assert.Equal(Text + " second", File.ReadAllText(secondSource));
    }

    [Fact]
    public async Task ParsedCacheCleanupReportsLogicalRemovalAndKeepsOriginalAndUserSource()
    {
        using var fixture = new Fixture(); var source = fixture.Input("synthetic.txt", Text);
        var info = await fixture.Workspace.ImportLocalAsync(source);
        var originalBytes = fixture.Originals.TotalStoredBytes();
        var plan = await fixture.Service.PreviewCleanupAsync(Selection(StorageCleanupContent.ParsedCache));

        Assert.Equal(1, plan.Files);
        Assert.Equal(0, plan.PhysicalFileBytes);
        var result = await fixture.Service.ExecuteCleanupAsync(plan.Id);

        Assert.Equal(0, result.RemovedFileBytes);
        Assert.True(result.RemovedLogicalDatabaseBytes > 0);
        Assert.Equal(originalBytes, fixture.Originals.TotalStoredBytes());
        var retained = Assert.Single(fixture.Archive.ReadLibraryAssets(Account));
        Assert.Equal(info.Id, retained.Id);
        Assert.Equal(0, retained.ParsedUnits);
        Assert.Equal(Text, File.ReadAllText(source));
    }

    [Fact]
    public async Task ManagedCopyCleanupReportsOnlyActualCiphertextBytesAndLeavesUserSource()
    {
        using var fixture = new Fixture(); var source = fixture.Input("synthetic.txt", Text);
        await fixture.Workspace.ImportLocalAsync(source);
        var originalBytes = fixture.Originals.TotalStoredBytes();
        var plan = await fixture.Service.PreviewCleanupAsync(Selection(StorageCleanupContent.ManagedFiles));
        var result = await fixture.Service.ExecuteCleanupAsync(plan.Id);

        Assert.Equal(originalBytes, plan.PhysicalFileBytes);
        Assert.Equal(originalBytes, result.RemovedFileBytes);
        Assert.True(result.RemovedLogicalDatabaseBytes > 0);
        Assert.Equal(0, fixture.Originals.TotalStoredBytes());
        Assert.Empty(fixture.Archive.ReadLibraryAssets(Account));
        Assert.Equal(Text, File.ReadAllText(source));
    }

    [Fact]
    public async Task SharedOriginalIsCountedAndRemovedOnlyOnce()
    {
        using var fixture = new Fixture();
        await fixture.Workspace.ImportLocalAsync(fixture.Input("first.txt", Text));
        await fixture.Workspace.ImportLocalAsync(fixture.Input("second.txt", Text));
        var originalBytes = fixture.Originals.TotalStoredBytes();
        var plan = await fixture.Service.PreviewCleanupAsync(Selection(StorageCleanupContent.ManagedFiles));
        var result = await fixture.Service.ExecuteCleanupAsync(plan.Id);

        Assert.Equal(2, plan.Files);
        Assert.Equal(originalBytes, plan.PhysicalFileBytes);
        Assert.Equal(originalBytes, result.RemovedFileBytes);
        Assert.Equal(2, result.Files);
        Assert.Empty(fixture.Archive.ReadLibraryAssets(Account));
    }

    [Fact]
    public async Task UniqueParsedQqCopyWithoutOriginalIsProtectedFromParsedCacheCleanup()
    {
        using var fixture = new Fixture(); var source = Envelope("source"); fixture.Archive.Ingest([source]);
        var id = new string('A', 64);
        var info = new AttachmentDocumentInfo(id, "synthetic.txt", "text", 1, 9, false, "", source.Message.MessageId);
        fixture.Archive.SaveAttachment(Account, id, source.Message.MessageId, JsonSerializer.Serialize(info), [new(1, "synthetic", 0, 9)]);

        var plan = await fixture.Service.PreviewCleanupAsync(Selection(StorageCleanupContent.ParsedCache));

        Assert.Equal(0, plan.Files);
        Assert.False(plan.HasChanges);
        Assert.Contains(plan.Notices, notice => notice.Contains("唯一解析副本", StringComparison.Ordinal));
        Assert.Equal("synthetic", Assert.Single(fixture.Archive.ReadAttachmentUnits(Account, id)).Payload);
    }

    [Fact]
    public async Task ProtectedCurrentChatSessionIsNotAQuestionHistoryCandidate()
    {
        using var fixture = new Fixture(); var active = Guid.NewGuid().ToString("N"); var removable = Guid.NewGuid().ToString("N");
        SaveChat(fixture.Archive, active); SaveChat(fixture.Archive, removable);
        var plan = await fixture.Service.PreviewCleanupAsync(new(DateTimeOffset.UtcNow, [], StorageCleanupContent.QuestionHistory,
            ProtectedChatSessionId: active));
        Assert.Equal(1, plan.ChatTurns);

        await fixture.Service.ExecuteCleanupAsync(plan.Id);

        Assert.Equal(active, Assert.Single(fixture.Archive.ListChatHistorySessions(Account)).SessionId);
    }

    [Fact]
    public async Task ChangedOriginalAfterPreviewFailsBeforeDeletingAnyCandidate()
    {
        using var fixture = new Fixture();
        await fixture.Workspace.ImportLocalAsync(fixture.Input("synthetic.txt", Text));
        var asset = Assert.Single(fixture.Archive.ReadLibraryAssets(Account));
        var plan = await fixture.Service.PreviewCleanupAsync(Selection(StorageCleanupContent.ManagedFiles));
        await fixture.Originals.WriteAsync(asset.BlobId!, Encoding.UTF8.GetBytes(Text + " replacement"), replace: true);

        var stale = await Assert.ThrowsAsync<StorageManagementException>(() => fixture.Service.ExecuteCleanupAsync(plan.Id));
        Assert.Equal("stale_plan", stale.Code);

        Assert.Single(fixture.Archive.ReadLibraryAssets(Account));
        Assert.True(fixture.Originals.TotalStoredBytes() > 0);
    }

    [Fact]
    public async Task APreviewCanBeConfirmedOnlyOnceAndWrongIdentityDoesNotDelete()
    {
        using var fixture = new Fixture(); await fixture.Workspace.ImportLocalAsync(fixture.Input("synthetic.txt", Text));
        var plan = await fixture.Service.PreviewCleanupAsync(Selection(StorageCleanupContent.ManagedFiles));
        await Assert.ThrowsAsync<StorageManagementException>(() => fixture.Service.ExecuteCleanupAsync(Guid.NewGuid().ToString("N")));
        Assert.Single(fixture.Archive.ReadLibraryAssets(Account));
        await Assert.ThrowsAsync<StorageManagementException>(() => fixture.Service.ExecuteCleanupAsync(plan.Id));

        var renewed = await fixture.Service.PreviewCleanupAsync(Selection(StorageCleanupContent.ManagedFiles));
        await fixture.Service.ExecuteCleanupAsync(renewed.Id);
        await Assert.ThrowsAsync<StorageManagementException>(() => fixture.Service.ExecuteCleanupAsync(renewed.Id));
        Assert.Empty(fixture.Archive.ReadLibraryAssets(Account));
    }

    [Fact]
    public async Task CancellationBeforeExecutionPreservesTheManagedOriginalAndParsedContent()
    {
        using var fixture = new Fixture(); var info = await fixture.Workspace.ImportLocalAsync(fixture.Input("synthetic.txt", Text));
        var plan = await fixture.Service.PreviewCleanupAsync(Selection(StorageCleanupContent.ManagedFiles));
        using var cancellation = new CancellationTokenSource(); cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => fixture.Service.ExecuteCleanupAsync(plan.Id, cancellation.Token));

        Assert.Equal(Text, Assert.Single(fixture.Workspace.ReadEvidence([info.Id])).Text);
        Assert.True(fixture.Originals.TotalStoredBytes() > 0);
    }

    [Fact]
    public async Task ActiveLiveMaintenanceGuardRejectsCleanupBeforeMutatingStores()
    {
        using var fixture = new Fixture(); var info = await fixture.Workspace.ImportLocalAsync(fixture.Input("synthetic.txt", Text));
        var service = fixture.CreateService(() => throw new ArchiveStoragePlanException("synthetic active operation", "busy"));
        var plan = await service.PreviewCleanupAsync(Selection(StorageCleanupContent.ManagedFiles));

        var busy = await Assert.ThrowsAsync<StorageManagementException>(() => service.ExecuteCleanupAsync(plan.Id));
        Assert.Equal("busy", busy.Code);

        Assert.Equal(Text, Assert.Single(fixture.Workspace.ReadEvidence([info.Id])).Text);
        Assert.True(fixture.Originals.TotalStoredBytes() > 0);
    }

    [Fact]
    public async Task MaintenanceLeaseHoldsNewImportsUntilCleanupHasFinished()
    {
        using var fixture = new Fixture();
        var source = fixture.Input("pending.txt", Text);
        Task<AttachmentDocumentInfo> importing;
        using (fixture.Library.AcquireStorageMaintenance())
        {
            importing = fixture.Workspace.ImportLocalAsync(source);
            Assert.False(importing.IsCompleted);
            Assert.Empty(fixture.Archive.ReadLibraryAssets(Account));
        }

        var info = await importing;
        Assert.Equal(Text, Assert.Single(fixture.Workspace.ReadEvidence([info.Id])).Text);
        Assert.Equal(Text, File.ReadAllText(source));
    }

    [Fact]
    public async Task ReplacedCheckpointAfterPreviewIsNotDeletedAsTheOldCandidate()
    {
        using var fixture = new Fixture(); var id = new string('C', 64);
        await fixture.Checkpoints.WriteAsync(id, "synthetic checkpoint first"u8.ToArray());
        var plan = await fixture.Service.PreviewCleanupAsync(Selection(StorageCleanupContent.HarnessCache));
        Assert.Equal(1, plan.Files);
        await fixture.Checkpoints.WriteAsync(id, "synthetic replacement checkpoint of different length"u8.ToArray(), replace: true);

        var stale = await Assert.ThrowsAsync<StorageManagementException>(() => fixture.Service.ExecuteCleanupAsync(plan.Id));
        Assert.Equal("stale_plan", stale.Code);

        Assert.Equal("synthetic replacement checkpoint of different length", Encoding.UTF8.GetString(await fixture.Checkpoints.ReadAsync(id)));
    }

    [Fact]
    public async Task OriginalRemovalThenDatabaseWriteDenialReportsCompletedFileProgressAndStops()
    {
        using var fixture = new Fixture(useRuntimeArchive: true);
        var source = fixture.Input("partial-first.txt", Text);
        await fixture.Workspace.ImportLocalAsync(source);
        var originalBytes = fixture.Originals.TotalStoredBytes();
        var notifications = 0;
        var service = fixture.CreateService(dataChanged: () => notifications++);
        var plan = await service.PreviewCleanupAsync(Selection(StorageCleanupContent.ManagedFiles));
        fixture.Capacity.AvailableBytes = 1L << 30;

        var result = await service.ExecuteCleanupAsync(plan.Id);

        Assert.True(result.IsPartial);
        Assert.False(result.Cancelled);
        Assert.Equal(1, result.Files);
        Assert.Equal(originalBytes, result.RemovedFileBytes);
        Assert.Equal(0, result.RemovedLogicalDatabaseBytes);
        Assert.Equal(1, notifications);
        Assert.Equal(0, fixture.Originals.TotalStoredBytes());
        var unfinished = Assert.Single(fixture.Archive.ReadLibraryAssets(Account));
        Assert.True(unfinished.ParsedUnits > 0);
        Assert.Equal(Text, File.ReadAllText(source));
        Assert.Contains("文件库记录尚未完成清理", result.Notice, StringComparison.Ordinal);
        Assert.DoesNotContain(fixture.Runtime.Root, result.Notice, StringComparison.Ordinal);
        await Assert.ThrowsAsync<StorageManagementException>(() => service.ExecuteCleanupAsync(plan.Id));
    }

    [Fact]
    public async Task CancellationAfterOriginalRemovalStillReportsCompletedFileProgress()
    {
        using var fixture = new Fixture(useRuntimeArchive: true);
        var source = fixture.Input("partial-cancel.txt", Text);
        await fixture.Workspace.ImportLocalAsync(source);
        var originalBytes = fixture.Originals.TotalStoredBytes();
        var notifications = 0;
        var service = fixture.CreateService(dataChanged: () => notifications++);
        var plan = await service.PreviewCleanupAsync(Selection(StorageCleanupContent.ManagedFiles));
        using var cancellation = new CancellationTokenSource();
        fixture.Capacity.OnCapture = () =>
        {
            cancellation.Cancel();
            throw new OperationCanceledException("synthetic private upstream text must remain hidden", cancellation.Token);
        };

        var result = await service.ExecuteCleanupAsync(plan.Id, cancellation.Token);

        Assert.True(result.IsPartial);
        Assert.True(result.Cancelled);
        Assert.Equal(1, result.Files);
        Assert.Equal(originalBytes, result.RemovedFileBytes);
        Assert.Equal(0, result.RemovedLogicalDatabaseBytes);
        Assert.Equal(1, notifications);
        Assert.Equal(0, fixture.Originals.TotalStoredBytes());
        Assert.True(Assert.Single(fixture.Archive.ReadLibraryAssets(Account)).ParsedUnits > 0);
        Assert.Equal(Text, File.ReadAllText(source));
        Assert.DoesNotContain("synthetic private upstream", result.Notice, StringComparison.Ordinal);
    }

    [Fact]
    public async Task OtherConversationsKeepTheirSavedQqOriginalsWithinTheRollingLimitOldestFirstAndOfficialOnesStay()
    {
        using var fixture = new Fixture();
        const string official = Group, chatA = "20002", chatB = "20003";
        var sources = new[] { (official, "old-official", 0), (chatA, "oldest-other", 1), (chatB, "middle-other", 2), (chatA, "newest-other", 3) }
            .Select(item => (Group: item.Item1, Envelope: EnvelopeIn(item.Item1, item.Item2, Old.AddHours(item.Item3)))).ToArray();
        fixture.Archive.Ingest(sources.Select(source => source.Envelope).ToArray());
        var ids = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (group, envelope) in sources)
        {
            using var bytes = new MemoryStream(RandomNumberGenerator.GetBytes(1_000_000));
            var item = new PendingQqAttachmentDownload(envelope.Message.MessageId, group, envelope.Message.ServerTimestampUtc, 0, 0);
            ids[envelope.Message.MessageId] = await fixture.Workspace.RetainQqOriginalAsync(bytes, "合成图片.png", item, () => { }, CancellationToken.None);
        }
        Assert.Equal(AttachmentWorkspace.DefaultOtherMediaRollingBytes, (await fixture.Library.ReadSnapshotAsync()).OtherMediaRollingBytes);
        await fixture.Library.SetOtherMediaRollingBytesAsync(2_500_000);

        var (removed, newestRemoved) = await fixture.Library.EnforceOtherMediaRollingLimitAsync(new HashSet<string>([official]), CancellationToken.None);

        // Three other originals (3 MB) over a 2.5 MB limit: only the oldest of them goes; the older official one stays.
        Assert.Equal(1, removed);
        Assert.Equal(sources[1].Envelope.Message.ServerTimestampUtc, newestRemoved);
        var remaining = fixture.Archive.ReadLibraryAssets(Account).Select(asset => asset.Id).ToHashSet();
        Assert.Contains(ids[sources[0].Envelope.Message.MessageId], remaining);
        Assert.DoesNotContain(ids[sources[1].Envelope.Message.MessageId], remaining);
        Assert.Contains(ids[sources[2].Envelope.Message.MessageId], remaining);
        Assert.Contains(ids[sources[3].Envelope.Message.MessageId], remaining);
        Assert.Equal(0, (await fixture.Library.EnforceOtherMediaRollingLimitAsync(new HashSet<string>([official]), CancellationToken.None)).Removed);
    }

    [Fact]
    public async Task ConversationCacheActionRemovesOnlyThatConversationsQqFilesAndKeepsMessagesAndLocalFiles()
    {
        using var fixture = new Fixture();
        var mine = EnvelopeIn(Group, "mine", Old); var other = EnvelopeIn("20002", "other", Old);
        fixture.Archive.Ingest([mine, other]);
        var mineId = await RetainAsync(fixture, mine, Group); var otherId = await RetainAsync(fixture, other, "20002");
        var local = await fixture.Workspace.ImportLocalAsync(fixture.Input("local.txt", Text));
        var snapshot = await fixture.Service.ReadSnapshotAsync();
        Assert.True(Assert.Single(snapshot.Conversations, item => item.Id == Group).FileBytes >= 1_000_000);

        var plan = await fixture.Service.PreviewCleanupAsync(new(DateTimeOffset.UtcNow, [Group],
            StorageCleanupContent.ManagedFiles | StorageCleanupContent.ParsedCache, ConversationScopedOnly: true));
        Assert.Equal(1, plan.Files); Assert.Equal(0, plan.Messages);
        Assert.True(plan.Selection.ConversationScopedOnly);
        Assert.DoesNotContain(plan.Notices, item => item.Contains("本机文件", StringComparison.Ordinal));
        await fixture.Service.ExecuteCleanupAsync(plan.Id);

        var remaining = fixture.Archive.ReadLibraryAssets(Account).Select(item => item.Id).ToHashSet();
        Assert.DoesNotContain(mineId, remaining); Assert.Contains(otherId, remaining); Assert.Contains(local.Id, remaining);
        Assert.Equal(2, fixture.Archive.SnapshotMessages().Count);
        Assert.Null(fixture.Archive.GetManuallyClearedBefore(Group));
    }

    [Fact]
    public async Task ConversationDeleteAllRemovesItsMessagesKeepsFileSourcesForASecondPassAndBlocksBackfill()
    {
        using var fixture = new Fixture();
        var withFile = EnvelopeIn(Group, "with-file", Old); var plain = EnvelopeIn(Group, "plain", Old.AddMinutes(1));
        fixture.Archive.Ingest([withFile, plain]);
        await RetainAsync(fixture, withFile, Group);
        var local = await fixture.Workspace.ImportLocalAsync(fixture.Input("local.txt", Text));

        var plan = await fixture.Service.PreviewCleanupAsync(new(DateTimeOffset.UtcNow, [Group],
            StorageCleanupContent.Messages | StorageCleanupContent.ManagedFiles | StorageCleanupContent.ParsedCache, ConversationScopedOnly: true));
        Assert.Equal(1, plan.Messages); Assert.Equal(1, plan.ProtectedMessages); Assert.Equal(1, plan.Files);
        Assert.Contains(plan.Notices, item => item.Contains("仍有关联文件", StringComparison.Ordinal));
        await fixture.Service.ExecuteCleanupAsync(plan.Id);

        Assert.Equal(withFile.Message.MessageId, Assert.Single(fixture.Archive.SnapshotMessages()).MessageId);
        Assert.Equal(local.Id, Assert.Single(fixture.Archive.ReadLibraryAssets(Account)).Id);
        Assert.NotNull(fixture.Archive.GetManuallyClearedBefore(Group));
        var second = await fixture.Service.PreviewCleanupAsync(new(DateTimeOffset.UtcNow, [Group],
            StorageCleanupContent.Messages | StorageCleanupContent.ManagedFiles | StorageCleanupContent.ParsedCache, ConversationScopedOnly: true));
        Assert.Equal(1, second.Messages); Assert.Equal(0, second.ProtectedMessages);
    }

    [Fact]
    public async Task CacheEstimateFollowsThePreviewRulesAndNeitherInvalidatesAPreviewNorDeletes()
    {
        using var fixture = new Fixture();
        var mine = EnvelopeIn(Group, "mine", Old); fixture.Archive.Ingest([mine]);
        await RetainAsync(fixture, mine, Group);
        var local = await fixture.Workspace.ImportLocalAsync(fixture.Input("local.txt", Text));
        await fixture.Checkpoints.WriteAsync(new string('C', 64), "synthetic checkpoint"u8.ToArray());

        var estimate = await fixture.Service.EstimateCacheAsync(new(DateTimeOffset.UtcNow, []));
        var library = Assert.IsType<StorageLibraryCacheEstimate>(estimate.Library);
        Assert.Equal(1, estimate.HarnessFiles); Assert.True(estimate.HarnessBytes > 0);
        var parsed = await fixture.Service.PreviewCleanupAsync(Selection(StorageCleanupContent.ParsedCache));
        Assert.Equal(parsed.Files, library.ParsedFiles); Assert.Equal(parsed.LogicalDatabaseBytes, library.ParsedBytes);
        var media = await fixture.Service.PreviewCleanupAsync(Selection(StorageCleanupContent.ManagedFiles));
        Assert.Equal(media.Files, library.MediaFiles); Assert.Equal(media.PhysicalFileBytes, library.MediaFileBytes);
        Assert.Equal(media.LogicalDatabaseBytes, library.MediaParsedBytes);

        // A protected attachment is left out, as a preview protects it; and an estimate holds no preview of its own.
        var protectedEstimate = await fixture.Service.EstimateCacheAsync(new(DateTimeOffset.UtcNow, [local.Id]));
        Assert.Equal(library.MediaFiles - 1, protectedEstimate.Library!.MediaFiles);
        Assert.Equal(2, fixture.Archive.ReadLibraryAssets(Account).Count);
        var result = await fixture.Service.ExecuteCleanupAsync(media.Id);
        Assert.Equal(media.Files, result.Files);
        Assert.Empty(fixture.Archive.ReadLibraryAssets(Account));
    }

    [Fact]
    public async Task TheNarrowLibraryReadsReturnExactlyWhatTheFullReadReturns()
    {
        using var fixture = new Fixture(); var source = Envelope("source"); fixture.Archive.Ingest([source]);
        await fixture.Workspace.ImportLocalAsync(fixture.Input("first.txt", Text));
        // A legacy parsed entry without a library row comes through the same union.
        var legacy = new string('A', 64);
        var info = new AttachmentDocumentInfo(legacy, "synthetic.txt", "text", 1, 9, false, "", source.Message.MessageId);
        fixture.Archive.SaveAttachment(Account, legacy, source.Message.MessageId, JsonSerializer.Serialize(info), [new(1, "synthetic", 0, 9)]);

        var all = fixture.Archive.ReadLibraryAssets(Account);
        Assert.Equal(2, all.Count);
        Assert.Equal(all, fixture.Archive.ReadLibraryAssetsById(Account, all.Select(item => item.Id).Reverse().Append("missing"), default));
        Assert.Equal(all.Select(item => (item.Id, item.BlobId, item.Manifest)),
            fixture.Archive.ReadLibraryManifests(Account).Select(item => (item.Id, item.BlobId, item.Manifest)));
        Assert.Empty(fixture.Archive.ReadLibraryAssetsById(Account, [], default));
    }

    [Theory]
    [InlineData(false, StorageCleanupContent.ManagedFiles)]
    [InlineData(true, StorageCleanupContent.ManagedFiles | StorageCleanupContent.HarnessCache)]
    [InlineData(true, StorageCleanupContent.QuestionHistory)]
    [InlineData(true, StorageCleanupContent.Logs)]
    public async Task AConversationActionMustNameAConversationAndPlanNothingAccountWide(bool named, StorageCleanupContent content)
    {
        using var fixture = new Fixture(); fixture.Archive.Ingest([Envelope("source")]);
        var error = await Assert.ThrowsAsync<StorageManagementException>(() => fixture.Service.PreviewCleanupAsync(
            new(DateTimeOffset.UtcNow, named ? new[] { Group } : Array.Empty<string>(), content, ConversationScopedOnly: true)));
        Assert.Equal("invalid_selection", error.Code);
    }

    private static async Task<string> RetainAsync(Fixture fixture, SourceMessageEnvelope envelope, string group)
    {
        using var bytes = new MemoryStream(RandomNumberGenerator.GetBytes(1_000_000));
        var item = new PendingQqAttachmentDownload(envelope.Message.MessageId, group, envelope.Message.ServerTimestampUtc, 0, 0);
        return await fixture.Workspace.RetainQqOriginalAsync(bytes, "合成图片.png", item, () => { }, CancellationToken.None);
    }

    private static SourceMessageEnvelope EnvelopeIn(string group, string nativeId, DateTimeOffset sent)
    {
        var conversation = new ConversationRef(Account, ConversationKind.Group, group);
        var message = new CanonicalMessage(MessageIdentity.CreateStableNative(group, "synthetic-" + nativeId), group,
            "合成测试群", "synthetic-sender", "合成发言人", sent, sent, sent,
            [new MessageElement(0, MessageElementKind.Image, "[图片]")], conversation);
        var observation = new MessageObservation("synthetic-observation-" + nativeId, message.MessageId,
            MessageSourceType.NapCatRealtime, "synthetic-batch", nativeId,
            Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(nativeId))).ToLowerInvariant(), "synthetic/v1", "synthetic/1",
            new SourceTimestampMetadata(sent.ToString("O", CultureInfo.InvariantCulture), SourceTimestampKind.Iso8601,
                SourceTimeZoneStatus.ExplicitOffset, originalUtcOffsetMinutes: 0, fractionalSecondDigits: 7), [], sent);
        return new(message, observation);
    }

    private static StorageCleanupSelection Selection(StorageCleanupContent content) => new(DateTimeOffset.UtcNow, [], content);
    private static void SaveChat(EncryptedMessageArchive archive, string session) =>
        archive.SaveChatHistoryTurn(Account, session, "synthetic", Old, Old, Guid.NewGuid().ToString("N"), "{\"answer\":\"synthetic\"}");

    private static SourceMessageEnvelope Envelope(string nativeId)
    {
        var conversation = new ConversationRef(Account, ConversationKind.Group, Group);
        var message = new CanonicalMessage(MessageIdentity.CreateStableNative(Group, "synthetic-" + nativeId), Group,
            "合成测试群", "synthetic-sender", "合成发言人", Old, Old, Old,
            [new MessageElement(0, MessageElementKind.Text, "synthetic body")], conversation);
        var observation = new MessageObservation("synthetic-observation-" + nativeId, message.MessageId,
            MessageSourceType.NapCatRealtime, "synthetic-batch", nativeId,
            Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(nativeId))).ToLowerInvariant(), "synthetic/v1", "synthetic/1",
            new SourceTimestampMetadata(Old.ToString("O", CultureInfo.InvariantCulture), SourceTimestampKind.Iso8601,
                SourceTimeZoneStatus.ExplicitOffset, originalUtcOffsetMinutes: 0, fractionalSecondDigits: 7), [], Old);
        return new(message, observation);
    }

    private sealed class Fixture : IDisposable
    {
        private const string Parent = @"D:\QQ-AI-Assistant\Temp\storage-management-service-tests";
        private readonly byte[] _key = RandomNumberGenerator.GetBytes(32);
        private readonly string _root = Path.Combine(Parent, Guid.NewGuid().ToString("N"));
        internal VerifiedRuntimeLayout Runtime { get; }
        internal EncryptedMessageArchive Archive { get; }
        internal ProtectedArtifactStore Originals { get; }
        internal ProtectedArtifactStore Checkpoints { get; }
        internal AttachmentWorkspace Workspace { get; }
        internal FileLibraryService Library { get; }
        internal StorageManagementService Service { get; }
        internal MutableCapacity Capacity { get; } = new();
        internal Fixture(bool useRuntimeArchive = false)
        {
            ManagedPathGuard.ValidateExistingPathChain(FixedRuntimeLayout.CreateProduction(), _root);
            Directory.CreateDirectory(_root);
            using var identity = WindowsIdentity.GetCurrent(); var owner = identity.User ?? throw new InvalidOperationException();
            var acl = new DirectorySecurity(); acl.SetOwner(owner); acl.SetAccessRuleProtection(true, false);
            foreach (var principal in new[] { owner, new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
                new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null) })
                acl.AddAccessRule(new FileSystemAccessRule(principal, FileSystemRights.FullControl,
                    InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
            new DirectoryInfo(_root).SetAccessControl(acl);
            Runtime = new(FixedRuntimeLayout.CreateForTests(_root), Capacity, "synthetic-storage-volume", DateTimeOffset.UtcNow, 32L << 30);
            Directory.CreateDirectory(Runtime.Layout.Database);
            Archive = useRuntimeArchive ? EncryptedMessageArchive.Open(Runtime) :
                EncryptedMessageArchive.OpenForTests(Path.Combine(Runtime.Layout.Database, "synthetic.db"), _key);
            Archive.BindAccount(Account);
            Originals = new(Runtime, ProtectedArtifactArea.OriginalAttachments, () => 32L << 30);
            Checkpoints = new(Runtime, ProtectedArtifactArea.HarnessCheckpoints, () => 32L << 30);
            Workspace = new(Archive, new ActiveQueryScopeManager(), new LocalAttachmentParser(), Originals);
            Library = new(Archive, Workspace, Originals, Checkpoints);
            Service = CreateService();
        }
        internal StorageManagementService CreateService(Func<IDisposable>? acquireMaintenance = null, Action? dataChanged = null) =>
            new(Archive, Runtime, Library, Originals, Checkpoints, dataChanged, acquireMaintenance);
        internal string Input(string name, string text)
        { var path = Path.Combine(_root, name); File.WriteAllText(path, text, new UTF8Encoding(false)); return path; }
        public void Dispose()
        {
            Archive.Dispose(); CryptographicOperations.ZeroMemory(_key);
            var resolved = Path.GetFullPath(_root);
            if (!string.Equals(Path.GetDirectoryName(resolved), Parent, StringComparison.OrdinalIgnoreCase) ||
                !Guid.TryParseExact(Path.GetFileName(resolved), "N", out _)) throw new InvalidOperationException("Invalid synthetic cleanup path.");
            ManagedPathGuard.ValidateExistingPathChain(FixedRuntimeLayout.CreateProduction(), resolved);
            foreach (var path in Directory.EnumerateFileSystemEntries(resolved, "*", SearchOption.AllDirectories))
                if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) throw new InvalidOperationException("Synthetic cleanup refuses links.");
            Directory.Delete(resolved, true);
        }
    }
    private sealed class MutableCapacity : IStorageCapacityProbe
    {
        internal long AvailableBytes { get; set; } = 32L << 30;
        internal Action? OnCapture { get; set; }
        public StorageCapacitySnapshot Capture()
        { OnCapture?.Invoke(); return new(true, AvailableBytes, DateTimeOffset.UtcNow); }
    }
}
