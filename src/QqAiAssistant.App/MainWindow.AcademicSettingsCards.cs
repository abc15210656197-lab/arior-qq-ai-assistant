using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Threading;
using QqAiAssistant.App.Presentation;

namespace QqAiAssistant.App;

public partial class MainWindow
{
    private AcademicSettingsSectionPages? _academicSettingsSectionPages;

    private void ConfigureAcademicSettingsCards()
    {
        var pages = new AcademicSettingsSectionPages(AcademicSettingsCards, AcademicSettingsSectionPage, AcademicSettingsSections,
            AcademicSettingsSectionTitle, AcademicSettingsSectionScroll, AcademicSettingsSectionBackButton);
        _academicSettingsSectionPages = pages;
        // A section page belongs to the 群组规则 page: leaving that page (another settings page, closing settings,
        // opening history) closes it, without moving focus back to a card that is no longer shown.
        AcademicSettingsScroll.IsVisibleChanged += (_, args) =>
        {
            if (args.NewValue is false) pages.Close(restoreFocus: false);
        };
        // Esc also closes the page when keyboard focus happens to be outside it.
        AddHandler(Keyboard.KeyDownEvent, new KeyEventHandler((_, args) => pages.HandleKeyDown(args)));
    }
}

/// <summary>
/// The 群组规则 page's section cards and the full-window page they open. One section is shown at a time; 返回 or Esc
/// closes the page. Opening moves keyboard focus to 返回; closing returns it to the card that opened the page.
/// </summary>
internal sealed class AcademicSettingsSectionPages
{
    private readonly FrameworkElement _page;
    private readonly Panel _sections;
    private readonly TextBlock _title;
    private readonly ScrollViewer _scroll;
    private readonly ButtonBase _back;
    private readonly Action<IInputElement> _focus;
    private ButtonBase? _opener;
    private int _version;

    /// <param name="cards">Holds the cards; each card's Tag names the section (a child of <paramref name="sections"/>) it opens.</param>
    /// <param name="page">The full-window page; its visibility follows <see cref="RightSlideVisibility"/>.</param>
    /// <param name="sections">The sections; each one's Tag is its title.</param>
    /// <param name="focus">Moves keyboard focus; tests record the requests instead.</param>
    internal AcademicSettingsSectionPages(Panel cards, FrameworkElement page, Panel sections, TextBlock title,
        ScrollViewer scroll, ButtonBase back, Action<IInputElement>? focus = null)
    {
        _page = page;
        _sections = sections;
        _title = title;
        _scroll = scroll;
        _back = back;
        _focus = focus ?? (element => element.Focus());
        foreach (var card in cards.Children.OfType<ButtonBase>()) card.Click += Card_OnClick;
        back.Click += (_, _) => Close();
        page.KeyDown += (_, args) => HandleKeyDown(args);
    }

    internal bool IsOpen => RightSlideVisibility.GetIsOpen(_page);

    /// <summary>The section shown while the page is open; null once it is closed.</summary>
    internal FrameworkElement? Section { get; private set; }

    internal void Open(ButtonBase card)
    {
        if (card.Tag is not string name ||
            _sections.Children.OfType<FrameworkElement>().FirstOrDefault(child => child.Name == name) is not { } section) return;
        foreach (UIElement child in _sections.Children)
            child.Visibility = ReferenceEquals(child, section) ? Visibility.Visible : Visibility.Collapsed;
        _title.SetBinding(TextBlock.TextProperty, new Binding(nameof(FrameworkElement.Tag)) { Source = section });
        _opener = card;
        Section = section;
        _scroll.ScrollToHome();
        RightSlideVisibility.SetIsOpen(_page, true);
        var version = ++_version;
        // After the page has been laid out, so 返回 can take focus.
        _page.Dispatcher.InvokeAsync(() =>
        {
            if (version == _version && IsOpen) _focus(_back);
        }, DispatcherPriority.Loaded);
    }

    internal void Close(bool restoreFocus = true)
    {
        if (!IsOpen) return;
        _version++;
        var opener = _opener;
        _opener = null;
        Section = null;
        RightSlideVisibility.SetIsOpen(_page, false);
        if (restoreFocus && opener is not null) _focus(opener);
    }

    /// <summary>Esc closes the page, unless something inside it (an open drop-down list) has used the key already.</summary>
    internal void HandleKeyDown(KeyEventArgs args)
    {
        if (args.Handled || args.Key != Key.Escape || !IsOpen) return;
        args.Handled = true;
        Close();
    }

    private void Card_OnClick(object sender, RoutedEventArgs args)
    {
        if (sender is ButtonBase card) Open(card);
    }
}
