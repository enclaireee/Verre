using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace Verre.DesignSystem.Controls;

/// <summary>
/// Attached animation controller for LiquidToggleSwitchStyle so checked toggles render
/// immediately in their settled position on load (zero false sweep animation on tab switch)
/// while gliding smoothly on user clicks.
/// </summary>
public static class ToggleSwitchAnimator
{
    public static readonly DependencyProperty IsEnabledProperty =
        DependencyProperty.RegisterAttached(
            "IsEnabled",
            typeof(bool),
            typeof(ToggleSwitchAnimator),
            new PropertyMetadata(false, OnIsEnabledChanged));

    public static bool GetIsEnabled(DependencyObject obj) => (bool)obj.GetValue(IsEnabledProperty);
    public static void SetIsEnabled(DependencyObject obj, bool value) => obj.SetValue(IsEnabledProperty, value);

    private static void OnIsEnabledChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not CheckBox cb) return;

        if ((bool)e.NewValue)
        {
            cb.Loaded += OnLoaded;
            cb.Checked += OnToggleChanged;
            cb.Unchecked += OnToggleChanged;
        }
        else
        {
            cb.Loaded -= OnLoaded;
            cb.Checked -= OnToggleChanged;
            cb.Unchecked -= OnToggleChanged;
        }
    }

    private static void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (sender is CheckBox cb)
            ApplyState(cb, animate: false);
    }

    private static void OnToggleChanged(object sender, RoutedEventArgs e)
    {
        if (sender is CheckBox cb)
            ApplyState(cb, animate: cb.IsLoaded && cb.IsVisible);
    }

    private static void ApplyState(CheckBox cb, bool animate)
    {
        if (cb.Template is null) return;
        bool isOn = cb.IsChecked == true;
        double targetX = isOn ? 18.0 : 0.0;
        double targetOp = isOn ? 1.0 : 0.0;

        var thumbSlide = cb.Template.FindName("ThumbSlide", cb) as TranslateTransform;
        var trackOn = cb.Template.FindName("TrackOn", cb) as Border;
        if (thumbSlide is null || trackOn is null) return;

        if (!animate || !SystemParameters.ClientAreaAnimation)
        {
            thumbSlide.BeginAnimation(TranslateTransform.XProperty, null);
            trackOn.BeginAnimation(UIElement.OpacityProperty, null);
            thumbSlide.X = targetX;
            trackOn.Opacity = targetOp;
            return;
        }

        var slideAnim = new DoubleAnimation(targetX, TimeSpan.FromMilliseconds(175))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };
        var fadeAnim = new DoubleAnimation(targetOp, TimeSpan.FromMilliseconds(140))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };

        thumbSlide.BeginAnimation(TranslateTransform.XProperty, slideAnim);
        trackOn.BeginAnimation(UIElement.OpacityProperty, fadeAnim);
    }
}
