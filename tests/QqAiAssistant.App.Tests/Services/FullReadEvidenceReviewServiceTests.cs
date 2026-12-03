using System.Text.Json;
using QqAiAssistant.App.Services;
using QqAiAssistant.App.Services.LocalAi;
using QqAiAssistant.Contracts.Messages;
using QqAiAssistant.Search.Authorization;
using QqAiAssistant.Search.Catalog;

namespace QqAiAssistant.App.Tests.Services;

public sealed class FullReadEvidenceReviewServiceTests
{
    private static readonly DateTimeOffset Start = DateTimeOffset.Parse("2027-02-01T00:00:00Z");
    private const string Model = "gpt-6.1-terra";

    [Fact]
    public async Task AnswerDoesNotReviewAndMakesTheFinishedDraftAvailable()
    {
        var fixture = Create();
        var client = new Client(request => Completed(Draft(request)));
        var service = new FullReadAiService(client, fixture.Planner);
        var prepared = await service.PrepareAsync(fixture.Active.Generation, Model, "总结");

        var result = await service.ExecutePreparedAsync(prepared);

        Assert.Equal(1, result.RequestCount);
        Assert.Equal(0, result.ReviewRequestCount);
        Assert.False(Assert.Single(client.Requests).IsEvidenceReview);
        Assert.DoesNotContain("文字复核", prepared.Preview.Summary, StringComparison.Ordinal);
        Assert.Contains("保留的原有事实", result.Completion.Answer);
        Assert.True(result.ReviewSnapshot!.IsAvailable);
    }

    [Fact]
    public async Task ManualReviewUsesTheSameOriginalsAddsAnOmissionAndReportsItsOwnUsage()
    {
        var fixture = Create();
        var client = new Client(request => request.IsEvidenceReview
            ? Completed(Review(request, add: true), new(60, 30, 90))
            : Completed(Draft(request), new(100, 20, 120)));
        var result = await new FullReadAiService(client, fixture.Planner).AnswerAsync(fixture.Active.Generation, Model,
            "总结", budgetSettings: new AiQuestionBudgetSettings(), reasoningEffort: "medium", workspaceMemory: "用户背景");
        var snapshot = Assert.IsType<FullReadReviewSnapshot>(result.ReviewSnapshot);

        var reviewed = await snapshot.ReviewAsync();

        Assert.Equal(1, reviewed.RequestCount);
        Assert.Equal(1, reviewed.ReviewRequestCount);
        Assert.Equal(1, reviewed.ReviewAddedFindings);
        Assert.Equal(0, reviewed.ReviewReplacedFindings);
        Assert.Equal(0, reviewed.ReviewExcludedFindings);
        Assert.Equal(new AiTokenUsage(60, 30, 90), reviewed.TokenUsage);
        Assert.Equal(90, reviewed.BudgetStatus!.ActualTotalTokens);
        Assert.Equal(1, reviewed.BudgetStatus.StartedRequests);
        Assert.Equal(1, reviewed.BudgetStatus.UsageReportedRequests);
        Assert.Equal(0, reviewed.BudgetStatus.PendingReservationTokens);
        Assert.Equal(2, reviewed.FindingCount);
        Assert.Contains("保留的原有事实", reviewed.Completion.Answer);
        Assert.Contains("补回第二条独立事实", reviewed.Completion.Answer);
        var original = client.Requests[0];
        var review = client.Requests[1];
        Assert.True(review.IsTextOnlyVerification);
        Assert.Equal(AiEvidenceKind.Original, review.EvidenceKind);
        Assert.Equal(original.Evidence.Select(item => (item.MessageId, item.Text)),
            review.Evidence.Select(item => (item.MessageId, item.Text)));
        Assert.Same(original.AppendSession, review.AppendSession);
        Assert.Equal(original.WorkspaceMemory, review.WorkspaceMemory);
        Assert.Equal(original.ReasoningEffort, review.ReasoningEffort);
        Assert.Empty(review.QuoteRepairTargets);
        Assert.Equal("保留的原有事实", Assert.Single(review.ReviewFindings).Text);
        Assert.Equal(1, fixture.Store.Reads);
        Assert.True(snapshot.IsAvailable);
        Assert.Same(reviewed, await snapshot.ReviewAsync());
        Assert.Equal(2, client.Requests.Count);
    }

    [Fact]
    public async Task ConcurrentReviewClicksShareOneCompletedResult()
    {
        var fixture = Create();
        var entered = new TaskCompletionSource<AiRequest>(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource<AiCompletion>(TaskCreationOptions.RunContinuationsAsynchronously);
        var client = new Client(request => Completed(Draft(request)))
        {
            CompleteReviewAsync = request =>
            {
                Assert.True(entered.TrySetResult(request));
                return resume.Task;
            }
        };
        var initial = await new FullReadAiService(client, fixture.Planner).AnswerAsync(fixture.Active.Generation, Model, "总结");
        var snapshot = Assert.IsType<FullReadReviewSnapshot>(initial.ReviewSnapshot);

        var first = snapshot.ReviewAsync();
        var request = await entered.Task;
        var second = snapshot.ReviewAsync();
        Assert.False(snapshot.IsAvailable);
        resume.SetResult(Completed(Review(request)));

        Assert.Same(await first, await second);
        Assert.Single(client.Requests, item => item.IsEvidenceReview);
    }

    [Theory]
    [InlineData("补充条件", true, true)]
    [InlineData("冲突的主题", true, false)]
    [InlineData("补充条件", false, false)]
    public async Task RepeatedPlacementMustHaveTheSameTopicAndCoverEveryFinding(
        string repeatedTopic, bool placeOriginal, bool shouldSucceed)
    {
        var fixture = Create();
        const string newFact = "第2条独立原文";
        var client = new Client(request =>
        {
            if (!request.IsEvidenceReview) return Completed(Draft(request));
            var original = Assert.Single(request.ReviewFindings);
            var source = request.Evidence[1];
            var placements = new List<(string Key, string Topic)> { ("a1", "补充条件") };
            if (placeOriginal) placements.Add((original.Key, "原有事项"));
            placements.Add(("a1", repeatedTopic));
            return Completed(JsonSerializer.Serialize(new
            {
                findings = new[]
                {
                    new
                    {
                        key = "a1",
                        text = newFact,
                        sources = new[] { new { message_id = source.MessageId, quote = source.Text } }
                    }
                },
                exclude = Array.Empty<object>(),
                placements = placements.Select(row => new { key = row.Key, topic = row.Topic })
            }));
        });
        var initial = await new FullReadAiService(client, fixture.Planner).AnswerAsync(fixture.Active.Generation, Model, "总结");
        var snapshot = Assert.IsType<FullReadReviewSnapshot>(initial.ReviewSnapshot);

        if (!shouldSucceed)
        {
            var error = await Assert.ThrowsAsync<LocalAiException>(() => snapshot.ReviewAsync());
            Assert.Equal("full_read_invalid_evidence_review", error.Code);
            Assert.DoesNotContain(newFact, initial.Completion.Answer);
            Assert.True(snapshot.IsAvailable);
            return;
        }

        var reviewed = await snapshot.ReviewAsync();
        Assert.Equal(2, reviewed.FindingCount);
        Assert.Equal(1, reviewed.ReviewAddedFindings);
        Assert.Equal(1, reviewed.ReviewRequestCount);
        Assert.Equal(2, client.Requests.Count);
        var originalId = client.Requests[1].Evidence[0].MessageId;
        var addedId = client.Requests[1].Evidence[1].MessageId;
        Assert.Equal($"## 补充条件\n\n{newFact} [message_id:{addedId}]\n\n## 原有事项\n\n保留的原有事实 [message_id:{originalId}]",
            reviewed.Completion.Answer);
        Assert.Equal([addedId, originalId], reviewed.SourceEvidence!.Select(source => source.MessageId));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReviewRebuildsTheOverviewAndCompleteLedgerOrFallsBackToOnlyTheLedger(bool invalidOverviewAfterReview)
    {
        var fixture = Create();
        var arrangements = 0;
        var client = new Client(request =>
        {
            if (request.FullReadResponse == FullReadResponseKind.Arrangement)
            {
                Assert.True(request.IncludeFullReadOverview);
                var ids = request.Evidence.Select(item => item.MessageId["full_read_finding_".Length..]).ToArray();
                var summary = ++arrangements == 1 ? "初稿总览" : "复核后总览";
                return Completed(JsonSerializer.Serialize(new
                {
                    sections = new[] { new { title = "同名主题", finding_ids = ids } },
                    overview = new[]
                    {
                        new { text = summary, finding_ids = arrangements > 1 && invalidOverviewAfterReview ? ["unknown"] : ids }
                    }
                }));
            }

            var originals = request.Evidence.Where(item => !item.IsReadOnlyOverlapContext).ToArray();
            if (originals.Length > 1)
                return new("{}", AiCompletionStatus.Incomplete, "length") { Usage = new(20, 10, 30) };
            var source = Assert.Single(originals);
            if (!request.IsEvidenceReview)
                return Completed(Draft(request with { Evidence = originals }, findingCount: 6));
            return Completed(JsonSerializer.Serialize(new
            {
                findings = new[]
                {
                    new
                    {
                        key = "a1",
                        text = $"补充：{source.Text}",
                        sources = new[] { new { message_id = source.MessageId, quote = source.Text } }
                    }
                },
                exclude = Array.Empty<object>(),
                placements = request.ReviewFindings.Select(item => new { key = item.Key, topic = "同名主题" })
                    .Append(new { key = "a1", topic = "同名主题" }).ToArray()
            }));
        });

        var initial = await new FullReadAiService(client, fixture.Planner).AnswerAsync(fixture.Active.Generation, Model, "总结");
        var reviewed = await initial.ReviewSnapshot!.ReviewAsync();

        Assert.Equal(2, initial.ProcessedMessages);
        Assert.Equal(2, initial.OriginalReadParts);
        Assert.Equal(12, initial.AnswerDraft!.Findings.Count);
        Assert.Equal(2, arrangements);
        Assert.Equal(14, reviewed.FindingCount);
        Assert.Equal(2, reviewed.ReviewAddedFindings);
        Assert.Equal(2, reviewed.ReviewRequestCount);
        Assert.Equal(3, reviewed.RequestCount);
        Assert.Equal(3, client.Requests.Count(FullReadReviewTestReply.IsExtraction));
        Assert.DoesNotContain("初稿总览", reviewed.Completion.Answer);
        Assert.Contains("补充：第1条独立原文。", reviewed.Completion.Answer);
        Assert.Contains("补充：第2条独立原文。", reviewed.Completion.Answer);
        if (invalidOverviewAfterReview)
        {
            Assert.Null(reviewed.AnswerDraft);
            Assert.DoesNotContain("综合总览", reviewed.Completion.Answer);
        }
        else
        {
            Assert.Equal(14, reviewed.AnswerDraft!.Findings.Count);
            Assert.Equal("复核后总览", Assert.Single(reviewed.AnswerDraft.Overview).Text);
            Assert.Contains("综合总览", reviewed.Completion.Answer);
        }
    }

    [Theory]
    [InlineData("malformed", "full_read_invalid_evidence_review")]
    [InlineData("quote", "full_read_invalid_findings")]
    [InlineData("length", "full_read_review_window_limit")]
    [InlineData("incomplete", "full_read_incomplete")]
    public async Task FailedReviewPreservesTheAnswerAndCanBeRetried(string kind, string code)
    {
        var fixture = Create();
        var fail = true;
        var client = new Client(request => !request.IsEvidenceReview ? Completed(Draft(request)) : !fail
            ? Completed(Review(request))
            : kind switch
            {
                "malformed" => Completed("{\"findings\":[],\"exclude\":[],\"placements\":[]}"),
                "quote" => Completed(Review(request, add: true, invalidQuote: true)),
                "length" => new("{}", AiCompletionStatus.Incomplete, "length") { Usage = new(20, 10, 30) },
                "incomplete" => new("{}", AiCompletionStatus.Incomplete, "error") { Usage = new(20, 10, 30) },
                _ => throw new InvalidOperationException()
            });
        var original = await new FullReadAiService(client, fixture.Planner).AnswerAsync(fixture.Active.Generation, Model, "总结");
        var snapshot = Assert.IsType<FullReadReviewSnapshot>(original.ReviewSnapshot);

        var failure = await Assert.ThrowsAsync<LocalAiException>(() => snapshot.ReviewAsync());

        Assert.Equal(code, failure.Code);
        Assert.Equal(2, client.Requests.Count);
        Assert.True(snapshot.IsAvailable);
        Assert.Contains("保留的原有事实", original.Completion.Answer);
        Assert.DoesNotContain(client.Requests, request => request.IsQuoteRepair);

        fail = false;
        var reviewed = await snapshot.ReviewAsync();
        Assert.Equal(original.Completion.Answer, reviewed.Completion.Answer);
        Assert.Single(client.Requests, FullReadReviewTestReply.IsExtraction);
    }

    [Fact]
    public async Task ScopeRevocationBeforeReviewPreventsTransmission()
    {
        var fixture = Create();
        var client = new Client(request => Completed(Draft(request)));
        var original = await new FullReadAiService(client, fixture.Planner).AnswerAsync(fixture.Active.Generation, Model, "总结");
        var snapshot = Assert.IsType<FullReadReviewSnapshot>(original.ReviewSnapshot);

        fixture.Manager.Revoke();

        Assert.False(snapshot.IsAvailable);
        var error = await Assert.ThrowsAsync<LocalAiException>(() => snapshot.ReviewAsync());
        Assert.Equal("full_read_review_scope_revoked", error.Code);
        Assert.Single(client.Requests);
    }

    [Fact]
    public async Task CancellationDuringReviewIgnoresLateProviderResponse()
    {
        var fixture = Create();
        using var cancellation = new CancellationTokenSource();
        var client = new Client(request =>
        {
            if (!request.IsEvidenceReview) return Completed(Draft(request));
            cancellation.Cancel();
            return Completed(Review(request));
        });
        var original = await new FullReadAiService(client, fixture.Planner).AnswerAsync(fixture.Active.Generation, Model, "总结");
        var snapshot = Assert.IsType<FullReadReviewSnapshot>(original.ReviewSnapshot);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => snapshot.ReviewAsync(cancellation.Token));

        Assert.Equal(2, client.Requests.Count);
        Assert.True(snapshot.IsAvailable);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReviewLimitSplitsOnlyDraftFindingsAndKeepsTheOriginalEvidence(bool limitReportedByModel)
    {
        var fixture = Create();
        var client = new Client(request =>
        {
            if (!request.IsEvidenceReview) return Completed(Draft(request, findingCount: 4));
            if (limitReportedByModel && request.ReviewFindings.Count > 1)
                return new("{}", AiCompletionStatus.Incomplete, "length") { Usage = new(20, 10, 30) };
            return Completed(Review(request, add: true));
        })
        { Size = request => !limitReportedByModel && request.ReviewFindings.Count > 1 ? 2_000_000 : 100, Limit = 900_000 };
        var original = await new FullReadAiService(client, fixture.Planner).AnswerAsync(fixture.Active.Generation, Model, "总结");
        var snapshot = Assert.IsType<FullReadReviewSnapshot>(original.ReviewSnapshot);

        var reviewed = await snapshot.ReviewAsync();

        var extraction = Assert.Single(client.Requests, FullReadReviewTestReply.IsExtraction);
        var sentReviews = client.Requests.Where(request => request.IsEvidenceReview).ToArray();
        Assert.Equal(limitReportedByModel ? 7 : 4, sentReviews.Length);
        Assert.Equal(sentReviews.Length, reviewed.ReviewRequestCount);
        Assert.All(sentReviews, request =>
        {
            Assert.Equal(extraction.Evidence.Select(item => (item.MessageId, item.Text)),
                request.Evidence.Select(item => (item.MessageId, item.Text)));
            Assert.Same(extraction.AppendSession, request.AppendSession);
        });
        Assert.Equal(4, sentReviews.Where(request => request.ReviewFindings.Count == 1)
            .Select(request => Assert.Single(request.ReviewFindings).Key).Distinct().Count());
        Assert.Equal(1, reviewed.ReviewAddedFindings);
        Assert.Equal(5, reviewed.FindingCount);
        Assert.Equal(1, fixture.Store.Reads);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CachedPrefixRejectedBeforeDispatchRetriesTheSameDraftOnceWithTheOriginalEvidence(bool meterUsage)
    {
        var fixture = Create();
        var client = new Client(request =>
        {
            if (!request.IsEvidenceReview)
            {
                request.AppendSession!.RecordCompletedTurn("system", "query", "draft", null);
                return Completed(Draft(request));
            }
            if (request.AppendSession is { HasPriorTurns: true })
                throw new LocalAiException("input_too_large", "cached history exceeded the local window")
                    { RejectedBeforeDispatch = true };
            return Completed(Review(request, add: true));
        });
        var initial = await new FullReadAiService(client, fixture.Planner).AnswerAsync(fixture.Active.Generation, Model, "总结",
            budgetSettings: meterUsage ? new AiQuestionBudgetSettings() : null);

        var reviewed = await initial.ReviewSnapshot!.ReviewAsync();

        var extraction = Assert.Single(client.Requests, FullReadReviewTestReply.IsExtraction);
        var calls = client.Requests.Where(request => request.IsEvidenceReview).ToArray();
        Assert.Equal(2, calls.Length);
        Assert.Same(extraction.AppendSession, calls[0].AppendSession);
        Assert.Null(calls[1].AppendSession);
        Assert.Equal(calls[0].Evidence, calls[1].Evidence);
        Assert.Equal(calls[0].ReviewFindings.Select(finding => (finding.Key, finding.Text)),
            calls[1].ReviewFindings.Select(finding => (finding.Key, finding.Text)));
        Assert.Equal(1, reviewed.RequestCount);
        Assert.Equal(1, reviewed.ReviewAddedFindings);
        if (meterUsage)
        {
            Assert.Equal(1, reviewed.BudgetStatus!.StartedRequests);
            Assert.Equal(1, reviewed.BudgetStatus.UsageReportedRequests);
            Assert.Equal(15, reviewed.BudgetStatus.ActualTotalTokens);
            Assert.False(reviewed.BudgetStatus.HasUncertainUsage);
        }
        Assert.Equal(1, fixture.Store.Reads);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ConfirmedPreDispatchRejectionCanRetryWithinProtectedBudget(bool retryWithoutCache)
    {
        var fixture = Create();
        var delivered = new List<AiRequest>();
        var client = new Client(request =>
        {
            if (!request.IsEvidenceReview)
            {
                if (retryWithoutCache)
                    request.AppendSession!.RecordCompletedTurn("system", "query", "draft", null);
                return Completed(Draft(request, findingCount: 2));
            }
            if (retryWithoutCache ? request.AppendSession?.HasPriorTurns == true : request.ReviewFindings.Count > 1)
                throw new LocalAiException("input_too_large", "Rejected before model dispatch")
                {
                    RejectedBeforeDispatch = true
                };
            delivered.Add(request);
            return Completed(Review(request));
        })
        { Size = _ => 100 };
        var initial = await new FullReadAiService(client, fixture.Planner).AnswerAsync(fixture.Active.Generation, Model, "总结",
            budgetSettings: new AiQuestionBudgetSettings(10_000, 1));

        var result = await initial.ReviewSnapshot!.ReviewAsync();

        Assert.Single(client.Requests, FullReadReviewTestReply.IsExtraction);
        Assert.Equal(retryWithoutCache ? 1 : 2, delivered.Count);
        Assert.Equal(delivered.Count, result.RequestCount);
        Assert.Equal(delivered.Count, result.ReviewRequestCount);
        Assert.Equal(delivered.Count, result.BudgetStatus!.StartedRequests);
        Assert.Equal(delivered.Count * 15, result.BudgetStatus.ActualTotalTokens);
        Assert.False(result.BudgetStatus.HasUncertainUsage);
        Assert.Equal(0, result.BudgetStatus.PendingReservationTokens);
        if (retryWithoutCache)
        {
            Assert.Null(Assert.Single(delivered).AppendSession);
            Assert.Equal(2, Assert.Single(delivered).ReviewFindings.Count);
        }
        else Assert.All(delivered, request => Assert.Single(request.ReviewFindings));
    }

    [Fact]
    public async Task FreshReviewStillChecksTheProtectedBudgetAfterAnUndispatchedAttempt()
    {
        var fixture = Create();
        var client = new Client(request =>
        {
            if (!request.IsEvidenceReview)
            {
                request.AppendSession!.RecordCompletedTurn("system", "query", "draft", null);
                return Completed(Draft(request));
            }

            Assert.NotNull(request.AppendSession);
            throw new LocalAiException("input_too_large", "Rejected before model dispatch")
            {
                RejectedBeforeDispatch = true
            };
        })
        { Size = request => request.IsEvidenceReview && request.AppendSession is null ? 2_000 : 100 };
        var initial = await new FullReadAiService(client, fixture.Planner).AnswerAsync(fixture.Active.Generation, Model, "总结",
            budgetSettings: new AiQuestionBudgetSettings(10_000, 1));

        var error = await Assert.ThrowsAsync<AiQuestionBudgetException>(() => initial.ReviewSnapshot!.ReviewAsync());

        Assert.Single(client.Requests, request => request.IsEvidenceReview);
        Assert.Equal("full_read_token_budget_exceeded", error.Code);
        Assert.Equal(0, error.BudgetStatus.StartedRequests);
        Assert.Equal(0, error.BudgetStatus.PendingReservationTokens);
        Assert.False(error.BudgetStatus.HasUncertainUsage);
        Assert.True(error.BudgetStatus.LastRequestedReservationTokens > error.BudgetStatus.RemainingTokens);
    }

    [Theory]
    [InlineData("input_too_large", 0L, "full_read_input_too_large")]
    [InlineData("response_too_large", 0L, "full_read_output_limit")]
    [InlineData("input_too_large", 10_000L, "full_read_input_too_large")]
    [InlineData("response_too_large", 10_000L, "full_read_output_limit")]
    public async Task SentRequestWithUnknownUsageDoesNotRetryOrReleaseProtectedBudget(string providerCode, long tokenLimit,
        string expectedFailure)
    {
        var fixture = Create();
        var client = new Client(request =>
        {
            if (request.IsEvidenceReview)
                throw new LocalAiException(providerCode, "The dispatched request returned no usage");
            request.AppendSession!.RecordCompletedTurn("system", "query", "draft", null);
            return Completed(Draft(request, findingCount: 2));
        })
        { Size = _ => 100 };
        var initial = await new FullReadAiService(client, fixture.Planner).AnswerAsync(fixture.Active.Generation, Model, "总结",
            budgetSettings: new AiQuestionBudgetSettings(tokenLimit, 1));

        var error = await Assert.ThrowsAsync<AiQuestionBudgetException>(() => initial.ReviewSnapshot!.ReviewAsync());

        Assert.Equal(expectedFailure, error.Code);
        Assert.Single(client.Requests, FullReadReviewTestReply.IsExtraction);
        Assert.Single(client.Requests, request => request.IsEvidenceReview);
        Assert.Equal(1, error.BudgetStatus.StartedRequests);
        Assert.Equal(0, error.BudgetStatus.ActualTotalTokens);
        Assert.True(error.BudgetStatus.HasUncertainUsage);
        Assert.Equal(0, error.BudgetStatus.PendingReservationTokens);
        Assert.True(initial.ReviewSnapshot!.IsAvailable);
        Assert.Equal(2, initial.FindingCount);
    }

    [Fact]
    public async Task CompletedReviewCanBeRecoveredWithoutSendingAgainWhileItsScopeRemainsActive()
    {
        var fixture = Create();
        var client = new Client(request => Completed(request.IsEvidenceReview ? Review(request) : Draft(request)));
        var initial = await new FullReadAiService(client, fixture.Planner).AnswerAsync(fixture.Active.Generation, Model, "总结");
        var snapshot = Assert.IsType<FullReadReviewSnapshot>(initial.ReviewSnapshot);
        var checkedAnswer = await snapshot.ReviewAsync();
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => snapshot.ReviewAsync(cancellation.Token));
        Assert.True(snapshot.IsScopeActive);
        Assert.True(snapshot.IsAvailable);
        Assert.Same(checkedAnswer, await snapshot.ReviewAsync());

        fixture.Manager.Revoke();

        Assert.False(snapshot.IsScopeActive);
        Assert.False(snapshot.IsAvailable);
        var failure = await Assert.ThrowsAsync<LocalAiException>(() => snapshot.ReviewAsync());
        Assert.Equal("full_read_review_scope_revoked", failure.Code);
        Assert.Equal(2, client.Requests.Count);
    }

    [Fact]
    public async Task ScopeWithoutFindingsHasNoReviewSnapshot()
    {
        var fixture = Create();
        var client = new Client(_ => Completed("{\"findings\":[]}"));

        var result = await new FullReadAiService(client, fixture.Planner).AnswerAsync(fixture.Active.Generation, Model, "总结");

        Assert.Equal(0, result.FindingCount);
        Assert.Null(result.ReviewSnapshot);
    }

    [Fact]
    public async Task ReviewFitsItsOwnBudgetBeforeSending()
    {
        var fixture = Create();
        var client = new Client(request => Completed(Draft(request), new(1_000, 1_000, 2_000)))
        { Size = request => request.IsEvidenceReview ? 2_000 : 100 };
        var result = await new FullReadAiService(client, fixture.Planner).AnswerAsync(fixture.Active.Generation, Model,
            "总结", budgetSettings: new AiQuestionBudgetSettings(10_000, 1));
        var snapshot = Assert.IsType<FullReadReviewSnapshot>(result.ReviewSnapshot);

        var error = await Assert.ThrowsAsync<AiQuestionBudgetException>(() => snapshot.ReviewAsync());

        Assert.Equal("full_read_token_budget_exceeded", error.Code);
        Assert.Single(client.Requests);
        Assert.Equal(0, error.BudgetStatus.StartedRequests);
        Assert.Equal(0, error.BudgetStatus.ActualTotalTokens);
        Assert.Equal(0, error.BudgetStatus.PendingReservationTokens);
        Assert.Equal(2_000, result.BudgetStatus!.ActualTotalTokens);
    }

    private static string Draft(AiRequest request, int findingCount = 1) => JsonSerializer.Serialize(new
    {
        findings = Enumerable.Range(0, findingCount).Select(index => new
        {
            text = index == 0 ? "保留的原有事实" : $"原有事实 {index}",
            sources = new[] { new { message_id = request.Evidence[0].MessageId, quote = request.Evidence[0].Text } }
        }),
        sections = Array.Empty<object>()
    });
    private static string Review(AiRequest request, bool add = false, bool invalidQuote = false) => JsonSerializer.Serialize(new
    {
        findings = add ? new[] { new { key = "a1", text = "补回第二条独立事实", sources = new[] {
            new { message_id = request.Evidence[1].MessageId, quote = invalidQuote ? "不存在于原文" : request.Evidence[1].Text } } } } : [],
        exclude = Array.Empty<object>(),
        placements = request.ReviewFindings.Select(item => new { key = item.Key, topic = "合成主题" })
            .Concat(add ? [new { key = "a1", topic = "合成主题" }] : []).ToArray()
    });
    private static AiCompletion Completed(string json, AiTokenUsage? usage = null) =>
        new(json, AiCompletionStatus.Completed, "stop") { Usage = usage ?? new(10, 5, 15) };

    private static Fixture Create()
    {
        var manager = new ActiveQueryScopeManager();
        var proposal = manager.Propose(new QueryScope(["synthetic-group"], Start, Start.AddDays(1)));
        var active = manager.Apply(proposal, manager.Confirm(proposal));
        var messages = Enumerable.Range(1, 2).Select(index =>
        {
            var at = Start.AddMinutes(index);
            return new CanonicalMessage(MessageIdentity.CreateStableNative("synthetic-group", index.ToString()),
                "synthetic-group", "合成群", "synthetic-author", "合成发送者", at, at, at,
                [new MessageElement(0, MessageElementKind.Text, $"第{index}条独立原文。")]);
        }).ToArray();
        var store = new Store(messages);
        return new(manager, active, new FullReadPlanner(manager, store), store);
    }
    private sealed record Fixture(ActiveQueryScopeManager Manager, ActiveQueryScope Active, FullReadPlanner Planner, Store Store);
    private sealed class Store(IReadOnlyList<CanonicalMessage> messages) : IFullScopeMessageQueryStore
    {
        public int Reads { get; private set; }
        public IReadOnlyList<CanonicalMessage> ReadFullScope(QueryScope scope, CancellationToken cancellationToken = default)
        { Reads++; return messages; }
        public IReadOnlyList<CanonicalMessage> SnapshotMessages() => throw new InvalidOperationException();
        public IReadOnlyList<CanonicalMessage> SnapshotMessages(QueryScope scope) => throw new InvalidOperationException();
    }
    private sealed class Client(Func<AiRequest, AiCompletion> complete) : ILocalAiClient,
        ILocalAiRequestInputSizer, ILocalAiRequestInputLimit
    {
        public List<AiRequest> Requests { get; } = [];
        public Func<AiRequest, long> Size { get; init; } = request => LocalAiRequestSizer.GetInputUtf8ByteUpperBound(request);
        public long Limit { get; init; } = long.MaxValue;
        public Func<AiRequest, Task<AiCompletion>>? CompleteReviewAsync { get; init; }
        public Task<IReadOnlyList<AiModel>> GetModelsAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<AiModel>>([new(Model)]);
        public Task<AiCompletion> CompleteAsync(AiRequest request, CancellationToken cancellationToken = default)
        {
            Requests.Add(request);
            return request.IsEvidenceReview && CompleteReviewAsync is not null
                ? CompleteReviewAsync(request) : Task.FromResult(complete(request));
        }
        public long GetInputUtf8ByteUpperBound(AiRequest request) => Size(request);
        public long GetInputUtf8ByteLimit(AiRequest request) => Limit;
        public int GetPlanningInputByteBudget(int requestedBudget) => requestedBudget;
    }
}
