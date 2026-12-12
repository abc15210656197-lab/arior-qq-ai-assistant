using System.Collections.Immutable;
using QqAiAssistant.App.Presentation;
using QqAiAssistant.App.Services.AcademicWorkflow;

namespace QqAiAssistant.App.Tests.Presentation;

public sealed class AcademicCardStatusTests
{
    // 2026-11-28 is a Saturday; 02:00 UTC is 10:00 in Beijing.
    private static readonly DateTimeOffset Saturday10 = DateTimeOffset.Parse("2026-11-28T02:00:00Z");
    private static readonly DateOnly Saturday = new(2026, 11, 28);
    private static readonly AcademicSource Source = new("m-1", "g-1", "合成课程群", Saturday10);

    private static string Day(DateOnly date) => AcademicDrawer.FormatCompactCardDay(date);

    private static AcademicRegistrationSession Session(DateOnly date, int hour, int endHour, string room, string title) =>
        new(date, new TimeOnly(hour, 0), new TimeOnly(endHour, 0), room, null, new(Source, title)) { Title = title };

    private static AcademicCandidate Registration(DateOnly deadline, params AcademicRegistrationSession[] sessions) =>
        new("合成工作坊报名", AcademicItemKind.Task, "原文", Date: deadline, Time: new TimeOnly(17, 0))
        {
            Registration = new AcademicRegistration("合成工作坊") { Sessions = ImmutableArray.Create(sessions) }
        };

    [Fact]
    public void An_open_registration_lists_the_deadline_before_the_activity()
    {
        var value = Registration(Saturday.AddDays(5), Session(Saturday.AddDays(7), 11, 12, "新教-202", "讲座"));

        var status = AcademicCardStatus.For(value, Saturday10);

        Assert.False(status.RegistrationClosed);
        Assert.Null(status.LeadDate);
        Assert.Equal(new[] { $"报名截止 {Day(Saturday.AddDays(5))} 17:00 · 还剩 5 天", $"活动 {Day(Saturday.AddDays(7))} 11:00" },
            status.Chips.Select(chip => chip.Text));
        Assert.All(status.Chips, chip => Assert.Equal(AcademicStatusTone.Normal, chip.Tone));
    }

    [Fact]
    public void A_deadline_within_two_days_stands_out()
    {
        var status = AcademicCardStatus.For(Registration(Saturday.AddDays(1), Session(Saturday.AddDays(3), 9, 10, "仙Ⅱ-201", "讲座")), Saturday10);

        Assert.Equal("明天 17:00 报名截止", status.Chips[0].Text);
        Assert.True(status.Chips[0].IsHighlight);
    }

    [Fact]
    public void After_the_deadline_the_activity_leads_and_the_deadline_is_shown_as_passed()
    {
        var value = Registration(Saturday.AddDays(-2),
            Session(Saturday, 11, 12, "新教-202", "上午一"), Session(Saturday, 11, 12, "新教-203", "上午二"),
            Session(Saturday, 14, 15, "新教-202", "下午"));

        var status = AcademicCardStatus.For(value, Saturday10);

        Assert.True(status.RegistrationClosed);
        Assert.Equal("今天 11:00 开始", status.Chips[0].Text);
        Assert.True(status.Chips[0].IsHighlight);
        Assert.Equal($"报名截止 {Day(Saturday.AddDays(-2))} 17:00", status.Chips[1].Text);
        Assert.True(status.Chips[1].IsPassed);
        Assert.Equal("今天 11-28", status.LeadDate);
        Assert.Equal("11:00 开始", status.LeadTime);
    }

    [Fact]
    public void A_running_session_reads_as_in_progress_and_the_next_one_follows_it()
    {
        var value = Registration(Saturday.AddDays(-2), Session(Saturday, 11, 12, "新教-202", "上午"), Session(Saturday, 14, 15, "新教-202", "下午"));

        Assert.Equal("进行中 11:00–12:00", AcademicCardStatus.For(value, Saturday10.AddMinutes(90)).Chips[0].Text);
        Assert.Equal("今天 14:00 开始", AcademicCardStatus.For(value, Saturday10.AddHours(2)).Chips[0].Text);
    }

    [Fact]
    [Trait("Case", "A-0044")]
    public void Workshop_card_advances_with_the_clock_without_new_messages()
    {
        // One saved registration throughout. The four parallel classes finish together.
        var day = new DateOnly(2031, 5, 10);
        var tomorrow = day.AddDays(1);
        var value = Registration(day.AddDays(-2),
            Session(day, 10, 11, "松楼101", "测光"), Session(day, 10, 11, "松楼102", "构图"),
            Session(day, 10, 11, "松楼103", "采音"), Session(day, 10, 11, "松楼104", "剪辑"),
            Session(tomorrow, 10, 11, "松楼201", "布光"), Session(tomorrow, 15, 16, "松楼202", "调色")) with
        {
            Time = new TimeOnly(20, 30),
            LayeredText = new(null, [], [new("入选结果公布", day.AddDays(-1), new(Source, "周五公布入选结果"))])
        };
        AcademicCardStatus At(int date, int hour, int minute = 0, int second = 0) =>
            AcademicCardStatus.For(value, new DateTimeOffset(2031, 5, date, hour, minute, second, TimeSpan.FromHours(8)));

        Assert.False(At(8, 20, 29, 59).RegistrationClosed);
        var deadline = At(8, 20, 30);
        Assert.False(deadline.RegistrationClosed);
        Assert.Equal("今天 20:30 报名截止", deadline.Chips[0].Text);
        var closed = At(8, 20, 30, 1);
        Assert.True(closed.RegistrationClosed);
        Assert.True(closed.Chips[1].IsPassed);
        Assert.Equal(Day(day), closed.LeadDate);
        Assert.Equal("10:00 开始", closed.LeadTime);

        // The result has a date but no time. It stays current for the whole Beijing day.
        Assert.False(At(9, 23, 59, 59).Chips.Single(chip => chip.KeyDate is not null).IsPassed);
        Assert.True(At(10, 0).Chips.Single(chip => chip.KeyDate is not null).IsPassed);
        Assert.Equal("今天 10:00 开始", At(10, 9, 59, 59).Chips[0].Text);
        Assert.Equal("进行中 10:00–11:00", At(10, 10).Chips[0].Text);
        Assert.Equal("进行中 10:00–11:00", At(10, 10, 59, 59).Chips[0].Text);

        var afterMorning = At(10, 11);
        Assert.True(afterMorning.RegistrationClosed);
        Assert.Equal("明天 05-11", afterMorning.LeadDate);
        Assert.Equal("10:00 开始", afterMorning.LeadTime);
        Assert.Equal("明天 10:00 开始", afterMorning.Chips[0].Text);
        Assert.True(afterMorning.Chips[0].IsHighlight);
        Assert.Equal(2, afterMorning.Chips.Count(chip => chip.IsPassed));

        Assert.Equal("进行中 10:00–11:00", At(11, 10).Chips[0].Text);
        Assert.Equal("今天 15:00 开始", At(11, 11).Chips[0].Text);
        Assert.Equal("进行中 15:00–16:00", At(11, 15).Chips[0].Text);
        var ended = At(11, 16);
        Assert.Null(ended.LeadDate);
        Assert.Null(ended.LeadTime);
        Assert.Equal(2, ended.Chips.Count);
        Assert.All(ended.Chips, chip => Assert.True(chip.IsPassed));
        var overview = AcademicSessionOverview.For(value.Registration)!;
        Assert.True(overview.StartsCollapsed);
        Assert.Equal(new[] { 4, 1, 1 }, overview.Slots.Select(slot => slot.Lines.Count));
    }

    [Fact]
    public void Past_registration_sessions_leave_the_stored_deadline_visible()
    {
        var value = Registration(Saturday.AddDays(-2), Session(Saturday, 11, 12, "新教-202", "上午"));

        var status = AcademicCardStatus.For(value, Saturday10.AddDays(1));

        Assert.True(status.RegistrationClosed);
        Assert.Null(status.LeadDate);
        Assert.Null(status.LeadTime);
        var chip = Assert.Single(status.Chips);
        Assert.Equal($"报名截止 {Day(Saturday.AddDays(-2))} 17:00", chip.Text);
        Assert.True(chip.IsPassed);

        var pastDay = new DateOnly(2000, 1, 2);
        var archivedRegistration = Registration(pastDay.AddDays(-1), Session(pastDay, 11, 12, "新教-202", "上午"));
        var row = new AcademicDrawer.AcademicDrawerRow(
            new AcademicItem("past-registration", archivedRegistration, AcademicItemStatus.Active, []), null,
            folder: AcademicItemDisposition.Pending);
        Assert.True(row.AsksParticipation);
        Assert.Equal("报上了", row.ParticipationAction);
    }

    [Fact]
    public void A_plain_event_only_gets_a_chip_when_it_is_near()
    {
        var later = new AcademicCandidate("合成讲座", AcademicItemKind.Event, "原文", Date: Saturday.AddDays(12), Time: new TimeOnly(19, 0));
        var today = later with { Date = Saturday, Time = new TimeOnly(15, 0) };

        Assert.Empty(AcademicCardStatus.For(later, Saturday10).Chips);
        var chip = Assert.Single(AcademicCardStatus.For(today, Saturday10).Chips);
        Assert.Equal("今天 15:00 开始", chip.Text);
        Assert.True(chip.IsHighlight);

        var elapsed = AcademicCardStatus.For(today with { EndTime = new TimeOnly(16, 0) }, Saturday10.AddHours(6));
        Assert.Empty(elapsed.Chips);
        Assert.Null(elapsed.LeadDate);
        Assert.Null(elapsed.LeadTime);
    }

    [Fact]
    public void A_plain_task_past_its_deadline_is_shown_as_passed()
    {
        var value = new AcademicCandidate("第 5 次作业", AcademicItemKind.Task, "原文", Date: Saturday.AddDays(-1), Time: new TimeOnly(18, 0));

        var chip = Assert.Single(AcademicCardStatus.For(value, Saturday10).Chips);

        Assert.Equal($"截止 {Day(Saturday.AddDays(-1))} 18:00", chip.Text);
        Assert.True(chip.IsPassed);
    }

    [Fact]
    public void Sessions_sharing_a_time_are_grouped_and_written_once()
    {
        string[] rooms = ["新教-202", "新教-203", "新教-204", "新教-301", "新教-304", "新教-302"];
        var sessions = rooms.Select((room, index) => Session(Saturday, 11, 12, room, $"讲题{index}"))
            .Append(Session(Saturday, 14, 15, "新教-202", "下午讲题")).ToArray();

        var overview = AcademicSessionOverview.For(new AcademicRegistration("合成工作坊") { Sessions = ImmutableArray.Create(sessions) })!;

        Assert.True(overview.StartsCollapsed);
        Assert.Equal($"共 7 场 · {Day(Saturday)} · 上午 11:00–12:00 6 场，下午 14:00–15:00 1 场", overview.Summary);
        Assert.Equal(new[] { "上午 11:00–12:00 · 6 场", "下午 14:00–15:00 · 1 场" }, overview.Slots.Select(slot => slot.Heading));
        Assert.Equal(new[] { "新教-202", "新教-203", "新教-204", "新教-301", "新教-302", "新教-304" },
            overview.Slots[0].Lines.Select(line => line.Room));
        Assert.Equal("下午讲题", Assert.Single(overview.Slots[1].Lines).Title);
    }

    [Fact]
    public void Two_sessions_are_listed_without_a_summary()
    {
        var overview = AcademicSessionOverview.For(new AcademicRegistration("合成讲座")
        {
            Sessions = ImmutableArray.Create(Session(Saturday, 9, 10, "仙Ⅱ-201", "第一场"), Session(Saturday, 14, 15, "仙Ⅱ-201", "第二场"))
        })!;

        Assert.Null(overview.Summary);
        Assert.False(overview.StartsCollapsed);
        Assert.Equal(2, overview.Slots.Count);
    }

    [Fact]
    public void Sessions_on_several_days_name_each_day()
    {
        var overview = AcademicSessionOverview.For(new AcademicRegistration("合成培训")
        {
            Sessions = ImmutableArray.Create(Session(Saturday, 9, 10, "A", "一"), Session(Saturday.AddDays(1), 9, 10, "A", "二"),
                Session(Saturday.AddDays(2), 19, 20, "A", "三"))
        })!;

        Assert.StartsWith($"共 3 场 · {Day(Saturday)} 至 {Day(Saturday.AddDays(2))} · ", overview.Summary);
        Assert.Equal($"{Day(Saturday.AddDays(2))} 晚上 19:00–20:00 · 1 场", overview.Slots[2].Heading);
    }

    [Fact]
    public void Same_day_ranges_kept_in_the_summary_appear_on_the_left_without_selecting_one()
    {
        const string quote = "12月2日规定时间前往。8:30-9:00——甲书院10:10-12:00——没课的同学12:30-13:00——甲书院";
        var source = Source with { SentAtUtc = new(2026, 12, 1, 1, 24, 0, TimeSpan.Zero) };
        var value = new AcademicCandidate("到场投票", AcademicItemKind.Event, quote, Date: new(2026, 12, 2),
            Details: "甲书院时段8:30–9:00或12:30–13:00。10:10–12:00没课的同学也可前往。");
        var row = new AcademicDrawer.AcademicDrawerRow(new("event", value, AcademicItemStatus.Active, [source]), null);

        Assert.Equal("08:30–09:00\n12:30–13:00\n10:10–12:00\n适用条件见摘要", row.CardEventSubLabel);
        Assert.Equal("当天几点未注明", AcademicDrawer.ScheduleTimeLabel(value));
        Assert.Null(row.Item.Value.Time);
    }

    [Theory]
    [InlineData("12月2日安排9:00–10:00或11:00–12:00", "09:00–10:00或14:00–15:00")]
    [InlineData("12月2日9:00–10:00，12月3日11:00–12:00", "09:00–10:00或11:00–12:00")]
    public void Another_date_or_an_unconfirmed_range_does_not_relabel_the_card(string quote, string summary)
    {
        var source = Source with { SentAtUtc = new(2026, 12, 1, 1, 24, 0, TimeSpan.Zero) };
        var value = new AcademicCandidate("到场办理", AcademicItemKind.Event, quote, Date: new(2026, 12, 2), Details: summary);
        var row = new AcademicDrawer.AcademicDrawerRow(new("event", value, AcademicItemStatus.Active, [source]), null);

        Assert.Equal("当天几点未注明", row.CardEventSubLabel);
    }

    [Fact]
    public void The_card_names_the_item_and_asks_whether_the_user_signed_up_after_the_deadline()
    {
        var today = AcademicScheduleClock.BeijingNow(DateTimeOffset.UtcNow).Today;
        var value = Registration(today.AddDays(-1), Session(today.AddDays(1), 11, 12, "新教-202", "讲座")) with
        {
            Details = "自愿报名，采用报名加互选模式。"
        };
        var row = new AcademicDrawer.AcademicDrawerRow(new AcademicItem("closed", value, AcademicItemStatus.Active, [Source]), null);

        Assert.Equal("合成工作坊报名", row.CardTitle);
        Assert.Equal("自愿报名，采用报名加互选模式。", row.CardDetails);
        Assert.Equal("报名已截止，你报上了吗？", row.ParticipationQuestion);
        Assert.Equal("报上了", row.ParticipationAction);
        Assert.Equal("没报", row.DeclineAction);
        Assert.Equal("明天 " + today.AddDays(1).ToString("MM-dd", System.Globalization.CultureInfo.InvariantCulture), row.CardEventDateLabel);
        Assert.Equal("11:00 开始", row.CardEventSubLabel);
    }
}
