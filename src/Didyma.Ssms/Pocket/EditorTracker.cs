using System;
using System.ComponentModel.Composition;
using Microsoft.VisualStudio.Text.Editor;
using Microsoft.VisualStudio.Utilities;

namespace Didyma.Ssms.Pocket;

/// <summary>Remembers the SQL editor that last had focus, for commands run from a menu or shortcut.</summary>
[Export(typeof(IWpfTextViewCreationListener))]
[ContentType("SQL")]
[TextViewRole(PredefinedTextViewRoles.Editable)]
internal sealed class EditorTracker : IWpfTextViewCreationListener
{
    private static WeakReference<IWpfTextView>? s_last;

    /// <summary>Raised on the UI thread when another SQL editor gets focus.</summary>
    public static event Action? FocusChanged;

    public static IWpfTextView? LastFocused =>
        s_last is not null && s_last.TryGetTarget(out var view) && !view.IsClosed ? view : null;

    public void TextViewCreated(IWpfTextView textView)
    {
        textView.GotAggregateFocus += OnFocus;
        textView.Closed += (_, _) => textView.GotAggregateFocus -= OnFocus;
        if (textView.HasAggregateFocus) s_last = new WeakReference<IWpfTextView>(textView);
    }

    private static void OnFocus(object sender, EventArgs e)
    {
        s_last = new WeakReference<IWpfTextView>((IWpfTextView)sender);
        FocusChanged?.Invoke();
    }
}
