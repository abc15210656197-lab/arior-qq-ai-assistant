using QqAiAssistant.App.Services.AcademicWorkflow;

namespace QqAiAssistant.App.ViewModels;

/// <summary>One choice of an advanced option: the words the user picks, and what picking it does.</summary>
public sealed record AdvancedOptionChoice(string Label, string Description)
{
    internal object Value { get; init; } = null!;
}

/// <summary>A titled group of advanced options on the settings page.</summary>
public sealed record AdvancedOptionSection(string Title, string Description, IReadOnlyList<AdvancedOptionRow> Rows);

/// <summary>
/// One advanced option: a question, what it is about, and its choices with the saved one selected. Picking a choice
/// hands the new value to the owner, which saves it at once; restoring a saved value never counts as a pick.
/// </summary>
public sealed class AdvancedOptionRow : ObservableObject
{
    private readonly Func<AcademicAdvancedOptions, object> _read;
    private readonly Func<AcademicAdvancedOptions, object, AcademicAdvancedOptions> _write;
    private readonly object _defaultValue;
    private Action<AdvancedOptionRow>? _picked;
    private AdvancedOptionChoice _selected;
    private bool _restoring;

    internal AdvancedOptionRow(string title, string description, IReadOnlyList<AdvancedOptionChoice> choices,
        Func<AcademicAdvancedOptions, object> read, Func<AcademicAdvancedOptions, object, AcademicAdvancedOptions> write)
    {
        Title = title;
        Description = description;
        _read = read;
        _write = write;
        _defaultValue = read(AcademicAdvancedOptions.Default);
        Choices = choices.Select(choice => Equals(choice.Value, _defaultValue)
            ? choice with { Label = choice.Label + "（默认）" } : choice).ToArray();
        _selected = Choices.First(choice => Equals(choice.Value, _defaultValue));
    }

    public string Title { get; }
    public string Description { get; }
    public IReadOnlyList<AdvancedOptionChoice> Choices { get; }

    public AdvancedOptionChoice Selected
    {
        get => _selected;
        set
        {
            if (value is null || !Choices.Contains(value) || !SetProperty(ref _selected, value)) return;
            OnPropertyChanged(nameof(IsChanged));
            if (!_restoring) _picked?.Invoke(this);
        }
    }

    /// <summary>Whether the selected choice differs from the default (the choice made in the alignment review).</summary>
    public bool IsChanged => !Equals(_selected.Value, _defaultValue);

    internal void OnPicked(Action<AdvancedOptionRow> picked) => _picked = picked;

    internal AcademicAdvancedOptions Apply(AcademicAdvancedOptions options) => _write(options, _selected.Value);

    internal void Restore(AcademicAdvancedOptions options)
    {
        var saved = _read(options);
        _restoring = true;
        try { Selected = Choices.FirstOrDefault(choice => Equals(choice.Value, saved)) ?? Choices[0]; }
        finally { _restoring = false; }
    }
}

public sealed partial class MainWindowViewModel
{
    private AcademicAdvancedOptions _advancedOptions = AcademicAdvancedOptions.Default;
    private IReadOnlyList<AdvancedOptionSection>? _advancedOptionSections;
    private string _advancedOptionsSaveStatus = string.Empty;
    private Task _advancedOptionsSave = Task.CompletedTask;
    private AsyncRelayCommand? _restoreAdvancedDefaultsCommand;

    /// <summary>The advanced options of the academic workflow, grouped as on the settings page.</summary>
    public IReadOnlyList<AdvancedOptionSection> AdvancedOptionSections => _advancedOptionSections ??= BuildAdvancedOptionSections();

    public string AdvancedOptionsSaveStatus
    {
        get => _advancedOptionsSaveStatus;
        private set => SetProperty(ref _advancedOptionsSaveStatus, value);
    }

    public bool HasChangedAdvancedOptions => _advancedOptions != AcademicAdvancedOptions.Default;

    public AsyncRelayCommand RestoreAdvancedDefaultsCommand => _restoreAdvancedDefaultsCommand ??=
        new AsyncRelayCommand(RestoreAdvancedDefaultsAsync, () => CanEditLearning && HasChangedAdvancedOptions);

    internal Task PendingAdvancedOptionsSave => _advancedOptionsSave;

    internal AcademicAdvancedOptions CurrentAdvancedOptions => _advancedOptions;

    private void AdvancedOptionPicked(AdvancedOptionRow row)
    {
        if (_disposed) return;
        if (_learningBusy && _academicFeedback is not null)
        {
            row.Restore(_advancedOptions);
            return;
        }
        SetAdvancedOptions(row.Apply(_advancedOptions));
        LearningSettingEdited();
        if (CanEditLearning && _academicFeedback is { } workflow && _learningAccountKey is { } accountKey)
            _advancedOptionsSave = SaveAdvancedOptionsAsync(workflow, accountKey, _advancedOptions);
    }

    private async Task RestoreAdvancedDefaultsAsync()
    {
        if (!CanEditLearning || _academicFeedback is not { } workflow || _learningAccountKey is not { } accountKey) return;
        RestoreAdvancedOptions(AcademicAdvancedOptions.Default);
        LearningSettingEdited();
        await (_advancedOptionsSave = SaveAdvancedOptionsAsync(workflow, accountKey, AcademicAdvancedOptions.Default));
    }

    private async Task SaveAdvancedOptionsAsync(AcademicWorkflowController workflow, string accountKey, AcademicAdvancedOptions options)
    {
        SetLearningBusy(true);
        AdvancedOptionsSaveStatus = "正在保存…";
        try
        {
            var settings = await workflow.SaveAdvancedOptionsAsync(options, accountKey);
            if (!IsCurrentLearningScope(workflow, accountKey)) return;
            Interlocked.Increment(ref _learningReadVersion);
            _learningSettingsSnapshot = settings;
            UpdateLearningSettingsDirty();
            AdvancedOptionsSaveStatus = "已保存，从下一次判断开始生效。";
        }
        catch (Exception)
        {
            if (!IsCurrentLearningScope(workflow, accountKey)) return;
            RestoreAdvancedOptions(_learningSettingsSnapshot?.Advanced ?? AcademicAdvancedOptions.Default);
            UpdateLearningSettingsDirty();
            AdvancedOptionsSaveStatus = "未能保存，已恢复为之前的选择，请重试。";
        }
        finally { SetLearningBusy(false); }
    }

    /// <summary>Shows saved advanced options without treating them as a new pick.</summary>
    private void RestoreAdvancedOptions(AcademicAdvancedOptions options)
    {
        // A saved review model may not be among the listed models yet; the rows are built again to include it.
        var reviewModelChanged = options.ReviewModelId != _advancedOptions.ReviewModelId;
        SetAdvancedOptions(options);
        if (_advancedOptionSections is null) return;
        if (reviewModelChanged)
        {
            RefreshAdvancedOptionSections();
            return;
        }
        foreach (var row in _advancedOptionSections.SelectMany(section => section.Rows)) row.Restore(options);
    }

    private void SetAdvancedOptions(AcademicAdvancedOptions options)
    {
        if (_advancedOptions == options) return;
        _advancedOptions = options;
        OnPropertyChanged(nameof(HasChangedAdvancedOptions));
        _restoreAdvancedDefaultsCommand?.NotifyCanExecuteChanged();
    }

    /// <summary>
    /// The advanced options chat follows. A view that does not show the settings page (an additional chat window)
    /// reads them from the workflow each time a question is sent.
    /// </summary>
    private AcademicAdvancedOptions ReadChatAdvancedOptions()
    {
        if (_learningSettingsSnapshot is null && _academicFeedback is { } workflow) SetAdvancedOptions(workflow.ReadAdvancedOptions());
        return _advancedOptions;
    }

    // Recognizes a recording request by its usual wording ("记一下", "改到周五") without asking the model.
    private static bool RecognizesImportWording(AcademicAdvancedOptions options) =>
        options.ChatImportDetection == AcademicChatImportDetection.Automatic;

    // Follows the model's judgement that a question asks to record or change an item.
    private static bool FollowsImportRoute(AcademicAdvancedOptions options) =>
        options.ChatImportDetection != AcademicChatImportDetection.Off;

    // "把群里说的……记下来": answered from the group chats first, then preview cards from the messages found.
    private static bool RecordsFromArchive(AcademicAdvancedOptions options) =>
        options.ChatImportDetection != AcademicChatImportDetection.Off &&
        options.ChatArchiveImport == AcademicChatArchiveImport.SearchThenPreview;

    /// <summary>
    /// Whether a recording conversation still goes with later questions: always, or, when the advanced option asks,
    /// only while the chat range is the one it was made under. One read back from saved history has no record of its
    /// range, so then it no longer goes with them.
    /// </summary>
    private bool CarriesAcademicContext(ChatTurnViewModel turn)
    {
        if (_advancedOptions.ChatContextCarry != AcademicChatContextCarry.ClearOnScopeChange) return true;
        if (!turn.AcademicScopeRecorded) return false;
        var current = _chatScopeManager?.GetCurrent()?.Scope;
        return turn.AcademicScope is not { } made ? current is null :
            current is not null && made.IsCoverageSubsetOf(current) && current.IsCoverageSubsetOf(made);
    }

    /// <summary>The recording conversations of this view that still go with later questions; null when all of them do.</summary>
    private IReadOnlySet<string>? CarriedAcademicTurnIds() =>
        _advancedOptions.ChatContextCarry != AcademicChatContextCarry.ClearOnScopeChange ? null :
            ChatTurns.Where(turn => turn.IsAcademicChatContext && CarriesAcademicContext(turn))
                .Select(turn => turn.TurnId).ToHashSet(StringComparer.Ordinal);

    private IReadOnlyList<AdvancedOptionSection> BuildAdvancedOptionSections()
    {
        AdvancedOptionSection[] sections =
        [
            new("核对与复核",
                "模型读出事项后，程序先在原文里核对；拿不准的再交给 AI 独立复核。这一组决定哪些内容送去复核、复核按什么标准判断。" +
                "只对在读取规则里开启了“AI 复核”的群生效（官方通知群默认开启，其他群聊默认关闭）。",
            [
                Row("程序已核实的日期，要不要再复核",
                    "程序在原文里找到了模型给出的日期，就算核实。这一项决定这类日期是否还交给 AI 再看一遍。",
                    options => options.VerifiedDateReview, (options, value) => options with { VerifiedDateReview = value },
                    (AcademicVerifiedDateReview.WhenSeveralDates, "原文有几个日期时才复核",
                        "一条消息里出现两个及以上不同日期时，容易把日期配错事项，这时送复核；只有一个日期时直接采用。"),
                    (AcademicVerifiedDateReview.UnsettledOnly, "不复核",
                        "程序核实过的日期直接采用，只有程序没能核实的内容才送复核。"),
                    (AcademicVerifiedDateReview.All, "全部复核",
                        "每个带日期的事项都送复核。更稳，但每条这样的消息多一次模型调用。")),
                Toggle("复核规则：“暂定”算不一致",
                    "原文说日期或时刻只是初定、暂定、待通知或可能变化时，复核判为不一致，事项留在待确认。只是别的细节不确定（例如要不要打印），不受影响。",
                    options => options.ReviewTentativeDates, (options, value) => options with { ReviewTentativeDates = value },
                    "暂定的时间不会直接放进周历。", "复核不专门检查这一点。"),
                Toggle("复核规则：几个可选日期只取一个算不一致",
                    "原文给出“周六或周日”这类几个可选日期或时刻，而事项只记了其中一个时，复核判为不一致。",
                    options => options.ReviewSingleChosenOption, (options, value) => options with { ReviewSingleChosenOption = value },
                    "只取一个可选日期的事项留在待确认。", "复核不专门检查这一点。"),
                Toggle("复核规则：不同章节、周次、场次是两件事",
                    "判断一条消息是否在改期或取消某个已存事项时，第 3 章和第 4 章的作业、第 5 周和第 6 周的活动按两件事处理。",
                    options => options.ReviewSeparateOccurrences, (options, value) => options with { ReviewSeparateOccurrences = value },
                    "不会把下一次的安排当成这一次的改期或取消。", "复核不专门检查这一点。"),
                Toggle("复核规则：只说时段时不猜具体几点",
                    "原文只说“中午”“下午”“晚上”时，只有通常对应的时刻算一致（中午即 12:00）；猜成具体的几点几分，复核判为不一致。",
                    options => options.ReviewNoGuessedMinutes, (options, value) => options with { ReviewNoGuessedMinutes = value },
                    "猜出来的具体时刻不会被采用。", "复核不专门检查这一点。"),
                ReviewModelRow(),
                Row("程序和模型读出的日期、时刻或用途不一致时",
                    "例如程序读成截止时间、模型读成开始时间，或者模型给出的日期在原文里找不到。",
                    options => options.ConflictResolution, (options, value) => options with { ConflictResolution = value },
                    (AcademicConflictResolution.AdoptWhenReviewAgrees, "AI 复核同意就采用模型的",
                        "复核认可模型的读法时直接采用；不认可时留在待确认。"),
                    (AcademicConflictResolution.SuggestOnly, "只作为建议",
                        "模型的读法始终作为建议显示在原事项旁边，由你决定是否采用。")),
                Row("关闭“程序核对”后，模型引用的原文对不上时",
                    "只对在读取规则里关闭了“程序核对”的群生效（其他群聊默认关闭）。",
                    options => options.UnverifiedQuoteDisplay, (options, value) => options with { UnverifiedQuoteDisplay = value },
                    (AcademicUnverifiedQuoteDisplay.ModelQuote, "显示模型的引用", "证据处照样显示模型给出的那句话。"),
                    (AcademicUnverifiedQuoteDisplay.WholeMessage, "显示整条原消息", "证据处改为显示这条 QQ 消息的全文。"),
                    (AcademicUnverifiedQuoteDisplay.MarkUnverified, "显示引用并标“未核对”", "照样显示模型的引用，旁边标出“未核对”。"))
            ]),
            new("改期与取消",
                "后来的消息改了或取消了已存事项时，哪些可以直接生效，哪些要先让你确认。你手动编辑过的事项，任何变更都要你确认。",
            [
                Row("消息取消了已存事项时",
                    "例如“明天的讲座不办了”。",
                    options => options.Cancellation, (options, value) => options with { Cancellation = value },
                    (AcademicCancellationJudgement.ModelThenReview, "按模型判断，再经 AI 复核",
                        "原文没有“取消”这类字样时，也按模型的判断处理，但要先经 AI 复核；复核同意才取消，否则留在待确认。"),
                    (AcademicCancellationJudgement.RequireCancelWords, "原文必须有取消字样",
                        "原文没有“取消”这类字样时不会自动取消，留在待确认由你决定。")),
                Row("已放进周历的事项，后来的消息改了时间",
                    "只在 AI 复核确认这是同一件事的新时间时才会发生。你自己拖动或改过时间的事项始终保留你的时间。",
                    options => options.HeldItemChange, (options, value) => options with { HeldItemChange = value },
                    (AcademicHeldItemChange.MoveAutomatically, "自动挪到新时间，保留变更记录",
                        "旧的时间留在事项的“变更记录”里，可以对照。"),
                    (AcademicHeldItemChange.SuggestOnly, "只给建议",
                        "周历里的事项不动，新时间作为建议显示，由你采用；取消也要你确认。")),
                Row("谁发的改期或取消可以直接生效",
                    "例如老师发的作业，助教在群里说改到周五。发布者按群区分：同一个人在两个群里算两个发布者。",
                    options => options.ChangePublisher, (options, value) => options with { ChangePublisher = value },
                    (AcademicChangePublisher.AnyoneInOfficialGroup, "按群类型区分",
                        "官方通知群发的都可以，不限发布者，也不限是哪个官方通知群；其他群聊只认原发布者。"),
                    (AcademicChangePublisher.SamePublisher, "只认原发布者",
                        "只有原发布者在原来的群里发的才直接生效，换了人或换了群都留在待确认。"),
                    (AcademicChangePublisher.AnyoneInSameGroup, "同一个群里谁发都行",
                        "不限发布者，但必须来自原事项所在的群；别的群发的留在待确认。")),
                Row("其他群聊的说法与官方事项的时间不一致时",
                    "例如课程群通知周四交，同学群里说改到周五。只有在读取规则里给其他群聊开启了“AI 复核”，第二个选项才会起作用。",
                    options => options.CommunityOverOfficial, (options, value) => options with { CommunityOverOfficial = value },
                    (AcademicCommunityOverOfficial.SuggestOnly, "只给建议",
                        "官方事项不动，其他群聊的说法作为建议显示。"),
                    (AcademicCommunityOverOfficial.ApplyWhenReviewAgrees, "AI 复核同意时也可以改",
                        "复核确认是同一件事的新时间时，直接改官方事项，旧值留在变更记录里。"))
            ]),
            new("时刻的写法",
                "原文用口语写时刻时怎么记。",
            [
                Row("“晚7点”这类写法",
                    "“最晚7点”是截止时间，不受这一项影响。",
                    options => options.EveningClock, (options, value) => options with { EveningClock = value },
                    (AcademicEveningClock.Review, "交给 AI 复核",
                        "采用模型读出的时刻，但要经 AI 复核同意。"),
                    (AcademicEveningClock.ReadLocally, "程序直接读成 19:00",
                        "程序自己把“晚7点”读成 19:00，不再等复核。")),
                Row("只写了“中午前”这类说法、没有具体时刻时",
                    "说法里含“中午”，但没有几点几分。",
                    options => options.NoonWording, (options, value) => options with { NoonWording = value },
                    (AcademicNoonWording.KeepWording, "保留原话", "事项显示“中午前”，不换算成具体时刻。"),
                    (AcademicNoonWording.Noon, "记成 12:00", "把含“中午”的说法记成 12:00。")),
                Row("等待复核的事项，原文写的结束时间",
                    "例如“19:00–21:00”，开始时间要等 AI 复核时，结束时间怎么办。",
                    options => options.PendingEndTime, (options, value) => options with { PendingEndTime = value },
                    (AcademicPendingEndTime.Review, "一起交给复核", "结束时间随开始时间一起送复核，同意后一起采用。"),
                    (AcademicPendingEndTime.Drop, "不记结束时间", "只记开始时间。"))
            ]),
            new("显示",
                "周历和事项详情里显示什么。",
            [
                Toggle("周历事项详情的“QQ 原文”显示原图",
                    "来源消息带图片时（例如通知本身是一张截图），在详情里显示原图。",
                    options => options.WeekDetailPictures, (options, value) => options with { WeekDetailPictures = value },
                    "显示原图，可以直接对照。", "只显示文字。")
            ]),
            new("整理节奏与重新整理",
                "官方通知群什么时候整理，以及在整理流水里重新整理一批消息时怎么处理上一次的结果。",
            [
                Row("开启静默窗口时，“整理间隔”是否同时生效",
                    "静默窗口：群里安静一段时间后再整理。整理间隔：一轮整理结束后，至少隔多久再开始下一轮。",
                    options => options.OfficialCadence, (options, value) => options with { OfficialCadence = value },
                    (AcademicOfficialCadence.QuietWindowOnly, "只按静默窗口",
                        "群里安静下来就整理，不再另等整理间隔，两个计时不叠加。"),
                    (AcademicOfficialCadence.Both, "两个都生效",
                        "群里安静下来之后，还要等距上一轮整理结束满一个整理间隔。")),
                Row("在整理流水里重新整理一批消息时",
                    "这批消息上一次整理出的事项怎么处理。你处理过的事项（改过、拖动过、放进周历、标为已读或无关、采用过等）、" +
                    "或还被别的消息引用的事项，始终保留。",
                    options => options.BatchRerun, (options, value) => options with { BatchRerun = value },
                    (AcademicBatchRerun.ReplaceUntouched, "替换你没动过的结果",
                        "先移除上一次整理出、你还没处理过的事项，再用新结果代替。"),
                    (AcademicBatchRerun.AddOnly, "只新增",
                        "保留上一次的结果，新结果与之合并或另外新增。"),
                    (AcademicBatchRerun.AskEachTime, "每次问我",
                        "点“重新整理”时先问你替换还是只新增。"))
            ]),
            new("对话",
                "在 Arior 对话里记录或修改学业事项。记录前都会先给出预览卡片，由你确认后才保存。",
            [
                Row("在对话里说“记一下”“改到周五”时",
                    "是否把这类话识别为要记录或修改事项。",
                    options => options.ChatImportDetection, (options, value) => options with { ChatImportDetection = value },
                    (AcademicChatImportDetection.Automatic, "自动识别",
                        "程序先按常见说法识别；没认出来时，在选了对话范围并开启自动选择阅读范围的情况下，由模型判断。"),
                    (AcademicChatImportDetection.ModelOnly, "只由模型判断",
                        "不按固定说法识别。只在选了对话范围并开启自动选择阅读范围时，由模型判断。"),
                    (AcademicChatImportDetection.Off, "关闭",
                        "这类话按普通提问回答，不生成预览卡片；“把群里说的……记下来”也一样。")),
                Row("说“把群里说的……记下来”时",
                    "要记的内容需要先从群聊记录里找出来。上一项选了“关闭”时，这一项不起作用。",
                    options => options.ChatArchiveImport, (options, value) => options with { ChatArchiveImport = value },
                    (AcademicChatArchiveImport.SearchThenPreview, "先查群聊，再给预览卡片",
                        "先在所选对话范围的群聊记录里查找并回答，再根据找到的原文生成预览卡片。"),
                    (AcademicChatArchiveImport.AnswerOnly, "只回答",
                        "只根据群聊记录回答，不生成预览卡片。")),
                Row("记录事项的对话，换了对话范围后是否还带上",
                    "之前记录或修改事项的对话，会作为之后提问的上下文。",
                    options => options.ChatContextCarry, (options, value) => options with { ChatContextCarry = value },
                    (AcademicChatContextCarry.Always, "一直带上", "之后的提问都能参考之前记录的内容。"),
                    (AcademicChatContextCarry.ClearOnScopeChange, "换了范围就不再带上",
                        "换了对话范围（例如从全部群换到某一个群）后，之前的记录对话不再作为上下文；重新打开的旧对话里的记录也不再带上。"))
            ])
        ];
        foreach (var row in sections.SelectMany(section => section.Rows))
        {
            row.Restore(_advancedOptions);
            row.OnPicked(AdvancedOptionPicked);
        }
        return sections;
    }

    /// <summary>
    /// The review model row: the summary model, the same model one level lower, or one of the listed models. A saved
    /// model no longer listed stays among the choices so the saved value is still shown.
    /// </summary>
    private AdvancedOptionRow ReviewModelRow()
    {
        const string same = "same", lower = "lower", model = "model:";
        var models = _learningModels.Select(option => option.Id)
            .Append(_advancedOptions is { ReviewModel: AcademicReviewModel.Separate, ReviewModelId: { } saved } ? saved : null)
            .OfType<string>().Distinct(StringComparer.Ordinal).ToArray();
        var choices = new List<(string Value, string Label, string Description)>
        {
            (same, "与整理用同一个模型", "和整理用同一个模型、同一档推理强度，只是另开一次调用。"),
            (lower, "同一个模型，推理强度低一档", "用量更少；这个模型没有更低的档位时，仍用原来的档位。")
        };
        choices.AddRange(models.Select(id => (model + id, "改用 " + id,
            "复核改用这个模型。推理强度沿用整理的档位；这个模型没有该档位时用“高”。")));
        return Row("AI 复核用哪个模型",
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
            choices.ToArray());
    }

    /// <summary>Builds the rows again (the model list changed); the saved choices are shown, nothing is saved.</summary>
    private void RefreshAdvancedOptionSections()
    {
        if (_advancedOptionSections is null) return;
        _advancedOptionSections = null;
        OnPropertyChanged(nameof(AdvancedOptionSections));
    }

    private static AdvancedOptionRow Row<T>(string title, string description, Func<AcademicAdvancedOptions, T> read,
        Func<AcademicAdvancedOptions, T, AcademicAdvancedOptions> write, params (T Value, string Label, string Description)[] choices)
        where T : notnull =>
        new(title, description, choices.Select(choice => new AdvancedOptionChoice(choice.Label, choice.Description) { Value = choice.Value })
            .ToArray(), options => read(options), (options, value) => write(options, (T)value));

    private static AdvancedOptionRow Toggle(string title, string description, Func<AcademicAdvancedOptions, bool> read,
        Func<AcademicAdvancedOptions, bool, AcademicAdvancedOptions> write, string whenOn, string whenOff) =>
        Row(title, description, read, write, (true, "开启", whenOn), (false, "关闭", whenOff));
}
