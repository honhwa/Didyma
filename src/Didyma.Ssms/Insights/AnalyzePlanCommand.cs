using System;
using System.Threading;
using System.Threading.Tasks;
using Didyma.Core.Insights;
using Didyma.Core.Navigation;
using Didyma.Ssms.Execution;
using Microsoft.Data.SqlClient;
using Microsoft.SqlServer.Management.UI.VSIntegration;
using Microsoft.VisualStudio;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Shell.Interop;

namespace Didyma.Ssms.Insights;

/// <summary>
/// Didyma › Analyze Plan: the estimated plan of the selection, or of the statement at the caret,
/// from a connection of Didyma's own to the window's server and database with SET SHOWPLAN_XML
/// ON, so nothing runs; its findings open in Query Insights.
/// </summary>
internal static class AnalyzePlanCommand
{
    private static AsyncPackage? s_package;

    public static void Initialize(AsyncPackage package) => s_package = package;

    /// <summary>Opens Didyma › Query Insights.</summary>
    public static void ShowWindow()
    {
        if (s_package is not { } package) return;
        _ = package.JoinableTaskFactory.RunAsync(async () =>
        {
            try
            {
                await package.ShowToolWindowAsync(typeof(InsightsWindow), 0, true, package.DisposalToken);
            }
            catch (Exception ex)
            {
                Log.Error("The Query Insights window could not be opened.", ex);
            }
        });
    }

    public static void Run()
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        if (Pocket.EditorTracker.LastFocused is not { } view)
        {
            Status("Open a query window first; Analyze Plan reads its selection or the statement at its caret.");
            return;
        }

        var text = view.TextSnapshot.GetText();
        string sql;
        if (!view.Selection.IsEmpty)
        {
            sql = view.Selection.StreamSelectionSpan.GetText();
        }
        else if (StatementSplitter.At(text, view.Caret.Position.BufferPosition.Position) is { } statement)
        {
            sql = text.Substring(statement.Start, statement.End - statement.Start);
        }
        else
        {
            Status("Put the caret in a statement, or select the statements to analyze.");
            return;
        }

        var editor = QueryWindows.FrameOf(view) is { } frame && ErrorHandler.Succeeded(frame.GetProperty((int)__VSFPROPID.VSFPROPID_DocView, out var docView)) ? docView : null;
        if (editor is not ISqlToolsWindowWithConnectionState window || QueryWindows.Connection(window) is not { } info || ActiveConnection.Capture(info) is not { } snapshot)
        {
            Status("This query window is not connected; connect it, then analyze the plan again.");
            return;
        }

        // The window's own SET options where they change plans; SSMS's defaults until its session has been read.
        var session = editor is null ? null : RunWatcher.LastReading(editor);
        var (ansiNulls, quotedIdentifier, arithAbort) = session is { IsPartial: false } ? (session.AnsiNulls, session.QuotedIdentifier, session.ArithAbort) : (true, true, true);
        Status("estimating the plan; nothing runs…");
        ShowWindow();
#pragma warning disable VSSDK007 // fire and forget: every outcome is shown in Query Insights
        _ = ThreadHelper.JoinableTaskFactory.RunAsync(async () =>
#pragma warning restore VSSDK007
        {
            InsightsRequest request;
            try
            {
                var plans = await Task.Run(async () =>
                {
                    // Not pooled: the connection keeps the SET options it is given.
                    var builder = new SqlConnectionStringBuilder(snapshot.ConnectionString) { ConnectTimeout = 10, Pooling = false };
                    if (snapshot.Database is { } database) builder.InitialCatalog = database;
                    using var connection = new SqlConnection(builder.ConnectionString);
                    await connection.OpenAsync().ConfigureAwait(false);
                    return await EstimatedPlan.ReadAsync(connection, EstimatedPlan.Batches(sql), ansiNulls, quotedIdentifier, arithAbort, 60, CancellationToken.None).ConfigureAwait(false);
                });
                request = new InsightsRequest("Estimated plan (Analyze Plan)", PlanAnalyzer.Analyze(plans), null);
            }
            catch (SqlException ex) when (ex.Number == 262)
            {
                request = new InsightsRequest("Analyze Plan", null, null, $"{ex.Message} Seeing a plan takes the SHOWPLAN permission in that database.");
            }
            catch (SqlException ex)
            {
                request = new InsightsRequest("Analyze Plan", null, null,
                    $"SQL Server could not compile it: {ex.Message} If it uses variables or #temp tables, select it together with their DECLARE or CREATE and analyze again.");
            }
            catch (Exception ex)
            {
                Log.Error("Analyze Plan failed.", ex);
                request = new InsightsRequest("Analyze Plan", null, null, $"The plan could not be estimated: {ex.Message}");
            }

            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
            InsightsControl.Show(editor, request);
            Status(request.Plan is { } plan ? $"the estimated plan has {plan.Findings.Count} finding{(plan.Findings.Count == 1 ? "" : "s")}; see Query Insights." : "the plan could not be estimated; see Query Insights.");
        });
    }

    private static void Status(string text)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        if (Package.GetGlobalService(typeof(SVsStatusbar)) is IVsStatusbar bar) bar.SetText("Didyma: " + text);
    }
}
