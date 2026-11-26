using System.Windows;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using QqAiAssistant.App.ViewModels;

namespace QqAiAssistant.App;

public partial class MainWindow
{
    private void ConfigureComposerPopupMotion()
    {
        ComposerPlusToggle.Checked += (_, _) => ComposerModelToggle.SetCurrentValue(ToggleButton.IsCheckedProperty, false);
        ComposerModelToggle.Checked += (_, _) =>
        {
            ComposerPlusToggle.SetCurrentValue(ToggleButton.IsCheckedProperty, false);
            if (DataContext is MainWindowViewModel viewModel) viewModel.OpenComposerModelPicker();
        };
        ConfigurePopup(ComposerPlusPopup, ComposerPlusToggle, slideDistance: 10);
        ConfigurePopup(ComposerModelPopup, ComposerModelToggle, slideDistance: 0);
        InputManager.Current.PreProcessInput += CloseComposerPopupOnOutsideInput;
        Deactivated += (_, _) => CloseComposerMenus();
        Closed += (_, _) => InputManager.Current.PreProcessInput -= CloseComposerPopupOnOutsideInput;
    }

    private void CloseComposerPopupOnOutsideInput(object sender, PreProcessInputEventArgs args)
    {
        if (ComposerPlusToggle.IsChecked != true && ComposerModelToggle.IsChecked != true) return;
        var input = args.StagingItem.Input;
        if (input is KeyEventArgs { RoutedEvent: var keyEvent, Key: Key.Escape } key && keyEvent == Keyboard.PreviewKeyDownEvent)
        {
            CloseComposerMenus();
            key.Handled = true;
        }
        else if (input is MouseButtonEventArgs { RoutedEvent: var mouseEvent } && mouseEvent == Mouse.PreviewMouseDownEvent &&
            !ComposerPlusToggle.IsMouseOver && !ComposerModelToggle.IsMouseOver &&
            !(ComposerPlusPopup.Child.IsMouseOver || ComposerModelPopup.Child.IsMouseOver)) CloseComposerMenus();
        else if (input is TouchEventArgs { RoutedEvent: var touchEvent } touch && touchEvent == UIElement.PreviewTouchDownEvent &&
            !ContainsTouch(ComposerPlusToggle, touch) && !ContainsTouch(ComposerModelToggle, touch) &&
            !ContainsTouch(ComposerPlusPopup.Child, touch) && !ContainsTouch(ComposerModelPopup.Child, touch)) CloseComposerMenus();

        static bool ContainsTouch(UIElement target, TouchEventArgs touch)
        {
            if (!target.IsVisible) return false;
            var position = touch.GetTouchPoint(target).Position;
            return new Rect(target.RenderSize).Contains(position);
        }
    }

    private static void ConfigurePopup(Popup popup, ToggleButton trigger, double slideDistance = 10)
    {
        var panel = (FrameworkElement)popup.Child;
        var translation = new TranslateTransform();
        panel.RenderTransform = translation;
        var revision = 0;
        trigger.Checked += (_, _) => Move(opening: true);
        trigger.Unchecked += (_, _) => Move(opening: false);
        trigger.IsVisibleChanged += (_, args) =>
        {
            if (args.NewValue is false) trigger.SetCurrentValue(ToggleButton.IsCheckedProperty, false);
        };
        popup.Closed += (_, _) =>
        {
            revision++;
            trigger.SetCurrentValue(ToggleButton.IsCheckedProperty, false);
        };

        void Move(bool opening)
        {
            var current = ++revision;
            var wasOpen = popup.IsOpen;
            if (!opening && !wasOpen) return;
            var animate = SystemParameters.ClientAreaAnimation && trigger.IsVisible;
            // Popups open above the composer footer: emerge gently upward from the trigger instead of sliding from the right.
            var y = wasOpen ? translation.Y : animate ? slideDistance : 0;
            var opacity = wasOpen ? panel.Opacity : animate ? 0 : 1;
            translation.BeginAnimation(TranslateTransform.YProperty, null);
            panel.BeginAnimation(OpacityProperty, null);
            translation.X = 0;
            translation.Y = y;
            panel.Opacity = opacity;
            panel.IsHitTestVisible = opening;
            if (opening && !wasOpen) popup.IsOpen = true;
            if (!animate) { Finish(); return; }

            var duration = TimeSpan.FromMilliseconds(opening ? 165 : 130);
            var easing = new CubicEase { EasingMode = opening ? EasingMode.EaseOut : EasingMode.EaseIn };
            var fade = new DoubleAnimation(opacity, opening ? 1 : 0, duration) { EasingFunction = easing };
            fade.Completed += (_, _) => Finish();
            if (slideDistance != 0)
                translation.BeginAnimation(TranslateTransform.YProperty,
                    new DoubleAnimation(y, opening ? 0 : slideDistance, duration) { EasingFunction = easing });
            panel.BeginAnimation(OpacityProperty, fade);

            void Finish()
            {
                if (current != revision) return;
                translation.BeginAnimation(TranslateTransform.YProperty, null);
                panel.BeginAnimation(OpacityProperty, null);
                translation.X = 0;
                translation.Y = opening ? 0 : slideDistance;
                panel.Opacity = opening ? 1 : 0;
                if (!opening) popup.IsOpen = false;
            }
        }
    }
}
