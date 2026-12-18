using System;
using System.ComponentModel;
using System.ComponentModel.Design;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Microsoft.VisualStudio.Imaging;
using Microsoft.VisualStudio.Imaging.Interop;
using Microsoft.VisualStudio.PlatformUI;
using Microsoft.VisualStudio.Shell;
using Microsoft.Web.WebView2.Core;
using Didyma.Core.Results;

namespace Didyma.Ssms.ResultsGrid;

/// <summary>
/// Results grid right-click > Didyma > View Cell Value: the selected cell in a data viewer of its own.
/// Text is word-wrapped and JSON and XML pretty-printed; a binary value also gets a hex dump, and an image
/// or the pages of a PDF when its bytes are one, with Save writing those bytes. The value is read and
/// decoded off the UI thread, so a large cell never freezes SSMS.
/// </summary>
internal sealed class CellViewerWindow : Window
{
    // A WPF TextBox lays out all of its text: much beyond this would hang SSMS for seconds.
    private const int MaxShown = 1_000_000;
    // SSMS's default Maximum Characters Retrieved, for an SSMS that does not say what it keeps.
    private const int DefaultCap = 65_535;

    private enum View
    {
        Text,
        Hex,
        Image,
        Pdf,
    }

    /// <param name="Text">What the Text view shows and Copy takes.</param>
    /// <param name="Length">Characters of a text value, bytes of a binary one.</param>
    /// <param name="Bytes">A binary value's bytes; null for text.</param>
    private sealed record Cell(string Column, string? Type, bool IsNull, long Length, string Text, CellValueKind Kind, byte[]? Bytes, BinaryFormat Format, BitmapSource? Image, string Note);

    // Flat buttons in the theme's text colour: a faint fill that deepens under the mouse, the accent for
    // the chosen view and for Save. Tints come from the text colour, so they suit dark and light themes.
    private const string StylesXaml = @"
<ResourceDictionary xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation'
                    xmlns:x='http://schemas.microsoft.com/winfx/2006/xaml'>
  <Style x:Key='Action' TargetType='ButtonBase'>
    <Setter Property='Foreground' Value='{Binding Foreground, RelativeSource={RelativeSource AncestorType=Window}}' />
    <Setter Property='Padding' Value='12,5,12,5' />
    <Setter Property='Margin' Value='6,0,0,0' />
    <Setter Property='Cursor' Value='Hand' />
    <Setter Property='FocusVisualStyle' Value='{x:Null}' />
    <Setter Property='Template'>
      <Setter.Value>
        <ControlTemplate TargetType='ButtonBase'>
          <Grid>
            <Border x:Name='Fill' CornerRadius='6' Background='{TemplateBinding Foreground}' Opacity='0.07' />
            <Border x:Name='Line' CornerRadius='6' BorderThickness='1' BorderBrush='{TemplateBinding Foreground}' Opacity='0.2' />
            <ContentPresenter Margin='{TemplateBinding Padding}' HorizontalAlignment='Center' VerticalAlignment='Center' />
          </Grid>
          <ControlTemplate.Triggers>
            <Trigger Property='IsMouseOver' Value='True'>
              <Setter TargetName='Fill' Property='Opacity' Value='0.15' />
              <Setter TargetName='Line' Property='Opacity' Value='0.4' />
            </Trigger>
            <Trigger Property='IsPressed' Value='True'>
              <Setter TargetName='Fill' Property='Opacity' Value='0.24' />
            </Trigger>
            <Trigger Property='IsKeyboardFocused' Value='True'>
              <Setter TargetName='Line' Property='BorderBrush' Value='#8C7BFF' />
              <Setter TargetName='Line' Property='Opacity' Value='1' />
            </Trigger>
            <Trigger Property='IsEnabled' Value='False'>
              <Setter Property='Opacity' Value='0.4' />
            </Trigger>
          </ControlTemplate.Triggers>
        </ControlTemplate>
      </Setter.Value>
    </Setter>
  </Style>
  <Style x:Key='ActionToggle' TargetType='ToggleButton' BasedOn='{StaticResource Action}'>
    <Style.Triggers>
      <Trigger Property='IsChecked' Value='True'>
        <Setter Property='Foreground' Value='#8C7BFF' />
      </Trigger>
    </Style.Triggers>
  </Style>
  <Style x:Key='Primary' TargetType='Button' BasedOn='{StaticResource Action}'>
    <Setter Property='Template'>
      <Setter.Value>
        <ControlTemplate TargetType='Button'>
          <Border x:Name='Fill' CornerRadius='6' Background='#8C7BFF' BorderThickness='1' BorderBrush='#8C7BFF'>
            <ContentPresenter Margin='{TemplateBinding Padding}' HorizontalAlignment='Center' VerticalAlignment='Center' TextElement.Foreground='White' />
          </Border>
          <ControlTemplate.Triggers>
            <Trigger Property='IsMouseOver' Value='True'>
              <Setter TargetName='Fill' Property='Background' Value='#9F91FF' />
            </Trigger>
            <Trigger Property='IsPressed' Value='True'>
              <Setter TargetName='Fill' Property='Background' Value='#7464E8' />
            </Trigger>
            <Trigger Property='IsKeyboardFocused' Value='True'>
              <Setter TargetName='Fill' Property='BorderBrush' Value='#FFC23D' />
            </Trigger>
          </ControlTemplate.Triggers>
        </ControlTemplate>
      </Setter.Value>
    </Setter>
  </Style>
  <Style x:Key='Segment' TargetType='ToggleButton'>
    <Setter Property='Foreground' Value='{Binding Foreground, RelativeSource={RelativeSource AncestorType=Window}}' />
    <Setter Property='Padding' Value='12,4,12,4' />
    <Setter Property='Cursor' Value='Hand' />
    <Setter Property='FocusVisualStyle' Value='{x:Null}' />
    <Setter Property='Template'>
      <Setter.Value>
        <ControlTemplate TargetType='ToggleButton'>
          <Grid>
            <Border x:Name='Fill' CornerRadius='5' Background='{TemplateBinding Foreground}' Opacity='0' />
            <ContentPresenter x:Name='Content' Margin='{TemplateBinding Padding}' HorizontalAlignment='Center' VerticalAlignment='Center' />
          </Grid>
          <ControlTemplate.Triggers>
            <Trigger Property='IsMouseOver' Value='True'>
              <Setter TargetName='Fill' Property='Opacity' Value='0.12' />
            </Trigger>
            <Trigger Property='IsChecked' Value='True'>
              <Setter TargetName='Fill' Property='Background' Value='#8C7BFF' />
              <Setter TargetName='Fill' Property='Opacity' Value='1' />
              <Setter TargetName='Content' Property='TextElement.Foreground' Value='White' />
            </Trigger>
            <Trigger Property='IsEnabled' Value='False'>
              <Setter Property='Opacity' Value='0.35' />
              <Setter Property='Cursor' Value='Arrow' />
            </Trigger>
          </ControlTemplate.Triggers>
        </ControlTemplate>
      </Setter.Value>
    </Setter>
  </Style>
</ResourceDictionary>";

    internal static readonly Lazy<ResourceDictionary> Styles = new(() => (ResourceDictionary)System.Windows.Markup.XamlReader.Parse(StylesXaml));

    private readonly TextBox _text = new()
    {
        IsReadOnly = true,
        BorderThickness = new Thickness(0),
        Padding = new Thickness(10, 8, 10, 8),
        FontFamily = new FontFamily("Consolas, Cascadia Mono, Courier New"),
        VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
        HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
        Text = "Reading the value…",
    };
    // A ListBox virtualizes its lines, so a dump of megabytes builds only the lines on screen.
    private readonly ListBox _hex = new()
    {
        BorderThickness = new Thickness(0),
        Padding = new Thickness(6, 4, 6, 4),
        FontFamily = new FontFamily("Consolas, Cascadia Mono, Courier New"),
        IsTextSearchEnabled = false,
    };
    private readonly Image _image = new() { HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
    private readonly ScrollViewer _imageScroll = new();
    private readonly Border _pdf = new();
    private readonly UIElement[] _views;
    private readonly ToggleButton[] _viewButtons;
    private readonly ToggleButton _actualSize = new() { Content = Label(KnownMonikers.ZoomOriginalSize, "Actual Size"), Margin = new Thickness(6, 0, 0, 0), Visibility = Visibility.Collapsed };
    private readonly Button _open;
    private readonly TextBlock _info = new() { Margin = new Thickness(10, 8, 10, 6), TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock _note = new() { Margin = new Thickness(10, 0, 10, 6), Opacity = 0.7, TextWrapping = TextWrapping.Wrap, Visibility = Visibility.Collapsed };
    private Cell? _cell;
    private string? _pdfFile;

    public static void Register(IMenuCommandService commands, AsyncPackage package)
    {
        var command = new OleMenuCommand((_, _) => Open(package), new CommandID(PackageIds.CommandSet, PackageIds.ViewCellCommandId));
        command.BeforeQueryStatus += (sender, _) =>
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            ((OleMenuCommand)sender).Enabled = ResultsGridIntegration.FocusedGrid() is not null;
        };
        commands.AddCommand(command);
    }

    private static void Open(AsyncPackage package)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        try
        {
            var internals = ResultsGridIntegration.Internals;
            var grid = ResultsGridIntegration.FocusedGrid();
            if (grid is null || internals is null || GridSelection.Capture(grid, grid.SelectedCells, internals) is not { } selection) return;

            var window = new CellViewerWindow();
            window.Show();
            var jtf = package.JoinableTaskFactory;
#pragma warning disable VSSDK007 // fire and forget: failures are logged
            _ = jtf.RunAsync(async () =>
            {
                try
                {
                    var cell = await Task.Run(() => Read(selection, internals));
                    await jtf.SwitchToMainThreadAsync();
                    if (window.IsVisible) window.Fill(cell);
                }
                catch (Exception ex)
                {
                    Log.Error("The cell value could not be shown.", ex);
                }
            });
#pragma warning restore VSSDK007
        }
        catch (Exception ex)
        {
            Log.Error("The cell viewer could not open.", ex);
        }
    }

    private CellViewerWindow()
    {
        Title = "Didyma Data Viewer";
        Width = 760;
        Height = 520;
        ShowInTaskbar = false;
        ResizeMode = ResizeMode.CanResizeWithGrip;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        new WindowInteropHelper(this).Owner = Process.GetCurrentProcess().MainWindowHandle;
        SetResourceReference(BackgroundProperty, EnvironmentColors.ToolWindowBackgroundBrushKey);
        SetResourceReference(ForegroundProperty, EnvironmentColors.ToolWindowTextBrushKey);
        Resources.MergedDictionaries.Add(Styles.Value);
        Brand.Apply(this);
        _actualSize.Style = (Style)Resources["ActionToggle"];
        _views = new UIElement[] { _text, _hex, _imageScroll, _pdf };
        _viewButtons = new[] { MakeViewButton("Text", View.Text), MakeViewButton("Hex", View.Hex), MakeViewButton("Image", View.Image), MakeViewButton("PDF", View.Pdf) };
        _open = MakeButton(KnownMonikers.OpenFile, "Open in App", OpenInApp);
        Content = Build();
        PreviewKeyDown += (_, e) =>
        {
            if (e.Key != Key.Escape) return;
            Close();
            e.Handled = true;
        };
        Closed += (_, _) =>
        {
            (_pdf.Child as IDisposable)?.Dispose();
            if (_pdfFile is not null) TryDelete(_pdfFile);
        };
    }

    private UIElement Build()
    {
        foreach (var themed in new Control[] { _text, _hex, _imageScroll })
        {
            themed.SetResourceReference(BackgroundProperty, EnvironmentColors.ToolWindowBackgroundBrushKey);
            themed.SetResourceReference(ForegroundProperty, EnvironmentColors.ToolWindowTextBrushKey);
        }

        VirtualizingPanel.SetVirtualizationMode(_hex, VirtualizationMode.Recycling);
        RenderOptions.SetBitmapScalingMode(_image, BitmapScalingMode.HighQuality);
        _imageScroll.Content = _image;
        _actualSize.Click += (_, _) => FitImage(_actualSize.IsChecked != true);

        // The views as one segmented control: the chosen one filled with the accent.
        var segments = new StackPanel { Orientation = Orientation.Horizontal };
        foreach (var button in _viewButtons) segments.Children.Add(button);
        var viewButtons = new Border { Child = segments, CornerRadius = new CornerRadius(7), BorderThickness = new Thickness(1), Padding = new Thickness(2), Margin = new Thickness(0, 8, 12, 6), VerticalAlignment = VerticalAlignment.Center };
        viewButtons.SetResourceReference(Border.BorderBrushProperty, EnvironmentColors.ToolWindowBorderBrushKey);
        var header = new DockPanel();
        DockPanel.SetDock(viewButtons, Dock.Right);
        header.Children.Add(viewButtons);
        header.Children.Add(_info);

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 10, 12, 12), HorizontalAlignment = HorizontalAlignment.Right };
        buttons.Children.Add(_actualSize);
        buttons.Children.Add(_open);
        buttons.Children.Add(MakeButton(KnownMonikers.Copy, "Copy", Copy));
        buttons.Children.Add(MakeButton(KnownMonikers.Save, "Save…", Save, primary: true));
        buttons.Children.Add(MakeButton(null, "Close", Close));
        _open.Visibility = Visibility.Collapsed;

        var body = new Grid();
        foreach (var view in _views) body.Children.Add(view);
        var bodyBorder = new Border { Child = body, BorderThickness = new Thickness(0, 1, 0, 1) };
        bodyBorder.SetResourceReference(Border.BorderBrushProperty, EnvironmentColors.ToolWindowBorderBrushKey);

        var layout = new DockPanel();
        var stripe = new Border { Height = 2, Background = Brand.Stripe };
        DockPanel.SetDock(stripe, Dock.Top);
        DockPanel.SetDock(header, Dock.Top);
        DockPanel.SetDock(_note, Dock.Top);
        DockPanel.SetDock(buttons, Dock.Bottom);
        layout.Children.Add(stripe);
        layout.Children.Add(header);
        layout.Children.Add(_note);
        layout.Children.Add(buttons);
        layout.Children.Add(bodyBorder);
        layout.SetResourceReference(TextElement.FontFamilyProperty, VsFonts.EnvironmentFontFamilyKey);
        // Lets the button icons follow a dark theme instead of staying dark.
        layout.SetResourceReference(ImageThemingUtilities.ImageBackgroundColorProperty, EnvironmentColors.ToolWindowBackgroundColorKey);
        ShowView(View.Text);
        return layout;
    }

    /// <summary>An icon (when given) and a text, for a button's content.</summary>
    private static object Label(ImageMoniker? icon, string text)
    {
        if (icon is null) return text;
        var content = new StackPanel { Orientation = Orientation.Horizontal };
        content.Children.Add(new CrispImage { Moniker = icon.Value, Width = 14, Height = 14, Margin = new Thickness(0, 0, 6, 0), VerticalAlignment = VerticalAlignment.Center });
        content.Children.Add(new TextBlock { Text = text, VerticalAlignment = VerticalAlignment.Center });
        return content;
    }

    private Button MakeButton(ImageMoniker? icon, string text, Action click, bool primary = false)
    {
        var button = new Button { Content = Label(primary ? null : icon, text), Style = (Style)Resources[primary ? "Primary" : "Action"] };
        button.Click += (_, _) => click();
        return button;
    }

    private ToggleButton MakeViewButton(string text, View view)
    {
        var button = new ToggleButton { Content = text, Style = (Style)Resources["Segment"], IsEnabled = view == View.Text };
        button.Click += (_, _) => ShowView(view);
        return button;
    }

    /// <summary>Runs off the UI thread: reads the cell, tells what its bytes are and decodes an image.</summary>
    private static Cell Read(GridSelection selection, GridInternals internals)
    {
        var (text, bytes, column, type, cap) = selection.FirstCell(internals);
        var limit = cap ?? DefaultCap;
        var fromHexText = bytes is null && text is not null && BinaryValue.IsBinaryType(type);
        if (fromHexText) bytes = BinaryValue.FromHex(text!);
        if (bytes is null)
        {
            if (text is null) return new Cell(column, type, true, 0, "NULL", CellValueKind.Text, null, BinaryFormat.Binary, null, "");
            var (kind, pretty) = CellValueFormatter.Pretty(text);
            var cut = kind == CellValueKind.Text && BinaryValue.IsCut(text.Length, limit);
            return new Cell(column, type, false, text.Length, pretty, kind, null, BinaryFormat.Binary, null, cut ? CutNote(text.Length, "characters") : "");
        }

        var (format, decoded) = BinaryValue.Sniff(bytes);
        var (textKind, shown) = decoded is null ? (CellValueKind.Text, text ?? BinaryValue.ToHex(bytes)) : CellValueFormatter.Pretty(decoded);
        var image = BinaryValue.IsImage(format) ? DecodeImage(bytes) : null;
        var note = BinaryValue.IsCut(bytes.Length, limit, fromHexText) ? CutNote(bytes.Length, "bytes") : "";
        if (BinaryValue.IsImage(format) && image is null) note = $"The {BinaryValue.Describe(format)} could not be decoded. {note}".TrimEnd();
        return new Cell(column, type, false, bytes.Length, shown, textKind, bytes, format, image, note);
    }

    private static string CutNote(long length, string unit) =>
        $"SSMS cut this value at {length.ToString("N0", CultureInfo.InvariantCulture)} {unit}: raise Tools > Options > Query Results > SQL Server > "
        + "Results to Grid > Maximum Characters Retrieved (up to 10,485,760) and run the query again.";

    private static BitmapSource? DecodeImage(byte[] bytes)
    {
        try
        {
            // shortcut: an animated GIF shows its first frame; animate it if users ask.
            var frames = BitmapDecoder.Create(new MemoryStream(bytes), BitmapCreateOptions.None, BitmapCacheOption.OnLoad).Frames;
            // An icon holds several sizes: show the largest.
            var frame = frames.OrderByDescending(f => f.PixelWidth).First();
            frame.Freeze();
            return frame;
        }
        catch
        {
            // Cut or damaged bytes, or a codec Windows does not have: the viewer says so and shows the hex.
            return null;
        }
    }

    private void Fill(Cell cell)
    {
        _cell = cell;
        Title = $"Didyma Data Viewer – {cell.Column}";
        var length = cell.Length.ToString("N0", CultureInfo.InvariantCulture);
        var kind = cell.Kind == CellValueKind.Text ? "" : $"  ·  {cell.Kind.ToString().ToUpperInvariant()}";
        _info.Text = cell.IsNull ? $"{cell.Column}  ·  {cell.Type}  ·  NULL"
            : cell.Bytes is null ? $"{cell.Column}  ·  {cell.Type}  ·  {length} characters{kind}"
            : $"{cell.Column}  ·  {cell.Type}  ·  {length} bytes  ·  {BinaryValue.Describe(cell.Format)}{kind}"
                + (cell.Image is { } image ? $"  ·  {image.PixelWidth} × {image.PixelHeight} px" : "");
        _text.TextWrapping = cell.Kind == CellValueKind.Text ? TextWrapping.Wrap : TextWrapping.NoWrap;
        _text.Text = cell.Text.Length > MaxShown ? cell.Text.Substring(0, MaxShown) : cell.Text;
        var shownNote = cell.Text.Length > MaxShown
            ? $"The Text view shows the first {MaxShown.ToString("N0", CultureInfo.InvariantCulture)} characters; Copy and Save take the whole value."
            : "";
        _note.Text = string.Join("  ", new[] { cell.Note, shownNote }.Where(note => note.Length > 0));
        _note.Visibility = _note.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;

        if (cell.Bytes is not null) _hex.ItemsSource = new HexDump(cell.Bytes);
        if (cell.Image is not null)
        {
            _image.Source = cell.Image;
            _image.MaxWidth = cell.Image.PixelWidth;
            _image.MaxHeight = cell.Image.PixelHeight;
            FitImage(true);
        }

        _viewButtons[(int)View.Hex].IsEnabled = cell.Bytes is not null;
        _viewButtons[(int)View.Image].IsEnabled = cell.Image is not null;
        _viewButtons[(int)View.Pdf].IsEnabled = cell.Format == BinaryFormat.Pdf;
        var file = cell.Bytes is not null && cell.Format is not (BinaryFormat.Binary or BinaryFormat.Utf8Text or BinaryFormat.Utf16Text);
        _open.Visibility = file ? Visibility.Visible : Visibility.Collapsed;
        ShowView(cell.Image is not null ? View.Image
            : cell.Format == BinaryFormat.Pdf ? View.Pdf
            : cell.Bytes is { Length: > 0 } && cell.Format is not (BinaryFormat.Utf8Text or BinaryFormat.Utf16Text) ? View.Hex
            : View.Text);
    }

    private void ShowView(View view)
    {
        for (var i = 0; i < _views.Length; i++)
        {
            _views[i].Visibility = i == (int)view ? Visibility.Visible : Visibility.Collapsed;
            _viewButtons[i].IsChecked = i == (int)view;
        }

        _actualSize.Visibility = view == View.Image ? Visibility.Visible : Visibility.Collapsed;
        if (view == View.Pdf && _pdf.Child is null) _ = ShowPdfAsync();
    }

    /// <summary>Fit shrinks the image to the window, never past its pixel size; actual size shows one pixel per pixel, with scroll bars.</summary>
    private void FitImage(bool fit)
    {
        _actualSize.IsChecked = !fit;
        _image.Stretch = fit ? Stretch.Uniform : Stretch.Fill;
        // Width and height in pixels, not the file's DPI, so a 72 DPI image is not drawn larger.
        _image.Width = fit ? double.NaN : _image.MaxWidth;
        _image.Height = fit ? double.NaN : _image.MaxHeight;
        var scroll = fit ? ScrollBarVisibility.Disabled : ScrollBarVisibility.Auto;
        _imageScroll.HorizontalScrollBarVisibility = scroll;
        _imageScroll.VerticalScrollBarVisibility = scroll;
    }

    private async Task ShowPdfAsync()
    {
        _pdf.Child = new TextBlock { Text = "Opening the PDF…", Margin = new Thickness(10, 8, 10, 8) };
        try
        {
            var file = _pdfFile = TempFile("pdf");
            await Task.Run(() => File.WriteAllBytes(file, _cell!.Bytes!));
            var dark = TryFindResource(EnvironmentColors.ToolWindowBackgroundBrushKey) is SolidColorBrush { Color: var c } && c.R + c.G + c.B < 384;
            await ShowInWebViewAsync(_pdf, file, dark);
        }
        catch (Exception ex)
        {
            Log.Info($"The PDF could not be shown in the data viewer: {ex.Message}");
            (_pdf.Child as IDisposable)?.Dispose();
            _pdf.Child = new TextBlock
            {
                Text = "This PDF cannot be shown here (Microsoft Edge WebView2 did not start). Open in App opens it in your PDF reader.",
                Margin = new Thickness(10, 8, 10, 8),
                TextWrapping = TextWrapping.Wrap,
            };
        }
    }

    // Apart from ShowPdfAsync so that an SSMS without WebView2 fails inside its try, not when the window loads.
    private static async Task ShowInWebViewAsync(Border host, string file, bool dark)
    {
        var web = new Microsoft.Web.WebView2.Wpf.WebView2();
        host.Child = web;
        // Our own profile folder: the default one, beside SSMS.exe in Program Files, cannot be written.
        var profile = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Didyma", "WebView2");
        await web.EnsureCoreWebView2Async(await CoreWebView2Environment.CreateAsync(null, profile));
        web.CoreWebView2.Profile.PreferredColorScheme = dark ? CoreWebView2PreferredColorScheme.Dark : CoreWebView2PreferredColorScheme.Light;
        web.CoreWebView2.Navigate(new Uri(file).AbsoluteUri);
    }

    // shortcut: files opened in an app stay in %TEMP%\Didyma until Windows cleans it; delete them on SSMS exit if users mind.
    private static string TempFile(string extension)
    {
        var folder = Path.Combine(Path.GetTempPath(), "Didyma");
        Directory.CreateDirectory(folder);
        return Path.Combine(folder, $"value-{Guid.NewGuid().ToString("N").Substring(0, 8)}.{extension}");
    }

    private static void TryDelete(string file)
    {
        try
        {
            File.Delete(file);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The browser can hold it a moment after closing; %TEMP% cleanup takes it then.
        }
    }

    private void OpenInApp()
    {
        if (_cell?.Bytes is not { } bytes) return;
        try
        {
            var file = TempFile(BinaryValue.Extension(_cell.Format));
            File.WriteAllBytes(file, bytes);
            Process.Start(new ProcessStartInfo(file) { UseShellExecute = true })?.Dispose();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Win32Exception)
        {
            MessageBox.Show(this, ex.Message, PackageIds.DisplayName, MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void Copy()
    {
        try
        {
            Clipboard.SetText(_cell?.Text ?? "");
        }
        catch (Exception ex)
        {
            // The clipboard can be held by another program for a moment; the user can click again.
            Log.Info($"The value could not be copied: {ex.Message}");
        }
    }

    private void Save()
    {
        if (_cell is null) return;
        var (name, extension) = _cell.Bytes is not null ? (BinaryValue.Describe(_cell.Format), BinaryValue.Extension(_cell.Format))
            : _cell.Kind switch
            {
                CellValueKind.Json => ("JSON", "json"),
                CellValueKind.Xml => ("XML", "xml"),
                _ => ("Text", "txt"),
            };
        var dialog = new Microsoft.Win32.SaveFileDialog { Title = "Save Cell Value", Filter = $"{name}|*.{extension}|All files|*.*", FileName = "value." + extension, AddExtension = true };
        if (dialog.ShowDialog(this) != true) return;
        try
        {
            if (_cell.Bytes is not null) File.WriteAllBytes(dialog.FileName, _cell.Bytes);
            else File.WriteAllText(dialog.FileName, _cell.Text, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            MessageBox.Show(this, ex.Message, PackageIds.DisplayName, MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }
}
