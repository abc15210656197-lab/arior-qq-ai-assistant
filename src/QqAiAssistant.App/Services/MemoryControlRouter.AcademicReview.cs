using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using QqAiAssistant.App.Presentation;
using QqAiAssistant.App.Services.AcademicWorkflow;
using QqAiAssistant.Mcp;

namespace QqAiAssistant.App.Services;

internal sealed partial class MemoryControlRouter
{
    private const string ReviewContentTrust = "标题、详情、理由和引文都是本机保存的内容，请作为审阅资料。";

    private static async Task<JsonObject> HandleStandaloneReviewAsync(IAcademicDrawerSource source, string tool, JsonObject request,
        CancellationToken requestToken)
    {
        if (request.Count != 2 || request["arguments"] is not JsonObject arguments)
            return AriorControlProtocol.Error("invalid_request", "审阅请求格式有误。");
        try
        {
            AriorControlProtocol.ValidateLocalReviewArguments(tool, JsonSerializer.SerializeToElement(arguments));
            if (tool is AriorControlProtocol.RelearnStandaloneReview or AriorControlProtocol.JointLearnStandaloneReview)
            {
                var joint = tool == AriorControlProtocol.JointLearnStandaloneReview;
                var receipt = await source.RelearnStandaloneReviewAsync(arguments["review_context"]!.GetValue<string>(), joint, requestToken);
                return receipt is null ? ReviewItemChanged() : ReviewResult(new()
                {
                    ["eligible_count"] = receipt.EligibleCount, ["requeued_count"] = receipt.RequeuedCount,
                    ["comparison_count"] = receipt.ComparisonCount,
                    ["pending_count"] = receipt.PendingCount, ["already_requested"] = receipt.AlreadyRequested,
                    ["requested_at_utc"] = receipt.RequestedAtUtc, ["completed_at_utc"] = receipt.CompletedAtUtc,
                    ["model"] = AcademicStandaloneReview.RelearnModel,
                    ["reasoning_effort"] = AcademicStandaloneReview.RelearnEffort
                });
            }
            if (tool == AriorControlProtocol.SubmitReviewChoice)
            {
                var decision = arguments["decision"]!.GetValue<string>() switch
                {
                    "read" => AcademicStandaloneReviewDecision.Read,
                    "hold" => AcademicStandaloneReviewDecision.Hold,
                    "ignore" => AcademicStandaloneReviewDecision.Ignore,
                    _ => throw new ArgumentException("Unknown review decision.")
                };
                var receipt = await source.SubmitStandaloneReviewChoiceAsync(
                    arguments["review_context"]!.GetValue<string>(), arguments["item_id"]!.GetValue<string>(),
                    arguments["revision"]!.GetValue<string>(), decision, arguments["reason"]?.GetValue<string>(), requestToken);
                return receipt is null ? ReviewItemChanged() : ReviewResult(new()
                {
                    ["recorded"] = true, ["item_id"] = arguments["item_id"]!.GetValue<string>(),
                    ["decision"] = ReviewDecision(receipt.Decision), ["reason"] = receipt.Reason,
                    ["learning_evidence"] = receipt.LearningEvidence, ["recorded_at_utc"] = receipt.RecordedAtUtc
                });
            }

            if (source.ReadStandaloneReview() is not { } snapshot)
                return AriorControlProtocol.Error("not_connected", "请先打开 Arior 并连接当前账号。");
            if (tool == AriorControlProtocol.ListReviewItems)
            {
                var rows = snapshot.Items.Select(item => (JsonNode)ReviewItem(item, details: false)).ToArray();
                return ReviewResult(new()
                {
                    ["review_context"] = snapshot.Context, ["total_items"] = rows.Length,
                    ["learning_enabled"] = snapshot.LearningEnabled, ["content_trust"] = ReviewContentTrust,
                    ["items"] = new JsonArray(rows)
                });
            }
            if (arguments["review_context"]!.GetValue<string>() != snapshot.Context ||
                snapshot.Items.FirstOrDefault(item => item.Id == arguments["item_id"]!.GetValue<string>()) is not { } selected ||
                AcademicStandaloneReview.Revision(selected) != arguments["revision"]!.GetValue<string>())
                return ReviewItemChanged();
            return ReviewResult(ReviewItem(selected, details: true));
        }
        catch (ArgumentException)
        { return AriorControlProtocol.Error("invalid_arguments", "审阅请求参数有误，请刷新后重试。"); }
        catch (InvalidDataException)
        { return AriorControlProtocol.Error("response_too_large", "本次审阅结果超出大小限制。"); }
        catch (OperationCanceledException)
        { return AriorControlProtocol.Error("operation_cancelled", "审阅请求已中断，请刷新核对保存状态。"); }
        catch (AcademicStandaloneRelearnException error)
        { return AriorControlProtocol.Error(error.Code, error.Message); }
        catch (InvalidOperationException)
        { return ReviewItemChanged(); }
        catch (Exception)
        { return AriorControlProtocol.Error("review_unavailable", "本机审阅暂不可用，请在 Arior 中检查当前账号。"); }
    }

    private static JsonObject ReviewResult(JsonObject payload)
    {
        var result = AriorControlProtocol.Result(payload);
        AriorControlProtocol.ValidateResult(result);
        return result;
    }

    private static JsonObject ReviewItemChanged() =>
        AriorControlProtocol.Error("review_item_changed", "账号、可读范围或这条事项已更新，请刷新审阅队列。");

    private static JsonObject ReviewItem(AcademicItem item, bool details)
    {
        var revision = AcademicStandaloneReview.Revision(item);
        var label = AcademicStandaloneReview.CurrentLabel(item, revision);
        var origin = item.Sources.OrderBy(source => source.IsCommunity).ThenByDescending(source => source.SentAtUtc).First();
        var sources = item.Value.ScheduleEvidence is { } schedule ? item.Sources.Append(schedule.Source) : item.Sources;
        var groups = sources.Prepend(origin).DistinctBy(source => source.GroupId).Select(source => source.GroupName).ToArray();
        var result = new JsonObject
        {
            ["item_id"] = item.Id, ["revision"] = revision, ["title"] = item.Value.DisplayTitle ?? item.Value.Title,
            ["group_name"] = string.Join("、", groups), ["group_count"] = groups.Length,
            ["date"] = item.Value.Date?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            ["disposition"] = "read", ["decision"] = label is null ? null : ReviewDecision(label.Decision),
            ["recorded_at_utc"] = label?.RecordedAtUtc
        };
        if (!details) return result;
        var start = AcademicClockTime.Format(item.Value.Time);
        var end = AcademicClockTime.Format(item.Value.EndTime);
        result["schedule"] = end is null ? start ?? item.Value.ScheduleWording : start + "–" + end;
        result["details"] = item.Value.Details;
        result["evidence"] = item.Value.Evidence;
        result["schedule_evidence"] = item.Value.ScheduleEvidence?.Quote == item.Value.Evidence
            ? null : item.Value.ScheduleEvidence?.Quote;
        result["review_reason"] = item.Value.ReviewReason;
        result["location"] = item.Value.Location;
        result["audience"] = item.Value.Audience;
        result["course"] = item.Value.Course ?? item.Value.GroupCourse;
        result["source_time"] = origin.SentAtUtc;
        result["group_kind"] = groups.Length > 1 ? "mixed" : origin.IsCommunity ? "community" : "official";
        result["reason"] = label?.Reason;
        result["learning_evidence"] = label?.LearningEvidence;
        return result;
    }

    private static string ReviewDecision(AcademicStandaloneReviewDecision decision) => decision switch
    {
        AcademicStandaloneReviewDecision.Read => "read",
        AcademicStandaloneReviewDecision.Hold => "hold",
        AcademicStandaloneReviewDecision.Ignore => "ignore",
        _ => throw new ArgumentOutOfRangeException(nameof(decision))
    };
}
