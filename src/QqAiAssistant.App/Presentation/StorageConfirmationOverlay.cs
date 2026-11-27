using System.ComponentModel;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Threading;
using QqAiAssistant.App.ViewModels;

namespace QqAiAssistant.App.Presentation;

/// <summary>
/// The in-app confirmation for storage actions, shown over the content it sits on: a light scrim that takes the clicks
/// and the wheel without reflowing anything beneath, and a white card with the title, a progress line while the plan is
/// computed or run, what will be deleted, and 取消 / confirm. Esc cancels; Enter never triggers the confirm button.
/// Focus moves into the card when it opens and back to the originating control when it closes.
/// </summary>
public sealed class StorageConfirmationOverlay : Grid
{
    public static readonly DependencyProperty ConfirmationProperty = DependencyProperty.Register(nameof(Confirmation),
        typeof(StorageConfirmation), typeof(StorageConfirmationOverlay), new PropertyMetadata(null, OnConfirmationChanged));

    private const double ModalStartScale = 0.94;
    private static readonly Brush ScrimBrush = Frozen(Color.FromArgb(0x47, 0x2A, 0x1F, 0x2A));
    private static readonly Brush CardBorderBrush = Frozen(Color.FromRgb(0xEC, 0xE8, 0xEF));
    private static readonly Brush DangerBrush = Frozen(Color.FromRgb(0xB1, 0x3C, 0x42));
    private readonly Border _card;
    private readonly ScaleTransform _cardScale = new(1, 1);
    private readonly TextBlock _body;
    private readonly Button _cancel;
    private readonly Button _confirm;
    private IInputElement? _returnFocus;
    private int _motionVersion;

    public StorageConfirmationOverlay()
    {
        Visibility = Visibility.Collapsed;
        Background = ScrimBrush;
        Focusable = false;
        KeyboardNavigation.SetTabNavigation(this, KeyboardNavigationMode.Cycle);
        KeyboardNavigation.SetControlTabNavigation(this, KeyboardNavigationMode.Cycle);
        KeyboardNavigation.SetDirectionalNavigation(this, KeyboardNavigationMode.Cycle);

        var title = new TextBlock { FontSize = 16, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 10) };
        title.SetResourceReference(TextBlock.ForegroundProperty, "InkBrush");
        title.SetBinding(TextBlock.TextProperty, new Binding(nameof(StorageConfirmation.Title)));

        var loader = new BrandLoadingView { Width = 24, Height = 24, Margin = new Thickness(0, 0, 10, 0), VerticalAlignment = VerticalAlignment.Center };
        DockPanel.SetDock(loader, Dock.Left);
        var progressText = new TextBlock { TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center, FontSize = 13 };
        progressText.SetResourceReference(TextBlock.ForegroundProperty, "MutedInkBrush");
        progressText.SetBinding(TextBlock.TextProperty, new Binding(nameof(StorageConfirmation.ProgressText)));
        AutomationProperties.SetLiveSetting(progressText, AutomationLiveSetting.Polite);
        var progress = new DockPanel { Margin = new Thickness(0, 0, 0, 10), MinHeight = 28 };
        progress.Children.Add(loader); progress.Children.Add(progressText);
        progress.SetBinding(VisibilityProperty, Visible(nameof(StorageConfirmation.ShowsProgress)));

        _body = new TextBlock { TextWrapping = TextWrapping.Wrap, FontSize = 13, LineHeight = 20 };
        _body.SetResourceReference(TextBlock.ForegroundProperty, "InkBrush");
        _body.SetBinding(TextBlock.TextProperty, new Binding(nameof(StorageConfirmation.Body)));
        AutomationProperties.SetLiveSetting(_body, AutomationLiveSetting.Polite);
        var bodyScroll = new ScrollViewer
        {
            Content = _body, MaxHeight = 300, Focusable = false, Background = Brushes.Transparent,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled
        };
        bodyScroll.SetBinding(VisibilityProperty, Visible(nameof(StorageConfirmation.HasBody)));

        var blocked = new TextBlock { TextWrapping = TextWrapping.Wrap, FontSize = 12, Margin = new Thickness(0, 10, 0, 0) };
        blocked.SetResourceReference(TextBlock.ForegroundProperty, "WarningBrush");
        blocked.SetBinding(TextBlock.TextProperty, new Binding(nameof(StorageConfirmation.BlockedText)));
        blocked.SetBinding(VisibilityProperty, Visible(nameof(StorageConfirmation.HasBlockedText)));

        _cancel = new Button { MinWidth = 88, MinHeight = 34, Padding = new Thickness(14, 6, 14, 6), Margin = new Thickness(0, 0, 8, 0) };
        _cancel.SetResourceReference(StyleProperty, "SecondaryButton");
        _cancel.SetBinding(ContentControl.ContentProperty, new Binding(nameof(StorageConfirmation.CancelLabel)));
        _cancel.SetBinding(System.Windows.Controls.Primitives.ButtonBase.CommandProperty, new Binding(nameof(StorageConfirmation.CancelCommand)));
        _confirm = new Button { MinWidth = 96, MinHeight = 34, Padding = new Thickness(14, 6, 14, 6) };
        // Enter on a focused button would click it; the confirm button only answers a click or Space.
        KeyboardNavigation.SetAcceptsReturn(_confirm, false);
        _confirm.SetBinding(ContentControl.ContentProperty, new Binding(nameof(StorageConfirmation.ConfirmLabel)));
        _confirm.SetBinding(System.Windows.Controls.Primitives.ButtonBase.CommandProperty, new Binding(nameof(StorageConfirmation.ConfirmCommand)));
        _confirm.SetBinding(VisibilityProperty, Visible(nameof(StorageConfirmation.ShowsConfirm)));
        var buttons = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 18, 0, 0) };
        buttons.Children.Add(_cancel); buttons.Children.Add(_confirm);

        var content = new StackPanel();
        foreach (var element in new UIElement[] { title, progress, bodyScroll, blocked, buttons }) content.Children.Add(element);
        _card = new Border
        {
            Background = Brushes.White, BorderBrush = CardBorderBrush, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(12),
            Padding = new Thickness(22, 20, 22, 18), Margin = new Thickness(24), MaxWidth = 460,
            HorizontalAlignment = HorizontalAlignment.Stretch, VerticalAlignment = VerticalAlignment.Center, Child = content,
            RenderTransformOrigin = new Point(0.5, 0.5), RenderTransform = _cardScale,
            Effect = new DropShadowEffect { BlurRadius = 20, ShadowDepth = 3, Opacity = 0.16, Color = Color.FromRgb(0x4A, 0x1D, 0x44) }
        };
        _card.SetBinding(AutomationProperties.NameProperty, new Binding(nameof(StorageConfirmation.Title)));
        Children.Add(_card);
        PreviewKeyDown += OnPreviewKeyDown;
        Unloaded += OnUnloaded;
    }

    public StorageConfirmation? Confirmation
    {
        get => (StorageConfirmation?)GetValue(ConfirmationProperty);
        set => SetValue(ConfirmationProperty, value);
    }

    /// <summary>Where focus returns when the card closes; set just before opening (otherwise the focused control is used).</summary>
    public IInputElement? ReturnFocusTarget { get; set; }

    /// <summary>Takes focus when the originating control is gone or disabled (for instance a list row that was rebuilt).</summary>
    public IInputElement? FallbackFocusTarget { get; set; }

    internal Button CancelButton => _cancel;
    internal Button ConfirmButton => _confirm;
    internal Border Card => _card;

    private static void OnConfirmationChanged(DependencyObject owner, DependencyPropertyChangedEventArgs change)
    {
        var overlay = (StorageConfirmationOverlay)owner;
        if (change.OldValue is StorageConfirmation old) old.PropertyChanged -= overlay.OnConfirmationPropertyChanged;
        if (change.NewValue is not StorageConfirmation current) { overlay.Close(); return; }
        var opening = change.OldValue is null;
        if (opening) overlay._returnFocus = overlay.ReturnFocusTarget ?? Keyboard.FocusedElement;
        overlay.ReturnFocusTarget = null;
        current.PropertyChanged += overlay.OnConfirmationPropertyChanged;
        overlay._card.DataContext = current;
        overlay.ApplyAppearance(current);
        overlay.Open(animateEntrance: opening);
        overlay.FocusCard();
    }

    private void OnConfirmationPropertyChanged(object? sender, PropertyChangedEventArgs change)
    {
        if (sender is not StorageConfirmation confirmation) return;
        ApplyAppearance(confirmation);
        // The confirm button disappears or is disabled when the card finishes; keep focus inside the card.
        if (change.PropertyName == nameof(StorageConfirmation.Phase)) FocusCard();
    }

    private void ApplyAppearance(StorageConfirmation confirmation)
    {
        if (confirmation.IsDestructive) { _confirm.Background = DangerBrush; _confirm.BorderBrush = DangerBrush; }
        else { _confirm.ClearValue(Control.BackgroundProperty); _confirm.ClearValue(Control.BorderBrushProperty); }
        if (confirmation.IsError) _body.Foreground = DangerBrush;
        else _body.SetResourceReference(TextBlock.ForegroundProperty, "InkBrush");
    }

    // After layout (Input runs below Loaded and Render), so the card's buttons can take focus.
    private void FocusCard() => Dispatcher.InvokeAsync(() =>
    {
        if (Confirmation is null || !IsVisible) return;
        if (!IsKeyboardFocusWithin) _cancel.Focus();
    }, DispatcherPriority.Input);

    private void Open(bool animateEntrance)
    {
        var version = ++_motionVersion;
        var wasVisible = Visibility == Visibility.Visible;
        var startOpacity = wasVisible ? Opacity : 0d;
        var startScaleX = wasVisible ? _cardScale.ScaleX : ModalStartScale;
        var startScaleY = wasVisible ? _cardScale.ScaleY : ModalStartScale;
        StopMotion();
        IsHitTestVisible = true;
        Visibility = Visibility.Visible;
        Opacity = 1;
        _cardScale.ScaleX = 1;
        _cardScale.ScaleY = 1;
        if (!animateEntrance || !IsLoaded || !SystemParameters.ClientAreaAnimation) return;

        var duration = TimeSpan.FromMilliseconds(220);
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        var fade = new DoubleAnimation(startOpacity, 1, duration) { EasingFunction = ease, FillBehavior = FillBehavior.Stop };
        fade.Completed += (_, _) =>
        {
            if (version != _motionVersion) return;
            StopMotion();
            Opacity = 1;
            _cardScale.ScaleX = 1;
            _cardScale.ScaleY = 1;
        };
        BeginAnimation(OpacityProperty, fade, HandoffBehavior.SnapshotAndReplace);
        _cardScale.BeginAnimation(ScaleTransform.ScaleXProperty,
            new DoubleAnimation(startScaleX, 1, duration) { EasingFunction = ease, FillBehavior = FillBehavior.Stop },
            HandoffBehavior.SnapshotAndReplace);
        _cardScale.BeginAnimation(ScaleTransform.ScaleYProperty,
            new DoubleAnimation(startScaleY, 1, duration) { EasingFunction = ease, FillBehavior = FillBehavior.Stop },
            HandoffBehavior.SnapshotAndReplace);
    }

    private void Close()
    {
        var version = ++_motionVersion;
        var target = _returnFocus; _returnFocus = null;
        if (Visibility != Visibility.Visible || !IsLoaded || !SystemParameters.ClientAreaAnimation)
        {
            SettleClosed(target);
            return;
        }

        // Keep DataContext intact while fading out so text does not flash blank during exit.
        IsHitTestVisible = false;
        var startOpacity = Opacity;
        var startScaleX = _cardScale.ScaleX;
        var startScaleY = _cardScale.ScaleY;
        StopMotion();
        Opacity = startOpacity;
        _cardScale.ScaleX = startScaleX;
        _cardScale.ScaleY = startScaleY;

        var duration = TimeSpan.FromMilliseconds(165);
        var ease = new CubicEase { EasingMode = EasingMode.EaseIn };
        var fade = new DoubleAnimation(startOpacity, 0, duration) { EasingFunction = ease, FillBehavior = FillBehavior.HoldEnd };
        fade.Completed += (_, _) =>
        {
            if (version != _motionVersion) return;
            SettleClosed(target);
        };
        BeginAnimation(OpacityProperty, fade, HandoffBehavior.SnapshotAndReplace);
        _cardScale.BeginAnimation(ScaleTransform.ScaleXProperty,
            new DoubleAnimation(startScaleX, ModalStartScale, duration) { EasingFunction = ease, FillBehavior = FillBehavior.HoldEnd },
            HandoffBehavior.SnapshotAndReplace);
        _cardScale.BeginAnimation(ScaleTransform.ScaleYProperty,
            new DoubleAnimation(startScaleY, ModalStartScale, duration) { EasingFunction = ease, FillBehavior = FillBehavior.HoldEnd },
            HandoffBehavior.SnapshotAndReplace);
    }

    private void SettleClosed(IInputElement? returnTarget)
    {
        StopMotion();
        Opacity = 1;
        _cardScale.ScaleX = 1;
        _cardScale.ScaleY = 1;
        IsHitTestVisible = true;
        Visibility = Visibility.Collapsed;
        _card.DataContext = null;
        if (returnTarget is null && FallbackFocusTarget is null) return;
        Dispatcher.InvokeAsync(() =>
        {
            if (Confirmation is not null) return;
            if (returnTarget is UIElement { IsVisible: true, IsEnabled: true, Focusable: true } element && element.Focus()) return;
            if (FallbackFocusTarget is UIElement { IsVisible: true } fallback) fallback.Focus();
        }, DispatcherPriority.Input);
    }

    private void OnUnloaded(object sender, RoutedEventArgs args)
    {
        if (Confirmation is not null) return;
        _motionVersion++;
        SettleClosed(null);
    }

    private void StopMotion()
    {
        BeginAnimation(OpacityProperty, null);
        _cardScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
        _cardScale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
    }

    private void OnPreviewKeyDown(object sender, KeyEventArgs args)
    {
        if (Confirmation is not { } confirmation) return;
        if (args.Key == Key.Escape)
        {
            if (confirmation.CancelCommand.CanExecute(null)) confirmation.CancelCommand.Execute(null);
            args.Handled = true;
        }
        else if (args.Key == Key.Enter && ReferenceEquals(Keyboard.FocusedElement, _confirm)) args.Handled = true;
    }

    private static Binding Visible(string path) => new(path) { Converter = new BooleanToVisibilityConverter() };

    private static SolidColorBrush Frozen(Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }
}
