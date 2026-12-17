using System;
using System.Linq;
using Didyma.Core.Safety;
using Didyma.Ssms.Options;
using EnvDTE;
using Microsoft.VisualStudio.Shell;

namespace Didyma.Ssms.Safety;

/// <summary>
/// Asks before SSMS runs a DELETE or UPDATE without WHERE, a DROP or a TRUNCATE. It listens to
/// Query.Execute (F5, Ctrl+E, the Execute button) through DTE's BeforeExecute and analyses what
/// will run: the selection, or else the whole window. Cancel sets CancelDefault, which makes the
/// shell drop the command before it reaches the query window, so nothing is sent to the server.
/// A window whose results an Excel export or a #temp send is still reading does not run either.
/// </summary>
internal static class ExecutionGuard
{
    // DTE drops its event sources unless someone holds them.
    private static CommandEvents? s_executeEvents;

    /// <summary>Call before the history recorder starts, so a cancelled run is not recorded.</summary>
    public static void Start(DTE dte)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        var execute = dte.Commands.Item("Query.Execute");
        s_executeEvents = dte.Events.CommandEvents[execute.Guid, execute.ID];
        s_executeEvents.BeforeExecute += (string guid, int id, object customIn, object customOut, ref bool cancel) =>
        {
            if (!cancel && (ResultsGrid.ExportCommands.BlocksRun() || !MayRun(dte))) cancel = true;
        };
    }

    private static bool MayRun(DTE dte)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        try
        {
            var settings = UserSettings.Current;
            if (!settings.WarnDangerousStatements || dte.ActiveDocument?.Object("TextDocument") is not TextDocument document) return true;
            var selection = document.Selection as TextSelection;
            var selected = selection?.Text;
            var whole = string.IsNullOrWhiteSpace(selected);
            var text = whole ? document.StartPoint.CreateEditPoint().GetText(document.EndPoint) : selected!;
            var found = DangerousStatements.Find(text);
            if (found.Count == 0) return true;

            var window = ActiveConnection.Describe();
            var environment = window is { } w ? EnvironmentRules.Match(settings.Environments, w.Server, w.Database) : null;
            if (settings.WarnOnlyInProduction && environment != ServerEnvironment.Production) return true;

            // Lines as the editor numbers them, also when only a selection runs.
            var offset = whole ? 0 : selection!.TopPoint.Line - 1;
            return ExecutionWarningDialog.Confirm(found.Select(s => s with { Line = s.Line + offset }).ToList(), window, environment);
        }
        catch (Exception ex)
        {
            // A broken check must not stop the user's work: the query runs.
            Log.Error("The statements could not be checked before running.", ex);
            return true;
        }
    }
}
