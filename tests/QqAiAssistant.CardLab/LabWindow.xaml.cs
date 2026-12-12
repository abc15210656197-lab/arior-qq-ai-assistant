using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Threading;
using System.Xml.Linq;
using QqAiAssistant.App.Presentation;
using QqAiAssistant.App.Tests.Presentation;
using Row = QqAiAssistant.App.Presentation.AcademicDrawer.AcademicDrawerRow;

namespace QqAiAssistant.CardLab;

internal static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        bool verify = args is ["--verify"];
        try
        {
            var application = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            XNamespace ui = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
            XNamespace xaml = "http://schemas.microsoft.com/winfx/2006/xaml";
            using var file = typeof(Program).Assembly.GetManifestResourceStream("App.styles.xaml")!;
            var document = XDocument.Load(file);
            var resources = new XElement(ui + "ResourceDictionary", new XAttribute(XNamespace.Xmlns + "x", xaml),
                document.Root!.Element(ui + "Application.Resources")!.Elements().Select(element => new XElement(element)));
            WpfFixtureMarkup.LinkApplicationControls(resources);
            application.Resources = (ResourceDictionary)XamlReader.Parse(resources.ToString());
            var window = new LabWindow();
            if (verify)
            {
                window.Verify();
                return 0;
            }
            application.ShutdownMode = ShutdownMode.OnMainWindowClose;
            return application.Run(window);
        }
        catch (Exception ex)
        {
            if (verify)
            {
                Directory.CreateDirectory(LabWindow.Output);
                File.WriteAllText(Path.Combine(LabWindow.Output, "failed.txt"), ex.ToString());
            }
            else MessageBox.Show(ex.GetBaseException().Message, "无法打开卡片测试");
            return 1;
        }
    }
}

public partial class LabWindow : Window
{
    private readonly Timeline _data = Timeline.Load();
    private readonly AcademicDrawer _drawer = new(new EmptySource(), chatWindowOnly: true);
    private readonly ListBox _list;
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(3) };
    private int Current => (int)Axis.Value;
    private Phase Phase => _data.Phases[Current];

    public LabWindow()
    {
        InitializeComponent();
        // Use the real card templates. Never attach the drawer or start its wall-clock refresh timer.
        _list = (ListBox)_drawer.FindName("ItemList");
        ((Panel)_list.Parent).Children.Remove(_list);
        _list.Resources.MergedDictionaries.Add(_drawer.Resources);
        _list.ItemTemplateSelector = null;
        _list.ItemTemplate = (DataTemplate)_list.Resources["ChecklistItemTemplate"];
        _list.Visibility = Visibility.Visible;
        _list.IsEnabled = true;
        Cards.Child = _list;
        _list.FontFamily = _drawer.FontFamily;
        _list.PreviewMouseLeftButtonDown += OnCardClick;
        _list.PreviewKeyDown += (_, e) =>
        {
            if (e.Key is Key.Enter or Key.Space && e.OriginalSource is Button) e.Handled = true;
        };
        Preview.Click += (_, _) => { Pause(); Paint(); };
        Axis.Maximum = _data.Phases.Length - 1;
        if (_data.IsLocal) Origin.Text = "本机原消息  /  仅改日期";
        Axis.Value = _data.IsLocal ? Array.FindIndex(_data.Phases, p => p.At == _data.Anchor.AddSeconds(-1)) : 3;
        IEnumerable<int> jumps = _data.IsLocal
            ? Enumerable.Range(0, _data.Phases.Length).Where(i => _data.Phases[i].Jump)
            : [1, 3, 4, 5, 6, 11, 13, 14, 17, 19, 20];
        foreach (var i in jumps)
        {
            var jump = new Button { Style = (Style)Resources["Command"], Tag = i, Content = _data.Phases[i].Label,
                FontSize = 13, Padding = new Thickness(9, 5, 9, 5) };
            jump.Click += (_, _) => Move(i);
            Jumps.Children.Add(jump);
        }
        Prev.Click += (_, _) => Move(Current - 1);
        Next.Click += (_, _) => Move(Current + 1);
        Axis.PreviewMouseDown += (_, _) => Pause();
        Axis.ValueChanged += (_, _) => Paint();
        Filter.SelectionChanged += (_, _) => { Pause(); Paint(); Scroll()?.ScrollToTop(); };
        Play.Click += (_, _) =>
        {
            if (_timer.IsEnabled) { Pause(); return; }
            if (Current == Axis.Maximum) Axis.Value = 0;
            _timer.Start();
            Play.Content = "暂停";
        };
        _timer.Tick += (_, _) => { Axis.Value++; if (Current == Axis.Maximum) Pause(); };
        PreviewKeyDown += (_, args) =>
        {
            if (Filter.IsDropDownOpen || args.Key is not (Key.Left or Key.Right)) return;
            Move(Current + (args.Key == Key.Left ? -1 : 1));
            args.Handled = true;
        };
        Closed += (_, _) => { Pause(); _drawer.Detach(); };
        Paint();
    }

    private void Move(int index)
    {
        Pause();
        Axis.Value = Math.Clamp(index, 0, _data.Phases.Length - 1);
    }

    private void Pause() { _timer.Stop(); Play.Content = "自动播放"; }

    private bool Include(Scenario sample) => Filter.SelectedIndex switch
    {
        1 => sample.Signup,
        2 => sample.Kind == "choice",
        3 => sample.Kind == "event" && !sample.Undated,
        4 => sample.Undated && sample.Kind != "choice",
        5 => sample.Id == "A-0044",
        _ => true
    };

    private ScrollViewer? Scroll() => _list.Template.FindName("PART_ScrollViewer", _list) as ScrollViewer;

    private void Paint()
    {
        var now = Phase.At;
        var rows = _data.Cases.Where(Include).SelectMany(c => c.Rows(now)).ToList();
        var expanded = _list.Items.Cast<object>().Select(Unwrap).OfType<Row>().Where(r => r.IsSessionListExpanded)
            .Select(r => r.Item.Id).ToHashSet();
        foreach (var row in rows) row.IsSessionListExpanded = expanded.Contains(row.Item.Id);
        var offset = Scroll()?.VerticalOffset ?? 0;
        _list.ItemsSource = Preview.IsChecked == true ? rows.Select(r => EndedPreview.Project(r, now)).ToArray() : rows;
        Scroll()?.ScrollToVerticalOffset(offset);
        Stamp.Text = now.ToString("yyyy-MM-dd  HH:mm:ss");
        Node.Text = $"{Phase.Label}    {Current + 1} / {_data.Phases.Length}";
        Count.Text = $"{rows.Count} 张卡片";
        Prev.IsEnabled = Current > 0;
        Next.IsEnabled = Current < Axis.Maximum;
        foreach (Button button in Jumps.Children)
        {
            bool selected = (int)button.Tag == Current;
            button.Foreground = selected ? Brushes.White : (Brush)FindResource("AcademicGoldInk");
            button.Background = selected ? (Brush)FindResource("BrandGoldInkBrush") : (Brush)FindResource("AcademicGoldPaper");
        }
        if (_data.IsLocal)
        {
            Hint.Text = (Preview.IsChecked == true ? "结束态预览　" : "") +
                (Phase.Hint ?? "已按发送时间回放。点「依据」查看当时已经收到的消息及原图。");
            return;
        }
        var tip = Current switch
        {
            0 => "报名通知还没有发出，报名卡不应提前出现。",
            1 or 2 => "报名通知陆续到达。没有给出截止时间的卡片应保留原意。",
            3 or 4 => "仍可报名。截止时刻本身包含在报名期内。",
            5 => "过了截止时刻，改问是否报上。无截止时间的报名不能一起过期。",
            6 or 7 or 8 => "结果公布日还没过完。公布结果不代表本人已入选。",
            9 or 10 => "工作坊的报名和公布日都应划线，下一场是今天上午十点。",
            11 or 12 => "首日上午四个平行场次进行中，合并显示时段，展开仍应有六场。",
            13 or 14 => "工作坊应指向明天上午十点。仍有两个场次，不能显示活动已结束。",
            15 => "工作坊次日上午场进行中，下午场仍保留。",
            16 => "上午场刚结束，工作坊应指向今天下午三点。",
            17 or 18 => "工作坊的最后一场正在进行。不能提前结束。",
            19 => "工作坊已结束。应撤下进行中和下一场提示，保留六场历史。未注明结束时间的其他活动仍可能显示到当天结束。",
            _ => "活动均已结束。应无下一场或进行中提示，不能替用户确认报名。"
        };
        if (Filter.SelectedIndex == 2) tip = "活动日期不是报名截止。没有截止时间，不应自动切换为已截止。";
        if (Filter.SelectedIndex == 3) tip = "只看开场或结束时间，单个场次结束不代表用户完成了事项。";
        if (Filter.SelectedIndex == 4) tip = "没有具体时刻或只有日期，不应凭空增加报名截止时间。";
        Hint.Text = (Preview.IsChecked == true ? "结束态预览　" : "预期　") + tip +
            (Preview.IsChecked == true ? "　·　取消勾选即可查看现有显示。" : Current >= 13 ? "　·　勾选右上角预览可对照结束样式。" : "　·　点「依据」查看当时的合成消息。");
    }

    private static Row? Unwrap(object? value) => value is EndedPreview demo ? demo.Original : value as Row;

    private void OnCardClick(object sender, MouseButtonEventArgs e)
    {
        var element = e.OriginalSource as DependencyObject;
        while (element is not null && element != _list)
        {
            // Keep the native expanders and summaries interactive. This viewer never submits a decision.
            if (element is ToggleButton) return;
            if (element is Button button)
            {
                if (button.Content is "展开摘要" or "收起摘要") return;
                e.Handled = true;
                if (button.Content is "依据" && Unwrap(button.DataContext) is Row row)
                {
                    Pause();
                    var sample = _data.Cases.FirstOrDefault(c => c.Id == row.SectionHeading || c.Id == row.Item.Id);
                    if (sample is null) return;
                    if (_data.IsLocal)
                    {
                        ShowLocalEvidence(sample);
                        return;
                    }
                    var lines = sample.Received(Phase.At).Select(m => $"{m.At:MM-dd HH:mm:ss}　{m.Group}\n{m.Body}");
                    MessageBox.Show(this, string.Join("\n\n", lines), sample.Id + "  ·  合成输入");
                }
                else Hint.Text = "只读测试　报名和已读等操作不会提交。可展开场次、更新记录，或点「依据」查看输入。";
                return;
            }
            element = element is Visual ? VisualTreeHelper.GetParent(element) : LogicalTreeHelper.GetParent(element);
        }
    }
}
