using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using QqAiAssistant.App.Services.AcademicWorkflow;
using QqAiAssistant.Contracts.Messages;
using QqAiAssistant.Contracts.Sources;
using QqAiAssistant.Platform.Windows.Storage;

namespace QqAiAssistant.App.Tests.Services;

public sealed class AcademicProfileTests
{
    private const string Account = "10001";
    private static readonly DateTimeOffset Now = new(2026, 11, 8, 4, 0, 0, TimeSpan.Zero);

    [Fact]
    public void ExplicitSelfStatementsAcrossIndexedConversationsProduceReviewableCandidates()
    {
        using var fixture = new Fixture();
        using var archive = fixture.Open();
        var privateStatement = Message("college", "我的书院是健雄书院。", Account, ConversationKind.Private);
        var groupStatement = Message("course", "我这学期选修了《高级英语》。", Account);
        archive.Ingest([privateStatement, groupStatement,
            Message("other-person", "我已选修《他人的课程》。", "10002"),
            Message("ambiguous", "我选了《高级物理》吗？", Account),
            Message("notice", "我转发一下：下周大家上《公共讲座》。", Account)]);

        var candidates = AcademicProfileDiscoveryService.Discover(Account, null, [], "合成显示名",
            archive.ReadAcademicProfileSelfMessages(Account), CancellationToken.None);
        Assert.Equal("合成显示名", candidates.Profile.DisplayName);
        Assert.Null(candidates.Profile.College);
        Assert.Empty(candidates.Profile.Courses);
        Assert.Null(candidates.Profile.Gender);
        var college = Assert.Single(candidates.Suggestions, item => item.Field == nameof(AcademicProfile.College));
        Assert.Equal("健雄书院", college.Value);
        Assert.Equal(privateStatement.Message.MessageId, college.Message?.MessageId);
        var course = Assert.Single(candidates.Suggestions, item => item.Field == nameof(AcademicProfile.Courses));
        Assert.Equal("高级英语", course.Course?.Name);
        Assert.Equal(groupStatement.Message.MessageId, course.Message?.MessageId);
        Assert.Equal(2, candidates.Suggestions.Count);
        Assert.Throws<InvalidOperationException>(() => archive.ReadAcademicProfileSelfMessages("99999").ToArray());
    }

    [Fact]
    public void ImportedCurrentTimetableAddsCoursesAndPreservesExplicitSectionOnConflict()
    {
        var date = new DateOnly(2026, 11, 8);
        var term = new AcademicTimetable("2026-2027-1", "当前学期", "https://example.nju.edu.cn/", Now,
        [
            new("微积分I(第一层次)（健雄2班）", date, new(8, 0), new(9, 0), Teacher: "测试老师"),
            new("信息科学中的物理学（上）02班", date, new(10, 0), new(11, 0)),
            new("智能程序设计（C语言）02班", date, new(12, 0), new(13, 0)),
            new("基础学术英语-读写53班", date, new(14, 0), new(15, 0))
        ]);
        var defaults = AcademicProfileDiscoveryService.CreateDefault(null, [term]);
        Assert.Equal("南京大学", defaults.University);
        Assert.Equal(4, defaults.Courses.Count);
        Assert.False(defaults.IsCourseListComplete);
        var calculus = Assert.Single(defaults.Courses, course => AcademicProfileDiscoveryService.CourseKey(course.Name) == "微积分I");
        Assert.Equal("第一层次·健雄2班", calculus.Section);
        var profile = defaults with { Courses = [new("微积分Ⅰ", "第一层次·2班"), new("信息科学中的物理学上", "3班")] };
        var discovered = AcademicProfileDiscoveryService.Discover(Account, profile, [term], null, [], CancellationToken.None);
        Assert.Equal("3班", discovered.Profile.Courses[1].Section);
        var conflict = Assert.Single(discovered.Suggestions, item => item.Source.Contains("不同", StringComparison.Ordinal));
        Assert.Equal("2班", conflict.Course?.Section);
        Assert.Contains(discovered.Suggestions, item => item.Course?.Name == "智能程序设计(C语言)");
        Assert.Equal(AcademicProfileDiscoveryService.CourseKey("智能程序设计C语言"),
            AcademicProfileDiscoveryService.CourseKey("智能程序设计（C语言）02班"));
    }

    [Fact]
    public void ProfileAndKeptItemsPersistSeparatelyFromTheAcademicSchedule()
    {
        using var fixture = new Fixture();
        string id;
        using (var archive = fixture.Open())
        {
            var store = new AcademicWorkflowStore(archive, Account);
            Assert.False(store.HasSavedProfile());
            store.SaveManual(null, new("独立的事项", AcademicItemKind.Task, ""));
            id = Assert.Single(store.Snapshot().Items).Id;
            store.SaveProfile(new("测试名称", "南京大学", null, null, null, [new("线性代数")],
                Gender: null, ExcludedAudiences: ["体育舞蹈"]));
            store.KeepProfileItem(id);
            Assert.Throws<InvalidOperationException>(() => archive.ReadAcademicProfileState("99999"));
            Assert.Throws<InvalidOperationException>(() => archive.WriteAcademicProfileState(Account, null, "stale"));
        }

        using var reopened = fixture.Open();
        var restored = new AcademicWorkflowStore(reopened, Account);
        Assert.True(restored.HasSavedProfile());
        Assert.Equal("测试名称", restored.ReadProfile().DisplayName);
        Assert.Equal("体育舞蹈", Assert.Single(restored.ReadProfile().ExcludedAudiences!));
        Assert.Equal(id, Assert.Single(restored.ReadProfileKeptItemIds()));
        Assert.Equal(id, Assert.Single(restored.Snapshot().Items).Id);
    }

    private static SourceMessageEnvelope Message(string nativeId, string content, string sender,
        ConversationKind kind = ConversationKind.Group)
    {
        var conversation = new ConversationRef(Account, kind, "20001");
        var message = new CanonicalMessage(MessageIdentity.CreateStableNative(conversation.ScopeKey, nativeId), conversation.ScopeKey,
            "合成会话", sender, "合成发送人", Now, Now, Now, [new MessageElement(0, MessageElementKind.Text, content)], conversation);
        var observation = new MessageObservation("synthetic-profile-" + nativeId, message.MessageId,
            MessageSourceType.NapCatRealtime, "synthetic-profile-batch", nativeId,
            Convert.ToHexString(SHA256.HashData("synthetic profile data"u8)).ToLowerInvariant(), "synthetic/v1", "synthetic/1",
            new SourceTimestampMetadata(Now.ToString("O", CultureInfo.InvariantCulture), SourceTimestampKind.Iso8601,
                SourceTimeZoneStatus.ExplicitOffset, originalUtcOffsetMinutes: 0, fractionalSecondDigits: 7), [], Now);
        return new(message, observation);
    }

    private sealed class Fixture : IDisposable
    {
        private readonly byte[] _key = RandomNumberGenerator.GetBytes(32);
        private readonly string _path = Path.Combine(@"D:\QQ-AI-Assistant\Temp", $"academic-profile-test-{Guid.NewGuid():N}.db");

        public EncryptedMessageArchive Open()
        {
            var archive = EncryptedMessageArchive.OpenForTests(_path, _key);
            archive.BindAccount(Account);
            return archive;
        }

        public void Dispose()
        {
            CryptographicOperations.ZeroMemory(_key);
            foreach (var suffix in new[] { "", "-wal", "-shm", "-journal" }) File.Delete(_path + suffix);
        }
    }
}
