using QqAiAssistant.App.Services;
using QqAiAssistant.App.Services.AcademicWorkflow;
using QqAiAssistant.App.Services.LocalAi;
using QqAiAssistant.Core.Storage;
using QqAiAssistant.Platform.Windows.Storage;
using QqAiAssistant.Search.Authorization;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace QqAiAssistant.App.Tests.Services;

public sealed class ChatHistoryCodecTests
{
    private static readonly DateTimeOffset Start = new(2026, 10, 23, 0, 0, 0, TimeSpan.Zero);
    internal static ChatHistoryTurn Turn(string account = "10001", int number = 0) => new(Guid.NewGuid().ToString("N"),
        $"合成问题{number}", $"合成回答{number}", "合成出处", "归档可能不完整", "synthetic-model", [],
        ChatHistoryScope.Capture(account, new QueryScope(["synthetic-group"], Start, Start.AddDays(1))),
        Start.AddSeconds(number), Start.AddSeconds(number + 1), TimeSpan.FromSeconds(1).Ticks,
        new AiTokenUsage(10, 5, 15), 1, 1, ChatHistoryTurnStatus.Completed);

    [Fact]
    public void AcademicProposalsUseEncryptedCompanionWithoutChangingLegacyTurnPayload()
    {
        const string account = "10001";
        var root = Path.Combine(@"D:\QQ-AI-Assistant\Temp\chat-history-codec-tests", Guid.NewGuid().ToString("N"));
        var database = Path.Combine(root, "history.db");
        ManagedPathGuard.ValidateExistingPathChain(FixedRuntimeLayout.CreateProduction(), root);
        Directory.CreateDirectory(root);
        var key = RandomNumberGenerator.GetBytes(32);
        var session = new ChatHistorySession(Guid.NewGuid().ToString("N"), "Synthetic history", Start, Start.AddMinutes(1), 1);
        var turn = Turn() with { Scope = null, IsAcademicChatContext = true, AcademicImport = AcademicImport() };
        try
        {
            using (var archive = EncryptedMessageArchive.OpenForTests(database, key))
            {
                archive.BindAccount(account);
                var store = new EncryptedArchiveChatHistoryStore(archive);
                store.SaveTurn(session, turn);
                var row = Assert.Single(archive.ReadChatHistoryTurns(account, session.SessionId).Turns);
                Assert.Equal(ChatHistoryCodec.Encode(turn with { AcademicImport = null }, account), row.Payload);
                Assert.Null(ChatHistoryCodec.Decode(row.Payload, account).AcademicImport);
                Assert.NotNull(row.AcademicPayload);
                Assert.Equal(turn.Answer, ChatHistoryCodec.Decode(row.Payload, account,
                    academicPayload: "{\"modelId\":14}").Answer);
            }
            using (var archive = EncryptedMessageArchive.OpenForTests(database, key))
            {
                archive.BindAccount(account);
                var store = new EncryptedArchiveChatHistoryStore(archive);
                var saved = Assert.Single(store.ReadTurns(session.SessionId).Turns);
                Assert.Equal(turn.AcademicImport!.Proposals, saved.AcademicImport!.Proposals);
                Assert.Equal(turn.AcademicImport.References, saved.AcademicImport.References);
                Assert.Equal(turn.AcademicImport.RawModelOutput, saved.AcademicImport.RawModelOutput);

                var proposals = saved.AcademicImport.Proposals.ToArray();
                proposals[0] = proposals[0] with { Status = ChatHistoryAcademicProposalStatus.Dismissed };
                store.SaveTurn(session, saved with { AcademicImport = saved.AcademicImport with { Proposals = proposals } });
                var updated = Assert.Single(store.ReadTurns(session.SessionId).Turns);
                Assert.Equal(proposals, updated.AcademicImport!.Proposals);

                archive.SaveChatHistoryTurn(account, session.SessionId, session.Title, session.CreatedAtUtc,
                    session.UpdatedAtUtc, updated.TurnId, ChatHistoryCodec.Encode(updated with { Answer = "Edited text" }, account));
                var edited = Assert.Single(store.ReadTurns(session.SessionId).Turns);
                Assert.Equal("Edited text", edited.Answer);
                Assert.Null(edited.AcademicImport);
            }
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    internal static ChatHistoryAcademicImport AcademicImport()
    {
        var exam = new AcademicChatImportProposal("prop-" + Guid.NewGuid().ToString("N"),
            AcademicChatProposalAction.Create, null, null, AcademicItemKind.Task, "合成考试", "合成课程",
            new DateOnly(2027, 1, 25), new TimeOnly(15, 0), null, null, "核对考试安排", "原材料摘录", null)
            { UserSpecifiedTime = true };
        var questionnaire = exam with
        {
            Id = "prop-" + Guid.NewGuid().ToString("N"), Title = "合成问卷", Date = null, Time = null,
            Details = "面向尚未填写的同学", UserSpecifiedTime = false
        };
        return new("synthetic-model", "synthetic raw output", "synthetic context",
            [new(exam), new(questionnaire, ChatHistoryAcademicProposalStatus.SavedPending, "saved-item", "合成问卷")],
            [new("mentioned-item", "合成参考事项")]);
    }

    [Fact]
    public void CompletedTurnRoundTripPreservesQuestionAnswerScopeTokenTimeAndSources()
    {
        var turn = Turn();
        var read = ChatHistoryCodec.Decode(ChatHistoryCodec.Encode(turn, "10001"), "10001");
        Assert.Equal(turn.Question, read.Question); Assert.Equal(turn.Answer, read.Answer);
        Assert.Equal(turn.CompletedAtUtc, read.CompletedAtUtc); Assert.Equal(turn.ElapsedTicks, read.ElapsedTicks);
        Assert.Equal(turn.TokenUsage, read.TokenUsage); Assert.Equal(turn.Citations, read.Citations);
        Assert.True(turn.Scope!.ToQueryScope().HasSameCoverage(read.Scope!.ToQueryScope()));
    }

    [Fact]
    public void StructuredDraftRoundTripsWithReviewFeedbackAndDropsUnknownSourceReferences()
    {
        var draft = new FullReadAnswerDraft(
            [new("f000001", "底稿原有发现", [new("original", "逐字引文")])],
            [new("原有主题", ["f000001"])],
            [new("精简结论", ["f000001"])],
            []);
        var turn = Turn() with
        {
            AnswerDraft = draft,
            Sources = [new("original", "逐字引文")],
            ReviewFeedback = "复核完成：与原文一致，未发现遗漏。"
        };

        var restored = ChatHistoryCodec.Decode(ChatHistoryCodec.Encode(turn, "10001"), "10001");

        var restoredDraft = Assert.IsType<FullReadAnswerDraft>(restored.AnswerDraft);
        Assert.Equal("底稿原有发现", Assert.Single(restoredDraft.Findings).Text);
        Assert.Equal("逐字引文", Assert.Single(Assert.Single(restoredDraft.Findings).Sources).Quote);
        Assert.Equal("精简结论", Assert.Single(restoredDraft.Overview).Text);
        Assert.Equal(turn.ReviewFeedback, restored.ReviewFeedback);
        var broken = ChatHistoryCodec.Decode(ChatHistoryCodec.Encode(turn with { Sources = [] }, "10001"), "10001");
        Assert.Null(broken.AnswerDraft);
        Assert.Equal(turn.Answer, broken.Answer);
    }

    [Fact]
    public void WrongDraftTypePreservesTheCompleteHistoryPageAndOtherSavedState()
    {
        const string account = "10001";
        var root = Path.Combine(@"D:\QQ-AI-Assistant\Temp\chat-history-codec-tests", Guid.NewGuid().ToString("N"));
        var database = Path.Combine(root, "history.db");
        ManagedPathGuard.ValidateExistingPathChain(FixedRuntimeLayout.CreateProduction(), root);
        Directory.CreateDirectory(root);
        var key = RandomNumberGenerator.GetBytes(32);
        try
        {
            using var archive = EncryptedMessageArchive.OpenForTests(database, key);
            archive.BindAccount(account);
            var store = new EncryptedArchiveChatHistoryStore(archive);
            var session = new ChatHistorySession(Guid.NewGuid().ToString("N"), "Synthetic history", Start, Start.AddMinutes(1), 2);
            var healthy = Turn(account, 1) with
            {
                AnswerDraft = new([new("f1", "Finding", [new("original", "Source text")])],
                    [new("Section", ["f1"])], [new("Overview", ["f1"])], []),
                Sources = [new("original", "Source text")],
                ReviewFeedback = "Reviewed"
            };
            store.SaveTurn(session, healthy);
            var saved = healthy with
            {
                TurnId = Guid.NewGuid().ToString("N"),
                Question = "Second question",
                Answer = "Second answer",
                FullReadProgress = new(ChatHistoryFullReadEnd.Completed, true, 4, 1, 2, 2, false, 0, [])
            };
            var (payload, progress) = ChatHistoryCodec.EncodeWithProgress(saved, account);
            var corrupted = JsonNode.Parse(payload)!;
            corrupted["turn"]!["answerDraft"]!["findings"] = new JsonObject();
            Save(corrupted);

            var page = store.ReadTurns(session.SessionId);
            Assert.Equal([healthy.TurnId, saved.TurnId], page.Turns.Select(turn => turn.TurnId).ToArray());
            Assert.NotNull(page.Turns[0].AnswerDraft);
            var restored = page.Turns[1];
            Assert.Null(restored.AnswerDraft);
            Assert.Equal((saved.Question, saved.Answer, saved.Citations, saved.EvidenceNotice, saved.ReviewFeedback),
                (restored.Question, restored.Answer, restored.Citations, restored.EvidenceNotice, restored.ReviewFeedback));
            Assert.Equal(saved.TokenUsage, restored.TokenUsage);
            Assert.Equal(saved.Sources, restored.Sources);
            Assert.True(saved.Scope!.ToQueryScope().HasSameCoverage(restored.Scope!.ToQueryScope()));
            Assert.Equal(4, restored.FullReadProgress?.ParsedAttachments);

            corrupted["turn"]!["question"] = new JsonObject();
            Save(corrupted);
            Assert.ThrowsAny<JsonException>(() => store.ReadTurns(session.SessionId));

            void Save(JsonNode node) => archive.SaveChatHistoryTurn(account, session.SessionId, session.Title,
                session.CreatedAtUtc, session.UpdatedAtUtc, saved.TurnId, node.ToJsonString(), progress);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
            foreach (var file in new[] { database, database + "-wal", database + "-shm" })
                File.Delete(file);
            Directory.Delete(root);
        }
    }

    [Fact]
    public void CrossAccountAndInvalidTokenUsageAreRejected()
    {
        Assert.Throws<InvalidDataException>(() => ChatHistoryCodec.Encode(Turn("20002"), "10001"));
        Assert.Throws<InvalidDataException>(() => ChatHistoryCodec.Encode(Turn() with { TokenUsage = new(10, 5, 16) }, "10001"));
        Assert.Throws<InvalidDataException>(() => ChatHistoryCodec.Encode(Turn() with { CompletedAtUtc = null }, "10001"));
    }

    [Fact]
    public void PendingQuestionHasNoAnswerAndMalformedOrOversizedHistoryDoesNotSilentlyLoad()
    {
        var pending = Turn() with { Answer = string.Empty, CompletedAtUtc = null, Status = ChatHistoryTurnStatus.Pending };
        Assert.Equal(ChatHistoryTurnStatus.Pending, ChatHistoryCodec.Decode(ChatHistoryCodec.Encode(pending, "10001"), "10001").Status);
        Assert.ThrowsAny<Exception>(() => ChatHistoryCodec.Decode("{\"unexpected\":true}", "10001"));
        Assert.Throws<InvalidDataException>(() => ChatHistoryCodec.Encode(Turn() with { Answer = new string('x', 4 * 1024 * 1024) }, "10001"));
    }

    [Fact]
    public void Cache_usage_round_trips_and_legacy_history_without_cache_fields_still_loads()
    {
        var cached = Turn() with
        {
            TokenUsage = new AiTokenUsage(10, 5, 15) { CachedInputTokens = 7, CachedInputReportedRequests = 1 }
        };
        Assert.Equal(cached.TokenUsage, ChatHistoryCodec.Decode(ChatHistoryCodec.Encode(cached, "10001"), "10001").TokenUsage);
        var legacy = JsonNode.Parse(ChatHistoryCodec.Encode(Turn(), "10001"))!;
        var usage = legacy["turn"]!["tokenUsage"]!.AsObject();
        usage.Remove("cachedInputTokens");
        usage.Remove("cachedInputReportedRequests");
        var restored = ChatHistoryCodec.Decode(legacy.ToJsonString(), "10001");
        Assert.Null(restored.TokenUsage!.CachedInputTokens);
        Assert.Equal(0, restored.TokenUsage.CachedInputReportedRequests);
    }

    [Theory]
    [InlineData(-1, 1)]
    [InlineData(11, 1)]
    [InlineData(1, 0)]
    [InlineData(1, 2)]
    public void Inconsistent_cache_usage_is_rejected(long cached, int requests)
    {
        var turn = Turn() with
        {
            TokenUsage = new AiTokenUsage(10, 5, 15) { CachedInputTokens = cached, CachedInputReportedRequests = requests }
        };
        Assert.Throws<InvalidDataException>(() => ChatHistoryCodec.Encode(turn, "10001"));
    }

    [Fact]
    public void Processing_steps_round_trip_and_invalid_steps_are_rejected()
    {
        var steps = new[]
        {
            new ChatHistoryProcessingStep("Memory", "已载入个人资料与群聊知识背景"),
            new ChatHistoryProcessingStep("Route", "已确定路径：全量通读所选范围", "按所选群聊读取", "24.3s"),
            new ChatHistoryProcessingStep("Render", "已完成回答", null, "1.2s")
        };
        var withSteps = Turn() with { ProcessingSteps = steps };
        var restored = ChatHistoryCodec.Decode(ChatHistoryCodec.Encode(withSteps, "10001"), "10001");
        Assert.NotNull(restored.ProcessingSteps);
        Assert.Equal(steps, restored.ProcessingSteps);

        Assert.Null(ChatHistoryCodec.Decode(ChatHistoryCodec.Encode(Turn(), "10001"), "10001").ProcessingSteps);
        Assert.Throws<InvalidDataException>(() => ChatHistoryCodec.Encode(Turn() with
        {
            ProcessingSteps = [new ChatHistoryProcessingStep("UnknownKind", "非法类型")]
        }, "10001"));
        Assert.Throws<InvalidDataException>(() => ChatHistoryCodec.Encode(Turn() with
        {
            ProcessingSteps = [new ChatHistoryProcessingStep("Route", "   ")]
        }, "10001"));
    }
}
