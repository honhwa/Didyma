using System;
using System.ComponentModel.Design;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using Microsoft.VisualStudio.PlatformUI;
using Microsoft.VisualStudio.Shell;
using Didyma.Core.Results;

namespace Didyma.Ssms.ResultsGrid;

/// <summary>
/// Results grid right-click > Didyma > View Cell Value: the selected cell in a window of its own,
/// pretty-printed when it is valid JSON or XML, word-wrapped text otherwise, with Copy and Save.
/// The value is read and formatted off the UI thread, so a large XML cell never freezes SSMS.
/// </summary>
internal sealed class CellViewerWindow : Window
{
    // A WPF TextBox lays out all of its text: much beyond this would hang SSMS for seconds.
    private const int MaxShown = 1_000_000;
    // SSMS's default cap for non-XML text in a grid cell (Query Results > Results to Grid > Maximum Characters Retrieved).
    private const int SsmsTextCap = 65_535;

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
    private readonly TextBlock _info = new() { Margin = new Thickness(10, 8, 10, 6), TextTrimming = TextTrimming.CharacterEllipsis };
    private readonly TextBlock _note = new() { Margin = new Thickness(10, 0, 10, 0), Opacity = 0.7, VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap };
    private string _value = "";
    private CellValueKind _kind;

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
                    var (cell, column, type, kind, text) = await Task.Run(() =>
                    {
                        var (value, name, sqlType) = selection.FirstCell(internals);
                        var (valueKind, pretty) = value is null ? (CellValueKind.Text, "NULL") : CellValueFormatter.Pretty(value);
                        return (value, name, sqlType, valueKind, pretty);
                    });
                    await jtf.SwitchToMainThreadAsync();
                    if (window.IsVisible) window.Fill(cell, column, type, kind, text);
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
        Title = "Didyma Cell Viewer";
        Width = 760;
        Height = 520;
        ShowInTaskbar = false;
        ResizeMode = ResizeMode.CanResizeWithGrip;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        new WindowInteropHelper(this).Owner = System.Diagnostics.Process.GetCurrentProcess().MainWindowHandle;
        SetResourceReference(BackgroundProperty, EnvironmentColors.ToolWindowBackgroundBrushKey);
        SetResourceReference(ForegroundProperty, EnvironmentColors.ToolWindowTextBrushKey);
        Content = Build();
        PreviewKeyDown += (_, e) =>
        {
            if (e.Key != Key.Escape) return;
            Close();
            e.Handled = true;
        };
    }

    private UIElement Build()
    {
        _text.SetResourceReference(BackgroundProperty, EnvironmentColors.ToolWindowBackgroundBrushKey);
        _text.SetResourceReference(ForegroundProperty, EnvironmentColors.ToolWindowTextBrushKey);

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 8, 14, 10) };
        buttons.Children.Add(MakeButton("Copy", Copy));
        buttons.Children.Add(MakeButton("Save…", Save));
        buttons.Children.Add(MakeButton("Close", Close));

        var bottom = new DockPanel();
        DockPanel.SetDock(buttons, Dock.Right);
        bottom.Children.Add(buttons);
        bottom.Children.Add(_note);

        var textBorder = new Border { Child = _text, BorderThickness = new Thickness(0, 1, 0, 1) };
        textBorder.SetResourceReference(Border.BorderBrushProperty, EnvironmentColors.ToolWindowBorderBrushKey);

        var layout = new DockPanel();
        var stripe = new Border { Height = 2, Background = Brand.Stripe };
        DockPanel.SetDock(stripe, Dock.Top);
        DockPanel.SetDock(_info, Dock.Top);
        DockPanel.SetDock(bottom, Dock.Bottom);
        layout.Children.Add(stripe);
        layout.Children.Add(_info);
        layout.Children.Add(bottom);
        layout.Children.Add(textBorder);
        layout.SetResourceReference(TextElement.FontFamilyProperty, VsFonts.EnvironmentFontFamilyKey);
        return layout;
    }

    private static Button MakeButton(string text, Action click)
    {
        var button = new Button { Content = text, Margin = new Thickness(6, 0, 0, 0), Padding = new Thickness(14, 3, 14, 3) };
        button.Click += (_, _) => click();
        return button;
    }

    private void Fill(string? cell, string column, string? type, CellValueKind kind, string text)
    {
        _value = text;
        _kind = kind;
        Title = $"Didyma Cell Viewer – {column}";
        var length = cell?.Length ?? 0;
        _info.Text = cell is null
            ? $"{column}  ·  {type}  ·  NULL"
            : $"{column}  ·  {type}  ·  {length.ToString("N0", CultureInfo.InvariantCulture)} characters  ·  {kind.ToString().ToUpperInvariant()}";
        _text.TextWrapping = kind == CellValueKind.Text ? TextWrapping.Wrap : TextWrapping.NoWrap;
        _text.Text = text.Length > MaxShown ? text.Substring(0, MaxShown) : text;
        _note.Text = text.Length > MaxShown
            ? $"Showing the first {MaxShown.ToString("N0", CultureInfo.InvariantCulture)} characters; Copy and Save take the whole value."
            : kind == CellValueKind.Text && length == SsmsTextCap
                ? "SSMS may have cut this value at 65,535 characters: see Tools > Options > Query Results > Results to Grid."
                : "";
    }

    private void Copy()
    {
        try
        {
            Clipboard.SetText(_value);
        }
        catch (Exception ex)
        {
            // The clipboard can be held by another program for a moment; the user can click again.
            Log.Info($"The value could not be copied: {ex.Message}");
        }
    }

    private void Save()
    {
        var (filter, extension) = _kind switch
        {
            CellValueKind.Json => ("JSON|*.json|All files|*.*", "json"),
            CellValueKind.Xml => ("XML|*.xml|All files|*.*", "xml"),
            _ => ("Text|*.txt|All files|*.*", "txt"),
        };
        var dialog = new Microsoft.Win32.SaveFileDialog { Title = "Save Cell Value", Filter = filter, FileName = "value." + extension, AddExtension = true };
        if (dialog.ShowDialog(this) != true) return;
        try
        {
            File.WriteAllText(dialog.FileName, _value, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            MessageBox.Show(this, ex.Message, PackageIds.DisplayName, MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }
}
