using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;

namespace Didyma.Ssms;

/// <summary>The product's own colours and mark; everything else in the UI follows the SSMS theme.</summary>
internal static class Brand
{
    public const string Author = "Umut Koçak";
    public const string Repository = "https://github.com/umutkocak/Didyma";

    public static readonly Color Night = Color.FromRgb(0x1B, 0x14, 0x46);
    public static readonly Color Gold = Color.FromRgb(0xFF, 0xC2, 0x3D);
    public static readonly Color Accent = Color.FromRgb(0x8C, 0x7B, 0xFF);

    public static readonly SolidColorBrush AccentBrush = Frozen(new SolidColorBrush(Accent));
    public static readonly SolidColorBrush SelectionBrush = Frozen(new SolidColorBrush(Color.FromArgb(0x40, Accent.R, Accent.G, Accent.B)));
    public static readonly LinearGradientBrush Stripe = Frozen(new LinearGradientBrush(Accent, Gold, 0));

    /// <summary>Manrope, embedded in this assembly, for Didyma's own windows; Segoe UI if it cannot load.</summary>
    public static readonly FontFamily Font = new(new System.Uri("pack://application:,,,/Didyma.Ssms;component/"), "./Fonts/#Manrope, Segoe UI");

    /// <summary>The Didyma mark (an eye whose pupil is a text caret), drawn at <paramref name="size"/> pixels.</summary>
    public static FrameworkElement Mark(double size)
    {
        var canvas = new Canvas { Width = 128, Height = 128 };
        canvas.Children.Add(new Rectangle { Width = 128, Height = 128, RadiusX = 28, RadiusY = 28, Fill = new SolidColorBrush(Night) });
        canvas.Children.Add(new Path
        {
            Data = Geometry.Parse("M12 64C29 35 48 26 64 26S99 35 116 64C99 93 80 102 64 102S29 93 12 64Z"),
            Fill = new SolidColorBrush(Gold),
        });
        var iris = new Ellipse { Width = 50, Height = 50, Fill = AccentBrush };
        Canvas.SetLeft(iris, 39);
        Canvas.SetTop(iris, 39);
        canvas.Children.Add(iris);
        var caret = new Rectangle { Width = 10, Height = 38, RadiusX = 3, RadiusY = 3, Fill = new SolidColorBrush(Night) };
        Canvas.SetLeft(caret, 59);
        Canvas.SetTop(caret, 45);
        canvas.Children.Add(caret);
        return new Viewbox { Width = size, Height = size, Child = canvas };
    }

    private static T Frozen<T>(T brush) where T : Brush
    {
        brush.Freeze();
        return brush;
    }
}
