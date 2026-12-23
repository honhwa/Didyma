using System;
using System.ComponentModel.Composition;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Text.Editor;
using Microsoft.VisualStudio.Utilities;

namespace Didyma.Ssms.Catalog;

/// <summary>
/// Starts reading a query window's server the moment the window gets focus, so the catalog is
/// usually in memory before the first FROM is typed.
/// </summary>
[Export(typeof(IWpfTextViewCreationListener))]
[ContentType("SQL")]
[TextViewRole(PredefinedTextViewRoles.Editable)]
internal sealed class CatalogPrewarm : IWpfTextViewCreationListener
{
    public void TextViewCreated(IWpfTextView textView)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        Warm();
        textView.GotAggregateFocus += OnFocus;
        textView.Closed += (_, _) => textView.GotAggregateFocus -= OnFocus;
    }

    private static void OnFocus(object sender, EventArgs e)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        Warm();
    }

    private static void Warm()
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        try
        {
            if (ActiveConnection.Capture() is { } connection)
            {
                CatalogStore.For(connection).Prewarm(connection.Database);
                Search.CodeIndexStore.IndexOnConnect(connection);
            }
        }
        catch (Exception ex)
        {
            Log.Error("The catalog could not be pre-loaded.", ex);
        }
    }
}
