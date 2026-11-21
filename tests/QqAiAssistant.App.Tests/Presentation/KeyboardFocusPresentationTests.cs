using System.Xml.Linq;

namespace QqAiAssistant.App.Tests.Presentation;

public sealed class KeyboardFocusPresentationTests
{
    private static readonly XNamespace Ui = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
    private static readonly XNamespace Xaml = "http://schemas.microsoft.com/winfx/2006/xaml";

    [Fact]
    public void Shared_keyboard_focus_uses_a_rounded_ring_and_text_input_does_not_force_a_click_outline()
    {
        var document = XDocument.Load(Path.Combine(AppContext.BaseDirectory, "Fixtures", "App.styles.xaml"));
        var focus = document.Descendants(Ui + "Style")
            .Single(style => (string?)style.Attribute(Xaml + "Key") == "KeyboardFocusOutline");
        var ring = Assert.Single(focus.Descendants(Ui + "Border"));
        Assert.Equal("1", (string?)ring.Attribute("BorderThickness"));
        Assert.Equal("7", (string?)ring.Attribute("CornerRadius"));
        Assert.Equal("{DynamicResource AccentBrush}", (string?)ring.Attribute("BorderBrush"));
        Assert.Equal("False", (string?)ring.Attribute("IsHitTestVisible"));

        var fallback = Assert.Single(document.Descendants(Ui + "Style"), style =>
            (string?)style.Attribute(Xaml + "Key") == "{x:Static SystemParameters.FocusVisualStyleKey}");
        Assert.Equal("{StaticResource KeyboardFocusOutline}", (string?)fallback.Attribute("BasedOn"));

        foreach (var type in new[] { "Button", "TextBox", "CheckBox", "ComboBoxItem", "MenuItem", "Slider" })
        {
            var style = document.Descendants(Ui + "Style").Single(item =>
                (string?)item.Attribute("TargetType") == type && item.Attribute(Xaml + "Key") is null);
            Assert.Contains(style.Elements(Ui + "Setter"), setter =>
                (string?)setter.Attribute("Property") == "FocusVisualStyle" &&
                (string?)setter.Attribute("Value") == "{StaticResource KeyboardFocusOutline}");
            Assert.DoesNotContain(style.Descendants(Ui + "Trigger"), trigger =>
                (string?)trigger.Attribute("Property") is "IsFocused" or "IsKeyboardFocused" or "IsKeyboardFocusWithin");
        }
    }

    [Fact]
    public void Expandable_headers_use_a_short_vertical_keyboard_focus_mark_instead_of_a_separator()
    {
        const string focusResource = "{StaticResource DisclosureKeyboardFocus}";
        var fixtures = Path.Combine(AppContext.BaseDirectory, "Fixtures");
        var app = XDocument.Load(Path.Combine(fixtures, "App.styles.xaml"));
        var focus = Assert.Single(app.Descendants(Ui + "Style"), style =>
            (string?)style.Attribute(Xaml + "Key") == "DisclosureKeyboardFocus");
        var mark = Assert.Single(focus.Descendants(Ui + "Border"));
        Assert.Equal("2", (string?)mark.Attribute("Width"));
        Assert.Equal("12", (string?)mark.Attribute("Height"));
        Assert.Equal("Left", (string?)mark.Attribute("HorizontalAlignment"));
        Assert.Equal("False", (string?)mark.Attribute("IsHitTestVisible"));
        Assert.Null(mark.Attribute("BorderThickness"));

        foreach (var document in new[]
        {
            app,
            XDocument.Load(Path.Combine(fixtures, "AcademicDrawer.layout.xaml")),
            XDocument.Load(Path.Combine(fixtures, "GroupMemoryManagementView.layout.xaml"))
        })
        {
            var style = Assert.Single(document.Descendants(Ui + "Style"), item => (string?)item.Attribute("TargetType") == "Expander");
            Assert.Contains(style.Elements(Ui + "Setter"), setter =>
                (string?)setter.Attribute("Property") == "Focusable" && (string?)setter.Attribute("Value") == "False");
            var toggle = Assert.Single(style.Descendants(Ui + "ToggleButton"));
            Assert.Equal(focusResource, (string?)toggle.Attribute("FocusVisualStyle"));
            Assert.NotEqual("False", (string?)toggle.Attribute("Focusable"));
        }

        var main = XDocument.Load(Path.Combine(fixtures, "MainWindow.layout.xaml"));
        var sidebar = Assert.Single(main.Descendants(Ui + "Style"), style =>
            (string?)style.Attribute(Xaml + "Key") == "SidebarCategoryToggle");
        Assert.Contains(sidebar.Elements(Ui + "Setter"), setter =>
            (string?)setter.Attribute("Property") == "FocusVisualStyle" && (string?)setter.Attribute("Value") == focusResource);
    }

    [Fact]
    public void Conversation_lists_leave_focus_to_rows_and_do_not_fill_rows_on_hover()
    {
        var layout = XDocument.Load(Path.Combine(AppContext.BaseDirectory, "Fixtures", "MainWindow.layout.xaml"));
        foreach (var name in new[] { "GroupedConversationList", "GroupingAssignmentList" })
        {
            var list = Assert.Single(layout.Descendants(Ui + "ListBox"), element =>
                (string?)element.Attribute(Xaml + "Name") == name);
            Assert.Equal("{x:Null}", (string?)list.Attribute("FocusVisualStyle"));
        }

        var document = XDocument.Load(Path.Combine(AppContext.BaseDirectory, "Fixtures", "App.styles.xaml"));
        var row = Assert.Single(document.Descendants(Ui + "Style"), style =>
            (string?)style.Attribute("TargetType") == "ListBoxItem" && style.Attribute(Xaml + "Key") is null);
        Assert.DoesNotContain(row.Descendants(Ui + "Trigger"), trigger =>
            (string?)trigger.Attribute("Property") == "IsMouseOver");
        Assert.Contains(row.Descendants(Ui + "Trigger"), trigger =>
            (string?)trigger.Attribute("Property") == "IsSelected");
    }

    [Fact]
    public void Settings_and_personalization_have_non_editing_initial_focus_targets()
    {
        var layout = XDocument.Load(Path.Combine(AppContext.BaseDirectory, "Fixtures", "MainWindow.layout.xaml"));
        var host = layout.Descendants(Ui + "Grid").Single(grid =>
            (string?)grid.Attribute(Xaml + "Name") == "SettingsHost");
        var rail = Assert.Single(layout.Descendants(Ui + "Grid"), grid =>
            (string?)grid.Attribute(Xaml + "Name") == "SettingsNavigationRail");
        var back = Assert.Single(rail.Descendants(Ui + "Button"), button =>
            (string?)button.Attribute(Xaml + "Name") == "SettingsBackButton");
        Assert.Equal("0", (string?)back.Attribute("TabIndex"));
        var personalization = Assert.Single(host.Descendants(Ui + "TabItem"), item =>
            (string?)item.Attribute("Header") == "个性化");
        var heading = Assert.Single(personalization.Descendants(Ui + "TextBlock"), text =>
            (string?)text.Attribute("Text") == "开屏问候");
        var input = Assert.Single(personalization.Descendants(Ui + "TextBox"));
        Assert.Equal("True", (string?)heading.Attribute("Focusable"));
        Assert.Equal("True", (string?)heading.Attribute("KeyboardNavigation.IsTabStop"));
        Assert.True(XNode.DocumentOrderComparer.Compare(heading, input) < 0);
    }
}
