using QqAiAssistant.App.Services.AcademicWorkflow;
using QqAiAssistant.Contracts.Messages;
using QqAiAssistant.Search.Authorization;
using QqAiAssistant.Search.Catalog;

namespace QqAiAssistant.App.Services;

public sealed partial class LiveDesktopSession
{
    internal GroupMessageReadSnapshot BeginGroupBackgroundRead(string accountId, QueryScope scope, CancellationToken token) =>
        _archive.CreateGroupReadSnapshot(accountId, scope, token);

    internal GroupMessageReadSnapshot BeginIncrementalGroupBackgroundRead(string accountId, QueryScope scope,
        string previousSnapshotId, CancellationToken token, DateTimeOffset? newMessagesSinceUtc = null) =>
        _archive.CreateIncrementalGroupReadSnapshot(accountId, scope, previousSnapshotId, newMessagesSinceUtc, token);

    internal IReadOnlyList<CanonicalMessage> ReadGroupBackgroundContext(string accountId, QueryScope scope, string snapshotId,
        CancellationToken token) => _archive.ReadGroupSnapshotContext(accountId, scope, snapshotId, token);

    internal GroupMessageReadSnapshot? FindCompletedGroupBackgroundSnapshot(string accountId, QueryScope exactScope,
        DateTimeOffset summaryUpdatedAt, long count, DateTimeOffset? earliest, DateTimeOffset? latest, CancellationToken token,
        bool requireExactEnd = true) =>
        _archive.FindCompletedGroupReadSnapshot(accountId, exactScope, summaryUpdatedAt, count, earliest, latest, token, requireExactEnd);

    internal GroupMessageReadSnapshot BeginGroupBackgroundRecentWeekRead(string accountId, string groupId,
        DateTimeOffset cutoffUtc, CancellationToken token) =>
        _archive.CreateGroupReadSnapshot(accountId, RecentWeekGroupBackgroundScope(groupId, cutoffUtc), token);

    internal static QueryScope RecentWeekGroupBackgroundScope(string groupId, DateTimeOffset cutoffUtc) =>
        new([groupId], cutoffUtc.AddDays(-7), cutoffUtc, allowContext: true);

    internal GroupMessageReadSnapshot ResumeGroupBackgroundRead(string accountId, QueryScope scope, string snapshotId,
        CancellationToken token) => _archive.GetGroupReadSnapshot(accountId, scope, snapshotId, token);

    internal GroupMessageSnapshotPage ReadGroupBackgroundPage(string accountId, QueryScope scope, string snapshotId,
        long after, CancellationToken token) => _archive.ReadGroupSnapshotPage(accountId, scope, snapshotId, after,
            maximumMessages: 512, maximumPayloadBytes: 1024 * 1024, cancellationToken: token);

    internal static AcademicNotice ToGroupBackgroundNotice(CanonicalMessage message, string groupName, string accountId)
    {
        var text = string.Concat(message.Elements.Select(element => element.Kind == MessageElementKind.Text
            ? SourceTextEncoding.GetVisibleText(element) : $"\n[归档消息元素：{element.Kind}；本轮只读取消息文本，未读取此元素内部内容。]\n"));
        var sender = message.SenderId == accountId ? "用户本人（本机账号核对） · " + message.SenderDisplayName : message.SenderDisplayName;
        return new(new(message.MessageId, message.GroupId, groupName, message.ServerTimestampUtc), text, sender);
    }
}
