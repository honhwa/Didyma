using System.Windows.Media;
using Didyma.Core.Safety;

namespace Didyma.Ssms.Safety;

/// <summary>The colour of each environment, the same everywhere it is shown.</summary>
internal static class EnvironmentStyle
{
    public static SolidColorBrush Background(ServerEnvironment environment) => environment switch
    {
        ServerEnvironment.Production => Production,
        ServerEnvironment.Test => Test,
        ServerEnvironment.Development => Development,
        _ => Sandbox,
    };

    /// <summary>Dark text on the light amber of Test, white on the others.</summary>
    public static SolidColorBrush Foreground(ServerEnvironment environment) =>
        environment == ServerEnvironment.Test ? Dark : Light;

    private static readonly SolidColorBrush Production = Frozen(Color.FromRgb(0xC6, 0x28, 0x28));
    private static readonly SolidColorBrush Test = Frozen(Color.FromRgb(0xF9, 0xA8, 0x25));
    private static readonly SolidColorBrush Development = Frozen(Color.FromRgb(0x2E, 0x7D, 0x32));
    private static readonly SolidColorBrush Sandbox = Frozen(Color.FromRgb(0x15, 0x65, 0xC0));
    private static readonly SolidColorBrush Light = Frozen(Colors.White);
    private static readonly SolidColorBrush Dark = Frozen(Color.FromRgb(0x1F, 0x1F, 0x1F));

    private static SolidColorBrush Frozen(Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }
}
