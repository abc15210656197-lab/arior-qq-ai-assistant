using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using QqAiAssistant.App.Services.AcademicWorkflow;
using QqAiAssistant.Platform.Windows.Storage;

namespace QqAiAssistant.App.Tests.Services;

/// <summary>规则组设置里的“整理时读取”和“上下文窗口”：默认值、旧数据兼容、校验和保存。</summary>
public sealed class AcademicReadingOptionsTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 14, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void DefaultsKeepTheEarlierWindowAndDifferByMode()
    {
        var official = AcademicReadingOptions.For(AcademicReadingMode.Official);
        Assert.True(official.ReadWebLinks);
        Assert.True(official.ReadImages);
        Assert.True(official.ReadFiles);
        Assert.Equal(AcademicNoticeContextSelector.NearbyWindow, official.Before);
        Assert.Equal(AcademicNoticeContextSelector.NearbyWindow, official.After);
        Assert.Equal(AcademicNoticeContextSelector.MaximumPerNotice, official.MaxMessages);
        Assert.Equal(TimeSpan.FromDays(7), official.MaximumBefore);
        Assert.Equal(TimeSpan.FromDays(2), official.MaximumAfter);
        Assert.Equal(24, official.MaxTotalMessages);
        Assert.Equal(2, official.LookupRounds);

        var community = AcademicReadingOptions.For(AcademicReadingMode.Community);
        Assert.True(community.ReadWebLinks);
        Assert.False(community.ReadImages);
        Assert.False(community.ReadFiles);
        Assert.Equal(TimeSpan.FromDays(1), community.MaximumBefore);
        Assert.Equal(TimeSpan.FromHours(12), community.MaximumAfter);
        Assert.Equal(16, community.MaxTotalMessages);
        Assert.Equal(1, community.LookupRounds);
        Assert.True(official.IsValid);
        Assert.True(community.IsValid);
        Assert.Equal(AcademicContextWindow.Default, official.Window);
    }

    [Fact]
    public void ARuleSavedBeforeTheOptionsLoadsWithItsModeDefaults()
    {
        var json = """
            {"Id":"official","Name":"官方通知","Mode":0,"Instructions":"","CategoryIds":["academic"],"GroupIds":[],"IsFallback":false,"ReviewAnswers":null}
            """;
        var rule = JsonSerializer.Deserialize<AcademicReadingRule>(json)!;
        Assert.Null(rule.Reading);
        Assert.Equal(AcademicReadingOptions.OfficialDefaults, rule.Options);
        var community = rule with { Mode = AcademicReadingMode.Community };
        Assert.Equal(AcademicReadingOptions.CommunityDefaults, community.Options);
    }

    [Fact]
    public void CustomOptionsRoundTripThroughJsonAndTheStore()
    {
        var custom = AcademicReadingOptions.OfficialDefaults with
        {
            ReadImages = false, ReadFiles = false, MinutesBefore = 30, MaxMessages = 12,
            MaxMinutesBefore = 3 * 24 * 60, MaxTotalMessages = 20, LookupRounds = 3
        };
        AcademicReadingRule[] rules =
        [
            new("official", "官方通知", AcademicReadingMode.Official, "", ["academic"], [], Reading: custom),
            new("other", "其他群聊", AcademicReadingMode.Community, "", [], [], IsFallback: true)
        ];
        var json = JsonSerializer.Serialize(rules[0]);
        Assert.Equal(custom, JsonSerializer.Deserialize<AcademicReadingRule>(json)!.Reading);

        using var fixture = new ArchiveFixture();
        var store = fixture.Open();
        store.SaveReadingRules(AcademicWorkflowStore.NormalizeReadingRules(rules), Ids(), Ids(), Now);
        var saved = fixture.Open().ReadReadingRules();
        Assert.Equal(custom, saved[0].Reading);
        Assert.Equal(custom, saved[0].Options);
        // The fallback kept its mode defaults, which are not stored.
        Assert.Null(saved[1].Reading);
        Assert.Equal(AcademicReadingOptions.CommunityDefaults, saved[1].Options);
        var (payload, _) = fixture.Archive.ReadAcademicWorkflowState("10001");
        var stored = JsonNode.Parse(payload!)!["ReadingRules"]!.AsArray();
        Assert.NotNull(stored[0]!["Reading"]);
        Assert.Null(stored[1]!["Reading"]);
    }

    [Fact]
    public void LegacyChatReviewFieldsAreIgnoredWhenLoadingSavedGroupRules()
    {
        const string account = "10001";
        using var fixture = new ArchiveFixture();
        var store = fixture.Open();
        var rules = AcademicReadingRule.Defaults();
        rules[0] = rules[0] with { Reading = AcademicReadingOptions.OfficialDefaults with { VerifyWithAi = false } };
        store.SaveReadingRules(rules, Ids(), Ids(), Now);
        var (payload, _) = fixture.Archive.ReadAcademicWorkflowState(account);
        var legacy = JsonNode.Parse(payload!)!;
        var legacyRules = legacy["ReadingRules"]!.AsArray();
        legacyRules[0]!["ReviewAnswers"] = true;
        legacyRules[1]!["review_answers"] = "obsolete";
        fixture.Archive.WriteAcademicWorkflowState(account, payload, legacy.ToJsonString(), [], []);

        store = fixture.Open();
        var loaded = store.ReadReadingRules();
        Assert.True(loaded[0].VerifiesExtractionWithProgram);
        Assert.False(loaded[0].VerifiesExtractionWithAi);
        Assert.False(loaded[1].VerifiesExtractionWithProgram);
        Assert.False(loaded[1].VerifiesExtractionWithAi);
        loaded[0] = loaded[0] with { Name = "课程通知" };
        store.SaveReadingRules(loaded, Ids(), Ids(), Now);

        var (saved, _) = fixture.Archive.ReadAcademicWorkflowState(account);
        var savedRules = JsonNode.Parse(saved!)!["ReadingRules"]!.AsArray();
        Assert.False(savedRules[0]!.AsObject().ContainsKey("ReviewAnswers"));
        Assert.False(savedRules[1]!.AsObject().ContainsKey("review_answers"));
    }

    [Fact]
    public void SameComparesTheEffectiveOptions()
    {
        var rule = AcademicReadingRule.Defaults()[0];
        Assert.True(AcademicReadingRule.Same(rule, rule with { Reading = AcademicReadingOptions.OfficialDefaults }));
        Assert.False(AcademicReadingRule.Same(rule, rule with { Reading = AcademicReadingOptions.OfficialDefaults with { ReadImages = false } }));
        Assert.False(AcademicReadingRule.Same(rule, rule with { Reading = AcademicReadingOptions.OfficialDefaults with { LookupRounds = 0 } }));
        // Unset options follow the mode, so changing the mode changes them.
        Assert.False(AcademicReadingRule.Same(rule, rule with { Mode = AcademicReadingMode.Community }));
    }

    [Fact]
    public void NormalizingClampsDropsDefaultsAndClearsTheSkippedRule()
    {
        var wide = AcademicReadingOptions.OfficialDefaults with
        {
            MinutesBefore = 120, MaxMinutesBefore = 15, MaxMessages = 30, MaxTotalMessages = 4, LookupRounds = 9, MinutesAfter = -5
        };
        Assert.False(wide.IsValid);
        var normalized = wide.Normalized();
        Assert.True(normalized.IsValid);
        Assert.Equal(120, normalized.MaxMinutesBefore);
        Assert.Equal(AcademicReadingOptions.MaximumMessages, normalized.MaxMessages);
        Assert.Equal(AcademicReadingOptions.MaximumMessages, normalized.MaxTotalMessages);
        Assert.Equal(AcademicReadingOptions.MaximumLookupRounds, normalized.LookupRounds);
        Assert.Equal(0, normalized.MinutesAfter);
        // A stored value outside its range is read clamped, never rejected.
        Assert.Equal(normalized, (AcademicReadingRule.Defaults()[0] with { Reading = wide }).Options);

        var rules = AcademicWorkflowStore.NormalizeReadingRules(
        [
            new("official", "官方通知", AcademicReadingMode.Official, "", ["academic"], [], Reading: wide),
            new("same", "默认", AcademicReadingMode.Community, "", [], ["g1"], Reading: AcademicReadingOptions.CommunityDefaults),
            AcademicReadingRule.ExclusionList(["muted"]) with { Reading = AcademicReadingOptions.OfficialDefaults with { ReadImages = false } },
            new("other", "其他群聊", AcademicReadingMode.Community, "", [], [], IsFallback: true)
        ]);
        Assert.Equal(normalized, rules[0].Reading);
        Assert.Null(rules[1].Reading);
        Assert.Null(rules[2].Reading);
        Assert.True(rules[2].IsExclusionList);
    }

    [Fact]
    public void LookupsNeverReachBeforeTheAuthorizedStartOrPastTheRuleLimit()
    {
        var options = AcademicReadingOptions.OfficialDefaults;
        var sent = Now;
        var authorized = Now.AddDays(-3);
        Assert.Equal(authorized, options.EarliestLookup(sent, authorized));
        Assert.Equal(sent.AddDays(-7), options.EarliestLookup(sent, sent.AddDays(-30)));

        var first = AcademicLookupWindow.Earlier(options, sent, 1, sent.AddDays(-30))!.Value;
        var second = AcademicLookupWindow.Earlier(options, sent, 2, sent.AddDays(-30))!.Value;
        Assert.Equal(sent, first.End);
        Assert.True(second.Start < first.Start);
        Assert.Equal(sent - options.Before - TimeSpan.FromDays(1), first.Start);
        for (var round = 1; round <= 3; round++)
        {
            var clamped = AcademicLookupWindow.Earlier(options, sent, round, authorized)!.Value;
            Assert.True(clamped.Start >= authorized);
            Assert.True(clamped.Start >= sent - options.MaximumBefore);
            var after = AcademicLookupWindow.Later(options, sent, round, sent.AddDays(30))!.Value;
            Assert.Equal(sent, after.Start);
            Assert.True(after.End <= sent + options.MaximumAfter);
        }
        Assert.Equal(sent.AddDays(-7), AcademicLookupWindow.Earlier(options with { MaxMinutesBefore = 7 * 24 * 60 }, sent, 30, sent.AddDays(-60))!.Value.Start);
        // Nothing after now, and nothing at all when the notice is at the authorized start or no later window exists yet.
        Assert.Equal(sent.AddHours(1), AcademicLookupWindow.Later(options, sent, 1, sent.AddHours(1))!.Value.End);
        Assert.Null(AcademicLookupWindow.Later(options, sent, 1, sent));
        Assert.Null(AcademicLookupWindow.Earlier(options, sent, 1, sent));
        Assert.Null(AcademicLookupWindow.Later(options with { MinutesAfter = 0, MaxMinutesAfter = 0 }, sent, 1, sent.AddDays(1)));
    }

    [Fact]
    public void CommunityOverlapLimitControlsCarryOverTranscriptCount()
    {
        var rows = new[]
        {
            new AcademicNotice(new("old-1", "g1", "社团群", Now.AddHours(-3), IsCommunity: true), "前序消息 1"),
            new AcademicNotice(new("old-2", "g1", "社团群", Now.AddHours(-2), IsCommunity: true), "前序消息 2"),
            new AcademicNotice(new("new-1", "g1", "社团群", Now, IsCommunity: true), "本轮待整理消息")
        };
        var none = Assert.Single(AcademicCommunityReadBatch.Plan(rows, Now.AddMinutes(-30), new HashSet<string>(), _ => 0));
        Assert.Empty(none.Transcript);

        var one = Assert.Single(AcademicCommunityReadBatch.Plan(rows, Now.AddMinutes(-30), new HashSet<string>(), _ => 1));
        Assert.Equal("old-2", Assert.Single(one.Transcript).Source.MessageId);

        var all = Assert.Single(AcademicCommunityReadBatch.Plan(rows, Now.AddMinutes(-30), new HashSet<string>(),
            _ => AcademicReadingOptions.Unlimited));
        Assert.Equal(2, all.Transcript.Count);
    }

    private static HashSet<string> Ids(params string[] ids) => ids.ToHashSet(StringComparer.Ordinal);

    private sealed class ArchiveFixture : IDisposable
    {
        private readonly string _path = Path.Combine(@"D:\QQ-AI-Assistant\Temp", "academic-reading-options-" + Guid.NewGuid().ToString("N") + ".db");
        private readonly byte[] _key = RandomNumberGenerator.GetBytes(32);
        private EncryptedMessageArchive? _archive;
        internal EncryptedMessageArchive Archive => _archive!;

        internal AcademicWorkflowStore Open()
        {
            _archive?.Dispose();
            _archive = EncryptedMessageArchive.OpenForTests(_path, _key);
            _archive.BindAccount("10001");
            return new(_archive, "10001");
        }

        public void Dispose()
        {
            _archive?.Dispose();
            CryptographicOperations.ZeroMemory(_key);
            foreach (var suffix in new[] { "", "-wal", "-shm", "-journal" }) File.Delete(_path + suffix);
        }
    }
}
