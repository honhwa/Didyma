using System;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Text;
using Microsoft.VisualStudio.Text.Editor;
using Didyma.Core.Catalog;
using Didyma.Core.Navigation;
using Didyma.Ssms.Catalog;
using Didyma.Ssms.Navigation;

namespace Didyma.Ssms.Completion;

/// <summary>Tab after "ALTER PROCEDURE dbo.Name": the line becomes the module's current definition, as ALTER.</summary>
internal static class AlterTemplate
{
    public static bool TryStart(ITextView view)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        if (!view.Selection.IsEmpty) return false;
        var snapshot = view.TextSnapshot;
        var text = snapshot.GetText();
        if (Definitions.AlterTarget(text, view.Caret.Position.BufferPosition.Position) is not { } target) return false;
        if (ActiveConnection.Capture() is not { } connection) return false;
        if (Definitions.Find(text, target.Name, CatalogStore.For(connection), connection.Database) is not ServerDefinition server ||
            server.Object.Kind is ObjectKind.Table or ObjectKind.Synonym)
        {
            return false;
        }

        var header = snapshot.CreateTrackingSpan(target.Start, target.Length, SpanTrackingMode.EdgeExclusive);
        var original = header.GetText(snapshot);
        GoToDefinitionCommand.Status($"Reading {server.Object.Schema}.{server.Object.Name}...");
        _ = ThreadHelper.JoinableTaskFactory.RunAsync(async () =>
        {
            try
            {
                var definition = await GoToDefinitionCommand.ReadAsync(connection.ConnectionString, server);
                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
                var now = header.GetSpan(view.TextBuffer.CurrentSnapshot);
                // Typed on meanwhile, or the window closed: leave it as it is.
                if (definition is null || view.IsClosed || now.GetText() != original) return;
                var script = Definitions.AsAlter(definition).Trim('\r', '\n').Replace("\r\n", "\n").Replace("\n", "\r\n");
                view.TextBuffer.Replace(now, script);
                GoToDefinitionCommand.Status($"{server.Object.Schema}.{server.Object.Name} written as ALTER.");
            }
            catch (Exception ex)
            {
                Log.Error("The definition could not be read.", ex);
            }
        });
        return true;
    }
}
