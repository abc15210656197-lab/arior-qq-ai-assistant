using System.Reflection;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using QqAiAssistant.App.Services;
using QqAiAssistant.App.Services.AcademicWorkflow;
using QqAiAssistant.App.ViewModels;
using QqAiAssistant.Contracts.Messages;
using QqAiAssistant.Platform.Windows.Storage;
using QqAiAssistant.Search.Authorization;

namespace QqAiAssistant.App.Tests.ViewModels;

public sealed class MentionedSourceScopeTests
{
    private static readonly DateTimeOffset Start = new(2026, 11, 1, 0, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task PreviouslyMentionedCardIdStopsResolvingWhenItsGroupIsRevoked()
    {
        const string account = "10001";
        const string group = "10002";
        var path = Path.Combine(Path.GetTempPath(), $"mention-visibility-{Guid.NewGuid():N}.db");
        var key = RandomNumberGenerator.GetBytes(32);
        try
        {
            using var archive = EncryptedMessageArchive.OpenForTests(path, key);
            archive.BindAccount(account);
            var store = new AcademicWorkflowStore(archive, account);
            store.Enable([group], Start);
            var source = new AcademicSource("archived", group, "来源群", Start.AddMinutes(1));
            Assert.True(store.Enqueue(source));
            store.Apply(Assert.Single(store.GetDueJobs(source.SentAtUtc, 1)),
                [new("交材料", AcademicItemKind.Task, "周五交材料")], source.SentAtUtc);
            var session = (LiveDesktopSession)RuntimeHelpers.GetUninitializedObject(typeof(LiveDesktopSession));
            typeof(LiveDesktopSession).GetField("_archive", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(session, archive);
            await using var workflow = new AcademicWorkflowController(session, null!, _ => Task.CompletedTask, deferBackgroundWorkers: true);
            workflow.SetContext(account, [new(group, "来源群")]);
            var chipId = Assert.Single(workflow.ReadMentionableItems()).Id;
            workflow.SetContext(account, []);
            Assert.DoesNotContain(workflow.ReadMentionableItems(), item => item.Id == chipId);
            Assert.Contains(store.Snapshot(false).Items, item => item.Id == chipId);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
            foreach (var suffix in new[] { "", "-wal", "-shm", "-journal" }) File.Delete(path + suffix);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void OnlySelectedGroupsAndTimesReachArchiveReader(bool selectGroup)
    {
        var scope = selectGroup ? new QueryScope(["group-a"], Start, Start.AddHours(1)) : null;
        var identity = MessageIdentity.CreateStableNative("group-a", "inside");
        var inside = new AcademicSource(identity.MessageId, "group-a", "所选群", Start);
        var outside = new AcademicSource("outside", "group-b", "其他群", Start);
        var late = inside with { MessageId = "late", SentAtUtc = Start.AddHours(1) };
        var mixedCard = new AcademicItem("card", new("通知", AcademicItemKind.Notice, "摘录"),
            AcademicItemStatus.Active, [outside, late, inside, inside]);
        var reads = new List<AcademicSource>();
        var result = MainWindowViewModel.ReadMentionedSourceDetails([mixedCard], scope, source =>
        {
            reads.Add(source);
            return new CanonicalMessage(identity, source.GroupId, source.GroupName, "sender", "某人",
                source.SentAtUtc, source.SentAtUtc, source.SentAtUtc, [new(0, MessageElementKind.Text, "所选消息")]);
        });
        Assert.Equal(selectGroup ? new[] { inside } : [], reads);
        Assert.Equal(selectGroup ? new[] { "所选消息" } : [], result.Values.Select(row => row.FullText));
    }
}
