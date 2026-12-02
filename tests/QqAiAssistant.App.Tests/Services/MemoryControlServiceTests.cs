using System.Diagnostics;
using System.IO.Pipes;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows.Threading;
using QqAiAssistant.App.Presentation;
using QqAiAssistant.App.Services;
using QqAiAssistant.App.Services.AcademicWorkflow;
using QqAiAssistant.Mcp;

namespace QqAiAssistant.App.Tests.Services;

public sealed class MemoryControlServiceTests
{
    private static readonly DateTimeOffset Time = new(2026, 11, 13, 0, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Status_and_list_report_real_progress_and_usage_without_exposing_hidden_groups_or_memory_bodies()
    {
        var source = new SyntheticSource { Snapshot = Snapshot() };
        var router = new MemoryControlRouter(source, "synthetic-version");
        var status = Data(router.Handle(Request("arior_status")));
        Assert.Equal("synthetic-version", status["version"]!.GetValue<string>());
        Assert.Equal(Environment.ProcessId, status["process_id"]!.GetValue<int>());
        Assert.Equal(2, status["visible_groups"]!.GetValue<int>());
        Assert.Equal(1, status["stored_full_archive_complete_groups"]!.GetValue<int>());
        Assert.Equal(100_000, status["stored_read_messages"]!.GetValue<long>());
        Assert.Equal(25, status["checkpoint_read_messages"]!.GetValue<long>());
        Assert.Equal(1, status["failed_groups"]!.GetValue<int>());
        var activity = status["activity"]!.AsObject();
        Assert.Equal("gpt-6-astra", activity["model"]!.GetValue<string>());
        Assert.Equal("xhigh", activity["reasoning_effort"]!.GetValue<string>());
        Assert.Equal(152, activity["usage"]!["total_tokens"]!.GetValue<long>());
        Assert.Single(activity["active_groups"]!.AsArray());
        var list = Data(router.Handle(Request("arior_list_group_memories")));
        Assert.Equal(2, list["groups"]!.AsArray().Count);
        Assert.DoesNotContain("隐藏群", list.ToJsonString());
        Assert.DoesNotContain("用户保存正文", list.ToJsonString());
        Assert.DoesNotContain("AI 完整正文", list.ToJsonString());
    }

    [Fact]
    public void Get_returns_the_user_body_and_separate_activity_answers_with_saved_citations()
    {
        var source = new SyntheticSource { Snapshot = Snapshot() };
        var reference = source.Snapshot.GroupBackgrounds[0];
        source.Snapshot = source.Snapshot with
        {
            GroupBackgrounds = [reference with { CoverageStartUtc = Time.AddDays(-7), CoverageEndUtc = Time }]
        };
        var group = Data(new MemoryControlRouter(source, "test").Handle(Request("arior_get_group_memory", "1001")));
        Assert.Equal("用户保存正文", group["body"]!.GetValue<string>());
        Assert.DoesNotContain("已报名", group["body"]!.GetValue<string>());
        Assert.Equal("user_revision", group["body_source"]!.GetValue<string>());
        Assert.Equal("AI 完整正文", group["generated_reference_summary"]!.GetValue<string>());
        Assert.Equal("recent_window", group["reference"]!["read_scope"]!.GetValue<string>());
        Assert.False(group["reference"]!["is_full_archive_complete"]!.GetValue<bool>());
        Assert.Equal("answer:q1", Assert.Single(group["answer_entries"]!.AsArray())!["id"]!.GetValue<string>());
        Assert.Equal("已报名", Assert.Single(group["answer_entries"]!.AsArray())!["answer"]!.GetValue<string>());
        Assert.Equal("m1", Assert.Single(group["citations"]!.AsArray())!["message_id"]!.GetValue<string>());
        Assert.Equal("q1", Assert.Single(group["questions"]!.AsArray())!["id"]!.GetValue<string>());
        Assert.Contains("untrusted data", group["content_trust"]!.GetValue<string>());
        Assert.DoesNotContain("隐藏群", group.ToJsonString());
    }

    [Fact]
    public void Incremental_scope_and_counts_are_reported_separately_from_saved_reference_coverage()
    {
        var source = new SyntheticSource { Snapshot = Snapshot() };
        var reference = source.Snapshot.GroupBackgrounds[0];
        source.Snapshot = source.Snapshot with
        {
            GroupBackgrounds = [reference with { LastUpdateNewMessages = 8, LastUpdateContextMessages = 10 }],
            GroupBackgroundOutcomes = [new("1001", new("snapshot", 0, 0, 0, true, "new-run")
                { BaselineSnapshotId = "prior-snapshot", Unchanged = true }, null)]
        };
        var group = Data(new MemoryControlRouter(source, "test").Handle(Request("arior_get_group_memory", "1001")));
        Assert.Equal("all_archived_messages", group["reference"]!["read_scope"]!.GetValue<string>());
        Assert.Equal(8, group["reference"]!["last_update_new_messages"]!.GetValue<long>());
        Assert.Equal(10, group["reference"]!["last_update_context_messages"]!.GetValue<int>());
        Assert.Equal("incremental", group["checkpoint"]!["read_scope"]!.GetValue<string>());
        Assert.True(group["checkpoint"]!["unchanged"]!.GetValue<bool>());
    }

    [Fact]
    public void Every_request_uses_fresh_scope_and_account_snapshot_instead_of_a_cached_group()
    {
        var source = new SyntheticSource { Snapshot = Snapshot() };
        var router = new MemoryControlRouter(source, "test");
        Assert.Equal("用户保存正文", Data(router.Handle(Request("arior_get_group_memory", "1001")))["body"]!.GetValue<string>());
        source.Snapshot = source.Snapshot with
        {
            GroupMemoryRevisions = new Dictionary<string, AcademicGroupMemoryRevision>
                { ["1001"] = new("1001", "另一账号的当前正文", "v2", Time) }
        };
        Assert.Equal("另一账号的当前正文", Data(router.Handle(Request("arior_get_group_memory", "1001")))["body"]!.GetValue<string>());
        source.Snapshot = source.Snapshot with { AllVisibleGroups = [new("2002", "当前可见群")] };
        AssertError(router.Handle(Request("arior_get_group_memory", "1001")), "group_unavailable");
        source.Snapshot = source.Snapshot with { Workflow = null };
        Assert.Empty(Data(router.Handle(Request("arior_list_group_memories")))["groups"]!.AsArray());
        AssertError(router.Handle(Request("arior_get_group_memory", "2002")), "group_unavailable");
    }

    [Theory]
    [InlineData("{\"tool\":\"arior_status\",\"arguments\":{\"path\":\"private\"}}")]
    [InlineData("{\"tool\":\"arior_get_group_memory\",\"arguments\":{\"group_id\":\"../private\"}}")]
    [InlineData("{\"tool\":\"execute_shell\",\"arguments\":{}}")]
    [InlineData("{\"tool\":\"arior_pause_memory\",\"arguments\":{},\"account\":\"other\"}")]
    public void Closed_command_contract_rejects_unknown_parameters_before_reading_any_snapshot(string json)
    {
        var source = new SyntheticSource { Snapshot = Snapshot() };
        var result = new MemoryControlRouter(source, "test").Handle(JsonNode.Parse(json)!.AsObject());
        Assert.True(result["isError"]!.GetValue<bool>());
        Assert.Equal(0, source.SnapshotsRead);
        Assert.Equal(0, source.Retries);
        Assert.Equal(0, source.Pauses);
    }

    [Fact]
    public void Retry_returns_while_model_is_pending_and_later_reports_completion_without_running_it_twice()
    {
        var pending = new TaskCompletionSource();
        var source = new SyntheticSource { Snapshot = Snapshot(), RetryTask = pending.Task };
        var router = new MemoryControlRouter(source, "test");
        var accepted = Data(router.Handle(Request("arior_retry_failed_recent_week")));
        Assert.True(accepted["accepted"]!.GetValue<bool>());
        Assert.False(pending.Task.IsCompleted);
        Assert.Equal("running", accepted["status"]!["last_control_command"]!["state"]!.GetValue<string>());
        var duplicate = Data(router.Handle(Request("arior_retry_failed_recent_week")));
        Assert.False(duplicate["accepted"]!.GetValue<bool>());
        Assert.Equal(1, source.Retries);
        pending.SetResult();
        Assert.Equal("completed", Data(router.Handle(Request("arior_status")))["last_control_command"]!["state"]!.GetValue<string>());
    }

    [Fact]
    public void Already_completed_action_is_observed_before_acceptance_is_returned()
    {
        var source = new SyntheticSource { Snapshot = Snapshot(), RetryTask = Task.CompletedTask };
        var accepted = Data(new MemoryControlRouter(source, "test").Handle(Request("arior_retry_failed_recent_week")));
        Assert.True(accepted["accepted"]!.GetValue<bool>());
        var command = accepted["status"]!["last_control_command"]!;
        Assert.Equal("completed", command["state"]!.GetValue<string>());
        Assert.NotNull(command["completed_at_utc"]);
        Assert.Equal(1, source.Retries);
    }

    [Theory]
    [InlineData("completed")]
    [InlineData("failed")]
    [InlineData("cancelled")]
    public void Completion_during_acceptance_reports_the_terminal_state_and_never_restarts_the_action(string terminalState)
    {
        var pending = new TaskCompletionSource();
        var source = new SyntheticSource
        {
            Snapshot = Snapshot(), RetryTask = pending.Task,
            SnapshotRead = count =>
            {
                if (count != 2) return;
                // Finish while the accepted response captures its status, without timing sleeps
                // or a real model call. The command observer must already cover every outcome.
                if (terminalState == "failed") pending.SetException(new InvalidOperationException("synthetic private error"));
                else if (terminalState == "cancelled") pending.SetCanceled();
                else pending.SetResult();
            }
        };
        var router = new MemoryControlRouter(source, "test");
        var accepted = Data(router.Handle(Request("arior_retry_failed_recent_week")));
        Assert.True(accepted["accepted"]!.GetValue<bool>());
        var command = accepted["status"]!["last_control_command"]!;
        Assert.Equal(terminalState, command["state"]!.GetValue<string>());
        Assert.NotNull(command["completed_at_utc"]);
        var subsequent = Data(router.Handle(Request("arior_status")));
        Assert.Equal(terminalState, subsequent["last_control_command"]!["state"]!.GetValue<string>());
        Assert.DoesNotContain("synthetic private error", subsequent.ToJsonString());
        Assert.Equal(1, source.Retries);
    }

    [Fact]
    public void Pause_does_not_wait_for_shutdown_and_async_failures_are_observed_without_leaking_exception_details()
    {
        var pending = new TaskCompletionSource();
        var source = new SyntheticSource { Snapshot = Snapshot() with { IsBuildingGroupBackgrounds = true }, PauseTask = pending.Task };
        var router = new MemoryControlRouter(source, "test");
        Assert.True(Data(router.Handle(Request("arior_pause_memory")))["accepted"]!.GetValue<bool>());
        Assert.Equal(1, source.Pauses);
        Assert.False(pending.Task.IsCompleted);
        pending.SetException(new InvalidOperationException("fake secret and private file path"));
        var status = Data(router.Handle(Request("arior_status")));
        Assert.Equal("failed", status["last_control_command"]!["state"]!.GetValue<string>());
        Assert.DoesNotContain("fake secret", status.ToJsonString());
    }

    [Fact]
    public void Oversize_saved_memory_is_rejected_as_a_whole_instead_of_silently_truncating_confirmed_text()
    {
        var source = new SyntheticSource { Snapshot = Snapshot() with
        {
            GroupMemoryRevisions = new Dictionary<string, AcademicGroupMemoryRevision>
                { ["1001"] = new("1001", new string('x', 1_100_000), "v1", Time) }
        } };
        var result = new MemoryControlRouter(source, "test").Handle(Request("arior_get_group_memory", "1001"));
        AssertError(result, "response_too_large");
        Assert.DoesNotContain("xxxxxxxx", result.ToJsonString());
    }

    [Fact]
    public async Task Request_expiring_during_snapshot_read_cannot_start_a_retry_or_clear_rules()
    {
        foreach (var tool in new[] { "arior_retry_failed_recent_week", "arior_reset_review_rule_learning" })
        {
            using var deadline = new CancellationTokenSource();
            var source = new SyntheticSource { Snapshot = Snapshot(), SnapshotRead = _ => deadline.Cancel() };
            var router = new MemoryControlRouter(source, "test");
            AssertError(await router.HandleAsync(Request(tool), deadline.Token), "operation_cancelled");
            Assert.Equal(1, source.SnapshotsRead);
            Assert.Equal(0, source.Retries);
            Assert.Equal(0, source.RuleResets);
        }
    }

    [Theory]
    [InlineData("client-timeout")]
    [InlineData("client-cancel")]
    [InlineData("server-deadline")]
    [InlineData("legacy-disconnect")]
    public async Task Pipe_abandonment_cancels_a_command_waiting_for_its_write_lock(string scenario)
    {
        using var watchdog = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var release = new ManualResetEventSlim();
        using var caller = new CancellationTokenSource();
        var admission = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var ready = new TaskCompletionSource<Dispatcher>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() => { ready.SetResult(Dispatcher.CurrentDispatcher); Dispatcher.Run(); }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        var dispatcher = await ready.Task.WaitAsync(watchdog.Token);
        var source = new SyntheticSource
        {
            Snapshot = Snapshot() with { IsBuildingGroupBackgrounds = true },
            BeforePause = token =>
            {
                using var registration = token.Register(() => cancelled.TrySetResult());
                admission.SetResult(token);
                release.Wait(watchdog.Token);
            }
        };
        var name = "arior-control-v1-" + Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();
        var service = new MemoryControlService(source, dispatcher, "synthetic", (_, _, _) =>
            throw new InvalidOperationException(), pipeName: name);
        try
        {
            if (scenario is "server-deadline" or "legacy-disconnect")
            {
                using var peer = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                await peer.ConnectAsync(watchdog.Token);
                var request = Request("arior_pause_memory");
                if (scenario == "server-deadline")
                    request[AriorControlProtocol.DeadlineField] = DateTimeOffset.UtcNow.AddSeconds(2).UtcTicks;
                await AriorControlProtocol.WriteLineAsync(peer, request, AriorControlProtocol.MaximumRequestBytes, watchdog.Token);
                await admission.Task.WaitAsync(watchdog.Token);
                if (scenario == "legacy-disconnect") peer.Dispose();
                else
                {
                    // Keep the peer connected. Only the transmitted deadline can terminate this request early.
                    var response = await AriorControlProtocol.ReadLineAsync(peer, AriorControlProtocol.MaximumResponseBytes, watchdog.Token);
                    AssertError(Assert.IsType<JsonObject>(response), "arior_timeout");
                }
            }
            else
            {
                var timeout = TimeSpan.FromSeconds(scenario == "client-timeout" ? 2 : 10);
                var client = new AriorControlPipeClient(name, requestTimeout: timeout);
                var call = client.CallAsync("arior_pause_memory", JsonSerializer.SerializeToElement(new { }), caller.Token).AsTask();
                await admission.Task.WaitAsync(watchdog.Token);
                if (scenario == "client-cancel")
                {
                    caller.Cancel();
                    await Assert.ThrowsAnyAsync<OperationCanceledException>(() => call);
                }
                else AssertError(await call.WaitAsync(watchdog.Token), "arior_timeout");
            }
            // This must arrive well before the server's ten-second fallback, while the write is still blocked.
            await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(3), watchdog.Token);
            release.Set();
            await dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle, watchdog.Token);
            Assert.Equal(0, source.Pauses);

            // Reconnect with the original two-field frame. Healthy legacy clients still receive normal replies.
            using var legacy = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            await legacy.ConnectAsync(watchdog.Token);
            await AriorControlProtocol.WriteLineAsync(legacy, Request("arior_status"), AriorControlProtocol.MaximumRequestBytes, watchdog.Token);
            var status = await AriorControlProtocol.ReadLineAsync(legacy, AriorControlProtocol.MaximumResponseBytes, watchdog.Token);
            Assert.Equal("synthetic", Data(Assert.IsType<JsonObject>(status))["version"]!.GetValue<string>());
        }
        finally
        {
            release.Set();
            await service.DisposeAsync();
            dispatcher.BeginInvokeShutdown(DispatcherPriority.Normal);
            Assert.True(thread.Join(TimeSpan.FromSeconds(5)));
        }
    }

    [Fact]
    public async Task Rule_reset_reports_verified_zero_counts_without_modifying_group_memory_or_starting_group_jobs()
    {
        var source = new SyntheticSource { Snapshot = Snapshot() };
        var router = new MemoryControlRouter(source, "test");
        var before = Data(router.Handle(Request("arior_get_group_memory", "1001"))).ToJsonString();

        var result = Data(await router.HandleAsync(Request("arior_reset_review_rule_learning")));

        Assert.True(result["cleared"]!.GetValue<bool>());
        Assert.Equal("current_account_review_rule_learning", result["scope"]!.GetValue<string>());
        Assert.False(result["group_backgrounds_reset"]!.GetValue<bool>());
        AssertResetCounts(result["verification"]!, 0, 0, 0);
        Assert.Equal(1, source.RuleResets);
        Assert.Equal(0, source.Retries);
        Assert.Equal(0, source.Pauses);
        Assert.Equal(before, Data(router.Handle(Request("arior_get_group_memory", "1001"))).ToJsonString());
        var command = Data(router.Handle(Request("arior_status")))["last_control_command"]!;
        Assert.Equal("completed", command["state"]!.GetValue<string>());
        Assert.Equal(result["command_id"]!.GetValue<string>(), command["id"]!.GetValue<string>());
        AssertResetCounts(command["verification"]!, 0, 0, 0);
    }

    [Fact]
    public async Task Rule_reset_leaves_dispatcher_available_and_rejects_duplicate_until_the_local_reset_finishes()
    {
        var pending = new TaskCompletionSource<AcademicReviewRuleLearningResetResult>();
        var source = new SyntheticSource { Snapshot = Snapshot(), RuleResetTask = pending.Task };
        var router = new MemoryControlRouter(source, "test");

        var reset = router.HandleAsync(Request("arior_reset_review_rule_learning"));

        Assert.False(reset.IsCompleted);
        // The account check reads its snapshot on the thread pool; the command is registered right after that read.
        using (var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3)))
            while (Data(router.Handle(Request("arior_status")))["last_control_command"]?["state"]?.GetValue<string>() != "running")
                await Task.Delay(10, timeout.Token);
        Assert.Equal("running", Data(router.Handle(Request("arior_status")))["last_control_command"]!["state"]!.GetValue<string>());
        AssertError(await router.HandleAsync(Request("arior_reset_review_rule_learning")), "reset_in_progress");
        Assert.Equal(1, source.RuleResets);
        pending.SetResult(new(0, 0, 0));
        Assert.True(Data(await reset)["cleared"]!.GetValue<bool>());
        Assert.Equal("completed", Data(router.Handle(Request("arior_status")))["last_control_command"]!["state"]!.GetValue<string>());
    }

    [Fact]
    public async Task Rule_reset_refuses_disconnected_account_without_calling_the_source()
    {
        var source = new SyntheticSource { Snapshot = Snapshot() with { Workflow = null } };
        var result = await new MemoryControlRouter(source, "test").HandleAsync(Request("arior_reset_review_rule_learning"));
        AssertError(result, "not_connected");
        Assert.Equal(0, source.RuleResets);
    }

    [Theory]
    [InlineData("{\"tool\":\"arior_reset_review_rule_learning\",\"arguments\":{\"account\":\"other\"}}")]
    [InlineData("{\"tool\":\"arior_reset_review_rule_learning\",\"arguments\":{\"clear_group_backgrounds\":true}}")]
    [InlineData("{\"tool\":\"arior_reset_review_rule_learning\",\"arguments\":{},\"path\":\"private\"}")]
    public async Task Rule_reset_rejects_scope_overrides_before_reading_or_mutating_any_account(string json)
    {
        var source = new SyntheticSource { Snapshot = Snapshot() };
        var result = await new MemoryControlRouter(source, "test").HandleAsync(JsonNode.Parse(json)!.AsObject());
        Assert.True(result["isError"]!.GetValue<bool>());
        Assert.Equal(0, source.SnapshotsRead);
        Assert.Equal(0, source.RuleResets);
    }

    [Fact]
    public async Task Rule_reset_safety_refusal_does_not_claim_success_or_expose_internal_error_text()
    {
        var source = new SyntheticSource
        {
            Snapshot = Snapshot(),
            RuleResetTask = Task.FromException<AcademicReviewRuleLearningResetResult>(
                new InvalidOperationException("private account path and learner details"))
        };
        var router = new MemoryControlRouter(source, "test");
        var result = await router.HandleAsync(Request("arior_reset_review_rule_learning"));
        AssertError(result, "reset_unavailable");
        Assert.Null(result["structuredContent"]!["cleared"]);
        var command = Data(router.Handle(Request("arior_status")))["last_control_command"]!;
        Assert.Equal("failed", command["state"]!.GetValue<string>());
        Assert.Null(command["verification"]);
        Assert.DoesNotContain("private account", result.ToJsonString());
        Assert.DoesNotContain("private account", command.ToJsonString());
    }

    [Fact]
    public async Task Rule_reset_retains_failed_verification_for_status_and_never_claims_remaining_records_were_cleared()
    {
        var source = new SyntheticSource
        {
            Snapshot = Snapshot(), RuleResetTask = Task.FromResult(new AcademicReviewRuleLearningResetResult(1, 2, 3))
        };
        var router = new MemoryControlRouter(source, "test");
        var result = await router.HandleAsync(Request("arior_reset_review_rule_learning"));
        AssertError(result, "reset_verification_failed");
        Assert.Null(result["structuredContent"]!["cleared"]);
        var command = Data(router.Handle(Request("arior_status")))["last_control_command"]!;
        Assert.Equal("failed", command["state"]!.GetValue<string>());
        AssertResetCounts(command["verification"]!, 1, 2, 3);
    }

    private static void AssertResetCounts(JsonNode verification, int rules, int pending, int recent)
    {
        Assert.Equal(rules, verification["remaining_rules"]!.GetValue<int>());
        Assert.Equal(pending, verification["remaining_pending_records"]!.GetValue<int>());
        Assert.Equal(recent, verification["remaining_recent_records"]!.GetValue<int>());
    }

    [Fact]
    public async Task Group_backfill_control_reports_only_the_exact_visible_job_receipt()
    {
        var source = new SyntheticSource { Snapshot = Snapshot() };
        var pending = new TaskCompletionSource<GroupBackfillControlResult>();
        var received = new List<ArchiveRequestedInterval>();
        var router = new MemoryControlRouter(source, "test", (window, _, _) => { received.Add(window); return pending.Task; });
        JsonObject Retry(string key) => router.Handle(new JsonObject
        {
            ["tool"] = "arior_retry_group_backfill", ["arguments"] = new JsonObject
            {
                ["group_id"] = key, ["start_utc"] = "2026-11-13T07:23:09.9808345+00:00", ["end_utc"] = "2026-11-14T07:23:09.9808345Z"
            }
        });

        AssertError(Retry("9999"), "group_unavailable");
        Assert.Empty(received);
        var first = Data(Retry("1001"));
        Assert.True(first["accepted"]!.GetValue<bool>());
        Assert.Equal("already_running", Data(Retry("2002"))["reason"]!.GetValue<string>());
        var window = Assert.Single(received);
        Assert.Equal("1001", window.ScopeKey);
        Assert.Equal(9808345, window.StartUtc.Ticks % TimeSpan.TicksPerSecond);
        Assert.Equal(TimeSpan.FromDays(1), window.EndUtc - window.StartUtc);
        pending.SetResult(new("completed", 400, Time));
        var job = Data(router.Handle(Request("arior_status")))["last_group_backfill"]!;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        while (job["state"]!.GetValue<string>() == "running")
        {
            await Task.Delay(10, timeout.Token);
            job = Data(router.Handle(Request("arior_status")))["last_group_backfill"]!;
        }
        Assert.Equal(first["command_id"]!.GetValue<string>(), job["command_id"]!.GetValue<string>());
        Assert.Equal("completed", job["state"]!.GetValue<string>());
        Assert.Equal(400, job["archived_messages"]!.GetValue<long>());
        Assert.Equal(Time, job["receipt_observed_at_utc"]!.GetValue<DateTimeOffset>());
        source.Snapshot = source.Snapshot with { AllVisibleGroups = [] };
        Assert.Null(Data(router.Handle(Request("arior_status")))["last_group_backfill"]);
    }

    [Fact]
    public void Backfill_issue_list_returns_exact_retryable_windows_of_visible_groups_only()
    {
        var source = new SyntheticSource { Snapshot = Snapshot() };
        IReadOnlyCollection<string>? asked = null;
        var router = new MemoryControlRouter(source, "test", listBackfillIssues: groups =>
        {
            asked = groups;
            return
            [
                new("1001", Time.AddDays(-2), Time.AddDays(-1), QqAiAssistant.Platform.Windows.Storage.ArchiveTimelineReceiptState.Paused,
                    QqAiAssistant.Platform.Windows.Storage.ArchiveTimelineReason.SourceNoHistoryAnchor, Time),
                new("9999", Time.AddDays(-2), Time, QqAiAssistant.Platform.Windows.Storage.ArchiveTimelineReceiptState.Failed,
                    QqAiAssistant.Platform.Windows.Storage.ArchiveTimelineReason.SourceTimeout, Time)
            ];
        });

        var data = Data(router.Handle(Request("arior_list_backfill_issues")));

        Assert.Equal(["1001", "2002"], asked!.Order());
        var issue = Assert.Single(data["issues"]!.AsArray())!.AsObject();
        Assert.Equal("1001", issue["group_id"]!.GetValue<string>());
        Assert.Equal(Time.AddDays(-2), issue["start_utc"]!.GetValue<DateTimeOffset>());
        Assert.Equal(Time.AddDays(-1), issue["end_utc"]!.GetValue<DateTimeOffset>());
        Assert.Equal("paused", issue["state"]!.GetValue<string>());
        Assert.Equal("SourceNoHistoryAnchor", issue["reason"]!.GetValue<string>());
        Assert.DoesNotContain("9999", data.ToJsonString());
        AssertError(router.Handle(new JsonObject { ["tool"] = "arior_list_backfill_issues", ["arguments"] = new JsonObject { ["group_id"] = "1001" } }),
            "invalid_arguments");
    }

    [Fact]
    public async Task Single_item_recheck_requires_authorized_visible_source_and_reports_verified_result_without_moving_it()
    {
        const string id = "01abcdef01abcdef01abcdef01abcdef";
        var card = new AcademicItem(id, new("活动报名", AcademicItemKind.Task, "合成依据"),
            AcademicItemStatus.Review, [new("a", "1001", "测试学业群", Time)])
            { Disposition = AcademicItemDisposition.Read, Participation = AcademicParticipationDecision.Participating };
        var workflow = Snapshot().Workflow! with { Enabled = true, GroupIds = ["1001"], Items = [card] };
        var finished = new TaskCompletionSource<AcademicItemRecheckResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var source = new SyntheticSource
        {
            Snapshot = Snapshot() with { Workflow = workflow },
            Recheck = itemId => { started.SetResult(itemId); return finished.Task; }
        };
        var router = new MemoryControlRouter(source, "test");
        JsonObject Submit() => Data(router.Handle(new JsonObject { ["tool"] = "arior_recheck_academic_item",
            ["arguments"] = new JsonObject { ["item_id"] = id } }));
        source.Snapshot = source.Snapshot with { Workflow = workflow with { GroupIds = [] } };
        Assert.Equal("item_unavailable", Submit()["reason"]!.GetValue<string>());
        source.Snapshot = source.Snapshot with { Workflow = workflow, IsRefreshing = true };
        Assert.Equal("busy", Submit()["reason"]!.GetValue<string>());
        source.Snapshot = source.Snapshot with { IsRefreshing = false };
        var first = Submit();
        Assert.True(first["accepted"]!.GetValue<bool>());
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        Assert.Equal(id, await started.Task.WaitAsync(timeout.Token));
        Assert.Equal("busy", Submit()["reason"]!.GetValue<string>());
        finished.SetResult(new(1, 0, 0, 0));
        JsonNode? receipt;
        do
        {
            await Task.Delay(10, timeout.Token);
            receipt = Data(router.Handle(Request("arior_status")))["last_academic_recheck"];
        } while (receipt!["state"]!.GetValue<string>() == "running");
        Assert.Equal("completed", receipt["state"]!.GetValue<string>());
        Assert.Equal(first["command_id"]!.GetValue<string>(), receipt["command_id"]!.GetValue<string>());
        Assert.Equal(1, receipt["updated"]!.GetValue<int>());
        Assert.DoesNotContain("活动报名", receipt.ToJsonString());
        source.Snapshot = source.Snapshot with { AllVisibleGroups = [] };
        Assert.Null(Data(router.Handle(Request("arior_status")))["last_academic_recheck"]);
        Assert.Equal("item_unavailable", Submit()["reason"]!.GetValue<string>());
    }

    private static JsonObject Request(string tool, string? group = null) => new()
    {
        ["tool"] = tool, ["arguments"] = group is null ? new JsonObject() : new JsonObject { ["group_id"] = group }
    };

    private static JsonObject Data(JsonObject result)
    {
        Assert.False(result["isError"]!.GetValue<bool>(), result.ToJsonString());
        return result["structuredContent"]!.AsObject();
    }

    private static void AssertError(JsonObject result, string code)
    {
        Assert.True(result["isError"]!.GetValue<bool>());
        Assert.Equal(code, result["structuredContent"]!["error_code"]!.GetValue<string>());
    }

    private static AcademicDrawerSnapshot Snapshot() => new(
        new(false, null, [], [], 0, 0, false, false, null, 1), [], "合成测试", false)
    {
        AllVisibleGroups = [new("1001", "测试学业群"), new("2002", "测试活动群")],
        GroupBackgrounds =
        [
            new("1001", "测试学业群", "AI 完整正文", [], [new("m1", "已保存引用", Time)],
                100_000, 100_000, Time.AddMonths(-2), Time, Time, true),
            new("9999", "隐藏群", "隐藏群正文", [], [], 50, 50, Time, Time, Time, true)
        ],
        GroupMemoryRevisions = new Dictionary<string, AcademicGroupMemoryRevision>
            { ["1001"] = new("1001", "用户保存正文", "v1", Time), ["9999"] = new("9999", "隐藏群修订", "vh", Time) },
        GroupMemoryEntries = [new("answer:q1", "1001", "q1", "报名了吗？", "已报名", Time),
            new("answer:hidden", "9999", "hidden", "隐藏群问题", "隐藏群答案", Time)],
        Clarifications = [new("q1", "participation", "activity", "活动", "报名了吗？", "确认参与状态",
            new("m1", "1001", "测试学业群", Time), "已保存引用", AcademicClarificationStatus.Answered, "已报名", Time, Time),
            new("hidden", "participation", "hidden", "隐藏群", "隐藏群问题", "隐藏群原因",
                new("mh", "9999", "隐藏群", Time), "隐藏群引用", AcademicClarificationStatus.Pending, null, Time, Time)],
        GroupBackgroundOutcomes = [new("2002", new("snapshot", 25, 25, 1, false, "run"), new("run", "模型超时")),
            new("9999", new("hidden", 500, 500, 4, false, "run"), new("run", "隐藏群错误"))],
        GroupBackgroundActivity = new(2, "gpt-6-astra", "xhigh", Stopwatch.GetTimestamp())
        {
            Requests = 2, UsageReportedRequests = 1, Usage = new(120, 32, 152),
            ActiveGroups = [new("2002", "测试活动群", "正在整理"), new("9999", "隐藏群", "隐藏群阶段")]
        }
    };

    private sealed class SyntheticSource : IAcademicDrawerSource
    {
        internal required AcademicDrawerSnapshot Snapshot { get; set; }
        internal int SnapshotsRead { get; private set; }
        internal int Retries { get; private set; }
        internal int Pauses { get; private set; }
        internal int RuleResets { get; private set; }
        internal Task RetryTask { get; init; } = Task.CompletedTask;
        internal Func<string, Task<AcademicItemRecheckResult>>? Recheck { get; init; }
        internal Task PauseTask { get; init; } = Task.CompletedTask;
        internal Action<CancellationToken>? BeforePause { get; init; }
        internal Task<AcademicReviewRuleLearningResetResult> RuleResetTask { get; init; } =
            Task.FromResult(new AcademicReviewRuleLearningResetResult(0, 0, 0));
        internal Action<int>? SnapshotRead { get; init; }
        public event Action? Changed { add { } remove { } }
        public AcademicDrawerSnapshot GetSnapshot() { SnapshotsRead++; SnapshotRead?.Invoke(SnapshotsRead); return Snapshot; }
        public Task RetryFailedGroupMemoriesRecentWeekAsync(CancellationToken requestToken = default)
        { Retries++; Snapshot = Snapshot with { IsBuildingGroupBackgrounds = true }; return RetryTask; }
        public Task PauseGroupBackgroundsAsync(CancellationToken requestToken = default)
        {
            BeforePause?.Invoke(requestToken);
            requestToken.ThrowIfCancellationRequested();
            Pauses++;
            return PauseTask;
        }
        public Task<AcademicReviewRuleLearningResetResult> ResetReviewRuleLearningAsync(CancellationToken requestToken = default)
        {
            requestToken.ThrowIfCancellationRequested();
            RuleResets++;
            return RuleResetTask;
        }
        public Task EnableAsync(IReadOnlyList<string> groupIds) => throw new NotSupportedException();
        public Task EnableCommunityAsync(IReadOnlyList<string> groupIds) => throw new NotSupportedException();
        public Task SetPausedAsync(bool paused) => throw new NotSupportedException();
        public Task ImportPreviewAsync() => throw new NotSupportedException();
        public Task RetryAsync() => throw new NotSupportedException();
        public Task RefreshAsync() => throw new NotSupportedException();
        public Task RecheckItemAsync(string itemId) => throw new NotSupportedException();
        public Task<AcademicItemRecheckResult> RecheckSingleItemWhenIdleAsync(string itemId, CancellationToken requestToken = default) => Recheck!(itemId);
        public Task SaveAsync(AcademicDrawerDraft draft) => throw new NotSupportedException();
        public Task SetCompletedAsync(string itemId, bool completed) => throw new NotSupportedException();
        public Task ResolveReviewAsync(string itemId, bool accept) => throw new NotSupportedException();
        public Task OpenEvidenceAsync(AcademicSource evidence) => throw new NotSupportedException();
        public Task<AcademicProfileDiscovery?> DiscoverProfileAsync() => throw new NotSupportedException();
        public Task SaveProfileAsync(AcademicProfile profile) => throw new NotSupportedException();
        public Task KeepItemAsync(string itemId) => throw new NotSupportedException();
    }
}
