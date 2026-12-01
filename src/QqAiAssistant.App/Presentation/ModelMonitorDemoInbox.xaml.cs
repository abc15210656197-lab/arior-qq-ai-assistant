using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using QqAiAssistant.App.Services;

namespace QqAiAssistant.App.Presentation;

internal partial class ModelMonitorDemoInbox : UserControl
{
    private static readonly string[] AcademicExamples =
    [
        "【健雄自习室预告】明晚 18:30 至 20:30，在新教 202 和 204 开放答疑。",
        "请已报名秋游的同学尽快加入活动 QQ 群，进群后备注姓名。",
        "周五的习题讲评调到下午四点，地点仍是新教 202。",
        "线代作业收齐后会发订正说明。提交时请检查附件能否打开。",
        "智 C 答疑可以带自己的电脑，公共插座在教室后排。",
        "今晚汇总实验报告里的共性问题，明早发到群文件。",
        "本周读书讨论改到周六上午，报名名单在活动表里更新。",
        "微积分加练题放在群文件的习题目录，选做后可带来答疑。",
        "下周讲座的提问表今晚截止，每人可填一个问题。",
        "书院活动签到处移到一楼大厅，已经报名的同学直接过去。",
        "今天的讨论室延长开放半小时，离开时请带走自己的文具。",
        "请课代表收集本周的高频问题，发到答疑群便于准备。",
        "周日复习会先讲上次错题，第二节留给现场提问。",
        "实验分组的互换请两人一起确认，群文件会同步更新名单。",
        "课程分享材料允许提交 PDF，截止时间以活动表为准。",
        "晚间自习室临时换到新教 204，门口会贴通知。",
        "助教已补上传第三章笔记，重点标在最后一页。",
        "下周预约答疑使用新表，已登记的时段会保留。"
    ];

    private static readonly string[] CalculusExamples =
    [
        "今晚微积分答疑先讲数列极限，有同类疑问的同学可提前发题。",
        "第三题在化简时要保留绝对值，分情况处理后再比较结果。",
        "助教整理的习题解法已上传，第二种证明在文件最后一页。",
        "请先检查函数在讨论点附近是否连续，再判断导数条件。",
        "泰勒展开的余项写法下次课会统一说明，练习时可先注明条件。",
        "这一题可用单调有界证明收敛，求极限时再代入递推式。",
        "今晚留十分钟对照两种定积分换元写法，欢迎带上你的过程。",
        "校对过新发的习题答案，第五题漏掉的负号已经补上。"
    ];

    private static readonly string[] TransferExamples =
    [
        "转专业咨询会本周五下午举行，请有意参加的同学先提交问题。",
        "这里只汇总去年办理经验，具体课程认定请向本院教务确认。",
        "新一轮大类分流说明已放进群文件，大家可以先看课程要求。",
        "准备咨询材料时请带成绩单，并标清当前培养方案的版本。",
        "有同学问先修课能否替换，建议把课程大纲一并发给教务老师。",
        "群里收集的往年面试题只供练习，大家可结伴试讲。",
        "下周分享会开放了线上名额，跨校区的同学可以在表里选择。",
        "已经提交咨询预约的同学，后续安排会通过报名表登记方式提醒。"
    ];

    private static readonly string[] GenericExamples =
    [
        "今天的通知已发到群文件，请确认自己需要准备的材料。",
        "相关问题请先留在群里，晚些时候会统一回复。",
        "刚发的安排补充了地点说明，有变化会在群里更新。"
    ];

    private static readonly string[] NeighborExamples =
    [
        "收到，我晚些时候看群文件。",
        "好的，我先把相关材料整理一下。",
        "谢谢提醒，我已经记下来了。"
    ];

    public ModelMonitorDemoInbox() => InitializeComponent();

    public event RoutedEventHandler? ReturnRequested;

    internal sealed record MessageRow(string? MessageId, string Sender, string Text, string Timestamp, string AvatarColor)
    {
        public string Avatar => Sender[..1];
        public bool IsMonitorBatchTarget => MessageId is not null;
    }

    internal void ShowBatch(ModelActivityQqMessageGroup group)
    {
        var ids = group.MessageIds.Distinct(StringComparer.Ordinal).ToArray();
        var examples = group.GroupId switch
        {
            "demo-jx" => AcademicExamples,
            "demo-calc" => CalculusExamples,
            "demo-transfer" => TransferExamples,
            _ => GenericExamples
        };

        var rows = new List<MessageRow>();
        AddRow(null, "同学", "大家下午好，今天的安排会发在群里吗？", "#826776");
        for (var index = 0; index < ids.Length; index++)
        {
            var messageId = ids[index];
            var exampleIndex = GetExampleIndex(group.GroupId, messageId, index) % examples.Length;
            AddRow(messageId, index % 3 == 1 ? "学习委员" : "助教", examples[exampleIndex], "#8E613F");
            if (index % 3 == 0)
                AddRow(null, "同学", NeighborExamples[index / 3 % NeighborExamples.Length], "#826776");
        }

        DemoInboxGroupName.Text = group.GroupName;
        DemoInboxBatchSummary.Text = $"本批 {ids.Length} 条模拟消息，淡黄色标出本批内容";
        DemoInboxMessagesList.ItemsSource = rows;
        DemoInboxMessagesList.ScrollIntoView(rows[0]);

        void AddRow(string? id, string sender, string text, string color)
        {
            var timestamp = new TimeOnly(16, 30).AddMinutes(rows.Count).ToString("HH:mm", CultureInfo.InvariantCulture);
            rows.Add(new(id, sender, text, timestamp, color));
        }
    }

    private static int GetExampleIndex(string groupId, string messageId, int fallback)
    {
        var prefix = groupId + "-";
        return messageId.StartsWith(prefix, StringComparison.Ordinal) &&
            int.TryParse(messageId.AsSpan(prefix.Length), NumberStyles.None, CultureInfo.InvariantCulture, out var number) &&
            number > 0 ? number - 1 : fallback;
    }

    internal void ClearBatch() => DemoInboxMessagesList.ItemsSource = null;

    internal void FocusReturnButton() => DemoInboxReturnButton.Focus();

    private void ReturnButton_OnClick(object sender, RoutedEventArgs e) => ReturnRequested?.Invoke(this, e);
}
