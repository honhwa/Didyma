using System;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows.Input;
using Didyma.Core.Parsing;
using Didyma.Ssms.Pocket;
using Microsoft.VisualStudio;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Shell.Interop;
using Microsoft.VisualStudio.Text.Editor;

namespace Didyma.Ssms.Search;

/// <summary>Didyma › SQL Search: finds names and code across a server's databases.</summary>
[Guid("92b2c0c4-19af-4500-8048-ff08c647c8f4")]
public sealed class SqlSearchWindow : ToolWindowPane
{
    private readonly SqlSearchControl _control = new();

    public SqlSearchWindow() : base(null)
    {
        Caption = "SQL Search";
        Content = _control;
    }

    /// <summary>
    /// Shows the window on the last query window's server, searching for what is selected in that editor; with
    /// <paramref name="find"/>, for the name at its caret when nothing is.
    /// </summary>
    internal static void Show(AsyncPackage package, bool find)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
#pragma warning disable VSSDK007 // fire and forget: failures are logged
        _ = package.JoinableTaskFactory.RunAsync(async () =>
        {
            try
            {
                var pane = await package.FindToolWindowAsync(typeof(SqlSearchWindow), 0, true, package.DisposalToken);
                await package.JoinableTaskFactory.SwitchToMainThreadAsync(package.DisposalToken);
                if (pane is not SqlSearchWindow { Frame: IVsWindowFrame frame } window) return;
                // The server follows the editor the user comes from; a server picked in the window stays while it is showing.
                var fresh = find || !window._control.IsVisible;
                if (fresh) window._control.UseDefaultServer();
                var text = fresh && EditorTracker.LastFocused is { } view && (find || !view.Selection.IsEmpty) ? TextAt(view) : null;
                ErrorHandler.ThrowOnFailure(frame.Show());
                window._control.Begin(text);
            }
            catch (Exception ex)
            {
                Log.Error("The SQL Search window could not be opened.", ex);
            }
        });
#pragma warning restore VSSDK007
    }

    /// <summary>F8 (Object Explorer in SSMS) and Ctrl+F reach the window before the shell's own shortcuts.</summary>
    protected override bool PreProcessMessage(ref System.Windows.Forms.Message m)
    {
        const int keyDown = 0x0100;
        return (m.Msg == keyDown && _control.HandleKey(KeyInterop.KeyFromVirtualKey(m.WParam.ToInt32()))) || base.PreProcessMessage(ref m);
    }

    protected override void Dispose(bool disposing)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        if (disposing) _control.Close();
        base.Dispose(disposing);
    }

    /// <summary>The selected text on one line, or the name or @variable at the caret; null for neither.</summary>
    private static string? TextAt(IWpfTextView view)
    {
        if (!view.Selection.IsEmpty)
        {
            var selected = view.Selection.StreamSelectionSpan.GetText().Trim();
            return selected.Length is 0 or > 200 || selected.Contains('\n') ? null : selected;
        }

        var caret = view.Caret.Position.BufferPosition;
        var line = caret.GetContainingLine();
        var at = caret.Position - line.Start.Position;
        return SqlTokenizer.Tokenize(line.GetText()).FirstOrDefault(t => t.Start <= at && at <= t.End && (t.IsName || t.Kind == TokenKind.Variable))?.Name;
    }
}
