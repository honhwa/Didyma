using System;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using Didyma.Core.Execution;
using Didyma.Ssms.Options;
using Microsoft.VisualStudio;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Shell.Interop;

namespace Didyma.Ssms.Execution;

/// <summary>
/// When a run took longer than the set time while SSMS was in the background, flashes SSMS in
/// the taskbar until it comes back and shows a Windows notification with the time and outcome;
/// clicking it brings the query window back.
/// </summary>
internal static class LongRunNotifier
{
    private const uint FlashTray = 0x2;
    private const uint FlashUntilForeground = 0xC;

    private static NotifyIcon? s_icon;

    public static void OnFinished(IVsWindowFrame frame, TimeSpan elapsed, string result)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        var settings = UserSettings.Current;
        if (!settings.LongRunNotice || elapsed < TimeSpan.FromSeconds(settings.LongRunSeconds) || IsSsmsInForeground()) return;

        var main = System.Diagnostics.Process.GetCurrentProcess().MainWindowHandle;
        var flash = new FlashInfo { Size = (uint)Marshal.SizeOf<FlashInfo>(), Window = main, Flags = FlashTray | FlashUntilForeground };
        FlashWindowEx(ref flash);

        var caption = ErrorHandler.Succeeded(frame.GetProperty((int)__VSFPROPID.VSFPROPID_Caption, out var value)) ? value as string : null;
        Show(RunNotices.Finished(elapsed, result), string.IsNullOrEmpty(caption) ? "SQL Server Management Studio" : caption!, () =>
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            SetForegroundWindow(main);
            frame.Show();
        });
    }

    private static void Show(string title, string text, Action onClick)
    {
        // One notice at a time: a newer run replaces the older notice.
        s_icon?.Dispose();
        var icon = new NotifyIcon
        {
            Icon = Icon.ExtractAssociatedIcon(System.Diagnostics.Process.GetCurrentProcess().MainModule!.FileName) ?? SystemIcons.Information,
            Text = PackageIds.DisplayName,
            Visible = true,
        };
        s_icon = icon;
        void Close()
        {
            icon.Dispose();
            if (s_icon == icon) s_icon = null;
        }

        icon.BalloonTipClicked += (_, _) =>
        {
            Close();
            try
            {
                onClick();
            }
            catch (Exception ex)
            {
                Log.Error("The query window could not be brought back.", ex);
            }
        };
        icon.BalloonTipClosed += (_, _) => Close();
        icon.ShowBalloonTip(10_000, title, text, ToolTipIcon.Info);

        // Windows may never report the notice as closed; take the tray icon away regardless.
        var timer = new Timer { Interval = 30_000 };
        timer.Tick += (_, _) =>
        {
            timer.Dispose();
            Close();
        };
        timer.Start();
    }

    private static bool IsSsmsInForeground()
    {
        GetWindowThreadProcessId(GetForegroundWindow(), out var process);
        return process == (uint)System.Diagnostics.Process.GetCurrentProcess().Id;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FlashInfo
    {
        public uint Size;
        public IntPtr Window;
        public uint Flags;
        public uint Count;
        public uint Timeout;
    }

    [DllImport("user32.dll")]
    private static extern bool FlashWindowEx(ref FlashInfo info);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr window, out uint processId);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr window);
}
