using QqAiAssistant.App.Services.LocalAi;

namespace QqAiAssistant.App.Tests.Services;

public sealed class FullReadTokenCalibrationTests
{
    // The reference counts were obtained with tiktoken 0.12.0 o200k_base on the
    // literal compact JSON below. These are text token counts without the CLI prompt.
    private const string ChineseRows =
        """[["q1a2b_100001","17:00:08","某某同学","本周三下午三点在教学楼 A201 召开新学期班会，请提前十分钟签到。",null],""" +
        """["q1a2b_100002","17:01:08","某某同学","选课补退选截止时间为 8 月 28 日 17:00，逾期系统关闭。",null],""" +
        """["q1a2b_100003","17:02:08","某某同学","老师，我刚在系统提交补选了，不过页面一直显示等待审核。大家有碰到吗？",null],""" +
        """["q1a2b_100004","17:03:08","某某同学","收到，今天晚上我会把报名表、分组名单和参考课件一起放在群文件。签到失败可以稍后补录。",null],""" +
        """["q1a2b_100005","17:04:08","某某同学","周五安排有调整，换到第二教学楼 401。请有海报或音频的同学周四下班之前发给我。",null],""" +
        """["q1a2b_100006","17:05:08","某某同学","我也在等结果，早上打开以后出现了提示：“活动暂未开始”。",null],""" +
        """["q1a2b_100007","17:06:08","某某同学","文件夹入口是 https://example.com/course/CS101?week=03，记得先用学校账户登录。",null],""" +
        """["q1a2b_100008","17:07:08","某某同学","补充：到校登记不影响住宿安排，宿舍钥匙领取地点以昨晚发的表格为准。",null]]""";

    private const string TraditionalRows =
        """[["q1a2b_100001","17:00:08","某某同学","這個學期有許多與生活息息相關的課程安排，和同學一起討論這份資料可以幫助大家理解。請確認繳交時間與登記方式，並保留群組公告及附件。",null]]""";

    private const string EscapedRows =
        """[["q1a2b_100001","17:00:08","某某同学","第一行缩进：\u3000\u3000\"报错\"。C:\\QQ\\Archive\r\n第二行 \uD83E\uDD23。",null]]""";

    [Theory]
    [InlineData(ChineseRows, 399)]
    [InlineData(TraditionalRows, 78)]
    [InlineData(EscapedRows, 60)]
    public void CompactPlanningTargetsTheOfflineBpeScale(string rows, long actualTextTokens)
    {
        var estimate = RequestTokenEstimator.EstimateFullReadTokens(rows, calibrated: true);

        Assert.InRange((double)estimate / actualTextTokens, 1.0, 600_000.0 / 520_000);
        Assert.True(RequestTokenEstimator.EstimateUpperTokens(rows) > actualTextTokens * 1.5);
    }

    [Fact]
    public void RareHanUseConservativeScalarCosts()
    {
        // A deterministic sample spread over the BMP Han block, 393 o200k_base tokens.
        var rare = new string(Enumerable.Range(0, 200)
            .Select(i => (char)(0x4e00 + (i * 7129 + 3059) % 20_992)).ToArray());
        var planning = RequestTokenEstimator.EstimateFullReadTokens(rare, calibrated: true);
        var preflight = RequestTokenEstimator.EstimateFullReadSendTextTokens(rare, calibrated: true);
        Assert.InRange(planning, 381, 432);
        Assert.True(preflight >= 393);
    }

    [Fact]
    public async Task OversizedRareTextFailsBeforeAnyProviderDispatch()
    {
        var client = new CodexCliAiClient();
        var request = new AiRequest(CodexCliAiClient.ModelId, "总结", [new("original-message", new string('\u9fa5', 450_000))])
        {
            FullReadResponse = FullReadResponseKind.Findings
        };

        Assert.True(client.GetInputTokenUpperBound(request) > client.GetInputTokenLimit(request));
        var error = await Assert.ThrowsAsync<LocalAiException>(() => client.CompleteAsync(request));
        Assert.Equal("input_too_large", error.Code);
        Assert.True(error.RejectedBeforeDispatch);
    }

    [Fact]
    public void OnlyWideFullReadRequestsGetTheLargerWireCapAndKeepHeadroom()
    {
        const int availableWindow = 828_400;
        const int smallWindow = 131_072;
        const string wideModel = "gpt-6.1-terra";

        Assert.True(RequestTokenEstimator.SupportsCalibratedFullRead(availableWindow));
        Assert.False(RequestTokenEstimator.SupportsCalibratedFullRead(smallWindow));
        Assert.Equal(5_000_000, RequestTokenEstimator.MaxWireUtf8BytesForCodex(wideModel, true, availableWindow));
        Assert.Equal(2_600_000, RequestTokenEstimator.MaxWireUtf8BytesForCodex(wideModel, false, availableWindow));
        Assert.Equal(LocalAiRequestSizer.MaximumInputUtf8Bytes,
            RequestTokenEstimator.MaxWireUtf8BytesForCodex("unknown-small", true, smallWindow));
        var target = RequestTokenEstimator.PlanningInputTokenBudgetForWindow(availableWindow);
        var preflightAtTarget = RequestTokenEstimator.FullReadSendMargin(target) + RequestTokenEstimator.CodexCliBasePromptTokenReserve;
        Assert.True(preflightAtTarget < RequestTokenEstimator.HardInputTokenLimitForWindow(availableWindow));
        Assert.Equal(128_000, availableWindow - RequestTokenEstimator.HardInputTokenLimitForWindow(availableWindow));
    }
}
