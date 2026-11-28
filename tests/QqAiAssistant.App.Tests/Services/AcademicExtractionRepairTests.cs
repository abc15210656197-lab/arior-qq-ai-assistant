using System.IO;
using System.Text.Json;
using System.Text.Encodings.Web;
using QqAiAssistant.App.Services.AcademicWorkflow;
using QqAiAssistant.App.Services.LocalAi;
using QqAiAssistant.Platform.Windows.Storage;

namespace QqAiAssistant.App.Tests.Services;

/// <summary>Synthetic notices and scripted fake model replies only; no storage, network or real archive.</summary>
public sealed class AcademicExtractionRepairTests
{
    private const string GoodM1 = "{\"source\":\"m1\",\"items\":[{\"title\":\"实验报告\",\"kind\":\"task\",\"evidence\":\"请完成实验报告。\",\"change\":\"create\"}]}";
    private const string GoodM2 = "{\"source\":\"m2\",\"items\":[{\"title\":\"读书笔记\",\"kind\":\"task\",\"evidence\":\"请提交读书笔记。\",\"change\":\"create\"}]}";
    // An empty title fails candidate validation for this notice only.
    private const string BadM2 = "{\"source\":\"m2\",\"items\":[{\"title\":\"\",\"kind\":\"task\",\"evidence\":\"请提交读书笔记。\",\"change\":\"create\"}]}";
    // In the repair re-read the single notice is renumbered m1.
    private const string RepairedAsM1 = "{\"source\":\"m1\",\"items\":[{\"title\":\"读书笔记\",\"kind\":\"task\",\"evidence\":\"请提交读书笔记。\",\"change\":\"create\"}]}";
    private const string StillBadAsM1 = "{\"source\":\"m1\",\"items\":[{\"title\":\"\",\"kind\":\"task\",\"evidence\":\"请提交读书笔记。\",\"change\":\"create\"}]}";

    private static readonly AcademicNotice Report = Notice("report", "请完成实验报告。");
    private static readonly AcademicNotice Notes = Notice("notes", "请提交读书笔记。");

    [Fact]
    public async Task One_rejected_answer_is_sent_back_alone_with_its_reason_and_the_fix_joins_the_verified_answer()
    {
        var client = new ScriptedClient(Reply($"[{GoodM1},{BadM2}]", 1_000, 100), Reply($"[{RepairedAsM1}]", 400, 40));

        var result = await new AcademicNoticeExtractor(client).ExtractAsync([Report, Notes]);

        Assert.Equal("实验报告", Assert.Single(result["report"]).Title);
        Assert.Equal("读书笔记", Assert.Single(result["notes"]).Title);
        Assert.Empty(AcademicExtractionResult.FailedNotices(result));
        Assert.Equal((1, 1), AcademicExtractionResult.Repairs(result));
        Assert.Equal(new AcademicRunTokenUsage(2, 1_400, 140, 0, 0), AcademicExtractionResult.Usage(result));

        var repair = client.Requests[1];
        var anchor = Assert.Single(repair.Evidence!, row => row.AcademicContextFor is null);
        Assert.Equal("请提交读书笔记。", anchor.Text);
        Assert.Equal(AcademicNoticeExtractor.RepairFeedbackFor(DiagnosticFailure.ExtractionItemText), anchor.AcademicRepairFeedback);
        var wire = AcademicExtractionWire.BuildUserContent(repair, new JsonSerializerOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
        using var document = JsonDocument.Parse(wire);
        Assert.Equal(anchor.AcademicRepairFeedback, document.RootElement.GetProperty("repair_feedback").GetProperty(anchor.MessageId).GetString());
        // The fixed prompt stays first so the long prefix of the request is unchanged by repair metadata.
        Assert.Equal("question", document.RootElement.EnumerateObject().First().Name);
        Assert.Null(client.Requests[0].Evidence!.First().AcademicRepairFeedback);
    }

    [Fact]
    public async Task A_notice_missing_from_the_reply_is_repaired_instead_of_discarding_the_batch()
    {
        var client = new ScriptedClient(Reply($"[{GoodM1}]"), Reply($"[{RepairedAsM1}]"));

        var result = await new AcademicNoticeExtractor(client).ExtractAsync([Report, Notes]);

        Assert.Equal(2, client.Requests.Count);
        Assert.Equal(AcademicNoticeExtractor.RepairFeedbackFor(DiagnosticFailure.ExtractionRowCount),
            Assert.Single(client.Requests[1].Evidence!, row => row.AcademicContextFor is null).AcademicRepairFeedback);
        Assert.Single(result["notes"]);
    }

    [Fact]
    public async Task When_the_repair_fails_too_a_partial_caller_keeps_the_verified_answers_and_learns_which_notice_failed()
    {
        var client = new ScriptedClient(Reply($"[{GoodM1},{BadM2}]"), Reply($"[{StillBadAsM1}]"));

        var result = await new AcademicNoticeExtractor(client).ExtractAsync([Report, Notes], acceptPartialResults: true);

        Assert.Single(result["report"]);
        Assert.Empty(result["notes"]);
        Assert.Equal(DiagnosticFailure.ExtractionItemText, AcademicExtractionResult.FailedNotices(result)["notes"]);
        Assert.Equal((1, 0), AcademicExtractionResult.Repairs(result));

        var run = AcademicProcessingLedgerBuilder.BuildSucceeded(AcademicProcessingRunMode.Official, DateTimeOffset.UtcNow,
            DateTimeOffset.UtcNow, "g", "合成群", "model", [Report, Notes], result);
        var held = Assert.Single(run.Entries, entry => entry.MessageId == "notes");
        Assert.Equal(AcademicProcessingEntryOutcome.Failed, held.Outcome);
        Assert.Contains("仍待处理", held.DecisionReason, StringComparison.Ordinal);
        Assert.Contains("事项文字不合规", held.DecisionReason, StringComparison.Ordinal);
        Assert.Equal(AcademicProcessingEntryOutcome.Created, Assert.Single(run.Entries, entry => entry.MessageId == "report").Outcome);
        Assert.Equal((1, 0), (run.RepairRequested, run.RepairFixed));
    }

    [Fact]
    public async Task When_the_repair_fails_too_a_whole_batch_caller_still_gets_the_rejection_with_the_cost_of_both_replies()
    {
        var client = new ScriptedClient(Reply($"[{GoodM1},{BadM2}]", 500, 50), Reply($"[{StillBadAsM1}]", 200, 20));

        var error = await Assert.ThrowsAsync<InvalidDataException>(
            () => new AcademicNoticeExtractor(client).ExtractAsync([Report, Notes]));

        Assert.Equal(DiagnosticFailure.ExtractionItemText, AcademicNoticeExtractor.RejectionReason(error));
        Assert.Equal(new AcademicRunTokenUsage(2, 700, 70, 0, 0), AcademicNoticeExtractor.ReplyUsage(error));
    }

    [Fact]
    public async Task A_repair_call_that_fails_as_a_whole_leaves_the_notice_failed_and_keeps_the_verified_answers()
    {
        var client = new ScriptedClient(Reply($"[{GoodM1},{BadM2}]"), new LocalAiException("rate_limited", "合成限流"));

        var result = await new AcademicNoticeExtractor(client).ExtractAsync([Report, Notes], acceptPartialResults: true);

        Assert.Single(result["report"]);
        Assert.Equal(DiagnosticFailure.ExtractionItemText, AcademicExtractionResult.FailedNotices(result)["notes"]);
    }

    [Fact]
    public async Task A_repair_is_attempted_once_and_never_repairs_its_own_repair()
    {
        var client = new ScriptedClient(Reply("[]"), Reply("[]"), Reply("[]"));

        await Assert.ThrowsAsync<InvalidDataException>(() => new AcademicNoticeExtractor(client).ExtractAsync([Report]));

        Assert.Equal(2, client.Requests.Count);
    }

    [Fact]
    public void Repair_feedback_names_the_rule_without_echoing_any_reply_text()
    {
        foreach (var rule in Enum.GetValues<DiagnosticFailure>())
        {
            var text = AcademicNoticeExtractor.RepairFeedbackFor(rule);
            Assert.False(string.IsNullOrWhiteSpace(text));
            Assert.DoesNotContain("读书笔记", text, StringComparison.Ordinal);
        }
    }

    private static AcademicNotice Notice(string id, string text) =>
        new(new(id, "synthetic-group", "合成群", new DateTimeOffset(2026, 11, 8, 9, 0, 0, TimeSpan.Zero)), text, "合成发件人");

    private static AiCompletion Reply(string text, long input = 0, long output = 0) =>
        new(text, AiCompletionStatus.Completed, "stop") { Usage = input == 0 ? null : new AiTokenUsage(input, output, input + output) };

    private sealed class ScriptedClient(params object[] replies) : ILocalAiClient
    {
        public List<AiRequest> Requests { get; } = [];
        public Task<IReadOnlyList<AiModel>> GetModelsAsync(CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public Task<AiCompletion> CompleteAsync(AiRequest request, CancellationToken cancellationToken = default)
        {
            Requests.Add(request);
            return replies[Requests.Count - 1] switch
            {
                AiCompletion completion => Task.FromResult(completion),
                Exception error => Task.FromException<AiCompletion>(error),
                _ => throw new InvalidOperationException()
            };
        }
    }
}
