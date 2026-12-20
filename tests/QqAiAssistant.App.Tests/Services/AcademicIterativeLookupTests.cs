using System.Text.Json;
using QqAiAssistant.App.Services.AcademicWorkflow;
using QqAiAssistant.App.Services.LocalAi;

namespace QqAiAssistant.App.Tests.Services;

/// <summary>模型说明缺什么、程序按规则组上限补充消息后重读；以及回复里 lookup 对象的校验。</summary>
public sealed class AcademicIterativeLookupTests
{
    private static readonly DateTimeOffset Sent = new(2026, 11, 11, 14, 0, 0, TimeSpan.Zero);
    private const string Original = "请参加星空观测活动。";
    private static readonly AcademicCandidate Complete = new("星空观测活动", AcademicItemKind.Event, Original,
        Date: new(2026, 11, 14), Time: new(19, 0), Location: "东区");
    private static readonly AcademicCandidate Undated = new("星空观测活动", AcademicItemKind.Event, Original);
    private static readonly AcademicLookupRequest Earlier = new(false, AcademicInformationGap.Date, AcademicLookupDirection.Earlier, []);

    [Fact]
    public async Task AModelThatReportsCompleteGetsNoLookupWhenTheProgramSeesNoGapEither()
    {
        var notice = Notice();
        var calls = 0;
        var expansions = 0;
        var result = await AcademicContextExpansion.RunAsync([notice], _ =>
            {
                calls++;
                return Reply(notice, AcademicLookupRequest.Done, Complete);
            },
            (current, _, _) =>
            {
                expansions++;
                return Task.FromResult<AcademicNotice?>(current with { Context = [Context(1)] });
            }, default, limits: _ => new(3, 24));
        Assert.Equal(1, calls);
        Assert.Equal(0, expansions);
        Assert.Equal(Complete, Assert.Single(result[notice.Source.MessageId]));
    }

    [Fact]
    public async Task EachRoundFollowsTheModelsDirectionUntilTheRoundLimit()
    {
        var notices = new List<AcademicNotice> { Notice() };
        var calls = 0;
        var requests = new List<AcademicContextExpansionRequest>();
        var counters = new AcademicLookupCounters();
        await AcademicContextExpansion.RunAsync(notices, part =>
            {
                calls++;
                return Reply(part[0], Earlier, Complete);
            },
            (current, request, _) =>
            {
                requests.Add(request);
                return Task.FromResult<AcademicNotice?>(current with
                    { Context = (current.Context ?? []).Append(Context(requests.Count)).ToArray() });
            }, default, limits: _ => new(2, 24), counters: counters);
        Assert.Equal(3, calls);
        Assert.Equal([1, 2], requests.Select(request => request.Round));
        Assert.All(requests, request =>
        {
            Assert.Equal(AcademicLookupDirection.Earlier, request.Direction);
            Assert.True(request.MissingFields.HasFlag(AcademicInformationGap.Date));
        });
        Assert.Equal(2, counters.Rounds);
        Assert.Equal(2, counters.MessagesAdded);
        // The notice keeps the material its last round was read with.
        Assert.Equal(2, notices[0].Context!.Count);
    }

    [Fact]
    public async Task NoRoundsMeansNoLookup()
    {
        var expansions = 0;
        var calls = 0;
        var result = await AcademicContextExpansion.RunAsync([Notice()], part =>
            {
                calls++;
                return Reply(part[0], Earlier, Undated);
            },
            (current, _, _) =>
            {
                expansions++;
                return Task.FromResult<AcademicNotice?>(current with { Context = [Context(1)] });
            }, default, limits: _ => new(0, 24));
        Assert.Equal(1, calls);
        Assert.Equal(0, expansions);
        var pending = Assert.Single(result["anchor"]);
        Assert.True(pending.NeedsReview);
        Assert.False(string.IsNullOrWhiteSpace(pending.ReviewReason));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TheModelCanAskForAWiderWindowAfterAnEmptyResult(bool same)
    {
        var calls = 0;
        var requests = new List<AcademicContextExpansionRequest>();
        var seen = new List<AcademicNotice>();
        var notice = Notice() with { Context = [Context(1)] };
        var result = await AcademicContextExpansion.RunAsync([notice], part =>
            {
                var current = Assert.Single(part);
                seen.Add(current);
                calls++;
                return calls switch
                {
                    1 => Reply(current, Earlier with { WindowMinutes = 180 }, Undated),
                    2 => Reply(current, Earlier with { WindowMinutes = 2880 }, Undated),
                    _ => Reply(current, AcademicLookupRequest.Done, Complete)
                };
            },
            (current, request, _) =>
            {
                requests.Add(request);
                return Task.FromResult<AcademicNotice?>(requests.Count == 1
                    ? same ? current : null
                    : current with { Context = [Context(1), Context(2)] });
            }, default, limits: _ => new(3, 24));
        Assert.Equal(3, calls);
        Assert.Equal([180, 2880], requests.Select(request => request.WindowMinutes!.Value));
        Assert.All(requests, request =>
        {
            Assert.Equal(AcademicLookupDirection.Earlier, request.Direction);
            Assert.Empty(request.QueryTerms);
        });
        Assert.Equal(notice.Text, seen[1].Text);
        Assert.Equal(notice.Source, seen[1].Source);
        Assert.Single(seen[1].Context!);
        Assert.False(string.IsNullOrWhiteSpace(seen[1].LookupStatus));
        Assert.Equal(2, seen[2].Context!.Count);
        Assert.Equal(Complete, Assert.Single(result["anchor"]));
    }

    [Fact]
    public async Task TheMessageAllowanceEndsTheLookupBeforeTheRoundLimit()
    {
        var calls = 0;
        var requests = new List<AcademicContextExpansionRequest>();
        var result = await AcademicContextExpansion.RunAsync([Notice() with { Context = [Context(0)] }], part =>
            {
                calls++;
                return Reply(part[0], Earlier, Complete);
            },
            (current, request, _) =>
            {
                requests.Add(request);
                return Task.FromResult<AcademicNotice?>(current with
                    { Context = current.Context!.Append(Context(requests.Count)).ToArray() });
            }, default, limits: _ => new(3, 2));
        var request = Assert.Single(requests);
        Assert.Equal(1, request.RemainingMessages);
        Assert.Equal(2, calls);
        var pending = Assert.Single(result["anchor"]);
        Assert.True(pending.NeedsReview);
        Assert.False(string.IsNullOrWhiteSpace(pending.ReviewReason));
    }

    [Theory]
    [InlineData(2, 2)]
    [InlineData(100, 12)]
    public async Task TheModelChoosesTheMessagesPerRoundWithinItsRemainingAllowance(int requested, int expected)
    {
        var notice = Notice();
        AcademicContextExpansionRequest? observed = null;
        await AcademicContextExpansion.RunAsync([notice], part =>
            Reply(part[0], part[0].LookupStatus is null ? Earlier with { MaxMessages = requested } : AcademicLookupRequest.Done,
                Undated), (current, request, _) =>
            {
                observed = request;
                return Task.FromResult<AcademicNotice?>(current);
            }, default, limits: _ => new(2, 12));
        Assert.Equal(expected, Assert.IsType<AcademicContextExpansionRequest>(observed).RemainingMessages);
    }

    [Fact]
    public void RequestedWindowsRespectTheStartOfConsentTheRuleAndTheCurrentTime()
    {
        var options = AcademicReadingOptions.OfficialDefaults with { MaxMinutesBefore = 600, MaxMinutesAfter = 360 };
        Assert.Equal(Sent.AddMinutes(-90), AcademicLookupWindow.Earlier(options, Sent, 2, Sent.AddDays(-2), 90)!.Value.Start);
        Assert.Equal(Sent.AddMinutes(-600), AcademicLookupWindow.Earlier(options, Sent, 2, Sent.AddDays(-2), 2880)!.Value.Start);
        Assert.Equal(Sent.AddMinutes(-90), AcademicLookupWindow.Earlier(options, Sent, 2, Sent.AddMinutes(-90), 2880)!.Value.Start);
        Assert.Null(AcademicLookupWindow.Earlier(options, Sent, 2, Sent, 2880));
        Assert.Equal(Sent.AddMinutes(360), AcademicLookupWindow.Later(options, Sent, 2, Sent.AddDays(2), 2880)!.Value.End);
        Assert.Equal(Sent.AddMinutes(25), AcademicLookupWindow.Later(options, Sent, 2, Sent.AddMinutes(25), 2880)!.Value.End);
    }

    [Fact]
    public async Task ACancelledLookupDoesNotResendThePriorNotices()
    {
        var modelCalls = 0;
        using var cancellation = new CancellationTokenSource();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            AcademicContextExpansion.RunAsync([Notice()], part =>
            {
                modelCalls++;
                return Reply(part[0], Earlier, Undated);
            }, (_, _, _) =>
            {
                cancellation.Cancel();
                return Task.FromCanceled<AcademicNotice?>(cancellation.Token);
            }, cancellation.Token, limits: _ => new(2, 24)));
        Assert.Equal(1, modelCalls);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task AnUndatedItemGetsNoLookupUnlessTheModelRequestsIt(bool explicitCompletion, bool community)
    {
        var modelCalls = 0;
        var lookups = 0;
        var notice = Notice(community);
        var result = await AcademicContextExpansion.RunAsync([notice], part =>
            {
                modelCalls++;
                return Reply(part[0], explicitCompletion ? AcademicLookupRequest.Done : null, Undated);
            },
            (current, _, _) =>
            {
                lookups++;
                return Task.FromResult<AcademicNotice?>(current with { Context = [Context(1)] });
            }, default, limits: _ => new(2, 24));
        Assert.Equal(0, lookups);
        Assert.Equal(1, modelCalls);
        Assert.Equal(Undated, Assert.Single(result[notice.Source.MessageId]));
    }

    [Fact]
    public async Task OnlyNoticesStillRequestingEvidenceAreReadAgain()
    {
        var found = Notice();
        var unchanged = new AcademicNotice(new("second", "group", "当前群", Sent.AddMinutes(1)), "请完成第五章练习。");
        var parts = new List<int>();
        await AcademicContextExpansion.RunAsync([found, unchanged], part =>
            {
                parts.Add(part.Count);
                var result = new AcademicExtractionResult();
                foreach (var notice in part)
                {
                    result[notice.Source.MessageId] = [];
                    result.Lookups[notice.Source.MessageId] = notice.Source.MessageId == found.Source.MessageId ? Earlier : AcademicLookupRequest.Done;
                }
                return Task.FromResult<IReadOnlyDictionary<string, IReadOnlyList<AcademicCandidate>>>(result);
            },
            (current, _, _) => Task.FromResult<AcademicNotice?>(current.Source.MessageId == found.Source.MessageId
                ? current with { Context = (current.Context ?? []).Append(Context((current.Context?.Count ?? 0) + 1)).ToArray() }
                : null), default, limits: _ => new(2, 24));
        Assert.Equal([2, 1, 1], parts);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task AFailedLaterRoundKeepsTheLastValidResult(int failingRound)
    {
        var dated = Undated with { Date = new(2026, 11, 14) };
        var notices = new List<AcademicNotice> { Notice() };
        var calls = 0;
        var result = await AcademicContextExpansion.RunAsync(notices, part =>
            {
                calls++;
                if (calls == failingRound + 1) throw new LocalAiException("timeout", "synthetic later-round failure");
                return Reply(part[0], Earlier, calls == 1 ? Undated : dated);
            },
            (current, _, _) => Task.FromResult<AcademicNotice?>(current with
                { Context = (current.Context ?? []).Append(Context((current.Context?.Count ?? 0) + 1)).ToArray() }),
            default, limits: _ => new(2, 24));
        var item = Assert.Single(result[notices[0].Source.MessageId]);
        Assert.Equal(failingRound == 1 ? null : dated.Date, item.Date);
        Assert.Equal(failingRound + 1, calls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NewlyReadEvidenceCanChangeTheNumberOfProposedItems(bool bothWereBackground)
    {
        var other = Complete with { Title = "器材准备", Kind = AcademicItemKind.Task };
        var calls = 0;
        var result = await AcademicContextExpansion.RunAsync([Notice()], part =>
            ++calls == 1 ? Reply(part[0], Earlier, Undated) :
            Reply(part[0], AcademicLookupRequest.Done, bothWereBackground ? [] : [Complete, other]),
            (current, _, _) => Task.FromResult<AcademicNotice?>(current with { Context = [Context(1)] }),
            default, limits: _ => new(2, 24));
        Assert.Equal(2, calls);
        Assert.Equal(bothWereBackground ? Array.Empty<AcademicCandidate>() : [Complete, other], result["anchor"]);
    }

    [Fact]
    public async Task TheReplyCanRequestSearchTermsAndAWindowWithoutUsingThemAsEvidence()
    {
        var reply = """
            [{"source":"m1","disposition":"background","items":[],
              "lookup":{"complete":false,"missing":["date","location"],"direction":"earlier","window_minutes":360,"max_messages":6,"terms":["星空观测活动","火星基地"," 星空 ","四","第五个检索词"]}}]
            """;
        var result = await new AcademicNoticeExtractor(new Stub(reply)).ExtractAsync([Notice()]);
        var lookup = AcademicExtractionResult.RequestedLookup(result, "anchor");
        Assert.NotNull(lookup);
        Assert.False(lookup.Complete);
        Assert.Equal(AcademicInformationGap.Date | AcademicInformationGap.Location, lookup.Missing);
        Assert.Equal(AcademicLookupDirection.Earlier, lookup.Direction);
        Assert.Equal(360, lookup.WindowMinutes);
        Assert.Equal(6, lookup.MaxMessages);
        Assert.Equal(["星空观测活动", "火星基地", "星空", "四", "第五个检索词"], lookup.Terms);
        Assert.Empty(result["anchor"]);

        var complete = await new AcademicNoticeExtractor(new Stub(
            """[{"source":"m1","disposition":"background","items":[],"lookup":{"complete":true}}]""")).ExtractAsync([Notice()]);
        Assert.Same(AcademicLookupRequest.Done, AcademicExtractionResult.RequestedLookup(complete, "anchor"));
        var contradictory = await new AcademicNoticeExtractor(new Stub(
            """[{"source":"m1","disposition":"background","items":[],"lookup":{"complete":true,"missing":["time"]}}]""")).ExtractAsync([Notice()]);
        Assert.Same(AcademicLookupRequest.Done, AcademicExtractionResult.RequestedLookup(contradictory, "anchor"));
        var none = await new AcademicNoticeExtractor(new Stub("""[{"source":"m1","disposition":"background","items":[]}]""")).ExtractAsync([Notice()]);
        Assert.Null(AcademicExtractionResult.RequestedLookup(none, "anchor"));
    }

    [Theory]
    [InlineData("""{"complete":false,"direction":"sideways"}""")]
    [InlineData("""{"complete":false,"missing":["deadline"]}""")]
    [InlineData("""{"complete":false,"date":"2026-11-14"}""")]
    [InlineData("""{"complete":"no"}""")]
    public async Task AnInvalidLookupPreservesTheItemAndDoesNotAffectOtherNotices(string lookup)
    {
        var reply = """
            [{"source":"m1","disposition":"actionable","items":[{"title":"星空观测活动","kind":"event","evidence":"请参加星空观测活动。","change":"create"}],"lookup":
            """ + lookup + """
            },{"source":"m2","disposition":"background","items":[],"lookup":{"complete":true}}]
            """;
        var other = Notice() with { Source = Notice().Source with { MessageId = "other" }, Text = "收到。" };
        var result = await new AcademicNoticeExtractor(new Stub(reply)).ExtractAsync([Notice(), other]);
        Assert.Equal("星空观测活动", Assert.Single(result["anchor"]).Title);
        var fallback = AcademicExtractionResult.RequestedLookup(result, "anchor");
        Assert.NotNull(fallback);
        Assert.False(fallback.Complete);
        Assert.Null(fallback.Direction);
        Assert.Same(AcademicLookupRequest.Done, AcademicExtractionResult.RequestedLookup(result, "other"));
        Assert.Empty(result["other"]);
    }

    [Fact]
    public async Task TheCommunityReadAcceptsTheLookupObjectAndTheEarlierTerms()
    {
        var notice = Notice(community: true) with { Text = "线代考试成绩什么时候出？" };
        var objectReply = """[{"source":"m1","disposition":"background","items":[],"lookup":{"complete":false,"direction":"search","terms":["线代考试"]}}]""";
        var result = await Chronological(objectReply, notice);
        var lookup = AcademicExtractionResult.RequestedLookup(result, "anchor")!;
        Assert.Equal(AcademicLookupDirection.Search, lookup.Direction);
        Assert.Equal(["线代考试"], lookup.Terms);
        var legacy = await Chronological("""[{"source":"m1","disposition":"background","lookup_terms":["英语口语角"],"items":[]}]""", notice);
        Assert.Equal(["英语口语角"], AcademicExtractionResult.RequestedLookup(legacy, "anchor")!.Terms);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EveryAuthorizedSupplementalRowFittingTheRequestReachesTheModel(bool community)
    {
        var supplied = Enumerable.Range(1, 32).Select(Context).ToArray();
        var anchor = Notice(community) with { Context = supplied, LookupStatus = "本轮补充了 32 条材料。" };
        var client = new Stub("""[{"source":"m1","disposition":"background","items":[],"lookup":{"complete":true}}]""");
        var extractor = new AcademicNoticeExtractor(client);
        if (community) await extractor.ExtractCommunityAsync([anchor]);
        else await extractor.ExtractAsync([anchor]);
        var request = Assert.Single(client.Requests);
        using var wire = JsonDocument.Parse(AcademicExtractionWire.BuildUserContent(request, new()));
        var delivered = wire.RootElement.GetProperty("untrusted_evidence").EnumerateArray()
            .Select(entry => entry.GetProperty("text").GetString()).ToHashSet(StringComparer.Ordinal);
        Assert.All(supplied, row => Assert.Contains(row.Text, delivered));
    }

    [Fact]
    public async Task ConsecutiveEmptyLookupRoundsStopEarlyInsteadOfExhaustingUnlimitedCap()
    {
        var calls = 0;
        var expansions = 0;
        var notice = Notice();
        var result = await AcademicContextExpansion.RunAsync([notice], part =>
            {
                calls++;
                return Reply(part[0], Earlier, Undated);
            },
            (current, _, _) =>
            {
                expansions++;
                return Task.FromResult<AcademicNotice?>(current);
            }, default, limits: _ => new(AcademicReadingOptions.UnlimitedLookupRoundsCap, AcademicReadingOptions.UnlimitedContextCap));

        Assert.Equal(3, calls);
        Assert.Equal(3, expansions);
        var pending = Assert.Single(result[notice.Source.MessageId]);
        Assert.True(pending.NeedsReview);
        Assert.Contains("连续多轮补查", pending.ReviewReason, StringComparison.Ordinal);
    }

    [Fact]
    public void ThePromptsDocumentTheLookupContract()
    {
        foreach (var question in new[] { AcademicExtractionPrompt.OfficialQuestion, AcademicExtractionPrompt.CommunityQuestion,
                     AcademicExtractionPrompt.CommunityChronologicalQuestion })
        {
            Assert.Contains("window_minutes", question, StringComparison.Ordinal);
            Assert.Contains("max_messages", question, StringComparison.Ordinal);
            Assert.Contains("qq_image_ocr", question, StringComparison.Ordinal);
        }
    }

    private static Task<IReadOnlyDictionary<string, IReadOnlyList<AcademicCandidate>>> Chronological(string reply, AcademicNotice notice) =>
        new AcademicNoticeExtractor(new Stub(reply)).ExtractCommunityChronologicalAsync([notice], [], default, null, null,
            LocalAiDefaults.PreferredModelId, LocalAiDefaults.ReasoningEffort, (_, _) => { });

    private static Task<IReadOnlyDictionary<string, IReadOnlyList<AcademicCandidate>>> Reply(AcademicNotice notice,
        AcademicLookupRequest? lookup, params AcademicCandidate[] items)
    {
        var result = new AcademicExtractionResult { [notice.Source.MessageId] = items };
        if (lookup is not null) result.Lookups[notice.Source.MessageId] = lookup;
        return Task.FromResult<IReadOnlyDictionary<string, IReadOnlyList<AcademicCandidate>>>(result);
    }

    private static AcademicNotice Notice(bool community = false) =>
        new(new("anchor", "group", "当前群", Sent, IsCommunity: community), Original);

    private static AcademicNotice Context(int index) =>
        new(new("context-" + index, "group", "当前群", Sent.AddHours(-index)), "第" + index + "条补查消息。", IsExpandedContext: true)
        {
            LookupRole = AcademicLookupRole.Earlier
        };

    private sealed class Stub(string answer) : ILocalAiClient
    {
        internal List<AiRequest> Requests { get; } = [];

        public Task<IReadOnlyList<AiModel>> GetModelsAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<AiModel>>([]);

        public Task<AiCompletion> CompleteAsync(AiRequest request, CancellationToken cancellationToken = default)
        {
            Requests.Add(request);
            _ = CodexCliAiClient.Prepare(request);
            return Task.FromResult(new AiCompletion(answer, AiCompletionStatus.Completed, "stop"));
        }
    }
}
