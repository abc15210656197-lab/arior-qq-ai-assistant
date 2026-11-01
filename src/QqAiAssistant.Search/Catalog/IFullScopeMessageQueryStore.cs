using QqAiAssistant.Contracts.Messages;
using QqAiAssistant.Search.Authorization;

namespace QqAiAssistant.Search.Catalog;

/// <summary>A fixed safe resource-limit failure, never archive payload or native-provider diagnostics.</summary>
public sealed class FullScopeReadLimitException() : InvalidOperationException(
    "所选范围超过本机全量读取保护上限（10万条或64 MiB归档载荷）；请明确缩小时间范围，没有抽样或上传部分消息。");

/// <summary>A full, scope-bounded snapshot; implementations must reject resource overflow, never sample.</summary>
public interface IFullScopeMessageQueryStore : IMessageQueryStore
{
    IReadOnlyList<CanonicalMessage> ReadFullScope(QueryScope scope,
        CancellationToken cancellationToken = default);
}
