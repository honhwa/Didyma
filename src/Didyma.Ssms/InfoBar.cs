using System;
using Microsoft.VisualStudio;
using Microsoft.VisualStudio.Imaging.Interop;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Shell.Interop;

namespace Didyma.Ssms;

/// <summary>A notice in the main window's info bar. Each action's context is the <see cref="Action"/> it runs; a button closes the bar too, a link leaves it open.</summary>
internal sealed class InfoBar : IVsInfoBarUIEvents
{
    private readonly Action? _closed;
    private uint _cookie;

    private InfoBar(Action? closed) => _closed = closed;

    /// <summary>Shows it; null when SSMS has no info bar. <paramref name="closed"/> runs however it goes away.</summary>
    public static IVsInfoBarUIElement? Show(string text, ImageMoniker image, Action? closed, params InfoBarActionItem[] actions)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        if (Package.GetGlobalService(typeof(SVsShell)) is not IVsShell shell ||
            ErrorHandler.Failed(shell.GetProperty((int)__VSSPROPID7.VSSPROPID_MainWindowInfoBarHost, out var value)) || value is not IVsInfoBarHost host ||
            Package.GetGlobalService(typeof(SVsInfoBarUIFactory)) is not IVsInfoBarUIFactory factory)
        {
            return null;
        }

        var element = factory.CreateInfoBar(new InfoBarModel(new[] { new InfoBarTextSpan(text) }, actions, image));
        var events = new InfoBar(closed);
        element.Advise(events, out events._cookie);
        host.AddInfoBar(element);
        return element;
    }

    public void OnActionItemClicked(IVsInfoBarUIElement element, IVsInfoBarActionItem item)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        if (item.IsButton) element.Close();
        try
        {
            (item.ActionContext as Action)?.Invoke();
        }
        catch (Exception ex)
        {
            Log.Error($"'{item.Text}' failed.", ex);
        }
    }

    public void OnClosed(IVsInfoBarUIElement element)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        element.Unadvise(_cookie);
        _closed?.Invoke();
    }
}