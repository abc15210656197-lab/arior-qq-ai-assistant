using QqAiAssistant.App.ViewModels;

namespace QqAiAssistant.App.Tests.ViewModels;

public sealed class TimeRangeViewModelTests
{
    private static readonly TimeZoneInfo UtcPlusEight =
        TimeZoneInfo.CreateCustomTimeZone(
            "qq-ai-test-utc-plus-eight",
            TimeSpan.FromHours(8),
            "UTC+08 test",
            "UTC+08 test");

    [Fact]
    public void ExactValuesAreLocalWhileQueryValuesAreUtc()
    {
        var range = new TimeRangeViewModel(
            DateTimeOffset.Parse("2026-08-20T00:00:00Z"),
            DateTimeOffset.Parse("2026-08-20T04:00:00Z"),
            UtcPlusEight);

        Assert.Equal(TimeSpan.FromHours(8), range.StartLocalInclusive.Offset);
        Assert.Equal(8, range.StartLocalInclusive.Hour);
        Assert.Equal(
            DateTimeOffset.Parse("2026-08-20T00:00:00Z"),
            range.StartUtcInclusive);
        Assert.Equal(
            DateTimeOffset.Parse("2026-08-20T04:00:00Z"),
            range.EndUtcExclusive);
        Assert.Equal("2026-08-20 08:00", range.StartLocalText);
        Assert.Equal("2026-08-20 12:00", range.EndLocalText);
        Assert.Contains("本地时区", range.RangeExplanation, StringComparison.Ordinal);
        Assert.Contains("[起始, 结束)", range.RangeExplanation, StringComparison.Ordinal);
    }

    [Fact]
    public void SliderAndExactValuesStayInSync()
    {
        var range = new TimeRangeViewModel(
            DateTimeOffset.Parse("2026-08-20T00:00:00Z"),
            DateTimeOffset.Parse("2026-08-20T04:00:00Z"),
            UtcPlusEight);

        range.StartSliderValue = 60;
        range.EndSliderValue = 180;

        Assert.Equal(60, range.StartSliderValue);
        Assert.Equal(180, range.EndSliderValue);
        Assert.Equal(
            DateTimeOffset.Parse("2026-08-20T01:00:00Z"),
            range.StartUtcInclusive);
        Assert.Equal(
            DateTimeOffset.Parse("2026-08-20T03:00:00Z"),
            range.EndUtcExclusive);

        range.StartLocalInclusive =
            TimeZoneInfo.ConvertTime(
                DateTimeOffset.Parse("2026-08-20T02:00:00Z"),
                UtcPlusEight);

        Assert.Equal(120, range.StartSliderValue);
        Assert.Equal("2026-08-20 10:00", range.StartLocalText);
    }

    [Fact]
    public void SliderMaintainsAPositiveHalfOpenRange()
    {
        var range = new TimeRangeViewModel(
            DateTimeOffset.Parse("2026-08-20T00:00:00Z"),
            DateTimeOffset.Parse("2026-08-20T04:00:00Z"),
            UtcPlusEight);

        range.StartSliderValue = range.SliderMaximum;

        Assert.True(range.IsValid);
        Assert.True(range.EndSliderValue > range.StartSliderValue);
        Assert.Equal(range.SliderStepMinutes, range.EndSliderValue - range.StartSliderValue);
    }

    [Fact]
    public void ExactFieldsCanExposeAnInvalidRangeForTheUiToCorrect()
    {
        var range = new TimeRangeViewModel(
            DateTimeOffset.Parse("2026-08-20T00:00:00Z"),
            DateTimeOffset.Parse("2026-08-20T04:00:00Z"),
            UtcPlusEight);

        range.SetRange(
            DateTimeOffset.Parse("2026-08-20T03:00:00Z"),
            DateTimeOffset.Parse("2026-08-20T02:00:00Z"));

        Assert.False(range.IsValid);
        Assert.Contains("晚于", range.ValidationMessage, StringComparison.Ordinal);
    }

    [Fact]
    public void SetRangeRaisesOneLogicalRangeChangedEvent()
    {
        var range = new TimeRangeViewModel(
            DateTimeOffset.Parse("2026-08-20T00:00:00Z"),
            DateTimeOffset.Parse("2026-08-20T04:00:00Z"),
            UtcPlusEight);
        var eventCount = 0;
        range.RangeChanged += (_, _) => eventCount++;

        range.SetRange(
            DateTimeOffset.Parse("2026-08-20T01:00:00Z"),
            DateTimeOffset.Parse("2026-08-20T03:00:00Z"));

        Assert.Equal(1, eventCount);
    }

    [Fact]
    public void InvalidVisibleTextInvalidatesTheQueriedRange()
    {
        var range = new TimeRangeViewModel(
            DateTimeOffset.Parse("2026-08-20T00:00:00Z"),
            DateTimeOffset.Parse("2026-08-20T04:00:00Z"),
            UtcPlusEight);
        var originalStart = range.StartUtcInclusive;

        range.StartLocalText = "不是时间";

        Assert.False(range.AreTextInputsValid);
        Assert.False(range.IsValid);
        Assert.Equal(originalStart, range.StartUtcInclusive);
        Assert.Contains("yyyy-MM-dd HH:mm", range.ValidationMessage, StringComparison.Ordinal);

        range.StartLocalText = "2026-08-20 09:00";

        Assert.True(range.AreTextInputsValid);
        Assert.True(range.IsValid);
        Assert.Equal(
            DateTimeOffset.Parse("2026-08-20T01:00:00Z"),
            range.StartUtcInclusive);
    }
}
