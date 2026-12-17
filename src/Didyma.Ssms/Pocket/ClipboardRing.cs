using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace Didyma.Ssms.Pocket;

/// <summary>A text that was copied, when, and from which program.</summary>
internal sealed record ClipboardItem(string Text, DateTime CopiedAt, string Source);

/// <summary>
/// Every text copied anywhere in Windows while SSMS runs (the editor, the results grid, a browser),
/// newest first, for the Pocket. Kept in memory only and never written to disk: a copied
/// password must not outlive the session.
/// </summary>
internal static class ClipboardRing
{
    private const int WmClipboardUpdate = 0x031D;
    private const int MaxItems = 80;
    private const int MaxLength = 1_000_000;

    private static readonly List<ClipboardItem> Items = new();
    private static HwndSource? s_listener;

    public static event EventHandler? Changed;

    public static IReadOnlyList<ClipboardItem> Snapshot
    {
        get { lock (Items) return Items.ToList(); }
    }

    /// <summary>Starts listening; UI thread, once.</summary>
    public static void Start()
    {
        if (s_listener is not null) return;
        s_listener = new HwndSource(new HwndSourceParameters("DidymaClipboardListener") { Width = 0, Height = 0, WindowStyle = 0 });
        s_listener.AddHook(Hook);
        if (!AddClipboardFormatListener(s_listener.Handle))
        {
            Log.Info("The clipboard cannot be watched; the Pocket's Clipboard tab stays empty.");
        }
    }

    public static void Remove(ClipboardItem item)
    {
        lock (Items) Items.Remove(item);
        Changed?.Invoke(null, EventArgs.Empty);
    }

    private static IntPtr Hook(IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (message == WmClipboardUpdate && Options.UserSettings.Current.WatchClipboard) Capture();
        return IntPtr.Zero;
    }

    private static void Capture()
    {
        string? text = null;
        for (var attempt = 0; attempt < 3 && text is null; attempt++)
        {
            try
            {
                if (!Clipboard.ContainsText()) return;
                text = Clipboard.GetText();
            }
            catch
            {
                System.Threading.Thread.Sleep(30); // another program still holds the clipboard
            }
        }

        if (string.IsNullOrWhiteSpace(text) || text!.Length > MaxLength) return;
        var item = new ClipboardItem(text, DateTime.Now, ForegroundProgram());
        lock (Items)
        {
            Items.RemoveAll(i => i.Text == text);
            Items.Insert(0, item);
            if (Items.Count > MaxItems) Items.RemoveRange(MaxItems, Items.Count - MaxItems);
        }

        Changed?.Invoke(null, EventArgs.Empty);
    }

    private static string ForegroundProgram()
    {
        try
        {
            GetWindowThreadProcessId(GetForegroundWindow(), out var pid);
            var name = Process.GetProcessById((int)pid).ProcessName;
            return name.Equals("SSMS", StringComparison.OrdinalIgnoreCase) ? "SSMS" : name;
        }
        catch
        {
            return "";
        }
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool AddClipboardFormatListener(IntPtr hwnd);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);
}
