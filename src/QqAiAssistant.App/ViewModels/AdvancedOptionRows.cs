using QqAiAssistant.App.Services.AcademicWorkflow;

namespace QqAiAssistant.App.ViewModels;

/// <summary>
/// Builds advanced option rows. The rows of a rule group's checks are shown in 群组规则 next to that group's 程序复核 and
/// AI 复核 switches. They read and write the checks through <see cref="AcademicAdvancedOptions.WithChecks"/>, so a pick
/// becomes <c>AcademicRuleChecks.From(row.Apply(AcademicAdvancedOptions.Default.WithChecks(checks)))</c>.
/// </summary>
internal static class AdvancedOptionRows
{
    /// <summary>
    /// The sections of one rule group's checks with <paramref name="checks"/> selected. The review model offers the
    /// summary model, the same model one level lower, and each of <paramref name="models"/> (plus a saved model that is
    /// no longer listed, so the saved value still shows).
    /// </summary>
    internal static IReadOnlyList<AdvancedOptionSection> RuleChecks(IEnumerable<string> models, AcademicRuleChecks checks)
    {
        ArgumentNullException.ThrowIfNull(models);
        ArgumentNullException.ThrowIfNull(checks);
        AdvancedOptionSection[] sections =
        [
            new("AI 复核",
                "这个规则组的消息交给 AI 复核时：用哪个模型、哪些内容送去复核、按什么标准判断。",
            [
                ReviewModel(models, checks),
                Check(AcademicRuleCheckScope.ProgramAndAi, "程序已核实的日期，要不要再复核",
                    "程序在原文里找到了模型给出的日期，就算核实。这一项决定这类日期是否还交给 AI 再看一遍。",
                    options => options.VerifiedDateReview, (options, value) => options with { VerifiedDateReview = value },
                    isCoreCheck: true,
                    (AcademicVerifiedDateReview.WhenSeveralDates, "原文有几个日期时才复核",
                        "一条消息里出现两个及以上不同日期时，容易把日期配错事项，这时送复核；只有一个日期时直接采用。"),
                    (AcademicVerifiedDateReview.UnsettledOnly, "不复核",
                        "程序核实过的日期直接采用，只有程序没能核实的内容才送复核。"),
                    (AcademicVerifiedDateReview.All, "全部复核",
                        "每个带日期的事项都送复核。更稳，但每条这样的消息多一次模型调用。")),
                Check(AcademicRuleCheckScope.ProgramAndAi, "程序和模型读出的日期、时刻或用途不一致时",
                    "例如程序读成截止时间、模型读成开始时间，或者模型给出的日期在原文里找不到。",
                    options => options.ConflictResolution, (options, value) => options with { ConflictResolution = value },
                    isCoreCheck: true,
                    (AcademicConflictResolution.AdoptWhenReviewAgrees, "AI 复核同意就采用模型的",
                        "复核认可模型的读法时直接采用；不认可时留在待确认。"),
                    (AcademicConflictResolution.SuggestOnly, "只作为建议",
                        "模型的读法始终作为建议显示在原事项旁边，由你决定是否采用。")),
                Check(AcademicRuleCheckScope.Ai, "复核规则：“暂定”算不一致",
                    "原文说日期或时刻只是初定、暂定、待通知或可能变化时，复核判为不一致，事项留在待确认。只是别的细节不确定（例如要不要打印），不受影响。",
                    options => options.ReviewTentativeDates, (options, value) => options with { ReviewTentativeDates = value },
                    isCoreCheck: false,
                    (true, "开启", "暂定的时间不会直接放进周历。"), (false, "关闭", "复核不专门检查这一点。")),
                Check(AcademicRuleCheckScope.Ai, "复核规则：几个可选日期只取一个算不一致",
                    "原文给出“周六或周日”这类几个可选日期或时刻，而事项只记了其中一个时，复核判为不一致。",
                    options => options.ReviewSingleChosenOption, (options, value) => options with { ReviewSingleChosenOption = value },
                    isCoreCheck: false,
                    (true, "开启", "只取一个可选日期的事项留在待确认。"), (false, "关闭", "复核不专门检查这一点。")),
                Check(AcademicRuleCheckScope.Ai, "复核规则：不同章节、周次、场次是两件事",
                    "判断一条消息是否在改期或取消某个已存事项时，第 3 章和第 4 章的作业、第 5 周和第 6 周的活动按两件事处理。",
                    options => options.ReviewSeparateOccurrences, (options, value) => options with { ReviewSeparateOccurrences = value },
                    isCoreCheck: false,
                    (true, "开启", "不会把下一次的安排当成这一次的改期或取消。"), (false, "关闭", "复核不专门检查这一点。")),
                Check(AcademicRuleCheckScope.Ai, "复核规则：只说时段时不猜具体几点",
                    "原文只说“中午”“下午”“晚上”时，只有通常对应的时刻算一致（中午即 12:00）；猜成具体的几点几分，复核判为不一致。",
                    options => options.ReviewNoGuessedMinutes, (options, value) => options with { ReviewNoGuessedMinutes = value },
                    isCoreCheck: false,
                    (true, "开启", "猜出来的具体时刻不会被采用。"), (false, "关闭", "复核不专门检查这一点。"))
            ]),
            new("时刻的写法",
                "原文用口语写时刻时怎么记。",
            [
                Check(AcademicRuleCheckScope.Program, "“晚7点”这类写法",
                    "“最晚7点”是截止时间，不受这一项影响。",
                    options => options.EveningClock, (options, value) => options with { EveningClock = value },
                    isCoreCheck: false,
                    (AcademicEveningClock.Review, "交给 AI 复核",
                        "采用模型读出的时刻，但要经 AI 复核同意；没开 AI 复核时留在待确认。"),
                    (AcademicEveningClock.ReadLocally, "程序直接读成 19:00",
                        "程序自己把“晚7点”读成 19:00，不再等复核。")),
                Check(AcademicRuleCheckScope.Program, "只写了“中午前”这类说法、没有具体时刻时",
                    "说法里含“中午”，但没有几点几分。",
                    options => options.NoonWording, (options, value) => options with { NoonWording = value },
                    isCoreCheck: false,
                    (AcademicNoonWording.KeepWording, "保留原话", "事项显示“中午前”，不换算成具体时刻。"),
                    (AcademicNoonWording.Noon, "记成 12:00", "把含“中午”的说法记成 12:00。")),
                Check(AcademicRuleCheckScope.Program, "等待复核的事项，原文写的结束时间",
                    "例如“19:00–21:00”，开始时间要等 AI 复核时，结束时间怎么办。",
                    options => options.PendingEndTime, (options, value) => options with { PendingEndTime = value },
                    isCoreCheck: false,
                    (AcademicPendingEndTime.Review, "一起交给复核", "结束时间随开始时间一起送复核，同意后一起采用。"),
                    (AcademicPendingEndTime.Drop, "不记结束时间", "只记开始时间。"))
            ]),
            new("引用对不上时",
                "直接采信模型（关闭程序复核）时，模型引用的话在原消息里找不到怎么显示。",
            [
                Check(AcademicRuleCheckScope.ProgramOff, "模型引用的原文对不上时",
                    "开着程序复核时，对不上的引用会先由程序处理，这一项不起作用。",
                    options => options.UnverifiedQuoteDisplay, (options, value) => options with { UnverifiedQuoteDisplay = value },
                    isCoreCheck: true,
                    (AcademicUnverifiedQuoteDisplay.ModelQuote, "显示模型的引用", "证据处照样显示模型给出的那句话。"),
                    (AcademicUnverifiedQuoteDisplay.WholeMessage, "显示整条原消息", "证据处改为显示这条 QQ 消息的全文。"),
                    (AcademicUnverifiedQuoteDisplay.MarkUnverified, "显示引用并标“未核对”", "照样显示模型的引用，旁边标出“未核对”。"))
            ])
        ];
        var current = AcademicAdvancedOptions.Default.WithChecks(checks);
        foreach (var row in sections.SelectMany(section => section.Rows)) row.Restore(current);
        return sections;
    }

    /// <summary>The review model row: the summary model, the same model one level lower, or one of the listed models.</summary>
    private static AdvancedOptionRow ReviewModel(IEnumerable<string> models, AcademicRuleChecks checks)
    {
        const string same = "same", lower = "lower", model = "model:";
        var listed = models.Append(checks is { ReviewModel: AcademicReviewModel.Separate, ReviewModelId: { } saved } ? saved : null)
            .OfType<string>().Where(id => id.Length > 0).Distinct(StringComparer.Ordinal).ToArray();
        var choices = new List<(string Value, string Label, string Description)>
        {
            (same, "与整理用同一个模型", "和整理用同一个模型、同一档推理强度，只是另开一次调用。"),
            (lower, "同一个模型，推理强度低一档", "用量更少；这个模型没有更低的档位时，仍用原来的档位。")
        };
        choices.AddRange(listed.Select(id => (model + id, "改用 " + id,
            "复核改用这个模型。推理强度沿用整理的档位；这个模型没有该档位时用“高”。")));
        return Check(AcademicRuleCheckScope.Ai, "AI 复核用哪个模型",
            "AI 复核会另调一次模型核对整理结果。使用阿里云千问整理时，复核总是用同一个模型。",
            options => options.ReviewModel switch
            {
                AcademicReviewModel.LowerEffort => lower,
                AcademicReviewModel.Separate when options.ReviewModelId is { } id => model + id,
                _ => same
            },
            (options, value) => value == lower ? options with { ReviewModel = AcademicReviewModel.LowerEffort, ReviewModelId = null }
                : value.StartsWith(model, StringComparison.Ordinal)
                    ? options with { ReviewModel = AcademicReviewModel.Separate, ReviewModelId = value[model.Length..] }
                    : options with { ReviewModel = AcademicReviewModel.SameAsSummary, ReviewModelId = null },
            isCoreCheck: true,
            choices.ToArray());
    }

    internal static AdvancedOptionRow Row<T>(string title, string description, Func<AcademicAdvancedOptions, T> read,
        Func<AcademicAdvancedOptions, T, AcademicAdvancedOptions> write, params (T Value, string Label, string Description)[] choices)
        where T : notnull => Create(null, title, description, read, write, isCoreCheck: true, choices);

    internal static AdvancedOptionRow Toggle(string title, string description, Func<AcademicAdvancedOptions, bool> read,
        Func<AcademicAdvancedOptions, bool, AcademicAdvancedOptions> write, string whenOn, string whenOff) =>
        Row(title, description, read, write, (true, "开启", whenOn), (false, "关闭", whenOff));

    private static AdvancedOptionRow Check<T>(AcademicRuleCheckScope scope, string title, string description,
        Func<AcademicAdvancedOptions, T> read, Func<AcademicAdvancedOptions, T, AcademicAdvancedOptions> write,
        bool isCoreCheck, params (T Value, string Label, string Description)[] choices) where T : notnull =>
        Create(scope, title, description, read, write, isCoreCheck, choices);

    private static AdvancedOptionRow Create<T>(AcademicRuleCheckScope? scope, string title, string description,
        Func<AcademicAdvancedOptions, T> read, Func<AcademicAdvancedOptions, T, AcademicAdvancedOptions> write,
        bool isCoreCheck, (T Value, string Label, string Description)[] choices) where T : notnull =>
        new(title, description, choices.Select(choice => new AdvancedOptionChoice(choice.Label, choice.Description) { Value = choice.Value })
            .ToArray(), options => read(options), (options, value) => write(options, (T)value), scope, isCoreCheck);
}
