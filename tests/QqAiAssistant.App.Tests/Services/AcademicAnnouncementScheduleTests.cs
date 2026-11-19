using System.Text.Json;
using QqAiAssistant.App.Services.AcademicWorkflow;
using QqAiAssistant.App.Services.LocalAi;

namespace QqAiAssistant.App.Tests.Services;

public sealed class AcademicAnnouncementScheduleTests
{
    private static readonly DateTimeOffset Sent = new(2026, 11, 12, 4, 20, 44, TimeSpan.Zero);
    private const string Title = "拼豆手作活动";
    private const string Heading = "【活动预告】一起亲近自然｜拼豆手作活动温暖返场";
    // Synthetic announcement preserving the reported paragraph/emoji layout. The link also
    // contains a date-like UUID fragment, which must not be treated as another arrangement.
    private const string Announcement = Heading + "\n" +
        "⭐期中刚过，来拼豆手作放松两小时！动植物图样任选，材料免费提供。\n" +
        "✨ 活动内容：\n" +
        "▫ 沉浸式拼豆创作 —— 一人一份工具，全流程自由创作\n" +
        "❗名额仅限30人，先到先得！\n" +
        "⏰ 时间：11月15日（周日）18:00-20:00\n" +
        "📍 地点：费B-201\n" +
        "👉 报名链接：https://example.invalid/forms/ab123e20-5abc-4321-9abc-1a923bcde99f/\n" +
        "@全体成员";

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task SingleAnnouncementKeepsItsDistantDecoratedSchedule(bool wholeQuote, bool modelSuppliesSchedule)
    {
        var result = await Extract(Announcement, wholeQuote ? Announcement : Heading, modelSuppliesSchedule);

        Assert.Equal(new DateOnly(2026, 11, 15), result.Date);
        Assert.Equal(new TimeOnly(18, 0), result.Time);
        Assert.Equal(new TimeOnly(20, 0), result.EndTime);
        Assert.Equal(Announcement, result.Evidence);
        Assert.False(result.NeedsReview);
    }

    [Theory]
    [InlineData("⏰ 时间：11月15日（周日）18:00-20:00")]
    [InlineData("🗓️ 活动日期：11月15日（周日）\n🕕 开始时间：18:00-20:00")]
    public async Task BlankLinesAndUnicodeDecorationsDoNotLoseTheOnlySchedule(string fields)
    {
        var original = Heading + "\r\n\r\n材料由组织方提供，完成作品后可以带走。\r\n\r\n" + fields;
        var result = await Extract(original, Heading);
        Assert.Equal(new DateOnly(2026, 11, 15), result.Date);
        Assert.Equal(new TimeOnly(18, 0), result.Time);
        Assert.Equal(new TimeOnly(20, 0), result.EndTime);
        Assert.Equal(original, result.Evidence);
    }

    [Theory]
    [InlineData("【活动预告】摄影讲座\n⏰ 时间：11月15日18:00-20:00")]
    [InlineData("摄影讲座\n⏰ 时间：11月15日18:00-20:00")]
    [InlineData("另：摄影讲座\n⏰ 时间：11月15日18:00-20:00")]
    [InlineData("⏰ 时间：11月15日18:00-20:00\n时间：11月16日19:00-20:00")]
    [InlineData("⏰ 时间：11月15日18:00-20:00\n时间：11月15日20:00-21:00")]
    public async Task AnotherEventOrCompetingScheduleIsNotBorrowed(string following)
    {
        var result = await Extract(Heading + "\n材料工具免费提供。\n" + following, Heading, modelSuppliesSchedule: true);
        Assert.Null(result.Date);
        Assert.Null(result.Time);
        Assert.Null(result.EndTime);
        Assert.True(result.NeedsReview);
    }

    [Fact]
    public async Task IncorrectModelDateIsNotOverwrittenByAnOtherwiseClearField()
    {
        var result = await Extract(Announcement, Heading, modelSuppliesSchedule: true, date: "2026-11-16");
        Assert.Null(result.Date);
        Assert.True(result.NeedsReview);
    }

    [Fact]
    public void ExistingUndatedCandidateCanRecoverTheSameGroundedSchedule()
    {
        var old = new AcademicCandidate(Title, AcademicItemKind.Event, Heading, NeedsReview: true);
        var result = AcademicNoticeExtractor.RecoverGroundedSchedule(old, Notice(Announcement));
        Assert.Equal(new DateOnly(2026, 11, 15), result.Date);
        Assert.Equal(new TimeOnly(18, 0), result.Time);
        Assert.Equal(new TimeOnly(20, 0), result.EndTime);
        Assert.Equal(Announcement, result.Evidence);
        Assert.True(result.NeedsReview);
    }

    private static async Task<AcademicCandidate> Extract(string original, string quote,
        bool modelSuppliesSchedule = false, string date = "2026-11-15")
    {
        var item = new Dictionary<string, object?>
        {
            ["title"] = Title, ["kind"] = "event", ["evidence"] = quote, ["change"] = "create",
            ["needs_review"] = false
        };
        if (modelSuppliesSchedule)
        {
            item["date"] = date;
            item["date_quote"] = "11月15日";
            item["time"] = "18:00";
            item["time_quote"] = "18:00";
            item["end_time"] = "20:00";
            item["end_time_quote"] = "20:00";
        }
        var response = JsonSerializer.Serialize(new[] { new { source = "m1", items = new[] { item } } });
        return Assert.Single((await new AcademicNoticeExtractor(new Client(response)).ExtractAsync([Notice(original)]))["announcement"]);
    }

    private static AcademicNotice Notice(string text) => new(new("announcement", "group", "合成活动通知群", Sent), text);

    private sealed class Client(string response) : ILocalAiClient
    {
        public Task<IReadOnlyList<AiModel>> GetModelsAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<AiCompletion> CompleteAsync(AiRequest request, CancellationToken cancellationToken = default) =>
            Task.FromResult(new AiCompletion(response, AiCompletionStatus.Completed, "stop"));
    }
}
