using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;

namespace NetworkManager;

internal static class AppBrand
{
    const int DwmwaBorderColor = 34;
    const int DwmwaCaptionColor = 35;
    const int DwmwaTextColor = 36;

    [DllImport("dwmapi.dll", PreserveSig = true)]
    static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

    static readonly Lazy<ImageSource?> CachedIcon = new(LoadIconSource);

    internal static ImageSource? IconSource => CachedIcon.Value;

    static ImageSource? LoadIconSource()
    {
        try
        {
            var uri = new Uri("pack://application:,,,/NetworkManager;component/Assets/app.ico", UriKind.Absolute);
            var frame = BitmapFrame.Create(uri);
            frame.Freeze();
            return frame;
        }
        catch
        {
            return null;
        }
    }

    internal static void ApplyWindowChrome(Window window)
    {
        if (IconSource is { } icon) window.Icon = icon;
        window.SourceInitialized += (_, _) =>
        {
            try
            {
                var hwnd = new WindowInteropHelper(window).Handle;
                if (hwnd == IntPtr.Zero) return;
                // COLORREF is 0x00BBGGRR. Match #F6F6F3 warm alabaster caption, #141413 carbon text, #E6E4DE stone border.
                int captionColor = 0x00F3F6F6;
                int textColor = 0x00131414;
                int borderColor = 0x00DEE4E6;
                _ = DwmSetWindowAttribute(hwnd, DwmwaCaptionColor, ref captionColor, sizeof(int));
                _ = DwmSetWindowAttribute(hwnd, DwmwaTextColor, ref textColor, sizeof(int));
                _ = DwmSetWindowAttribute(hwnd, DwmwaBorderColor, ref borderColor, sizeof(int));
            }
            catch
            {
                // Older OS builds without DWM caption coloring safely ignore this.
            }
        };
    }

    internal static Border CreateLogoBadge(double size = 36)
    {
        var bg = new LinearGradientBrush { StartPoint = new Point(0, 0), EndPoint = new Point(1, 1) };
        bg.GradientStops.Add(new GradientStop(Color.FromRgb(0x26, 0x26, 0x24), 0));
        bg.GradientStops.Add(new GradientStop(Color.FromRgb(0x16, 0x16, 0x14), 0.55));
        bg.GradientStops.Add(new GradientStop(Color.FromRgb(0x10, 0x10, 0x0F), 1));
        bg.Freeze();

        var canvas = new Canvas { Width = 32, Height = 32 };

        var arc = new Path
        {
            Stroke = Brushes.White,
            StrokeThickness = 2.6,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round,
            Data = Geometry.Parse("M 21.5,11.2 A 6.6,6.6 0 1 0 21.5,20.8")
        };
        canvas.Children.Add(arc);

        var dot = new Ellipse { Width = 3, Height = 3, Fill = Brushes.White };
        Canvas.SetLeft(dot, 22.4 - 1.5);
        Canvas.SetTop(dot, 16 - 1.5);
        canvas.Children.Add(dot);

        return new Border
        {
            Width = size,
            Height = size,
            CornerRadius = new CornerRadius(size * 0.28),
            Background = bg,
            BorderBrush = new SolidColorBrush(Color.FromArgb(0x38, 0xFF, 0xFF, 0xFF)),
            BorderThickness = new Thickness(1),
            Child = new Viewbox
            {
                Stretch = Stretch.Uniform,
                Child = canvas
            }
        };
    }
}
