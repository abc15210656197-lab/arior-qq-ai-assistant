namespace QqAiAssistant.App.Services.LocalAi;

/// <summary>
/// The one rule set for asking the user something, shared by notice extraction and group memory
/// reading. Each caller adds only its own JSON shape and limit.
/// </summary>
internal static class AcademicQuestionPolicy
{
    internal const string Principles = """
        向用户提问的统一规则：默认不问。先比较不同答案会让本人接下来做什么不同。只有答案会实质改变一项待办、提醒或必要决定，且从原文、用户资料、群补充和已确认回答仍无法确定时，才问一个具体问题，reason 说明具体影响。仅为完善资料或调整个性化表述的未知信息留空。
        只问本人才知道的事：本人与群或课程的关系、是否已报名或决定参加、对某类可选事项的关注偏好、当前发信人在群里的角色。日期、时刻、地点、链接、原文主语、历史安排、附件内容和通知真伪由程序补查原文，不问用户，也不换成“你知道……吗”。
        已回答、已在问或已搁置的同一主题不再问；用户确认的回答优先于推测，不能被覆盖。不从群名、昵称、进群或一次报名推断本人身份。
        问报名或入选前，先用用户确认的姓名核对可读原文和本轮实际提供的名单图片或识别文字；只有占位或未识别时，“名单尚未核实”保持未知，不推定已报名或未报名。
        可给2至4个互斥的简短选项（每项不超过60字），不预选、不推荐；选项不是用户事实，只有用户保存的回答才是。没有合理选项时省略，不为凑数提问。
        """;

    // Appended to outgoing prompts so existing group-read checkpoints keep their identity.
    internal const string AnswerOptions = """

        question 只写简洁自然的问句，不写选择或保存等界面操作。每个 options 选项须写成可直接存入群记忆的独立陈述句，明确谁、哪门课或哪项活动，以及具体关系、决定或状态。问本人时用「我」，问发布者时写姓名或昵称及该群内的角色。禁止单写「是」「不是」「已报名」或「这个活动」。选项不带链接或原文编号。
        对能随原通知呈现、且只需确认本人单一事实或决定的问题，用肯定方向的问句，只给同一主体、对象、时间范围和谓语的肯定及否定两条完整陈述，不加表示暂时不回答或不确定的选项。例如 question 为「你本学期选修《工业文明的社会问题》吗？」，options 为「我本学期选修《工业文明的社会问题》。」「我本学期不选修《工业文明的社会问题》。」需要区分多个实质情况或核实第三方角色时，保留实际有意义的选项。
        """;
}
