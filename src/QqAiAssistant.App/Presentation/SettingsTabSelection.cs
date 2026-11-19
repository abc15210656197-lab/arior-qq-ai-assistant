using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;

namespace QqAiAssistant.App.Presentation;

/// <summary>
/// Keeps the settings navigation on a page that is shown. The view model redirects retired page numbers, which a
/// TwoWay SelectedIndex write does not always carry back to the tab control, and some pages are hidden in some
/// windows; in both cases the highlighted tab and the page area must follow the page the source holds.
/// </summary>
internal static class SettingsTabSelection
{
    /// <summary>Re-reads the bound page and moves the selection off a hidden tab. Returns the selected index.</summary>
    internal static int Synchronize(TabControl tabs)
    {
        BindingOperations.GetBindingExpression(tabs, Selector.SelectedIndexProperty)?.UpdateTarget();
        var shown = ShownIndex(tabs, tabs.SelectedIndex);
        if (shown != tabs.SelectedIndex) tabs.SetCurrentValue(Selector.SelectedIndexProperty, shown);
        return tabs.SelectedIndex;
    }

    /// <summary>The requested tab when it is shown; otherwise the first shown tab, or the request when none is.</summary>
    internal static int ShownIndex(ItemsControl tabs, int requested)
    {
        if (IsShown(tabs, requested)) return requested;
        for (var index = 0; index < tabs.Items.Count; index++)
            if (IsShown(tabs, index)) return index;
        return requested;
    }

    private static bool IsShown(ItemsControl tabs, int index) =>
        index >= 0 && index < tabs.Items.Count &&
        (tabs.Items[index] as UIElement ?? tabs.ItemContainerGenerator.ContainerFromIndex(index) as UIElement) is
            { Visibility: Visibility.Visible };
}
