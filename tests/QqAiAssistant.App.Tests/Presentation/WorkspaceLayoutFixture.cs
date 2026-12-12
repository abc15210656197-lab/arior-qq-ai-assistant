using System.Xml.Linq;

namespace QqAiAssistant.App.Tests;

/// <summary>Load the actual source for tests that parse a fragment outside the compiled WPF window.</summary>
internal static class WorkspaceLayoutFixture
{
    private static readonly XNamespace Ui = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
    private static readonly XNamespace Xaml = "http://schemas.microsoft.com/winfx/2006/xaml";
    private static readonly XNamespace Views = "clr-namespace:QqAiAssistant.App.Presentation";

    internal static XDocument Load()
    {
        var fixtures = Path.Combine(AppContext.BaseDirectory, "Fixtures");
        var layout = XDocument.Load(Path.Combine(fixtures, "MainWindow.layout.xaml"));
        var resources = layout.Root!.Element(Ui + "Window.Resources")!;
        var dictionary = resources.Element(Ui + "ResourceDictionary")!;
        var merged = dictionary.Element(Ui + "ResourceDictionary.MergedDictionaries")!;
        var paths = merged.Elements().Select(d => (string)d.Attribute("Source")!).ToArray();
        var styles = paths.SelectMany(path => XDocument.Load(Path.Combine(fixtures, path)).Root!.Elements());
        resources.ReplaceNodes(styles.Concat(dictionary.Elements().Except([merged])).ToArray());

        // The original controls and event names are preserved. Only inline views that belong to the shell.
        foreach (var name in new[] { "InboxView", "StorageView", "CoverageBoardView", "ModelSettingsView", "ModelUsageView" })
        {
            var reference = layout.Descendants(Views + name).Single();
            var view = XDocument.Load(Path.Combine(fixtures, "Presentation", "Workspace", name + ".xaml")).Root!;
            Assert.Equal("QqAiAssistant.App.Presentation." + name, (string?)view.Attribute(Xaml + "Class"));
            view.Attribute(Xaml + "Class")!.Remove();
            foreach (var attribute in reference.Attributes()) view.SetAttributeValue(attribute.Name, attribute.Value);

            // The outer fixture already provides styles imported by both the shell and the page.
            var local = view.Element(Ui + (view.Name.LocalName + ".Resources"));
            if (local?.Element(Ui + "ResourceDictionary")?.Attribute("Source") is { } source)
            {
                Assert.Contains("Presentation/Workspace/" + source.Value, paths);
                local.Remove();
            }
            reference.ReplaceWith(view);
        }
        return layout;
    }
}
