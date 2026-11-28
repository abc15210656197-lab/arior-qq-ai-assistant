using System.Runtime.ExceptionServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Threading;
using System.Xml.Linq;

namespace QqAiAssistant.App.Tests.Presentation;

[Collection(WpfLayoutCollection.Name)]
public sealed class AcademicTimetableNavigationLayoutTests
{
    private static readonly XNamespace Ui = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
    private static readonly XNamespace Xaml = "http://schemas.microsoft.com/winfx/2006/xaml";

    [Theory]
    [InlineData(560, "隐藏课表")]
    [InlineData(560, "显示课表")]
    [InlineData(1100, "隐藏课表")]
    public void LongPendingItemHintCannotPushTheTimetableControlOutsideTheNavigation(double width, string label) => InSta(() =>
    {
        var frame = LoadNavigation();
        var elements = Descendants(frame).OfType<FrameworkElement>().ToArray();
        var button = Assert.IsType<Button>(elements.Single(element => element.Name == "TimetableVisibilityButton"));
        var week = Assert.IsType<TextBlock>(elements.Single(element => element.Name == "WeekLabel"));
        var hint = Assert.IsType<TextBlock>(elements.Single(element => element.Name == "UndatedHint"));
        button.Content = label;
        week.Text = "2026.11.09 – 11.15";
        hint.Text = "138 项日期待定 · 1 项有多个日期 · 6 项时间待定 · 7 项变更待确认 · 在时间线查看";
        Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.DataBind);
        for (var pass = 0; pass < 3; pass++)
        {
            frame.Measure(new(width, 60));
            frame.Arrange(new Rect(0, 0, width, 60));
            frame.UpdateLayout();
        }

        var buttonBounds = button.TransformToAncestor(frame).TransformBounds(new Rect(button.RenderSize));
        var weekBounds = week.TransformToAncestor(frame).TransformBounds(new Rect(week.RenderSize));
        var hintBounds = hint.TransformToAncestor(frame).TransformBounds(new Rect(hint.RenderSize));
        Assert.Equal(Visibility.Visible, button.Visibility);
        Assert.True(button.ActualWidth >= 55, "The full four-character control must remain readable.");
        Assert.InRange(buttonBounds.Left, 0, width);
        Assert.InRange(buttonBounds.Right, 0, width);
        Assert.InRange(buttonBounds.Bottom, 0, 60);
        Assert.True(weekBounds.Right <= buttonBounds.Left);
        Assert.True(hintBounds.Right <= buttonBounds.Left);
        Assert.Equal(TextTrimming.CharacterEllipsis, hint.TextTrimming);
        Assert.Contains(Descendants(button).OfType<TextBlock>(), text => text.Text == label);
    });

    private static Border LoadNavigation()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "Fixtures");
        var document = XDocument.Load(Path.Combine(path, "AcademicDrawer.layout.xaml"));
        var markup = new XElement(document.Descendants(Ui + "Border").Single(element =>
            (string?)element.Attribute(Xaml + "Name") == "WeekNavigation"));
        markup.SetAttributeValue("Visibility", "Visible");
        markup.Attribute("Grid.Row")?.Remove();
        var styles = XDocument.Load(Path.Combine(path, "App.styles.xaml"));
        var wrapper = new XElement(Ui + "Border", new XAttribute(XNamespace.Xmlns + "x", Xaml),
            new XElement(Ui + "Border.Resources", new XElement(Ui + "ResourceDictionary",
                // The application and the drawer are separate resource scopes in the app, so both may define
                // an implicit style for the same control. Merging keeps them apart, as the visual tree does.
                new XElement(Ui + "ResourceDictionary.MergedDictionaries", new XElement(Ui + "ResourceDictionary",
                    styles.Root!.Element(Ui + "Application.Resources")!.Elements().Select(element => new XElement(element)))),
                document.Root!.Element(Ui + "UserControl.Resources")!.Elements().Select(element => new XElement(element)))), markup);
        foreach (var element in wrapper.Descendants())
        {
            element.Attribute("Click")?.Remove();
            element.Attribute("AttachmentClick")?.Remove();
            element.Attribute("PreviewMouseLeftButtonDown")?.Remove();
            element.Attribute("PreviewMouseMove")?.Remove();
        }
        WpfFixtureMarkup.LinkApplicationControls(wrapper);
        return (Border)XamlReader.Parse(wrapper.ToString());
    }

    private static IEnumerable<DependencyObject> Descendants(DependencyObject root)
    {
        yield return root;
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(root); index++)
            foreach (var child in Descendants(VisualTreeHelper.GetChild(root, index))) yield return child;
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
        Assert.True(thread.Join(TimeSpan.FromSeconds(30)), "Weekly navigation layout timed out.");
        failure?.Throw();
    }
}
