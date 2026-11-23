using System.Globalization;
using QqAiAssistant.App.Services.LocalAi;

namespace QqAiAssistant.App.Services.AcademicWorkflow;

/// <summary>
/// Provider-reported tokens of the model replies behind one academic processing run, summed over the first read,
/// lookup rounds and repair rounds. Never an estimate: a reply whose provider reported no usage adds nothing, and a
/// provider that reports no cache count is kept apart from a cache count of zero.
/// </summary>
public sealed record AcademicRunTokenUsage(
    int Requests,
    long InputTokens,
    long OutputTokens,
    int CachedReportedRequests,
    long CachedInputTokens)
{
    internal const int MaximumRequests = 1_000;

    internal static AcademicRunTokenUsage? From(AiTokenUsage? usage) => usage is null ? null :
        new(1, usage.InputTokens, usage.OutputTokens, usage.CachedInputTokens.HasValue ? 1 : 0, usage.CachedInputTokens ?? 0);

    /// <summary>Converts an aggregated multi-turn <see cref="AiTokenUsage"/> into a validated ledger usage snapshot.</summary>
    internal static AcademicRunTokenUsage? FromAggregate(AiTokenUsage? usage, int reportedRequests)
    {
        if (usage is null || usage.InputTokens < 0 || usage.OutputTokens < 0) return null;
        var requests = Math.Clamp(reportedRequests > 0 ? reportedRequests : Math.Max(1, usage.CachedInputReportedRequests),
            1, MaximumRequests);
        var cachedReported = Math.Clamp(usage.CachedInputReportedRequests, 0, requests);
        var cachedInput = cachedReported > 0 && usage.CachedInputTokens is { } cached && cached >= 0
            ? Math.Min(cached, usage.InputTokens) : 0;
        var result = new AcademicRunTokenUsage(requests, usage.InputTokens, usage.OutputTokens, cachedReported, cachedInput);
        return result.IsValid ? result : null;
    }

    internal static AcademicRunTokenUsage? Sum(AcademicRunTokenUsage? first, AcademicRunTokenUsage? second)
    {
        if (first is null) return second;
        if (second is null) return first;
        return new(
            checked(first.Requests + second.Requests),
            checked(first.InputTokens + second.InputTokens),
            checked(first.OutputTokens + second.OutputTokens),
            checked(first.CachedReportedRequests + second.CachedReportedRequests),
            checked(first.CachedInputTokens + second.CachedInputTokens));
    }

    internal bool IsValid =>
        Requests is > 0 and <= MaximumRequests && InputTokens >= 0 && OutputTokens >= 0 &&
        CachedReportedRequests >= 0 && CachedReportedRequests <= Requests &&
        CachedInputTokens >= 0 && CachedInputTokens <= InputTokens &&
        (CachedReportedRequests > 0 || CachedInputTokens == 0);

    /// <summary>
    /// Three non-overlapping numbers when every reply reported its cache count; otherwise the input total with the
    /// cache count marked as missing, never shown as zero.
    /// </summary>
    internal string Describe()
    {
        var calls = Requests == 1 ? "1 次调用" : $"{Requests} 次调用";
        if (CachedReportedRequests == Requests)
            return $"{calls} · 未命中缓存的输入 {N(InputTokens - CachedInputTokens)} · 缓存命中 {N(CachedInputTokens)} · 输出 {N(OutputTokens)}";
        if (CachedReportedRequests == 0)
            return $"{calls} · 输入 {N(InputTokens)}（服务商未提供缓存命中数）· 输出 {N(OutputTokens)}";
        return $"{calls} · 输入 {N(InputTokens)}（其中缓存命中至少 {N(CachedInputTokens)}，" +
            $"{Requests - CachedReportedRequests} 次调用未提供缓存命中数）· 输出 {N(OutputTokens)}";
    }

    private static string N(long value) => value.ToString("N0", CultureInfo.InvariantCulture);
}
