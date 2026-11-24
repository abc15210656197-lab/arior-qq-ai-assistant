using System.IO;
using System.Text.Json;
using QqAiAssistant.App.Models;
using QqAiAssistant.App.ViewModels;
using QqAiAssistant.Contracts.Sources;
using QqAiAssistant.Contracts.Messages;
using QqAiAssistant.Core.Storage;
using QqAiAssistant.Mcp;
using QqAiAssistant.OneBotGateway;
using QqAiAssistant.Platform.Windows.Security;
using QqAiAssistant.Platform.Windows.Storage;
using QqAiAssistant.Search.Authorization;
using QqAiAssistant.Search.Query;

namespace QqAiAssistant.App.Services;

/// <summary>Real desktop composition. No account login, outbound QQ action, attachment download or AI API key.</summary>
public sealed partial class LiveDesktopSession : IConversationDesktopSession, IAsyncDisposable, IMcpArchiveMetadataStore,
    IReportingSynchronizeSession, IInboxWindowCountSession
{
    private const string StateDirectory = @"D:\QQ-AI-Assistant\Data\State";
    private const string ApprovalPath = StateDirectory + @"\napcat-login-path-verified.json";
    private readonly EncryptedMessageArchive _archive;
    private readonly VerifiedRuntimeLayout _runtime;
    private readonly Action<Action> _dispatch;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly SemaphoreSlim _operation = new(1, 1);
    private readonly Lock _statusLock = new();
    private readonly Dictionary<string, McpSyncState> _syncStates = new(StringComparer.Ordinal);
    private LoopbackOneBotClient? _client;
    private int _qqRequestIntensityLevel = QqRequestIntensityPolicy.DefaultLevel;
    private CancellationTokenSource? _collectionCancellation;
    private Task _realtimeTask = Task.CompletedTask;
    private Task _pipeTask = Task.CompletedTask;
    private volatile bool _realtimeReceiving;
    private volatile bool _disposed;

    private LiveDesktopSession(EncryptedMessageArchive archive, VerifiedRuntimeLayout runtime, Action<Action> dispatch)
    {
        _archive = archive;
        _runtime = runtime;
        _dispatch = dispatch;
        ScopeManager = new ActiveQueryScopeManager();
        QueryService = new LocalMessageQueryService(archive);
        InitialGroups = GetCachedConversations();
        var tools = new ScopedMcpToolService(ScopeManager, archive, this);
        _pipeTask = ObservePipeAsync(new McpNamedPipeServer(McpNamedPipeOptions.DefaultPipeName, tools));
        _catalogRefreshTask = Task.Run(ObserveCatalogRefreshAsync);
        _attachmentDownloadTask = Task.Run(ObserveQqAttachmentDownloadsAsync);
    }

    public ActiveQueryScopeManager ScopeManager { get; }
    public LocalMessageQueryService QueryService { get; }
    public LocalAiEvidenceBuilder AiEvidenceBuilder => new(ScopeManager, _archive);
    public FullReadPlanner FullReadPlanner => new(ScopeManager, _archive);
    public LocalArchiveSnapshot ReadLocalArchiveSnapshot(QueryScope scope)
    {
        var scoped = _archive.GetRangeSummary(scope);
        var available = _archive.GetSelectedGroupRangeSummary(scope.GroupIds.ToArray());
        return new LocalArchiveSnapshot(scoped.Messages, available.Messages, available.FirstMessageUtc, available.LastMessageUtc);
    }
    public IReadOnlyList<DesktopGroup> InitialGroups { get; }
    // Read on the UI thread for every catalog push. A bound archive never switches accounts,
    // so the first bound value is final and later reads stay off the archive lock.
    public string? ConversationGroupingAccountKey => _boundAccountId ??= _archive.BoundAccountId;
    // Read once per process like the login factory: a kernel switch applies after a restart.
    private readonly QqKernel _kernel = QqLoginSessions.Current;
    private string? _boundAccountId;
    public event Action<DesktopSessionStatus>? StatusChanged;

    public static async Task<LiveDesktopSession> CreateAsync(VerifiedRuntimeLayout runtime,
        Action<Action> dispatch, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(runtime);
        ArgumentNullException.ThrowIfNull(dispatch);
        cancellationToken.ThrowIfCancellationRequested();
        var archive = await Task.Run(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            return EncryptedMessageArchive.Open(runtime);
        }, cancellationToken);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            // The constructor reads the counted catalog (a full archive scan, ~1 s on a
            // large archive); building it off the caller's UI thread keeps the splash live.
            return await Task.Run(() => new LiveDesktopSession(archive, runtime, dispatch), cancellationToken);
        }
        catch { archive.Dispose(); throw; }
    }

    public Task<IReadOnlyList<DesktopGroup>> ConnectAsync(CancellationToken cancellationToken) =>
        HistoryBackgroundWork.RunAsync(() => ConnectCoreAsync(cancellationToken), cancellationToken);

    private async Task<IReadOnlyList<DesktopGroup>> ConnectCoreAsync(CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        await _operation.WaitAsync(cancellationToken);
        try
        {
            var resumeInbox = _allInboxRequested;
            _collectionCancellation?.Cancel();
            await DrainRealtimeAsync();
            _attachmentDownloadClient = null;
            _client?.Dispose();
            _client = null;
            try
            {
                var candidate = await Task.Run(CreateApprovedClient, cancellationToken);
                try
                {
                    var login = await candidate.GetLoginInfoAsync(cancellationToken);
                    if (_archive.BoundAccountId != login.UserId) RevokeAllChatScopes();
                    _archive.BindAccount(login.UserId);
                    var groups = await candidate.GetGroupsAsync(cancellationToken);
                    var friends = await candidate.GetFriendsAsync(cancellationToken);
                    var descriptors = groups.Select(group => new ConversationDescriptor(
                        new ConversationRef(login.UserId, ConversationKind.Group, group.GroupId), group.GroupName))
                        .Concat(friends.Select(friend => new ConversationDescriptor(
                            new ConversationRef(login.UserId, ConversationKind.Private, friend.UserId), friend.Nickname, friend.Remark)))
                        .ToList();
                    // Recent contacts supplement the authoritative lists (including stranger/private sessions).
                    // Failure is disclosed; a failed optional API never wipes the persisted catalog.
                    var recentAvailable = true;
                    try
                    {
                        var recent = await candidate.GetRecentContactsAsync(200, cancellationToken);
                        foreach (var contact in recent)
                            MergeRecentContact(descriptors, new ConversationRef(login.UserId, contact.Kind, contact.PeerId), contact);
                    }
                    catch (OperationCanceledException) { throw; }
                    catch (Exception) { recentAvailable = false; }
                    // Directory rows only: the counted catalog is not needed to keep known identities.
                    if (!recentAvailable)
                        descriptors.AddRange(_archive.GetConversationDescriptors().Where(item => item.Identity.AccountId == login.UserId &&
                                descriptors.All(current => current.Identity.ScopeKey != item.Identity.ScopeKey)));
                    _archive.UpsertConversations(login.UserId, descriptors, complete: true);
                    _lastCatalogRefreshUtc = DateTimeOffset.UtcNow;
                    // A (re)connect is a fresh start: it ends any back-off after repeated QQ timeouts.
                    _sourceBackoffUntil = null;
                    await Task.Run(() => CaptureStartupBaseline(login.UserId, recentAvailable), cancellationToken);
                    _client = candidate;
                    _attachmentDownloadClient = candidate;
                    WakeQqAttachmentDownloads();
                    PublishCatalog();
                    if (resumeInbox) ResumeInboxIfRequested(cancellationToken);
                    Publish(new(true, $"已加载 {groups.Count} 个群、{friends.Count} 位好友及最近会话；只读接入，不发送消息。" +
                        (recentAvailable ? string.Empty : _kernel == QqKernel.SnowLuma
                            ? "当前内核不提供最近会话，已有目录已保留。" : "最近会话暂不可用，已有目录已保留。"),
                        resumeInbox ? "○ 全部会话收件连接中" : "○ 全部会话收件未开始"));
                    return GetCachedConversations();
                }
                catch { candidate.Dispose(); throw; }
            }
            catch (Exception exception) when (resumeInbox && exception is not OperationCanceledException)
            {
                ReportReceptionStoppedByFailedConnect();
                throw;
            }
        }
        finally { _operation.Release(); }
    }

    // The previous receiver was stopped before the new connection could be verified.
    // Without this the last "connected" health stayed on screen while nothing received.
    // The automatic-receive intent is kept, so the next successful connect resumes it.
    private void ReportReceptionStoppedByFailedConnect()
    {
        lock (_inboxIntent)
        {
            if (_disposed) return;
            _receptionRun = null;
            _realtimeReceiving = false;
            _receptionPotentialGap = true;
            Publish(new(false, "QQ 重新连接失败，自动收件已停止；期间可能有缺口。请重新连接，恢复后补查。", "○ 收件已停止",
                ReceptionHealth: new(ReceptionHealthState.Paused, HasPotentialGap: true)));
        }
    }

    public Task SynchronizeAsync(IReadOnlyList<DesktopCollectionChoice> groups,
        DateTimeOffset startUtcInclusive, DateTimeOffset endUtcExclusive, CancellationToken cancellationToken) =>
        SynchronizeWithReadinessAsync(groups, startUtcInclusive, endUtcExclusive, cancellationToken);

    public Task<ArchiveRangeReadiness> SynchronizeWithReadinessAsync(IReadOnlyList<DesktopCollectionChoice> groups,
        DateTimeOffset startUtcInclusive, DateTimeOffset endUtcExclusive, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(groups);
        var captured = groups.ToArray();
        return HistoryBackgroundWork.RunAsync(async () =>
        {
            await ResetHistoryRetryAsync(captured.Select(item => item.GroupId).ToArray(), cancellationToken);
            return await SynchronizeCoreAsync(captured, startUtcInclusive, endUtcExclusive, cancellationToken);
        }, cancellationToken);
    }

    private async Task<ArchiveRangeReadiness> SynchronizeCoreAsync(IReadOnlyList<DesktopCollectionChoice> groups,
        DateTimeOffset startUtcInclusive, DateTimeOffset endUtcExclusive, CancellationToken cancellationToken,
        HistoryPageBudget? budget = null, HistoryBackfillReadOptions? readOptions = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(groups);
        if (groups.Count is < 1 or > ConversationLimits.MaximumSelected || groups.Any(group => group.Mode == GroupCollectionMode.None) ||
            groups.Select(group => group.GroupId).Distinct(StringComparer.Ordinal).Count() != groups.Count)
            throw new ArgumentException("Choose distinct enabled conversations within the local resource limit.", nameof(groups));
        _ = new QueryScope(groups.Select(group => group.GroupId), startUtcInclusive, endUtcExclusive);
        await _operation.WaitAsync(cancellationToken);
        try
        {
            if (_client is null) throw new InvalidOperationException("The local QQ connection is not ready.");
            _historyCancellation?.Dispose();
            _historyCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetime.Token);
            var selected = _archive.GetConversationDescriptors()
                .Where(item => groups.Any(choice => choice.GroupId == item.Identity.ScopeKey)).ToArray();
            if (selected.Length != groups.Count) throw new InvalidOperationException("Refresh the verified conversation catalog before backfill.");
            return await BackfillConversationsAsync(selected, startUtcInclusive, endUtcExclusive, _historyCancellation.Token,
                budget: budget, readOptions: readOptions);
        }
        finally { _operation.Release(); }
    }

    public void StopCollection()
    {
        StopAutomaticReception();
        _historyCancellation?.Cancel();
        Publish(new(_client is not null, "全部会话收件和当前补查已暂停；本地归档仍可浏览、搜索、总结。", "○ 收件已暂停"));
    }

    private async Task ObserveRealtimeAsync(OneBotCollectionCoordinator coordinator,
        IReadOnlyDictionary<string, string> groups, CancellationToken cancellationToken)
    {
        try { await coordinator.RunRealtimeAsync(groups, cancellationToken); }
        catch (OperationCanceledException) { }
        catch (Exception)
        {
            StopCollection();
            Publish(new(false, "持续采集因连接或安全存储错误停止；已有原文保留，期间可能有缺口。", "○ 持续采集已停止"));
        }
    }

    private async Task DrainRealtimeAsync()
    {
        try { await _realtimeTask; }
        catch (OperationCanceledException) { }
    }

    private async Task ObservePipeAsync(McpNamedPipeServer server)
    {
        try { await server.RunAsync(_lifetime.Token); }
        catch (OperationCanceledException) { }
        catch (Exception)
        {
            ScopeManager.Revoke();
            Publish(new(false, "本地 Codex 查询通道未能启动，AI 授权已撤销；本地查询不受影响。", "○ AI 通道未就绪"));
        }
    }

    private void OnCollectionUpdate(OneBotCollectionUpdate update)
    {
        lock (_statusLock)
        {
            foreach (var groupId in update.GroupIds)
                _syncStates[groupId] = new(groupId, update.ObservedAtUtc, update.Detail);
        }
        if (update.Activity == OneBotCollectionActivity.Realtime)
            _realtimeReceiving = update.State == OneBotCollectionState.Receiving;
        var active = update.State is not OneBotCollectionState.Failed and not OneBotCollectionState.RetryWaiting;
        Publish(new(active, update.Detail, update.Activity == OneBotCollectionActivity.History
            ? $"补查 · {update.PagesRead} 页" : update.State is OneBotCollectionState.Paused or OneBotCollectionState.Failed
                ? "○ 持续采集已停止" : _realtimeReceiving ? "● 已收录实时消息" : "○ 连接 / 等待新消息"));
    }

    private void Publish(DesktopSessionStatus status) => _dispatch(() =>
    {
        if (!_disposed) StatusChanged?.Invoke(status);
    });

    McpArchiveMetadata IMcpArchiveMetadataStore.Snapshot()
    {
        var coverage = _archive.GetCoverage().Select(entry => new McpCoverageEvent(
            entry.GroupId, entry.ObservedAtUtc ?? default, entry.Kind, entry.Status, entry.StartUtc, entry.EndUtc)).ToArray();
        var conversations = _archive.GetConversations().Select(row => new McpConversation(
            row.Descriptor.Identity.ScopeKey, row.Descriptor.DisplayName,
            row.Descriptor.Identity.Kind, row.Descriptor.Identity.PeerId)).ToArray();
        lock (_statusLock) return new(coverage, [], _syncStates.Values.ToArray(), conversations);
    }

    private static byte[] ReadBoundedFile(string path, int maximumBytes)
    {
        if (!File.Exists(path) || (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0 ||
            !WindowsAcl.InspectManagedChild(path).IsAcceptable)
            throw new InvalidDataException("A required protected local configuration is unavailable.");
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (stream.Length is < 1 || stream.Length > maximumBytes) throw new InvalidDataException("Invalid protected configuration length.");
        var bytes = new byte[checked((int)stream.Length)];
        stream.ReadExactly(bytes);
        return bytes;
    }

    private LoopbackOneBotClient CreateApprovedClient()
    {
        var spacing = CurrentQqRequestIntensity.ServerRequestSpacing;
        if (_kernel == QqKernel.SnowLuma)
        {
            // SnowLuma is admitted by the user's own consent in its web UI, recorded by SnowLuma itself.
            if (!SnowLumaLoginSession.HasRecordedConsent())
                throw new InvalidDataException("The SnowLuma agreement has not been accepted by the user.");
            return new LoopbackOneBotClient(new LoopbackOneBotOptions(
                new Uri("http://127.0.0.1:3000/"), new Uri("ws://127.0.0.1:3001/"), LocalOneBotCredentials.ReadToken(_runtime),
                dialect: OneBotSourceDialect.SnowLuma) { ServerRequestSpacing = spacing });
        }
        // A token alone is not permission to access the main account. The marker
        // is created only after the separate real login-path acceptance checkpoint.
        WindowsStorageProbe.ValidateReadOnlyManagedPath(StateDirectory);
        using var approval = JsonDocument.Parse(ReadBoundedFile(ApprovalPath, 8192));
        var approved = approval.RootElement;
        if (!approved.TryGetProperty("verified", out var verified) || verified.ValueKind != JsonValueKind.True ||
            !approved.TryGetProperty("napCatVersion", out var version) || version.GetString() != "4.18.38" ||
            !approved.TryGetProperty("qqDataPath", out var dataPath) || dataPath.ValueKind != JsonValueKind.String ||
            !IsPlainDDirectory(dataPath.GetString()!) ||
            !approved.TryGetProperty("verifiedAtUtc", out var verifiedAt) || !verifiedAt.TryGetDateTimeOffset(out _))
            throw new InvalidDataException("The approved NapCat login-path checkpoint is missing or invalid.");
        return new LoopbackOneBotClient(new LoopbackOneBotOptions(
            new Uri("http://127.0.0.1:3000/"), new Uri("ws://127.0.0.1:3001/"), LocalOneBotCredentials.ReadToken(_runtime))
            { ServerRequestSpacing = spacing });
    }

    // Spreads requests that reach QQ servers instead of bursting them; adjustable via QqRequestIntensityPolicy.
    internal static readonly TimeSpan ServerRequestSpacing = QqRequestIntensityPolicy.Default.ServerRequestSpacing;

    internal QqRequestIntensityProfile CurrentQqRequestIntensity =>
        QqRequestIntensityPolicy.ForLevel(Volatile.Read(ref _qqRequestIntensityLevel));

    public void SetQqRequestIntensity(int level)
    {
        var profile = QqRequestIntensityPolicy.ForLevel(level);
        Volatile.Write(ref _qqRequestIntensityLevel, profile.Level);
        try { _client?.SetServerRequestSpacing(profile.ServerRequestSpacing); }
        catch (ObjectDisposedException) { }
        lock (_historyRetryLock) _historyRetryCircuit?.SetCooldown(profile.RetryCircuitCooldown);
        var maxBackoffUntil = DateTimeOffset.UtcNow + profile.SourceBackoffDuration;
        if (_sourceBackoffUntil is { } backoff && backoff > maxBackoffUntil)
            _sourceBackoffUntil = maxBackoffUntil;
    }

    private static bool IsPlainDDirectory(string path)
    {
        if (!Path.IsPathFullyQualified(path) || !string.Equals(Path.GetPathRoot(path), @"D:\", StringComparison.OrdinalIgnoreCase) ||
            !Directory.Exists(path)) return false;
        for (var current = new DirectoryInfo(path); current is not null; current = current.Parent)
            if ((current.Attributes & FileAttributes.ReparsePoint) != 0) return false;
        return true;
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        _startupPreparation?.Cancel();
        if (_startupStatusSubscribed) { StatusChanged -= ObserveStartupPreparationStatus; _startupStatusSubscribed = false; }
        RevokeAllChatScopes();
        _lifetime.Cancel();
        StopCollection();
        await _operation.WaitAsync();
        try
        {
            await DrainRealtimeAsync();
            await _pipeTask;
            await _catalogRefreshTask;
            await _attachmentDownloadTask;
            await DrainCatalogPublicationAsync();
            _client?.Dispose();
            _collectionCancellation?.Dispose();
            _historyCancellation?.Dispose();
            _archive.Dispose();
        }
        finally { _operation.Release(); _lifetime.Dispose(); }
    }

    private sealed class ArchiveSink(EncryptedMessageArchive archive) : IOneBotArchiveSink
    {
        public ValueTask StoreAsync(IReadOnlyList<SourceMessageEnvelope> messages, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            archive.Ingest(messages);
            return ValueTask.CompletedTask;
        }
    }
}
