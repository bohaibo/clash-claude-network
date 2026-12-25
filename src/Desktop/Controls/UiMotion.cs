using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace NetworkManager;

internal static class UiMotion
{
    static readonly CubicEase EaseOut = CreateEase();
    static readonly SineEase PulseEase = CreatePulseEase();

    static CubicEase CreateEase()
    {
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        ease.Freeze();
        return ease;
    }

    static SineEase CreatePulseEase()
    {
        var ease = new SineEase { EasingMode = EasingMode.EaseInOut };
        ease.Freeze();
        return ease;
    }

    internal static bool SuppressProgressAnimation { get; set; }

    internal static void AnimateProgress(ProgressBar bar, double target, int durationMs = 280, bool immediate = false)
    {
        double clamped = Math.Clamp(target, bar.Minimum, bar.Maximum);
        bar.BeginAnimation(ProgressBar.ValueProperty, null);

        if (immediate || SuppressProgressAnimation || !SystemParameters.ClientAreaAnimation || !bar.IsVisible || Math.Abs(bar.Value - clamped) < 0.1)
        {
            bar.Value = clamped;
            return;
        }

        var anim = new DoubleAnimation(bar.Value, clamped, new Duration(TimeSpan.FromMilliseconds(durationMs)))
        {
            EasingFunction = EaseOut
        };
        anim.Completed += (_, _) =>
        {
            bar.BeginAnimation(ProgressBar.ValueProperty, null);
            bar.Value = clamped;
        };
        bar.BeginAnimation(ProgressBar.ValueProperty, anim);
    }

    internal static void StartPulse(UIElement element, bool immediate = false)
    {
        element.BeginAnimation(UIElement.OpacityProperty, null);
        if (immediate || !SystemParameters.ClientAreaAnimation)
        {
            element.Opacity = 1;
            return;
        }
        var pulse = new DoubleAnimation(1.0, 0.28, new Duration(TimeSpan.FromMilliseconds(900)))
        {
            AutoReverse = true,
            RepeatBehavior = RepeatBehavior.Forever,
            EasingFunction = PulseEase
        };
        element.BeginAnimation(UIElement.OpacityProperty, pulse);
    }

    internal static void StopPulse(UIElement element)
    {
        element.BeginAnimation(UIElement.OpacityProperty, null);
        element.Opacity = 1;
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
