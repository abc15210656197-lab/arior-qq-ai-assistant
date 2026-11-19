using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.Runtime.ExceptionServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Xml.Linq;
using QqAiAssistant.App.Presentation;

namespace QqAiAssistant.App.Tests.Presentation;

public sealed class AcademicReviewPresentationTests
{
    [Fact]
    public void Resolving_one_item_preserves_other_rows_and_never_resets_the_list()
    {
        var first = new Row("first", "pending");
        var second = new Row("second", "pending");
        var third = new Row("third", "pending");
        ObservableCollection<Row> rows = [first, second, third];
        var changes = new List<NotifyCollectionChangedAction>();
        rows.CollectionChanged += (_, args) => changes.Add(args.Action);

        Update(rows, [new("second", "pending"), new("third", "pending")]);
        Assert.Same(second, rows[0]);
        Assert.Same(third, rows[1]);
        Assert.Equal([NotifyCollectionChangedAction.Remove], changes);

        changes.Clear();
        Update(rows, [new("third", "pending"), new("second", "accepted")]);
        Assert.Same(third, rows[0]);
        Assert.Equal(new Row("second", "accepted"), rows[1]);
        Assert.DoesNotContain(NotifyCollectionChangedAction.Reset, changes);

        changes.Clear();
        Update(rows, [new("third", "pending"), new("second", "accepted")]);
        Assert.Empty(changes);
    }

    [Fact]
    public void Temporarily_disabling_review_actions_does_not_change_the_paper_background()
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                XNamespace ui = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
                XNamespace xaml = "http://schemas.microsoft.com/winfx/2006/xaml";
                var layout = XDocument.Load(Path.Combine(AppContext.BaseDirectory, "Fixtures", "AcademicDrawer.layout.xaml"));
                var list = layout.Descendants(ui + "ListBox").Single(element => (string?)element.Attribute(xaml + "Name") == "ItemList");
                var template = new XElement(list.Element(ui + "ListBox.Template")!.Element(ui + "ControlTemplate")!);
                template.SetAttributeValue(XNamespace.Xmlns + "x", xaml.NamespaceName);
                var control = new ListBox
                {
                    Background = Brushes.Transparent,
                    BorderThickness = new Thickness(0),
                    Template = (ControlTemplate)XamlReader.Parse(template.ToString())
                };
                var surface = new Border { Background = new SolidColorBrush(Color.FromRgb(243, 238, 230)), Child = control };
                surface.Measure(new Size(96, 96));
                surface.Arrange(new Rect(0, 0, 96, 96));
                surface.UpdateLayout();
                var before = Render(surface);
                control.IsEnabled = false;
                surface.UpdateLayout();
                var disabled = Render(surface);
                Assert.False(control.IsEnabled);
                Assert.Equal(before, disabled);
                Assert.Equal(new byte[] { 230, 238, 243, 255 }, disabled.Skip((48 * 96 + 48) * 4).Take(4));
            }
            catch (Exception exception) { failure = exception; }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (failure is not null) ExceptionDispatchInfo.Capture(failure).Throw();
    }

    private static byte[] Render(Visual visual)
    {
        var image = new RenderTargetBitmap(96, 96, 96, 96, PixelFormats.Pbgra32);
        image.Render(visual);
        var pixels = new byte[96 * 96 * 4];
        image.CopyPixels(pixels, 96 * 4, 0);
        return pixels;
    }

    private static void Update(ObservableCollection<Row> current, IReadOnlyList<Row> next) =>
        AcademicDrawer.ReconcileRows(current, next, (left, right) => left.Id == right.Id,
            (left, right) => left == right);

    private sealed record Row(string Id, string State);
}
