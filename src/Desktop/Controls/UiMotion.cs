using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace NetworkManager;

internal static class UiMotion
{
    static readonly CubicEase EaseOut = CreateEase();

    static CubicEase CreateEase()
    {
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        ease.Freeze();
        return ease;
    }

    internal static void Reveal(UIElement element, double offsetY = 7, int durationMs = 160, bool immediate = false)
    {
        element.BeginAnimation(UIElement.OpacityProperty, null);

        var transform = element.RenderTransform as TranslateTransform;
        if (transform is { IsFrozen: false })
        {
            transform.BeginAnimation(TranslateTransform.YProperty, null);
        }

        if (immediate || !SystemParameters.ClientAreaAnimation || !element.IsVisible)
        {
            element.Opacity = 1;
            if (transform is { IsFrozen: false }) transform.Y = 0;
            return;
        }

        if (transform == null || transform.IsFrozen)
        {
            transform = new TranslateTransform(0, 0);
            element.RenderTransform = transform;
        }

        var duration = new Duration(TimeSpan.FromMilliseconds(durationMs));
        var fade = new DoubleAnimation(0.0, 1.0, duration) { EasingFunction = EaseOut };
        fade.Completed += (_, _) =>
        {
            element.BeginAnimation(UIElement.OpacityProperty, null);
            element.Opacity = 1;
        };

        var slide = new DoubleAnimation(offsetY, 0.0, duration) { EasingFunction = EaseOut };
        slide.Completed += (_, _) =>
        {
            transform.BeginAnimation(TranslateTransform.YProperty, null);
            transform.Y = 0;
        };

        element.Opacity = 0;
        transform.Y = offsetY;
        element.BeginAnimation(UIElement.OpacityProperty, fade);
        transform.BeginAnimation(TranslateTransform.YProperty, slide);
    }
}
