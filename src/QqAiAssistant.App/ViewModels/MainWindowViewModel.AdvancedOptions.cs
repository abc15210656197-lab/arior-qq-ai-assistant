using QqAiAssistant.App.Services.AcademicWorkflow;

namespace QqAiAssistant.App.ViewModels;

/// <summary>One choice of an advanced option: the words the user picks, and what picking it does.</summary>
public sealed record AdvancedOptionChoice(string Label, string Description)
{
    internal object Value { get; init; } = null!;
}

/// <summary>A titled group of advanced options.</summary>
public sealed record AdvancedOptionSection(string Title, string Description, IReadOnlyList<AdvancedOptionRow> Rows);

/// <summary>
/// One advanced option: a question, what it is about, and its choices with the saved one selected. Picking a choice
/// hands the new value to the owner, which saves it; restoring a saved value never counts as a pick. A rule group's
/// check also says which of the group's switches it needs and whether it has an effect with the current ones.
/// </summary>
public sealed class AdvancedOptionRow : ObservableObject
{
    private readonly Func<AcademicAdvancedOptions, object> _read;
    private readonly Func<AcademicAdvancedOptions, object, AcademicAdvancedOptions> _write;
    private readonly object _defaultValue;
    private Action<AdvancedOptionRow>? _picked;
    private AdvancedOptionChoice _selected;
    private bool _restoring;
    private bool _applicable = true;

    internal AdvancedOptionRow(string title, string description, IReadOnlyList<AdvancedOptionChoice> choices,
        Func<AcademicAdvancedOptions, object> read, Func<AcademicAdvancedOptions, object, AcademicAdvancedOptions> write,
        AcademicRuleCheckScope? scope = null, bool isCoreCheck = true)
    {
        Title = title;
        Description = description;
        _read = read;
        _write = write;
        Scope = scope;
        IsCoreCheck = isCoreCheck;
        _defaultValue = read(AcademicAdvancedOptions.Default);
        Choices = choices.Select(choice => Equals(choice.Value, _defaultValue)
            ? choice with { Label = choice.Label + "（默认）" } : choice).ToArray();
        _selected = Choices.First(choice => Equals(choice.Value, _defaultValue));
    }

    public string Title { get; }
    public string Description { get; }
    public IReadOnlyList<AdvancedOptionChoice> Choices { get; }
    internal bool IsCoreCheck { get; }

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

    /// <summary>For a rule group's check, which of the group's switches it needs; null for an account-wide option.</summary>
    internal AcademicRuleCheckScope? Scope { get; }

    /// <summary>When a rule group's check has an effect, in the words of that group's switches; empty otherwise.</summary>
    public string ScopeNote => Scope switch
    {
        AcademicRuleCheckScope.ProgramAndAi => "同时开着“程序复核”和“AI 复核”时才起作用",
        AcademicRuleCheckScope.Ai => "开着“AI 复核”时才起作用",
        AcademicRuleCheckScope.Program => "开着“程序复核”时才起作用",
        AcademicRuleCheckScope.ProgramOff => "关掉“程序复核”时才起作用",
        _ => string.Empty
    };

    /// <summary>Whether the check has an effect with the rule group's current switches; always true for account-wide options.</summary>
    public bool IsApplicable
    {
        get => _applicable;
        private set => SetProperty(ref _applicable, value);
    }

    /// <summary>Updates <see cref="IsApplicable"/> from the rule group's 程序复核 and AI 复核 switches.</summary>
    internal void SetSwitches(bool program, bool ai) => IsApplicable = Scope switch
    {
        AcademicRuleCheckScope.ProgramAndAi => program && ai,
        AcademicRuleCheckScope.Ai => ai,
        AcademicRuleCheckScope.Program => program,
        AcademicRuleCheckScope.ProgramOff => !program,
        _ => true
    };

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
    private enum AdvancedOptionGroup { Strategy, Cadence, Chat, Display }

    private AcademicAdvancedOptions _advancedOptions = AcademicAdvancedOptions.Default;
    private IReadOnlyList<AdvancedOptionSection>? _advancedOptionSections;
    private AdvancedOptionRow? _cadenceAdvancedOptionRow;
    private IReadOnlyList<AdvancedOptionRow>? _chatAdvancedOptionRows;
    private IReadOnlyList<AdvancedOptionRow>? _displayAdvancedOptionRows;
    private Dictionary<AdvancedOptionRow, AdvancedOptionGroup>? _advancedOptionGroups;
    private string _advancedOptionsSaveStatus = string.Empty;
    private string _cadenceOptionsSaveStatus = string.Empty;
    private string _chatOptionsSaveStatus = string.Empty;
    private string _displayOptionsSaveStatus = string.Empty;
    private Task _advancedOptionsSave = Task.CompletedTask;
    private AsyncRelayCommand? _restoreAdvancedDefaultsCommand;

    /// <summary>The strategy advanced options shown under 群组规则 → 高级策略 (改期与取消、流水重新整理).</summary>
    public IReadOnlyList<AdvancedOptionSection> AdvancedOptionSections
    {
        get
        {
            EnsureAdvancedOptionRows();
            return _advancedOptionSections!;
        }
    }

    /// <summary>Official quiet-window vs interval rule, shown under 群组规则 → 整理引擎与节奏.</summary>
    public AdvancedOptionRow CadenceAdvancedOptionRow
    {
        get
        {
            EnsureAdvancedOptionRows();
            return _cadenceAdvancedOptionRow!;
        }
    }

    /// <summary>Chat import and context-carry rules, shown under 模型与授权 → 对话与随手录入.</summary>
    public IReadOnlyList<AdvancedOptionRow> ChatAdvancedOptionRows
    {
        get
        {
            EnsureAdvancedOptionRows();
            return _chatAdvancedOptionRows!;
        }
    }

    /// <summary>Week detail display rules, shown under 个性化 → 学业周历显示.</summary>
    public IReadOnlyList<AdvancedOptionRow> DisplayAdvancedOptionRows
    {
        get
        {
            EnsureAdvancedOptionRows();
            return _displayAdvancedOptionRows!;
        }
    }

    public string AdvancedOptionsSaveStatus
    {
        get => _advancedOptionsSaveStatus;
        private set => SetProperty(ref _advancedOptionsSaveStatus, value);
    }

    public string CadenceOptionsSaveStatus
    {
        get => _cadenceOptionsSaveStatus;
        private set => SetProperty(ref _cadenceOptionsSaveStatus, value);
    }

    public string ChatOptionsSaveStatus
    {
        get => _chatOptionsSaveStatus;
        private set => SetProperty(ref _chatOptionsSaveStatus, value);
    }

    public string DisplayOptionsSaveStatus
    {
        get => _displayOptionsSaveStatus;
        private set => SetProperty(ref _displayOptionsSaveStatus, value);
    }

    /// <summary>
    /// Whether any strategy option shown under 群组规则 → 高级策略 differs from its default.
    /// Relocated options (节奏、对话、显示) and per-rule checks do not count here.
    /// </summary>
    public bool HasChangedAdvancedOptions => HasChangedStrategyOptions(_advancedOptions);

    public AsyncRelayCommand RestoreAdvancedDefaultsCommand => _restoreAdvancedDefaultsCommand ??=
        new AsyncRelayCommand(RestoreAdvancedDefaultsAsync, () => CanEditLearning && HasChangedAdvancedOptions);

    internal Task PendingAdvancedOptionsSave => _advancedOptionsSave;

    internal AcademicAdvancedOptions CurrentAdvancedOptions => _advancedOptions;

    private static bool HasChangedStrategyOptions(AcademicAdvancedOptions options)
    {
        var defaults = AcademicAdvancedOptions.Default;
        return options.Cancellation != defaults.Cancellation ||
            options.HeldItemChange != defaults.HeldItemChange ||
            options.ChangePublisher != defaults.ChangePublisher ||
            options.CommunityOverOfficial != defaults.CommunityOverOfficial ||
            options.ExpiredCatalogWindow != defaults.ExpiredCatalogWindow ||
            options.BatchRerun != defaults.BatchRerun;
    }

    private void AdvancedOptionPicked(AdvancedOptionRow row)
    {
        if (_disposed) return;
        if (_learningBusy && _academicFeedback is not null)
        {
            row.Restore(_advancedOptions);
            return;
        }
        var group = _advancedOptionGroups is not null && _advancedOptionGroups.TryGetValue(row, out var found)
            ? found
            : AdvancedOptionGroup.Strategy;
        SetAdvancedOptions(row.Apply(_advancedOptions));
        LearningSettingEdited();
        if (CanEditLearning && _academicFeedback is { } workflow && _learningAccountKey is { } accountKey)
            _advancedOptionsSave = SaveAdvancedOptionsAsync(workflow, accountKey, _advancedOptions, group);
    }

    private async Task RestoreAdvancedDefaultsAsync()
    {
        if (!CanEditLearning || _academicFeedback is not { } workflow || _learningAccountKey is not { } accountKey) return;
        // Only reset the strategy options displayed on 高级策略; keep cadence, chat, display, and legacy checks intact.
        var defaults = AcademicAdvancedOptions.Default;
        var restored = _advancedOptions with
        {
            Cancellation = defaults.Cancellation,
            HeldItemChange = defaults.HeldItemChange,
            ChangePublisher = defaults.ChangePublisher,
            CommunityOverOfficial = defaults.CommunityOverOfficial,
            ExpiredCatalogWindow = defaults.ExpiredCatalogWindow,
            BatchRerun = defaults.BatchRerun
        };
        RestoreAdvancedOptions(restored);
        LearningSettingEdited();
        await (_advancedOptionsSave = SaveAdvancedOptionsAsync(workflow, accountKey, restored, AdvancedOptionGroup.Strategy));
    }

    private async Task SaveAdvancedOptionsAsync(AcademicWorkflowController workflow, string accountKey,
        AcademicAdvancedOptions options, AdvancedOptionGroup group)
    {
        SetLearningBusy(true);
        SetAdvancedOptionSaveStatus(group, "正在保存…");
        try
        {
            var settings = await workflow.SaveAdvancedOptionsAsync(options, accountKey);
            if (!IsCurrentLearningScope(workflow, accountKey)) return;
            Interlocked.Increment(ref _learningReadVersion);
            _learningSettingsSnapshot = settings;
            UpdateLearningSettingsDirty();
            SetAdvancedOptionSaveStatus(group, "已保存，从下一次判断开始生效。");
        }
        catch (Exception)
        {
            if (!IsCurrentLearningScope(workflow, accountKey)) return;
            RestoreAdvancedOptions(_learningSettingsSnapshot?.Advanced ?? AcademicAdvancedOptions.Default);
            UpdateLearningSettingsDirty();
            SetAdvancedOptionSaveStatus(group, "未能保存，已恢复为之前的选择，请重试。");
        }
        finally { SetLearningBusy(false); }
    }

    private void SetAdvancedOptionSaveStatus(AdvancedOptionGroup group, string status)
    {
        switch (group)
        {
            case AdvancedOptionGroup.Cadence: CadenceOptionsSaveStatus = status; break;
            case AdvancedOptionGroup.Chat: ChatOptionsSaveStatus = status; break;
            case AdvancedOptionGroup.Display: DisplayOptionsSaveStatus = status; break;
            default: AdvancedOptionsSaveStatus = status; break;
        }
    }

    /// <summary>Shows saved advanced options without treating them as a new pick.</summary>
    private void RestoreAdvancedOptions(AcademicAdvancedOptions options)
    {
        SetAdvancedOptions(options);
        if (_advancedOptionGroups is null) return;
        foreach (var row in _advancedOptionGroups.Keys) row.Restore(options);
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

    private void EnsureAdvancedOptionRows()
    {
        if (_advancedOptionSections is not null) return;

        AdvancedOptionSection[] strategySections =
        [
            new("改期与取消",
                "已排进周历的事项，改时间和撤下均由你在待确认中操作。这里可调整通知核实和其他变更的规则。",
            [
                AdvancedOptionRows.Row("消息取消了已存事项时",
                    "例如“明天的讲座不办了”。只对官方通知群起作用：其他群聊里说取消或改期，一律留在待确认。",
                    options => options.Cancellation, (options, value) => options with { Cancellation = value },
                    (AcademicCancellationJudgement.ModelThenReview, "按模型判断，再经 AI 复核",
                        "原文没有“取消”这类字样时，由 AI 复核是否确实取消。已排事项仍由你决定是否从周历撤下。"),
                    (AcademicCancellationJudgement.RequireCancelWords, "原文必须有取消字样",
                        "原文没有“取消”这类字样时不会自动取消，留在待确认由你决定。")),
                AdvancedOptionRows.Row("已排事项的其他变更",
                    "例如只改了地点。周历时间和撤下均在待确认中操作。",
                    options => options.HeldItemChange, (options, value) => options with { HeldItemChange = value },
                    (AcademicHeldItemChange.MoveAutomatically, "核实后更新其他信息",
                        "符合来源规则的变更可以更新，旧信息留在变更记录里。"),
                    (AcademicHeldItemChange.SuggestOnly, "只给建议",
                        "其他变更也留给你确认。")),
                AdvancedOptionRows.Row("谁发的改期或取消可以直接生效",
                    "例如老师发的作业，助教在群里说改到周五。发布者按群区分。已排进周历的事项仍由你确认。",
                    options => options.ChangePublisher, (options, value) => options with { ChangePublisher = value },
                    (AcademicChangePublisher.AnyoneInOfficialGroup, "按群类型区分",
                        "官方通知群发的都可以，不限发布者，也不限是哪个官方通知群；其他群聊只认原发布者。"),
                    (AcademicChangePublisher.SamePublisher, "只认原发布者",
                        "只有原发布者在原来的群里发的才直接生效，换了人或换了群都留在待确认。"),
                    (AcademicChangePublisher.AnyoneInSameGroup, "同一个群里谁发都行",
                        "不限发布者，但必须来自原事项所在的群；别的群发的留在待确认。")),
                AdvancedOptionRows.Row("其他群聊的说法与官方事项的时间不一致时",
                    "例如课程群通知周四交，同学群里说改到周五。只有在群组规则里给其他群聊开启了“AI 复核”，第二个选项才会起作用。",
                    options => options.CommunityOverOfficial, (options, value) => options with { CommunityOverOfficial = value },
                    (AcademicCommunityOverOfficial.SuggestOnly, "只给建议",
                        "官方事项不动，其他群聊的说法作为建议显示。"),
                    (AcademicCommunityOverOfficial.ApplyWhenReviewAgrees, "AI 复核同意时也可以改",
                        "复核确认是同一件事的新时间时，直接改官方事项，旧值留在变更记录里。")),
                AdvancedOptionRows.Row("已过期的事项，多久以内仍拿来比对",
                    "整理新消息时，已存事项会交给模型比对，判断是否为同一件事的补充、更正或改期。范围越大，很晚才发的更正越能对上原事项，但每次整理请求的内容也越多。",
                    options => options.ExpiredCatalogWindow, (options, value) => options with { ExpiredCatalogWindow = value },
                    (AcademicExpiredCatalogWindow.Days30, "30 天",
                        "过期超过 30 天的事项不再比对；之后的更正可能记成新事项。"),
                    (AcademicExpiredCatalogWindow.Days60, "60 天", "过期 60 天以内的事项仍参与比对。"),
                    (AcademicExpiredCatalogWindow.Days90, "90 天", "过期 90 天以内的事项仍参与比对。"),
                    (AcademicExpiredCatalogWindow.Days180, "180 天", "过期 180 天以内的事项仍参与比对。"))
            ]),
            new("流水重新整理",
                "在整理流水里重新整理一批消息时，怎么处理上一次整理出的事项。",
            [
                AdvancedOptionRows.Row("在整理流水里重新整理一批消息时",
                    "这批消息上一次整理出的事项怎么处理。你处理过的事项（改过、拖动过、放进周历、标为已读或无关、采用过等）、" +
                    "或还被别的消息引用的事项，始终保留。",
                    options => options.BatchRerun, (options, value) => options with { BatchRerun = value },
                    (AcademicBatchRerun.ReplaceUntouched, "替换你没动过的结果",
                        "先移除上一次整理出、你还没处理过的事项，再用新结果代替。"),
                    (AcademicBatchRerun.AddOnly, "只新增",
                        "保留上一次的结果，新结果与之合并或另外新增。"),
                    (AcademicBatchRerun.AskEachTime, "每次问我",
                        "点“重新整理”时先问你替换还是只新增。"))
            ])
        ];

        var cadenceRow = AdvancedOptionRows.Row("开启静默窗口时，“整理间隔”是否同时生效",
            "静默窗口：群里安静一段时间后再整理。整理间隔：一轮整理结束后，至少隔多久再开始下一轮。",
            options => options.OfficialCadence, (options, value) => options with { OfficialCadence = value },
            (AcademicOfficialCadence.QuietWindowOnly, "只按静默窗口",
                "群里安静下来就整理，不再另等整理间隔，两个计时不叠加。"),
            (AcademicOfficialCadence.Both, "两个都生效",
                "群里安静下来之后，还要等距上一轮整理结束满一个整理间隔。"));

        AdvancedOptionRow[] chatRows =
        [
            AdvancedOptionRows.Row("在对话里说“记一下”“改到周五”时",
                "是否把这类话识别为要记录或修改事项。记录前都会先给出预览卡片，由你确认后才保存。",
                options => options.ChatImportDetection, (options, value) => options with { ChatImportDetection = value },
                (AcademicChatImportDetection.Automatic, "自动识别",
                    "程序先按常见说法识别；没认出来时，在选了对话范围并开启自动选择阅读范围的情况下，由模型判断。"),
                (AcademicChatImportDetection.ModelOnly, "只由模型判断",
                    "不按固定说法识别。只在选了对话范围并开启自动选择阅读范围时，由模型判断。"),
                (AcademicChatImportDetection.Off, "关闭",
                    "这类话按普通提问回答，不生成预览卡片；“把群里说的……记下来”也一样。")),
            AdvancedOptionRows.Row("说“把群里说的……记下来”时",
                "要记的内容需要先从群聊记录里找出来。上一项选了“关闭”时，这一项不起作用。",
                options => options.ChatArchiveImport, (options, value) => options with { ChatArchiveImport = value },
                (AcademicChatArchiveImport.SearchThenPreview, "先查群聊，再给预览卡片",
                    "先在所选对话范围的群聊记录里查找并回答，再根据找到的原文生成预览卡片。"),
                (AcademicChatArchiveImport.AnswerOnly, "只回答",
                    "只根据群聊记录回答，不生成预览卡片。")),
            AdvancedOptionRows.Row("记录事项的对话，换了对话范围后是否还带上",
                "之前记录或修改事项的对话，会作为之后提问的上下文。",
                options => options.ChatContextCarry, (options, value) => options with { ChatContextCarry = value },
                (AcademicChatContextCarry.Always, "一直带上", "之后的提问都能参考之前记录的内容。"),
                (AcademicChatContextCarry.ClearOnScopeChange, "换了范围就不再带上",
                    "换了对话范围（例如从全部群换到某一个群）后，之前的记录对话不再作为上下文；重新打开的旧对话里的记录也不再带上。"))
        ];

        AdvancedOptionRow[] displayRows =
        [
            AdvancedOptionRows.Toggle("周历事项详情的“QQ 原文”显示原图",
                "来源消息带图片时（例如通知本身是一张截图），在详情里显示原图。",
                options => options.WeekDetailPictures, (options, value) => options with { WeekDetailPictures = value },
                "显示原图，可以直接对照。", "只显示文字。")
        ];

        var groups = new Dictionary<AdvancedOptionRow, AdvancedOptionGroup>();
        void Register(IEnumerable<AdvancedOptionRow> rows, AdvancedOptionGroup group)
        {
            foreach (var row in rows)
            {
                groups[row] = group;
                row.Restore(_advancedOptions);
                row.OnPicked(AdvancedOptionPicked);
            }
        }

        Register(strategySections.SelectMany(section => section.Rows), AdvancedOptionGroup.Strategy);
        Register([cadenceRow], AdvancedOptionGroup.Cadence);
        Register(chatRows, AdvancedOptionGroup.Chat);
        Register(displayRows, AdvancedOptionGroup.Display);

        _advancedOptionGroups = groups;
        _advancedOptionSections = strategySections;
        _cadenceAdvancedOptionRow = cadenceRow;
        _chatAdvancedOptionRows = chatRows;
        _displayAdvancedOptionRows = displayRows;
    }
}
