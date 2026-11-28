using QqAiAssistant.Platform.Windows.Storage;
using QqAiAssistant.Search.Authorization;
using System.IO;

namespace QqAiAssistant.App.Services;

/// <summary>Loading: this session has not concluded its own check yet, or the timeline is still being read.</summary>
public enum CoverageTimelineState { Unknown, Archived, Synchronizing, RequestFinished, NeedsContinuation, Failed, Loading }
public sealed record CoverageTimelineActivity(string ScopeKey, DateTimeOffset StartUtc, DateTimeOffset EndUtc,
    bool IsActive, ArchiveTimelineReceiptState? Outcome = null, ArchiveTimelineReason Reason = ArchiveTimelineReason.None,
    DateTimeOffset? ObservedUtc = null, bool IsPending = false);
public sealed record CoverageTimelineSnapshot(ArchiveCoverageTimeline Archive, IReadOnlyList<CoverageTimelineActivity> Activities);
public interface ICoverageTimelineSource
{
    event Action? CoverageTimelineChanged;
    Task<CoverageTimelineSnapshot> ReadCoverageTimelineAsync(QueryScope scope, int buckets, CancellationToken token);
}

public sealed record CoverageTimelineConversationStatus(string ScopeKey, string DisplayName, CoverageTimelineState State,
    long ArchivedMessages, long Conflicts, string Reason);
public sealed record CoverageTimelineSegment(DateTimeOffset StartUtc, DateTimeOffset EndUtc, CoverageTimelineState State,
    IReadOnlyList<CoverageTimelineConversationStatus> Conversations)
{
    public int Finished => Conversations.Count(item => item.State == CoverageTimelineState.RequestFinished);
    public int Failed => Conversations.Count(item => item.State == CoverageTimelineState.Failed);
    public int Pending => Conversations.Count - Finished;
    public string Label => CoverageTimelinePlanner.Label(State);
    public string Color => State switch
    {
        CoverageTimelineState.Archived => "#AAA0AD",
        CoverageTimelineState.Synchronizing => "#9270A1",
        CoverageTimelineState.RequestFinished => "#348163",
        CoverageTimelineState.NeedsContinuation => "#C48627",
        CoverageTimelineState.Failed => "#BD4D50",
        CoverageTimelineState.Loading => LoadingColor, _ => "#D2CDD3"
    };
    /// <summary>Base colour of the loading state; drawn as a moving light-blue shimmer so it cannot be read as a result.</summary>
    public const string LoadingColor = "#B9CCDF";
    public string Summary => $"{Label} · 已核对 {Finished}/{Conversations.Count} · 未确认 {Pending} · 失败 {Failed}";
}

/// <summary>Conservative visual aggregation. An archive hit is not continuous coverage.</summary>
public static class CoverageTimelinePlanner
{
    private const string FinishedReason = "来源核对请求已翻至起点或来源末尾；不是 QQ 历史完整的证明。";
    private const string ConflictReason = "存在同 ID 内容冲突；原归档保留，当前来源内容不确定。";
    public const int DisplayBucketCount = 144;
    public static string Label(CoverageTimelineState state) => state switch
    {
        CoverageTimelineState.Archived => "有归档 / 未确认补齐",
        CoverageTimelineState.Synchronizing => "正在同步",
        CoverageTimelineState.RequestFinished => "来源核对请求结束",
        CoverageTimelineState.NeedsContinuation => "待续查 / 内容冲突",
        CoverageTimelineState.Failed => "请求失败",
        CoverageTimelineState.Loading => "加载中 / 本次核对未完成", _ => "未核对"
    };

    public static IReadOnlyList<CoverageTimelineSegment> Build(CoverageTimelineSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        var archive = snapshot.Archive;
        if (archive.BucketCount is < 1 or > EncryptedMessageArchive.MaximumTimelineBuckets || archive.EndUtc <= archive.StartUtc || archive.Conversations.Count == 0 ||
            archive.Conversations.Select(item => item.ScopeKey).Distinct(StringComparer.Ordinal).Count() != archive.Conversations.Count)
            throw new ArgumentException("Invalid bounded timeline snapshot.", nameof(snapshot));
        var keys = archive.Conversations.Select(item => item.ScopeKey).ToHashSet(StringComparer.Ordinal);
        if (archive.Buckets.Any(item => !keys.Contains(item.ScopeKey) || item.Index < 0 || item.Index >= archive.BucketCount || item.Messages < 0 || item.Conflicts < 0) ||
            archive.Receipts.Any(item => !keys.Contains(item.ScopeKey) || item.EndUtc <= item.StartUtc))
            throw new InvalidDataException("Timeline metadata escaped its scope.");
        var buckets = archive.Buckets.ToDictionary(item => (item.ScopeKey, item.Index));
        var receipts = archive.Receipts.ToLookup(item => item.ScopeKey, StringComparer.Ordinal);
        var activities = snapshot.Activities.Where(item => keys.Contains(item.ScopeKey)).ToLookup(item => item.ScopeKey, StringComparer.Ordinal);
        var step = Math.Max(1, (archive.EndUtc.UtcTicks - archive.StartUtc.UtcTicks + archive.BucketCount - 1) / archive.BucketCount);
        var segments = new List<CoverageTimelineSegment>();
        for (var index = 0; index < archive.BucketCount; index++)
        {
            var startTicks = archive.StartUtc.UtcTicks + step * index;
            if (startTicks >= archive.EndUtc.UtcTicks) break;
            var start = new DateTimeOffset(startTicks, TimeSpan.Zero);
            var end = new DateTimeOffset(Math.Min(archive.EndUtc.UtcTicks, startTicks + step), TimeSpan.Zero);
            var states = new List<CoverageTimelineConversationStatus>();
            foreach (var conversation in archive.Conversations)
            {
                var count = buckets.GetValueOrDefault((conversation.ScopeKey, index));
                var localReceipts = receipts[conversation.ScopeKey].Where(item => Overlaps(start, end, item.StartUtc, item.EndUtc)).ToArray();
                var localActivities = activities[conversation.ScopeKey].Where(item => Overlaps(start, end, item.StartUtc, item.EndUtc)).ToArray();
                var closed = localReceipts.Concat(localActivities.Where(item => !item.IsActive && item.Outcome.HasValue)
                    .Select(item => new ArchiveTimelineReceipt(item.ScopeKey, item.StartUtc, item.EndUtc, item.Outcome!.Value, item.Reason, item.ObservedUtc))).ToArray();
                var finished = closed.Where(item => item.State == ArchiveTimelineReceiptState.Finished).ToArray();
                // A source limit (no kernel paging anchor yet, QQ refusing an empty conversation) means "cannot be
                // checked right now", not a failed or resumable request: it never paints the bar red or yellow.
                var limits = closed.Where(IsSourceLimit).ToArray();
                var failure = closed.Where(item => item.State is ArchiveTimelineReceiptState.Failed or ArchiveTimelineReceiptState.Paused && !IsSourceLimit(item))
                    .Where(item => !Covers(finished.Where(done => item.ObservedUtc.HasValue && done.ObservedUtc >= item.ObservedUtc),
                        Max(start, item.StartUtc), Min(end, item.EndUtc)))
                    .OrderByDescending(item => item.ObservedUtc).FirstOrDefault();
                // The attempt row of a run that then stopped at such a limit belongs to that limit.
                var attempted = closed.Where(item => item.State == ArchiveTimelineReceiptState.Attempted &&
                    !limits.Any(limit => (limit.ObservedUtc ?? DateTimeOffset.MinValue) >= (item.ObservedUtc ?? DateTimeOffset.MinValue))).ToArray();
                var limit = limits.OrderByDescending(item => item.ObservedUtc).FirstOrDefault();
                var hasConflict = (count?.Conflicts ?? 0) > 0;
                CoverageTimelineState state;
                string reason;
                // A persisted receipt establishes that a source check finished. Subsequent attempts and content
                // conflicts can still be reported in details without invalidating that coverage.
                if (Covers(localReceipts.Where(item => item.State == ArchiveTimelineReceiptState.Finished), start, end))
                {
                    state = CoverageTimelineState.RequestFinished;
                    reason = FinishedReason;
                    if (hasConflict) reason += "\n" + ConflictReason;
                    if (failure is not null)
                        reason += "\n后续核对提示 · " + Reason(failure.Reason, failure.State == ArchiveTimelineReceiptState.Paused);
                }
                else if (localActivities.Any(item => item.IsPending))
                {
                    var running = localActivities.Any(item => item.IsActive);
                    state = running ? CoverageTimelineState.Synchronizing : CoverageTimelineState.Loading;
                    reason = running ? "这段时间正在执行本机来源补查。" : "本次启动的来源核对尚未完成；完成后显示实际状态。";
                }
                else if (failure is { State: ArchiveTimelineReceiptState.Failed })
                {
                    state = CoverageTimelineState.Failed;
                    reason = Reason(failure.Reason, paused: false);
                }
                else if (localActivities.Any(item => item.IsActive))
                {
                    state = CoverageTimelineState.Synchronizing;
                    reason = "这段时间正在执行本机来源补查。";
                }
                else if (hasConflict)
                {
                    state = CoverageTimelineState.NeedsContinuation;
                    reason = ConflictReason;
                }
                else if (failure is not null)
                {
                    state = CoverageTimelineState.NeedsContinuation;
                    reason = Reason(failure.Reason, paused: true);
                }
                else if (Covers(finished, start, end)) { state = CoverageTimelineState.RequestFinished; reason = FinishedReason; }
                else if (attempted.Length != 0) { state = CoverageTimelineState.NeedsContinuation; reason = "曾尝试补查，但这整段没有完成收据，可继续核对。"; }
                else if ((count?.Messages ?? 0) > 0)
                {
                    state = CoverageTimelineState.Archived;
                    reason = limit is not null ? Reason(limit.Reason, paused: true) + "这段已有归档消息，不代表连续或完整。"
                        : "这段内有已归档消息，但没有覆盖整段的完成收据；不代表连续或完整。";
                }
                else
                {
                    state = CoverageTimelineState.Unknown;
                    reason = limit is not null ? Reason(limit.Reason, paused: true) : "这段尚无可确认的来源核对记录；没有消息不代表群里没说。";
                }
                states.Add(new(conversation.ScopeKey, SafeName(conversation.DisplayName), state, count?.Messages ?? 0, count?.Conflicts ?? 0, reason));
            }
            segments.Add(new(start, end, Aggregate(states), states.AsReadOnly()));
        }
        return segments.AsReadOnly();
    }

    internal static CoverageTimelineState Aggregate(IReadOnlyList<CoverageTimelineConversationStatus> states) =>
        states.Any(item => item.State == CoverageTimelineState.Failed) ? CoverageTimelineState.Failed :
        states.Any(item => item.State == CoverageTimelineState.Synchronizing) ? CoverageTimelineState.Synchronizing :
        states.Any(item => item.State == CoverageTimelineState.NeedsContinuation) ? CoverageTimelineState.NeedsContinuation :
        states.Any(item => item.State == CoverageTimelineState.Loading) ? CoverageTimelineState.Loading :
        states.All(item => item.State == CoverageTimelineState.RequestFinished) ? CoverageTimelineState.RequestFinished :
        states.Any(item => item.ArchivedMessages > 0) ? CoverageTimelineState.Archived : CoverageTimelineState.Unknown;

    private static bool Covers(IEnumerable<ArchiveTimelineReceipt> receipts, DateTimeOffset start, DateTimeOffset end)
    {
        var next = start;
        foreach (var receipt in receipts.OrderBy(item => item.StartUtc))
        {
            if (receipt.EndUtc <= next || receipt.StartUtc >= end) continue;
            if (receipt.StartUtc > next) return false;
            if (receipt.EndUtc > next) next = receipt.EndUtc;
            if (next >= end) return true;
        }
        return next >= end;
    }
    private static DateTimeOffset Min(DateTimeOffset left, DateTimeOffset right) => left < right ? left : right;
    private static DateTimeOffset Max(DateTimeOffset left, DateTimeOffset right) => left > right ? left : right;
    private static bool Overlaps(DateTimeOffset start, DateTimeOffset end, DateTimeOffset otherStart, DateTimeOffset otherEnd) => otherEnd > start && otherStart < end;
    private static bool IsSourceLimit(ArchiveTimelineReceipt item) => item.State == ArchiveTimelineReceiptState.Paused &&
        item.Reason is ArchiveTimelineReason.SourceNoHistoryAnchor or ArchiveTimelineReason.SourceEmptyConversation;
    private static string SafeName(string value) => new(value.Where(character => !char.IsControl(character)).Take(256).ToArray());
    private static string Reason(ArchiveTimelineReason reason, bool paused) => reason switch
    {
        ArchiveTimelineReason.SourceUnavailable => "QQ 未连接或来源翻页未完成。", ArchiveTimelineReason.StorageDenied => "D 盘安全写入检查未通过，已保留原记录。",
        ArchiveTimelineReason.AccessDenied => "本机访问被拒绝。", ArchiveTimelineReason.InvalidData => "来源元数据未通过校验。",
        ArchiveTimelineReason.StorageIo => "本机存储读写未完成。", ArchiveTimelineReason.StateInvalid => "连接或会话状态发生变化。",
        ArchiveTimelineReason.CursorMissing => "来源没有提供下一批位置；已存记录保留。",
        ArchiveTimelineReason.CursorRepeated => "来源反复返回同一位置，不能继续向前核对；不是断网或历史完整的证明。",
        ArchiveTimelineReason.Incomplete => "本轮未得到明确结束信号，可继续核对。",
        ArchiveTimelineReason.SourceTimeout => "QQ 历史请求超时；已保存批次保留。",
        ArchiveTimelineReason.SourceTransport => "本机 QQ 历史通道传输失败。",
        ArchiveTimelineReason.SourceHttpRejected => "本机接口拒绝请求；详情记入脱敏运行日志。",
        ArchiveTimelineReason.SourceApiRejected => "QQ 来源拒绝本次查询；实时在线不代表历史可查。",
        ArchiveTimelineReason.SourceUnsupported => "当前来源不支持这项历史查询。",
        ArchiveTimelineReason.SourceInvalidResponse => "来源响应未通过安全核验；已有原文保留。",
        ArchiveTimelineReason.SourceNoHistoryAnchor => "当前 QQ 内核还没有这个会话的翻页起点，暂不能核对；收到它的新消息后会自动补查。",
        ArchiveTimelineReason.SourceEmptyConversation => "QQ 不提供本机尚无消息的会话的记录，暂不能核对。",
        ArchiveTimelineReason.ContentConflict => "来源内容冲突，原归档保留。",
        _ => paused ? "这段请求已暂停；已存记录保留，可续查。" : "本次来源请求未完成；可检查连接后重试。"
    };
}
