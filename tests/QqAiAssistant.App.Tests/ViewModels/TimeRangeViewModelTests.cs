using QqAiAssistant.App.ViewModels;

namespace QqAiAssistant.App.Tests.ViewModels;

public sealed class TimeRangeViewModelTests
{
    [Fact]
    public void Timeline_interaction_is_idempotent_and_does_not_change_dates_or_following()
    {
        var start = DateTimeOffset.Parse("2026-10-20T00:00:00Z");
        var range = new TimeRangeViewModel(start, start.AddDays(2), TimeZoneInfo.Utc);
        var changes = new List<string?>();
        var rangeChanges = 0;
        range.PropertyChanged += (_, args) => changes.Add(args.PropertyName);
        range.RangeChanged += (_, _) => rangeChanges++;
        range.BeginTimelineInteraction();
        range.BeginTimelineInteraction();
        Assert.True(range.IsTimelineInteracting);
        Assert.Equal(start, range.StartUtcInclusive);
        Assert.Equal(0, rangeChanges);
        range.StartLocalInclusive = start.AddMinutes(1);
        Assert.Equal(1, rangeChanges);
        range.EndTimelineInteraction();
        range.EndTimelineInteraction();
        Assert.False(range.IsTimelineInteracting);
        Assert.False(range.FollowNow);
        Assert.Equal(2, changes.Count(name => name == nameof(TimeRangeViewModel.IsTimelineInteracting)));
    }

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
    public void TimelineInteractionStateIsObservableAndIdempotent()
    {
        var range = CalendarRange("2026-08-24T03:00:00Z");
        var propertyChanges = new List<string?>();
        range.PropertyChanged += (_, args) => propertyChanges.Add(args.PropertyName);

        Assert.False(range.IsTimelineInteracting);
        range.EndTimelineInteraction();
        Assert.Empty(propertyChanges);

        range.BeginTimelineInteraction();
        Assert.True(range.IsTimelineInteracting);
        range.BeginTimelineInteraction();
        Assert.Equal(new[] { nameof(TimeRangeViewModel.IsTimelineInteracting) }, propertyChanges);

        range.EndTimelineInteraction();
        Assert.False(range.IsTimelineInteracting);
        range.EndTimelineInteraction();
        Assert.Equal(
            new[]
            {
                nameof(TimeRangeViewModel.IsTimelineInteracting),
                nameof(TimeRangeViewModel.IsTimelineInteracting)
            },
            propertyChanges);
    }

    [Fact]
    public void TimelineInteractionDoesNotChangeRangeOrFollowingNow()
    {
        var range = CalendarRange("2026-08-24T03:00:00Z");
        range.FollowNow = true;
        range.TodayCommand.Execute(null);
        var originalStart = range.StartUtcInclusive;
        var originalEnd = range.EndUtcExclusive;
        var originalStartText = range.StartLocalText;
        var originalEndText = range.EndLocalText;
        var originalPreset = range.SelectedPreset;
        var originalHint = range.PresetHint;
        var rangeChanges = 0;
        range.RangeChanged += (_, _) => rangeChanges++;

        range.BeginTimelineInteraction();
        range.EndTimelineInteraction();

        Assert.Equal(originalStart, range.StartUtcInclusive);
        Assert.Equal(originalEnd, range.EndUtcExclusive);
        Assert.Equal(originalStartText, range.StartLocalText);
        Assert.Equal(originalEndText, range.EndLocalText);
        Assert.Equal(originalPreset, range.SelectedPreset);
        Assert.Equal(originalHint, range.PresetHint);
        Assert.True(range.FollowNow);
        Assert.Equal(0, rangeChanges);
    }

    [Fact]
    public void DateChangesStillRaiseRangeEventsDuringTimelineInteraction()
    {
        var range = CalendarRange("2026-08-24T03:00:00Z");
        range.TodayCommand.Execute(null);
        var rangeChanges = 0;
        range.RangeChanged += (_, _) => rangeChanges++;
        range.BeginTimelineInteraction();

        range.StartSliderValue += 60;
        range.EndSliderValue -= 60;

        Assert.True(range.IsTimelineInteracting);
        Assert.Equal(2, rangeChanges);
        Assert.Equal("2026-08-24 01:00", range.StartLocalText);
        Assert.Equal("2026-08-24 23:00", range.EndLocalText);
        Assert.True(range.IsValid);

        range.EndTimelineInteraction();
        Assert.Equal(2, rangeChanges);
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

    [Fact]
    public void TodayUsesCurrentDateInTheDisplayTimeZone()
    {
        var range = CalendarRange("2026-08-23T20:00:00Z");

        range.TodayCommand.Execute(null);

        Assert.Equal("今天", range.SelectedPreset);
        Assert.Equal("2026-08-24 00:00", range.StartLocalText);
        Assert.Equal("2026-08-25 00:00", range.EndLocalText);
        Assert.Equal(DateTimeOffset.Parse("2026-08-23T16:00:00Z"), range.StartUtcInclusive);
        Assert.Equal(DateTimeOffset.Parse("2026-08-24T16:00:00Z"), range.EndUtcExclusive);
        Assert.True(range.IsValid);
    }

    [Theory]
    [InlineData(3, "近 3 天", "2026-08-22 00:00")]
    [InlineData(7, "近 7 天", "2026-08-18 00:00")]
    public void RecentPresetsIncludeTodayAndThePrecedingCalendarDays(
        int dayCount,
        string label,
        string expectedStart)
    {
        var range = CalendarRange("2026-08-24T03:00:00Z");

        var command = dayCount == 3
            ? range.LastThreeDaysCommand
            : range.LastSevenDaysCommand;
        command.Execute(null);

        Assert.Equal(label, range.SelectedPreset);
        Assert.Equal(expectedStart, range.StartLocalText);
        Assert.Equal("2026-08-25 00:00", range.EndLocalText);
        Assert.True(range.IsValid);
    }

    [Fact]
    public void PresetClampsPartialLoadedCoverageAndExplainsIt()
    {
        var range = new TimeRangeViewModel(
            DateTimeOffset.Parse("2026-08-23T02:00:00Z"),
            DateTimeOffset.Parse("2026-08-24T04:00:00Z"),
            UtcPlusEight,
            new FixedTimeProvider(DateTimeOffset.Parse("2026-08-24T03:00:00Z")));

        range.LastThreeDaysCommand.Execute(null);

        Assert.Equal("2026-08-23 10:00", range.StartLocalText);
        Assert.Equal("2026-08-24 12:00", range.EndLocalText);
        Assert.Contains("重合的部分", range.PresetHint, StringComparison.Ordinal);
        Assert.True(range.IsValid);
    }

    [Theory]
    [InlineData(1, "今天")]
    [InlineData(3, "近 3 天")]
    [InlineData(7, "近 7 天")]
    public void OldSamplesFallbackToTheirLatestDayWithoutCallingItToday(
        int dayCount,
        string label)
    {
        var range = new TimeRangeViewModel(
            DateTimeOffset.Parse("2026-08-20T00:00:00Z"),
            DateTimeOffset.Parse("2026-08-24T08:41:00Z"),
            UtcPlusEight,
            new FixedTimeProvider(DateTimeOffset.Parse("2026-10-12T02:00:00Z")));

        var command = dayCount switch
        {
            1 => range.TodayCommand,
            3 => range.LastThreeDaysCommand,
            _ => range.LastSevenDaysCommand
        };
        command.Execute(null);

        Assert.Equal(label, range.SelectedPreset);
        Assert.Equal("2026-08-24 00:00", range.StartLocalText);
        Assert.Equal("2026-08-24 16:41", range.EndLocalText);
        Assert.Equal($"{label}没有已加载消息，显示最新样例日 2026-08-24。", range.PresetHint);
        Assert.True(range.IsValid);
    }

    [Fact]
    public void LatestSampleDayHonorsTheExclusiveMidnightBoundary()
    {
        var range = new TimeRangeViewModel(
            DateTimeOffset.Parse("2026-08-20T00:00:00Z"),
            DateTimeOffset.Parse("2026-08-23T16:00:00Z"),
            UtcPlusEight,
            new FixedTimeProvider(DateTimeOffset.Parse("2026-10-12T02:00:00Z")));

        range.TodayCommand.Execute(null);

        Assert.Equal("2026-08-23 00:00", range.StartLocalText);
        Assert.Equal("2026-08-24 00:00", range.EndLocalText);
        Assert.Contains("最新样例日 2026-08-23", range.PresetHint, StringComparison.Ordinal);
        Assert.True(range.IsValid);
    }

    [Fact]
    public void SelectingCustomPreservesTheRangeAndManualEditsSelectCustom()
    {
        var range = CalendarRange("2026-08-24T03:00:00Z");
        range.TodayCommand.Execute(null);
        var start = range.StartUtcInclusive;
        var end = range.EndUtcExclusive;

        range.CustomCommand.Execute(null);

        Assert.Equal("自定义", range.SelectedPreset);
        Assert.Equal(start, range.StartUtcInclusive);
        Assert.Equal(end, range.EndUtcExclusive);

        range.TodayCommand.Execute(null);
        range.StartSliderValue -= 30;
        Assert.Equal("自定义", range.SelectedPreset);
        Assert.True(range.IsValid);

        range.TodayCommand.Execute(null);
        range.EndLocalText = "无效时间";
        Assert.Equal("自定义", range.SelectedPreset);
        Assert.False(range.IsValid);
        Assert.Contains("有效", range.ValidationMessage, StringComparison.Ordinal);
    }

    [Fact]
    public void CalendarPresetRepairsInvalidTextAndRaisesOneRangeEvent()
    {
        var range = CalendarRange("2026-08-24T03:00:00Z");
        range.StartLocalText = "无效时间";
        var eventCount = 0;
        range.RangeChanged += (_, _) => eventCount++;

        range.TodayCommand.Execute(null);

        Assert.True(range.IsValid);
        Assert.Equal("2026-08-24 00:00", range.StartLocalText);
        Assert.Equal(1, eventCount);
    }

    private static TimeRangeViewModel CalendarRange(string utcNow) => new(
        DateTimeOffset.Parse("2026-08-16T16:00:00Z"),
        DateTimeOffset.Parse("2026-08-26T16:00:00Z"),
        UtcPlusEight,
        new FixedTimeProvider(DateTimeOffset.Parse(utcNow)));

    private sealed class FixedTimeProvider(DateTimeOffset utcNow) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => utcNow;
    }
}
