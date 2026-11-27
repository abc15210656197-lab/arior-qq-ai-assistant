using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using QqAiAssistant.App.Services.AcademicWorkflow;
using QqAiAssistant.Platform.Windows.Storage;
using QqAiAssistant.Search.Authorization;

namespace QqAiAssistant.App.Tests.Services;

public sealed class AcademicQuestionScopeMemoryTests
{
    [Fact]
    public void ManualQuestionChecksSourceGroupsForKnowledgeAndMergedScheduleCards()
    {
        const string account = "10001", a = "30001", b = "30002";
        var at = new DateTimeOffset(2026, 11, 21, 9, 0, 0, TimeSpan.Zero);
        var path = Path.Combine(@"D:\QQ-AI-Assistant\Temp", $"arior-question-memory-{Guid.NewGuid():N}.db");
        var key = RandomNumberGenerator.GetBytes(32);
        try
        {
            using var archive = EncryptedMessageArchive.OpenForTests(path, key);
            archive.BindAccount(account);
            var store = new AcademicWorkflowStore(archive, account);
            var both = new HashSet<string>([a, b], StringComparer.Ordinal);
            store.Enable(both, at);
            var sa = new AcademicSource("original-a", a, "A", at);
            var sb = new AcademicSource("original-b", b, "B", at);
            store.SaveUserKnowledgeCard(null, AcademicKnowledgeKind.MyRelation, "shared-personal-preference",
                "preference", null, both, at);
            store.SaveProposedKnowledge([
                new(sb, AcademicKnowledgeKind.MyRelation, true, "preference", "shared-personal-preference", "preference", true),
                new(sb, AcademicKnowledgeKind.Place, true, "room", "single-group-knowledge", "room", true),
                new(sa, AcademicKnowledgeKind.Place, true, "hall", "merged-knowledge", "hall", true),
                new(sb, AcademicKnowledgeKind.Place, true, "hall", "merged-knowledge", "hall", true)], both, at);
            store.SaveGroupBackgroundNote(a, "a-only-note");
            store.SaveGroupBackgroundNote(b, "b-only-note");

            // Include old stored cards whose editable title and details cannot be attributed to a single group.
            var (payload, _) = archive.ReadAcademicWorkflowState(account);
            var persisted = JsonNode.Parse(payload!)!.AsObject();
            AcademicItem Card(string title, AcademicSource[] sources, bool manual = false, string evidence = "quote")
                => new(Guid.NewGuid().ToString("N"), new(title, AcademicItemKind.Notice, evidence),
                    AcademicItemStatus.Active, sources, IsManual: manual);
            var foreignField = Card("b-sourced-field", [sa]) with
            {
                Value = new("b-sourced-field", AcademicItemKind.Notice, "quote")
                    { Location = "B-secret-location", LocationEvidence = new(sb, "B-secret-location") }
            };
            persisted["Items"] = JsonSerializer.SerializeToNode(new[]
            {
                Card("card-from-a", [sa]), Card("edited-b-card", [sb], manual: true),
                Card("merged-a-b-card", [sa, sb]), foreignField,
                Card("personal-manual-card", [], manual: true, evidence: ""),
                Card("unattributed-chat-import", [], manual: true)
            });
            archive.WriteAcademicWorkflowState(account, payload, persisted.ToJsonString(), [], []);
            var reopened = new AcademicWorkflowStore(archive, account);
            string Prompt(params string[] groups) =>
                reopened.BuildDynamicMemoryPrompt(new QueryScope(groups, at.AddHours(-1), at.AddHours(1)), "summary")!;

            var onlyA = Prompt(a);
            Assert.Contains("card-from-a", onlyA);
            Assert.Contains("a-only-note", onlyA);
            Assert.Contains("shared-personal-preference", onlyA);
            Assert.Contains("personal-manual-card", onlyA);
            foreach (var hidden in new[] { "single-group-knowledge", "merged-knowledge", "b-only-note", "merged-a-b-card",
                         "edited-b-card", "b-sourced-field", "B-secret-location", "unattributed-chat-import" })
                Assert.DoesNotContain(hidden, onlyA);

            var aAndB = Prompt(a, b);
            foreach (var visible in new[] { "single-group-knowledge", "merged-knowledge", "b-only-note", "merged-a-b-card",
                         "edited-b-card", "b-sourced-field", "B-secret-location" })
                Assert.Contains(visible, aAndB);
            Assert.DoesNotContain("unattributed-chat-import", aAndB);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
            foreach (var suffix in new[] { "", "-wal", "-shm", "-journal" }) File.Delete(path + suffix);
        }
    }
}
