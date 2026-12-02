using System.Text;
using System.Text.Json;
using QqAiAssistant.App.Services;
using QqAiAssistant.App.Services.Harness;
using QqAiAssistant.App.Services.LocalAi;

namespace QqAiAssistant.App.Tests.Services;

public sealed class HarnessQuestionBudgetTests
{
    private static readonly Guid Generation = Guid.Parse("d6842973-f8e5-450b-8f99-811e538187d0");

    [Fact]
    public void BindingDefensivelyCapturesToolsAndVisualBounds()
    {
        var tools = new List<string> { "qq_read" };
        var images = new Dictionary<string, long> { [new string('a', 64)] = 1000 };
        var binding = new HarnessQuestionBinding("ses_one", "msg_one", Generation, "qwen", "qwen3.8-max",
            "none", tools, authorizedImageTokenBounds: images);
        tools[0] = "shell"; images.Clear();
        Assert.Contains("qq_read", binding.AllowedToolNames);
        Assert.DoesNotContain("shell", binding.AllowedToolNames);
        Assert.Equal(1000, binding.AuthorizedImageTokenBounds[new string('A', 64)]);
        Assert.Equal(0, binding.TokenLimit);
        Assert.Equal(AiQuestionBudgetSettings.DefaultMaximumOutputTokens, binding.MaximumOutputTokens);
    }

    [Theory]
    [InlineData(4999, 128)]
    [InlineData(10_000_001, 128)]
    [InlineData(25_000, 0)]
    [InlineData(25_000, 65_537)]
    public void BindingRejectsUnboundedLimits(long limit, int output) =>
        Assert.Throws<ArgumentOutOfRangeException>(() => Binding(limit, output));

    [Fact]
    public async Task EveryCallUsesOneCapturedLeaseAndActualUsageReleasesUnusedReservation()
    {
        var budget = new HarnessQuestionBudget(generation => generation == Generation);
        var lease = budget.BeginQuestion(Binding(), providerAllowed: true);
        await using var call = await budget.BeginCallAsync(lease, "call_1", HarnessProviderRequestKind.ChatCompletions, Body("完整合成资料"));
        Assert.Equal(call.Reservation, budget.GetStatus(lease).PendingReservationTokens);
        Assert.Equal(call.Reservation, budget.GetStatus(lease).CurrentContextTokens);
        Assert.True(budget.GetStatus(lease).ContextUsageIsEstimated);
        Assert.Equal(call.Request.Utf8ByteCount + 8192 + 128, call.Reservation);
        Assert.Equal(0, budget.GetStatus(lease).StartedRequests);
        call.MarkSent();
        call.Complete(new(100, 10, 110));
        Assert.Equal(new AiTokenUsage(100, 10, 110), budget.GetStatus(lease).ActualUsage);
        Assert.Equal(1, budget.GetStatus(lease).StartedRequests);
        Assert.Equal(1, budget.GetStatus(lease).UsageReportedRequests);
        Assert.Equal(110, budget.GetStatus(lease).CurrentContextTokens);
        Assert.False(budget.GetStatus(lease).ContextUsageIsEstimated);
        Assert.Equal(0, budget.GetStatus(lease).PendingReservationTokens);
        Assert.Equal(1_000_000 - 110, budget.GetStatus(lease).RemainingTokens);
        budget.CompleteQuestion(lease);
        Assert.Equal(HarnessBudgetState.Completed, budget.GetStatus(lease).State);
        await Assert.ThrowsAsync<HarnessQuestionBudgetException>(() => budget.BeginCallAsync(lease, "late_title",
            HarnessProviderRequestKind.ChatCompletions, Body()));
    }

    [Fact]
    public async Task ParallelTitleCompactionAndToolLoopsSerializeAndShareTheQuestionAllowance()
    {
        var budget = new HarnessQuestionBudget(_ => true);
        var lease = budget.BeginQuestion(Binding(), true);
        await using var main = await budget.BeginCallAsync(lease, "main", HarnessProviderRequestKind.ChatCompletions, Body());
        main.MarkSent();
        var titleTask = budget.BeginCallAsync(lease, "title", HarnessProviderRequestKind.ChatCompletions, Body("title"));
        var compactTask = budget.BeginCallAsync(lease, "compact", HarnessProviderRequestKind.Responses, ResponsesBody());
        Assert.False(titleTask.IsCompleted);
        Assert.False(compactTask.IsCompleted);
        main.Complete(new(100, 10, 110));
        await using var title = await titleTask;
        Assert.False(compactTask.IsCompleted);
        title.MarkSent(); title.Complete(new(70, 5, 75));
        await using var compact = await compactTask;
        compact.MarkSent(); compact.Complete(new(200, 20, 220));
        Assert.Equal(405, budget.GetStatus(lease).ActualTotalTokens);
        Assert.Equal(3, budget.GetStatus(lease).UsageReportedRequests);
    }

    [Fact]
    public async Task QueuedPayloadIsCapturedBeforeTheCallerCanReuseItsBuffer()
    {
        var budget = new HarnessQuestionBudget(_ => true);
        var lease = budget.BeginQuestion(Binding(), true);
        await using var first = await budget.BeginCallAsync(lease, "first", HarnessProviderRequestKind.ChatCompletions, Body());
        var bytes = Body("captured-before-queue");
        var pending = budget.BeginCallAsync(lease, "queued", HarnessProviderRequestKind.ChatCompletions, bytes);
        Array.Fill(bytes, (byte)'!');
        first.Dispose();
        await using var next = await pending;
        Assert.Contains("captured-before-queue", next.Request.Json, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ScopeIsCheckedAgainAfterTheQueueAndLateUsageIsStillCharged()
    {
        var active = true;
        var budget = new HarnessQuestionBudget(_ => active);
        var lease = budget.BeginQuestion(Binding(), true);
        await using var first = await budget.BeginCallAsync(lease, "first", HarnessProviderRequestKind.ChatCompletions, Body());
        first.MarkSent();
        var pending = budget.BeginCallAsync(lease, "queued", HarnessProviderRequestKind.ChatCompletions, Body());
        active = false;
        Assert.Equal("harness_scope_revoked", Assert.Throws<HarnessQuestionBudgetException>(() => first.Complete(new(100, 10, 110))).Code);
        var error = await Assert.ThrowsAsync<HarnessQuestionBudgetException>(() => pending);
        Assert.Equal("harness_scope_revoked", error.Code);
        Assert.Equal(110, budget.GetStatus(lease).ActualTotalTokens);
        Assert.Equal(1, budget.GetStatus(lease).StartedRequests);
    }

    [Fact]
    public async Task MarkSentRechecksScopeBeforeAnyForwarding()
    {
        var active = true;
        var budget = new HarnessQuestionBudget(_ => active);
        var lease = budget.BeginQuestion(Binding(), true);
        await using var call = await budget.BeginCallAsync(lease, "one", HarnessProviderRequestKind.ChatCompletions, Body());
        active = false;
        Assert.Equal("harness_scope_revoked", Assert.Throws<HarnessQuestionBudgetException>(call.MarkSent).Code);
        call.Dispose();
        Assert.Equal(0, budget.GetStatus(lease).StartedRequests);
        Assert.Equal(0, budget.GetStatus(lease).UncertainReservedTokens);
    }

    [Fact]
    public async Task BudgetDenialOccursBeforeSendingAndSealsTheQuestion()
    {
        var budget = new HarnessQuestionBudget(_ => true);
        var lease = budget.BeginQuestion(Binding(5000), true);
        var error = await Assert.ThrowsAsync<HarnessQuestionBudgetException>(() => budget.BeginCallAsync(lease, "one",
            HarnessProviderRequestKind.ChatCompletions, Body()));
        Assert.Equal("harness_budget_exceeded", error.Code);
        Assert.Equal(0, error.Status.StartedRequests);
        Assert.Equal(HarnessBudgetState.BudgetExceeded, error.Status.State);
    }

    [Fact]
    public async Task ActualEarlierUsageReducesTheSameBudgetForTheNextLoop()
    {
        var budget = new HarnessQuestionBudget(_ => true);
        var lease = budget.BeginQuestion(Binding(25_000), true);
        await using var first = await budget.BeginCallAsync(lease, "one", HarnessProviderRequestKind.ChatCompletions, Body(new string('x', 12_000)));
        first.MarkSent(); first.Complete(new(19_000, 10, 19_010));
        var error = await Assert.ThrowsAsync<HarnessQuestionBudgetException>(() => budget.BeginCallAsync(lease, "two",
            HarnessProviderRequestKind.ChatCompletions, Body()));
        Assert.Equal("harness_budget_exceeded", error.Code);
        Assert.Equal(1, error.Status.StartedRequests);
        Assert.Equal(19_010, error.Status.ActualTotalTokens);
    }

    [Fact]
    public async Task MissingUsageRetainsReservationAndRejectsAutomaticRetry()
    {
        var budget = new HarnessQuestionBudget(_ => true);
        var lease = budget.BeginQuestion(Binding(), true);
        await using var call = await budget.BeginCallAsync(lease, "one", HarnessProviderRequestKind.ChatCompletions, Body());
        call.MarkSent();
        var error = Assert.Throws<HarnessQuestionBudgetException>(() => call.Complete(null));
        Assert.Equal("harness_usage_unknown", error.Code);
        Assert.Equal(call.Reservation, error.Status.UncertainReservedTokens);
        Assert.Equal(0, error.Status.PendingReservationTokens);
        Assert.Null(error.Status.ActualUsage);
        Assert.Equal("harness_usage_unknown", (await Assert.ThrowsAsync<HarnessQuestionBudgetException>(() =>
            budget.BeginCallAsync(lease, "retry", HarnessProviderRequestKind.ChatCompletions, Body()))).Code);
    }

    [Fact]
    public async Task CancelingAnAlreadySentRequestImmediatelySealsUnknownUsage()
    {
        using var canceled = new CancellationTokenSource();
        var budget = new HarnessQuestionBudget(_ => true);
        var lease = budget.BeginQuestion(Binding(), true);
        await using var call = await budget.BeginCallAsync(lease, "one", HarnessProviderRequestKind.ChatCompletions, Body(), canceled.Token);
        call.MarkSent();
        var queued = budget.BeginCallAsync(lease, "queued", HarnessProviderRequestKind.ChatCompletions, Body());
        canceled.Cancel();
        Assert.Equal(HarnessBudgetState.UsageUnknown, budget.GetStatus(lease).State);
        Assert.Equal(call.Reservation, budget.GetStatus(lease).UncertainReservedTokens);
        await Assert.ThrowsAsync<HarnessQuestionBudgetException>(() => queued);
    }

    [Fact]
    public async Task UnsentAbandonmentAndQueueCancellationDoNotInventTokenUsage()
    {
        using var canceled = new CancellationTokenSource();
        var budget = new HarnessQuestionBudget(_ => true);
        var lease = budget.BeginQuestion(Binding(), true);
        await using var first = await budget.BeginCallAsync(lease, "first", HarnessProviderRequestKind.ChatCompletions, Body());
        var queued = budget.BeginCallAsync(lease, "queued", HarnessProviderRequestKind.ChatCompletions, Body(), canceled.Token);
        canceled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => queued);
        first.Dispose();
        Assert.Equal(1_000_000, budget.GetStatus(lease).RemainingTokens);
        Assert.Equal(HarnessBudgetState.Open, budget.GetStatus(lease).State);
    }

    [Theory]
    [InlineData(-1, 1, 0)]
    [InlineData(1, 1, 3)]
    public async Task InvalidUsageIsTerminalAndNeverReleasesProtection(long input, long output, long total)
    {
        var budget = new HarnessQuestionBudget(_ => true);
        var lease = budget.BeginQuestion(Binding(), true);
        await using var call = await budget.BeginCallAsync(lease, "one", HarnessProviderRequestKind.ChatCompletions, Body());
        call.MarkSent();
        Assert.Equal("harness_usage_unknown", Assert.Throws<HarnessQuestionBudgetException>(() =>
            call.Complete(new(input, output, total))).Code);
        Assert.Equal(call.Reservation, budget.GetStatus(lease).UncertainReservedTokens);
        Assert.Equal(HarnessBudgetState.UsageUnknown, budget.GetStatus(lease).State);
    }

    [Theory]
    [InlineData(100_000, 1)]
    [InlineData(1, 129)]
    public async Task ConfirmedOverrunIsCountedOnceAndBlocksFurtherCalls(long input, long output)
    {
        var budget = new HarnessQuestionBudget(_ => true);
        var lease = budget.BeginQuestion(Binding(), true);
        await using var call = await budget.BeginCallAsync(lease, "one", HarnessProviderRequestKind.ChatCompletions, Body());
        call.MarkSent();
        Assert.Equal("harness_budget_exceeded", Assert.Throws<HarnessQuestionBudgetException>(() =>
            call.Complete(new(input, output, input + output))).Code);
        budget.Revoke(lease);
        var status = budget.GetStatus(lease);
        Assert.Equal(input + output, status.ActualTotalTokens);
        Assert.Equal(0, status.UncertainReservedTokens);
        Assert.Equal(HarnessBudgetState.BudgetExceeded, status.State);
        Assert.Equal("harness_budget_exceeded", (await Assert.ThrowsAsync<HarnessQuestionBudgetException>(() =>
            budget.BeginCallAsync(lease, "next", HarnessProviderRequestKind.ChatCompletions, Body()))).Code);
    }

    [Fact]
    public async Task CacheIsOnlyAnInputSubsetAndCannotDiscountTheReservation()
    {
        var budget = new HarnessQuestionBudget(_ => true);
        var lease = budget.BeginQuestion(Binding(), true);
        await using var call = await budget.BeginCallAsync(lease, "one", HarnessProviderRequestKind.ChatCompletions, Body());
        var full = call.Reservation;
        call.MarkSent(); call.Complete(new AiTokenUsage(100, 10, 110) { CachedInputTokens = 90, CachedInputReportedRequests = 1 });
        Assert.Equal(full, budget.GetStatus(lease).LastRequestedReservationTokens);
        Assert.Equal(110, budget.GetStatus(lease).ActualTotalTokens);
        Assert.Equal(90, budget.GetStatus(lease).ActualUsage!.CachedInputTokens);
    }

    [Fact]
    public async Task DuplicateIdsAndDoubleCompletionNeverForwardOrDoubleCharge()
    {
        var budget = new HarnessQuestionBudget(_ => true);
        var lease = budget.BeginQuestion(Binding(), true);
        await using var call = await budget.BeginCallAsync(lease, "same", HarnessProviderRequestKind.ChatCompletions, Body());
        call.MarkSent(); call.Complete(new(100, 10, 110));
        Assert.Throws<HarnessQuestionBudgetException>(() => call.Complete(new(100, 10, 110)));
        Assert.Equal("harness_duplicate_call", (await Assert.ThrowsAsync<HarnessQuestionBudgetException>(() =>
            budget.BeginCallAsync(lease, "same", HarnessProviderRequestKind.ChatCompletions, Body()))).Code);
        Assert.Equal(110, budget.GetStatus(lease).ActualTotalTokens);
    }

    [Fact]
    public async Task ANewQuestionCannotInheritThePreviousQuestionsUnknownStateOrSpend()
    {
        var budget = new HarnessQuestionBudget(_ => true);
        var first = budget.BeginQuestion(Binding(), true);
        await using var sent = await budget.BeginCallAsync(first, "same", HarnessProviderRequestKind.ChatCompletions, Body());
        sent.MarkSent(); sent.Dispose();
        var second = budget.BeginQuestion(Binding(), true);
        await using var next = await budget.BeginCallAsync(second, "same", HarnessProviderRequestKind.ChatCompletions, Body());
        Assert.NotEqual(first.Id, second.Id);
        Assert.Equal(HarnessBudgetState.Open, budget.GetStatus(second).State);
        Assert.Equal(0, budget.GetStatus(second).UncertainReservedTokens);
        Assert.Equal(HarnessBudgetState.UsageUnknown, budget.GetStatus(first).State);
    }

    [Fact]
    public void ProviderDenialForeignLeasesAndScopeExceptionsFailClosedWithoutEcho()
    {
        var budget = new HarnessQuestionBudget(_ => true);
        Assert.Equal("harness_provider_denied", Assert.Throws<HarnessQuestionBudgetException>(() => budget.BeginQuestion(Binding(), false)).Code);
        var lease = budget.BeginQuestion(Binding(), true);
        Assert.Throws<ArgumentException>(() => new HarnessQuestionBudget(_ => true).GetStatus(lease));
        var error = Assert.Throws<HarnessQuestionBudgetException>(() => new HarnessQuestionBudget(_ =>
            throw new Exception("synthetic-sensitive-content")).BeginQuestion(Binding(), true));
        Assert.DoesNotContain("synthetic-sensitive-content", error.ToString(), StringComparison.Ordinal);
        Assert.Null(error.InnerException);
    }

    internal static HarnessQuestionBinding Binding(long limit = 1_000_000, int output = 128) => new(
        "ses_synthetic", "msg_synthetic", Generation, "qwen", "qwen3.8-max", "none", ["qq_read", "file_read"], limit, output);
    internal static byte[] Body(string text = "synthetic input") => JsonSerializer.SerializeToUtf8Bytes(new
    { model = "ignored-model", messages = new[] { new { role = "user", content = text } } });
    private static byte[] ResponsesBody() => Encoding.UTF8.GetBytes("{\"input\":\"synthetic compression\"}");

    [Fact]
    public async Task NoCumulativeLimitAllowsMultipleValidWindowsToExceedOneMillionInTotal()
    {
        var budget = new HarnessQuestionBudget(_ => true);
        var lease = budget.BeginQuestion(Binding(limit: 0), true);
        for (var index = 0; index < 2; index++)
        {
            await using var call = await budget.BeginCallAsync(lease, "context_" + index,
                HarnessProviderRequestKind.ChatCompletions, Body(new string('x', 650_000)));
            call.MarkSent();
            call.Complete(new(600_000, 10, 600_010));
        }
        Assert.Equal(HarnessBudgetState.Open, budget.GetStatus(lease).State);
        Assert.Equal(1_200_020, budget.GetStatus(lease).ActualTotalTokens);
        Assert.Equal(600_010, budget.GetStatus(lease).CurrentContextTokens);
        Assert.Equal(1_000_000, budget.GetStatus(lease).ContextWindowTokens);
        Assert.False(budget.GetStatus(lease).ContextUsageIsEstimated);
        Assert.Equal(0, budget.GetStatus(lease).TokenLimit);
    }
}
