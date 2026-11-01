using System.Text;
using System.Text.Json.Nodes;
using QqAiAssistant.App.Services;

namespace QqAiAssistant.App.Tests.Services;

public sealed class ConversationGroupingTests
{
    [Theory]
    [InlineData("2026级健雄书院通知群", "academic")]
    [InlineData("老师答疑群", "academic")]
    [InlineData("英语读写三人小组", "academic")]
    [InlineData("数学建模小队", "academic")]
    [InlineData("26-27-1-02班智能C技科", "academic")]
    [InlineData("微积分1(第一层次)健雄2班", "academic")]
    [InlineData("线性代数-技术科学2026", "academic")]
    [InlineData("工业文明的社会问题（悦读平台）", "academic")]
    [InlineData("2026南大转专业&&辅修交流群", "academic")]
    [InlineData("2026南苏大合集迎新民间群", "social")]
    [InlineData("南哪2026级本科新生咨询①群", "social")]
    [InlineData("英语课吹水群", "social")]
    [InlineData("NJU林泉钢琴社2026官群", "clubs")]
    [InlineData("南大摄协2026", "clubs")]
    [InlineData("林泉钢琴社秋季流行志愿者", "clubs")]
    [InlineData("南园二舍2026级健雄书院楼栋群", "campus")]
    [InlineData("新教501&费410钢琴使用防撞车群", "campus")]
    [InlineData("602宿舍群", "campus")]
    [InlineData("没有说明用途的名称", "unclassified")]
    [InlineData("神秘官群", "unclassified")]
    public void GroupNamesReceiveConservativeCategories(string name, string expected) =>
        Assert.Equal(expected, ConversationGroupClassifier.Classify(name));

    [Fact]
    public void RemarkIsConsideredWithoutReadingMessages() =>
        Assert.Equal("academic", ConversationGroupClassifier.Classify("M2", "基础学术英语听说"));

    [Fact]
    public void DefaultsHaveMergedAcademicCategoryAndNoPrivateContacts()
    {
        var state = ConversationGroupingDefaults.CreateState();
        Assert.Equal(new[] { "academic", "social", "clubs", "campus", "unclassified" }, state.Categories.Select(item => item.Id));
        Assert.Equal("通知与学业", state.Categories[0].Name);
        Assert.Empty(state.Assignments);
        Assert.All(state.Categories, item => Assert.True(item.IsBuiltIn));
    }

    [Fact]
    public void CodecPreservesRenamesManualMovesCustomCategoriesAndCollapse()
    {
        var state = ConversationGroupingDefaults.CreateState();
        state = state with
        {
            Categories = state.Categories.Select(item => item.Id == "social" ? item with { Name = "闲聊" } : item)
                .Append(new ConversationCategory("custom-abc", "活动筹备", false)).ToArray(),
            Assignments = new Dictionary<string, string> { ["group:12345"] = "custom-abc", ["group:67890"] = "social" },
            CollapsedCategoryIds = new HashSet<string> { "academic", "friends" }
        };
        var restored = ConversationGroupingPreferences.Decode("test-account", ConversationGroupingPreferences.Encode("test-account", state));
        Assert.Equal(state.Categories, restored.Categories);
        Assert.Equal(state.Assignments.OrderBy(item => item.Key), restored.Assignments.OrderBy(item => item.Key));
        Assert.True(restored.CollapsedCategoryIds.SetEquals(state.CollapsedCategoryIds));
        Assert.Equal("通知与学业", restored.Categories[0].Name);
    }

    [Fact]
    public void CodecBindsSavedOrganizationToOneAccount()
    {
        var bytes = ConversationGroupingPreferences.Encode("first-account", ConversationGroupingDefaults.CreateState());
        Assert.Throws<InvalidDataException>(() => ConversationGroupingPreferences.Decode("second-account", bytes));
        Assert.DoesNotContain("first-account", Encoding.UTF8.GetString(bytes));
        Assert.NotEqual(ConversationGroupingPreferences.AccountDigest("first-account"), ConversationGroupingPreferences.AccountDigest("second-account"));
    }

    [Fact]
    public void LegacyV1LoadsWithoutDiscoveryAndV2PersistsPendingAndPrivateAssignments()
    {
        var state = ConversationGroupingDefaults.CreateState();
        var legacy = JsonNode.Parse(ConversationGroupingPreferences.Encode("account", state))!.AsObject();
        legacy["schema"] = "qq-ai-conversation-grouping/v1"; legacy.Remove("discovery");
        Assert.Null(ConversationGroupingPreferences.Decode("account", Encoding.UTF8.GetBytes(legacy.ToJsonString())).Discovery);
        var known = new HashSet<string> { "12345", "qqdm:10001:20001" };
        state = state with
        {
            Assignments = new Dictionary<string, string> { ["qqdm:10001:20001"] = "friends" },
            Discovery = new(known, ["12345"], ["12345"])
        };
        known.Add("caller-mutated");
        var restored = ConversationGroupingPreferences.Decode("account", ConversationGroupingPreferences.Encode("account", state));
        Assert.Equal("friends", restored.Assignments["qqdm:10001:20001"]);
        Assert.True(restored.Discovery!.KnownScopeKeys.SetEquals(["12345", "qqdm:10001:20001"]));
        Assert.True(restored.Discovery.PendingScopeKeys.SetEquals(["12345"]));
        Assert.True(restored.Discovery.NotifiedScopeKeys.SetEquals(["12345"]));
        Assert.Throws<InvalidDataException>(() => ConversationGroupingPreferences.Decode("another-account", ConversationGroupingPreferences.Encode("account", state)));
    }

    [Fact]
    public void DiscoveryRejectsDanglingPendingUnknownFieldsAndDuplicateKeys()
    {
        var state = ConversationGroupingDefaults.CreateState();
        Assert.Throws<InvalidDataException>(() => ConversationGroupingPreferences.Encode("account", state with { Discovery = new([], ["unknown"], []) }));
        Assert.Throws<InvalidDataException>(() => ConversationGroupingPreferences.Encode("account", state with { Discovery = new(["known"], [], ["known"]) }));
        Assert.Throws<InvalidDataException>(() => ConversationGroupingPreferences.Encode("account", state with { Discovery = new(["bad\nkey"], [], []) }));
        var valid = JsonNode.Parse(ConversationGroupingPreferences.Encode("account", state with { Discovery = new(["known"], ["known"], []) }))!.AsObject();
        valid["discovery"]!["known"] = new JsonArray("known", "known");
        Assert.Throws<InvalidDataException>(() => ConversationGroupingPreferences.Decode("account", Encoding.UTF8.GetBytes(valid.ToJsonString())));
        valid["discovery"]!["known"] = new JsonArray("known"); valid["discovery"]!["unexpected"] = true;
        Assert.Throws<InvalidDataException>(() => ConversationGroupingPreferences.Decode("account", Encoding.UTF8.GetBytes(valid.ToJsonString())));
    }

    [Fact]
    public void DuplicateAssignmentsAndForeignPropertiesAreRejected()
    {
        var valid = Encoding.UTF8.GetString(ConversationGroupingPreferences.Encode("account", ConversationGroupingDefaults.CreateState()));
        var duplicate = valid.Replace("\"assignments\":{}", "\"assignments\":{\"group:1\":\"social\",\"group:1\":\"campus\"}", StringComparison.Ordinal);
        Assert.NotEqual(valid, duplicate);
        Assert.Throws<InvalidDataException>(() => ConversationGroupingPreferences.Decode("account", Encoding.UTF8.GetBytes(duplicate)));
        var root = JsonNode.Parse(valid)!.AsObject();
        root["autoReceive"] = true;
        Assert.Throws<InvalidDataException>(() => ConversationGroupingPreferences.Decode("account", Encoding.UTF8.GetBytes(root.ToJsonString())));
    }

    [Fact]
    public void DanglingAssignmentsCannotHideGroupsOrCreateAnUnknownCategory()
    {
        var state = ConversationGroupingDefaults.CreateState() with
        { Assignments = new Dictionary<string, string> { ["group:1"] = "missing" } };
        Assert.Throws<InvalidDataException>(() => ConversationGroupingPreferences.Encode("account", state));
    }

    [Fact]
    public void BuiltInCategoriesAreRetainedAndCannotBeSpoofed()
    {
        var state = ConversationGroupingDefaults.CreateState();
        Assert.Throws<InvalidDataException>(() => ConversationGroupingPreferences.Encode("account", state with { Categories = state.Categories.Skip(1).ToArray() }));
        Assert.Throws<InvalidDataException>(() => ConversationGroupingPreferences.Encode("account", state with
        { Categories = state.Categories.Append(new ConversationCategory("custom-test", "自建", true)).ToArray() }));
        Assert.Throws<InvalidDataException>(() => ConversationGroupingPreferences.Encode("account", state with
        { Categories = state.Categories.Append(new ConversationCategory("custom-test", "校园生活", false)).ToArray() }));
    }

    [Theory]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData("account\n")]
    public void InvalidAccountBindingsAreRejected(string account) =>
        Assert.Throws<InvalidDataException>(() => ConversationGroupingPreferences.AccountDigest(account));

    [Fact]
    public void EmptyOversizedAndMalformedFilesAreRejected()
    {
        Assert.Throws<InvalidDataException>(() => ConversationGroupingPreferences.Decode("account", Array.Empty<byte>()));
        Assert.Throws<InvalidDataException>(() => ConversationGroupingPreferences.Decode("account", new byte[ConversationGroupingPreferences.MaximumBytes + 1]));
        Assert.Throws<InvalidDataException>(() => ConversationGroupingPreferences.Decode("account", Encoding.UTF8.GetBytes("{")));
    }
}
