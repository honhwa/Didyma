using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Interop;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Shapes;

namespace Didyma.Ssms;

/// <summary>The product's own colours, mark and fonts, and the look every Didyma window shares; everything else follows the SSMS theme.</summary>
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

    /// <summary>Segoe UI for text in Didyma's windows: sharp on screen at body sizes, where Manrope turns soft.</summary>
    public static readonly FontFamily Font = new("Segoe UI");

    /// <summary>Manrope, embedded in this assembly, for large headings only (18 px and up); Segoe UI if it cannot load.</summary>
    public static readonly FontFamily Display = new(new Uri("pack://application:,,,/Didyma.Ssms;component/"), "./Fonts/#Manrope, Segoe UI");

    private const string Xmlns = "xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation' xmlns:x='http://schemas.microsoft.com/winfx/2006/xaml' " +
                                 "xmlns:vs='clr-namespace:Microsoft.VisualStudio.PlatformUI;assembly=Microsoft.VisualStudio.Shell.15.0'";

    private static Style? s_themedScrollBar, s_scrollViewer, s_menu;

    /// <summary>
    /// Didyma's look on the root of a window or panel: layout on whole pixels, text in Display mode with ClearType, and
    /// thin scroll bars in the theme's colours (or <paramref name="scrollBar"/>, for a window with a palette of its own).
    /// </summary>
    public static void Apply(FrameworkElement root, Style? scrollBar = null)
    {
        root.UseLayoutRounding = true;
        TextOptions.SetTextFormattingMode(root, TextFormattingMode.Display);
        TextOptions.SetTextRenderingMode(root, TextRenderingMode.ClearType);
        root.Resources[typeof(ScrollBar)] = scrollBar ?? (s_themedScrollBar ??= ThinScrollBar(
            "{DynamicResource {x:Static vs:EnvironmentColors.ScrollBarThumbBackgroundBrushKey}}",
            "{DynamicResource {x:Static vs:EnvironmentColors.ScrollBarThumbMouseOverBackgroundBrushKey}}"));
        root.Resources[typeof(ScrollViewer)] = s_scrollViewer ??= ScrollViewerWithoutCorner();
    }

    /// <summary>
    /// A thin scroll bar, vertical and horizontal: a rounded <paramref name="thumb"/> on no track, <paramref name="hover"/>
    /// under the mouse or while dragged; a click beside the thumb pages. Both are XAML brush values (a colour or a resource).
    /// </summary>
    public static Style ThinScrollBar(string thumb, string hover) => (Style)XamlReader.Parse($@"
<Style {Xmlns} TargetType='ScrollBar'>
  <Style.Resources>
    <ControlTemplate x:Key='Thumb' TargetType='Thumb'>
      <Border Name='Fill' CornerRadius='4' Margin='{{TemplateBinding Padding}}' Background='{thumb}' />
      <ControlTemplate.Triggers>
        <Trigger Property='IsMouseOver' Value='True'><Setter TargetName='Fill' Property='Background' Value='{hover}' /></Trigger>
        <Trigger Property='IsDragging' Value='True'><Setter TargetName='Fill' Property='Background' Value='{hover}' /></Trigger>
      </ControlTemplate.Triggers>
    </ControlTemplate>
    <ControlTemplate x:Key='Page' TargetType='RepeatButton'><Border Background='Transparent' /></ControlTemplate>
  </Style.Resources>
  <Setter Property='Width' Value='10' />
  <Setter Property='MinWidth' Value='10' />
  <Setter Property='Template'>
    <Setter.Value>
      <ControlTemplate TargetType='ScrollBar'>
        <Track Name='PART_Track' IsDirectionReversed='True'>
          <Track.DecreaseRepeatButton><RepeatButton Command='ScrollBar.PageUpCommand' Template='{{StaticResource Page}}' Focusable='False' /></Track.DecreaseRepeatButton>
          <Track.Thumb><Thumb Template='{{StaticResource Thumb}}' Padding='2,4' /></Track.Thumb>
          <Track.IncreaseRepeatButton><RepeatButton Command='ScrollBar.PageDownCommand' Template='{{StaticResource Page}}' Focusable='False' /></Track.IncreaseRepeatButton>
        </Track>
      </ControlTemplate>
    </Setter.Value>
  </Setter>
  <Style.Triggers>
    <Trigger Property='Orientation' Value='Horizontal'>
      <Setter Property='Width' Value='Auto' />
      <Setter Property='MinWidth' Value='0' />
      <Setter Property='Height' Value='10' />
      <Setter Property='MinHeight' Value='10' />
      <Setter Property='Template'>
        <Setter.Value>
          <ControlTemplate TargetType='ScrollBar'>
            <Track Name='PART_Track'>
              <Track.DecreaseRepeatButton><RepeatButton Command='ScrollBar.PageLeftCommand' Template='{{StaticResource Page}}' Focusable='False' /></Track.DecreaseRepeatButton>
              <Track.Thumb><Thumb Template='{{StaticResource Thumb}}' Padding='4,2' /></Track.Thumb>
              <Track.IncreaseRepeatButton><RepeatButton Command='ScrollBar.PageRightCommand' Template='{{StaticResource Page}}' Focusable='False' /></Track.IncreaseRepeatButton>
            </Track>
          </ControlTemplate>
        </Setter.Value>
      </Setter>
    </Trigger>
  </Style.Triggers>
</Style>");

    /// <summary>The standard scroll viewer without its corner square, which is painted in the light system colour where both bars meet.</summary>
    private static Style ScrollViewerWithoutCorner() => (Style)XamlReader.Parse($@"
<Style {Xmlns} TargetType='ScrollViewer'>
  <Setter Property='Template'>
    <Setter.Value>
      <ControlTemplate TargetType='ScrollViewer'>
        <Grid Background='{{TemplateBinding Background}}'>
          <Grid.ColumnDefinitions><ColumnDefinition /><ColumnDefinition Width='Auto' /></Grid.ColumnDefinitions>
          <Grid.RowDefinitions><RowDefinition /><RowDefinition Height='Auto' /></Grid.RowDefinitions>
          <ScrollContentPresenter Name='PART_ScrollContentPresenter' Margin='{{TemplateBinding Padding}}' CanContentScroll='{{TemplateBinding CanContentScroll}}'
                                  Content='{{TemplateBinding Content}}' ContentTemplate='{{TemplateBinding ContentTemplate}}' />
          <ScrollBar Name='PART_VerticalScrollBar' Grid.Column='1' Cursor='Arrow' Minimum='0' Maximum='{{TemplateBinding ScrollableHeight}}'
                     ViewportSize='{{TemplateBinding ViewportHeight}}' Value='{{Binding VerticalOffset, Mode=OneWay, RelativeSource={{RelativeSource TemplatedParent}}}}'
                     Visibility='{{TemplateBinding ComputedVerticalScrollBarVisibility}}' AutomationProperties.AutomationId='VerticalScrollBar' />
          <ScrollBar Name='PART_HorizontalScrollBar' Grid.Row='1' Orientation='Horizontal' Cursor='Arrow' Minimum='0' Maximum='{{TemplateBinding ScrollableWidth}}'
                     ViewportSize='{{TemplateBinding ViewportWidth}}' Value='{{Binding HorizontalOffset, Mode=OneWay, RelativeSource={{RelativeSource TemplatedParent}}}}'
                     Visibility='{{TemplateBinding ComputedHorizontalScrollBarVisibility}}' AutomationProperties.AutomationId='HorizontalScrollBar' />
        </Grid>
      </ControlTemplate>
    </Setter.Value>
  </Setter>
</Style>");

    /// <summary>A menu, its items and separators in the shell's own menu colours; long ones scroll.</summary>
    public static Style MenuStyle => s_menu ??= (Style)XamlReader.Parse($@"
<Style {Xmlns} TargetType='ContextMenu'>
  <Style.Resources>
    <Style TargetType='MenuItem'>
      <Setter Property='Foreground' Value='{{DynamicResource {{x:Static vs:EnvironmentColors.CommandBarTextActiveBrushKey}}}}' />
      <Setter Property='Template'>
        <Setter.Value>
          <ControlTemplate TargetType='MenuItem'>
            <Border Name='Row' Background='Transparent' Padding='0,4,14,4'>
              <Grid>
                <Grid.ColumnDefinitions><ColumnDefinition Width='30' /><ColumnDefinition /><ColumnDefinition Width='Auto' /></Grid.ColumnDefinitions>
                <Path Name='Tick' Data='M0,4 L3.5,7.5 L10,0.5' Stroke='{{TemplateBinding Foreground}}' StrokeThickness='1.6' HorizontalAlignment='Center' VerticalAlignment='Center' Visibility='Collapsed' />
                <ContentPresenter Grid.Column='1' ContentSource='Header' RecognizesAccessKey='True' VerticalAlignment='Center' />
                <TextBlock Grid.Column='2' Text='{{TemplateBinding InputGestureText}}' Margin='28,0,0,0' Opacity='0.7' VerticalAlignment='Center' />
              </Grid>
            </Border>
            <ControlTemplate.Triggers>
              <Trigger Property='IsChecked' Value='True'><Setter TargetName='Tick' Property='Visibility' Value='Visible' /></Trigger>
              <Trigger Property='IsHighlighted' Value='True'>
                <Setter TargetName='Row' Property='Background' Value='{{DynamicResource {{x:Static vs:EnvironmentColors.CommandBarMenuItemMouseOverBrushKey}}}}' />
                <Setter Property='Foreground' Value='{{DynamicResource {{x:Static vs:EnvironmentColors.CommandBarMenuItemMouseOverTextBrushKey}}}}' />
              </Trigger>
              <Trigger Property='IsEnabled' Value='False'><Setter Property='Opacity' Value='0.5' /></Trigger>
            </ControlTemplate.Triggers>
          </ControlTemplate>
        </Setter.Value>
      </Setter>
    </Style>
    <Style x:Key='{{x:Static MenuItem.SeparatorStyleKey}}' TargetType='Separator'>
      <Setter Property='Template'>
        <Setter.Value>
          <ControlTemplate TargetType='Separator'><Border Height='1' Margin='30,3,0,3' Background='{{DynamicResource {{x:Static vs:EnvironmentColors.CommandBarMenuSeparatorBrushKey}}}}' /></ControlTemplate>
        </Setter.Value>
      </Setter>
    </Style>
  </Style.Resources>
  <Setter Property='FontFamily' Value='Segoe UI' />
  <Setter Property='Template'>
    <Setter.Value>
      <ControlTemplate TargetType='ContextMenu'>
        <Border Background='{{DynamicResource {{x:Static vs:EnvironmentColors.CommandBarMenuBackgroundGradientBeginBrushKey}}}}'
                BorderBrush='{{DynamicResource {{x:Static vs:EnvironmentColors.CommandBarMenuBorderBrushKey}}}}' BorderThickness='1' Padding='0,3' RenderOptions.ClearTypeHint='Enabled'>
          <ScrollViewer VerticalScrollBarVisibility='Auto'><ItemsPresenter KeyboardNavigation.DirectionalNavigation='Cycle' /></ScrollViewer>
        </Border>
      </ControlTemplate>
    </Setter.Value>
  </Setter>
</Style>");

    /// <summary>Asks Windows 11 to round a borderless window's corners once it has a handle; older Windows refuses and keeps them square.</summary>
    public static void RoundCorners(Window window) => window.SourceInitialized += (_, _) =>
    {
        var round = 2; // DWMWCP_ROUND
        _ = DwmSetWindowAttribute(new WindowInteropHelper(window).Handle, 33 /* DWMWA_WINDOW_CORNER_PREFERENCE */, ref round, sizeof(int));
    };

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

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
