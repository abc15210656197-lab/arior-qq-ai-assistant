using System.Xml.Linq;

namespace QqAiAssistant.App.Tests.Presentation;

internal static class AcademicDrawerLayoutFixture
{
    private static readonly XNamespace Ui = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";

    // Loose XAML previews run without the application's pack URI. Copy the same resources
    // in declaration order, then let the preview supply the outer application scope.
    internal static XDocument Load()
    {
        var fixtures = Path.Combine(AppContext.BaseDirectory, "Fixtures");
        var layout = XDocument.Load(Path.Combine(fixtures, "AcademicDrawer.layout.xaml"));
        var resources = layout.Root!.Element(Ui + "UserControl.Resources")!;
        var dictionary = resources.Element(Ui + "ResourceDictionary")!;
        var merged = dictionary.Element(Ui + "ResourceDictionary.MergedDictionaries")!;
        var entries = merged.Elements(Ui + "ResourceDictionary")
            .Select(source => XDocument.Load(Path.Combine(fixtures, source.Attribute("Source")!.Value)))
            .SelectMany(document => document.Root!.Elements());
        resources.ReplaceNodes(entries.Concat(dictionary.Elements().Except([merged])).ToArray());
        return layout;
    }
}
