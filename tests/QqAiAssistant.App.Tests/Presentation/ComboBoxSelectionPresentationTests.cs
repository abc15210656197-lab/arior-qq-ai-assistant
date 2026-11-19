using System.ComponentModel;
using System.Runtime.ExceptionServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Threading;
using System.Xml.Linq;

namespace QqAiAssistant.App.Tests.Presentation;

[Collection(WpfLayoutCollection.Name)]
public sealed class ComboBoxSelectionPresentationTests
{
    private static readonly XNamespace Presentation = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
    private static readonly XNamespace Xaml = "http://schemas.microsoft.com/winfx/2006/xaml";

    [Fact]
    public void Closed_category_choice_shows_display_name_and_updates_after_rename() => InSta(() =>
    {
        var category = new CategoryOption("通知与学业");
        var second = new CategoryOption("民间水群");
        var combo = CreateCombo();
        combo.DisplayMemberPath = nameof(CategoryOption.Name);
        combo.ItemsSource = new[] { category, second };
        combo.SelectedItem = category;
        Layout(combo);
        Assert.Equal("通知与学业", SelectionText(combo));

        category.Name = "老师与课程";
        Layout(combo);
        Assert.Same(category, combo.SelectedItem);
        Assert.Equal("老师与课程", SelectionText(combo));

        combo.SelectedItem = second;
        Layout(combo);
        Assert.Equal("民间水群", SelectionText(combo));
        Assert.False(combo.IsDropDownOpen);
    });

    [Fact]
    public void Closed_choice_preserves_item_string_format() => InSta(() =>
    {
        var combo = CreateCombo();
        combo.ItemStringFormat = "分组 {0}";
        combo.ItemsSource = new[] { "校园生活", "兴趣社团" };
        combo.SelectedIndex = 0;
        Layout(combo);
        Assert.Equal("分组 校园生活", SelectionText(combo));
    });

    private static ComboBox CreateCombo()
    {
        var document = XDocument.Load(Path.Combine(AppContext.BaseDirectory, "Fixtures", "App.styles.xaml"));
        var style = document.Descendants(Presentation + "Style")
            .Single(item => (string?)item.Attribute("TargetType") == "ComboBox" && item.Attribute(Xaml + "Key") is null);
        // The combo style references the shared keyboard focus style; copy it along rather than the whole dictionary.
        var focus = document.Descendants(Presentation + "Style")
            .Single(item => (string?)item.Attribute(Xaml + "Key") == "KeyboardFocusOutline");
        var markup = new XElement(Presentation + "ResourceDictionary", new XAttribute(XNamespace.Xmlns + "x", Xaml.NamespaceName),
            new XElement(Presentation + "SolidColorBrush", new XAttribute(Xaml + "Key", "LineBrush"), new XAttribute("Color", "#E7DFE5")),
            new XElement(Presentation + "SolidColorBrush", new XAttribute(Xaml + "Key", "InkBrush"), new XAttribute("Color", "#302A31")),
            new XElement(Presentation + "SolidColorBrush", new XAttribute(Xaml + "Key", "AcademicGoldFrame"), new XAttribute("Color", "#A8834A")),
            new XElement(focus),
            new XElement(style));
        var resources = (ResourceDictionary)XamlReader.Parse(markup.ToString());
        return new ComboBox { Style = (Style)resources[typeof(ComboBox)], Width = 200 };
    }

    private static string SelectionText(ComboBox combo)
    {
        var presenter = (ContentPresenter)combo.Template.FindName("SelectionBoxPresenter", combo);
        return string.Concat(Descendants(presenter).OfType<TextBlock>().Select(block => block.Text));
    }

    private static IEnumerable<DependencyObject> Descendants(DependencyObject parent)
    {
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(parent); index++)
        {
            var child = VisualTreeHelper.GetChild(parent, index);
            yield return child;
            foreach (var descendant in Descendants(child)) yield return descendant;
        }
    }

    private static void Layout(ComboBox combo)
    {
        combo.ApplyTemplate();
        combo.Measure(new Size(200, 50));
        combo.Arrange(new Rect(0, 0, 200, 50));
        combo.UpdateLayout();
        var frame = new DispatcherFrame();
        _ = Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() => frame.Continue = false));
        Dispatcher.PushFrame(frame);
        combo.UpdateLayout();
    }

    public sealed class CategoryOption(string name) : INotifyPropertyChanged
    {
        private string _name = name;
        public event PropertyChangedEventHandler? PropertyChanged;
        public string Name
        {
            get => _name;
            set
            {
                if (_name == value) return;
                _name = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Name)));
            }
        }
    }

    private static void InSta(Action action)
    {
        ExceptionDispatchInfo? failure = null;
        var thread = new Thread(() =>
        {
            try { action(); }
            catch (Exception exception) { failure = ExceptionDispatchInfo.Capture(exception); }
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(30)), "ComboBox selection rendering check timed out.");
        failure?.Throw();
    }
}
