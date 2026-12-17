using System;
using System.Collections.Generic;
using System.Reflection;

namespace Didyma.Ssms.Insights;

/// <summary>
/// The SSMS internals Query Insights reads after a run, by name, in one place (SQLEditors.dll,
/// which SSMS updates can change): the Messages text, the execution plan tab's XML and the
/// rows SSMS counted. Each is resolved once and switched off on its own, with one log line,
/// when this SSMS does not have it. Read them on the UI thread: they are WinForms controls.
/// </summary>
internal sealed class InsightsInternals
{
    private const BindingFlags Instance = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;

    // shortcut: the Messages tab is read up to this many characters; read in pieces if longer STATISTICS output ever matters.
    private const int MaxMessageChars = 2_000_000;

    private static InsightsInternals? s_resolved;
    private static bool s_tried;

    private readonly FieldInfo _resultsControl;
    private readonly PropertyInfo? _rowsAffected;
    private readonly (PropertyInfo Page, PropertyInfo View, PropertyInfo Buffer, PropertyInfo Length, MethodInfo GetText)? _messages;
    private readonly (FieldInfo Page, PropertyInfo Control, MethodInfo Xml)? _plan;

    private InsightsInternals(FieldInfo resultsControl, PropertyInfo? rowsAffected,
        (PropertyInfo, PropertyInfo, PropertyInfo, PropertyInfo, MethodInfo)? messages, (FieldInfo, PropertyInfo, MethodInfo)? plan)
    {
        _resultsControl = resultsControl;
        _rowsAffected = rowsAffected;
        _messages = messages;
        _plan = plan;
    }

    /// <summary>The internals for query windows of type <paramref name="editorType"/> (SqlScriptEditorControl); null when none is there.</summary>
    public static InsightsInternals? For(Type editorType)
    {
        if (s_tried) return s_resolved;
        s_tried = true;
        if (editorType.GetField("m_sqlResultsControl", Instance) is not { } resultsControl)
        {
            Log.Info("Query Insights cannot read results: this SSMS has no SqlScriptEditorControl.m_sqlResultsControl.");
            return null;
        }

        var results = resultsControl.FieldType;
        var rows = results.GetProperty("RowsAffected", Instance) is { PropertyType: var t } p && t == typeof(long) ? p : null;
        if (rows is null) Log.Info("Query Insights shows no row count: this SSMS has no DisplaySQLResultsControl.RowsAffected.");

        // In Results to Grid the Messages tab is SSMS's "text results" page.
        var missing = new List<string>();
        T? Need<T>(T? member, string name) where T : class
        {
            if (member is null) missing.Add(name);
            return member;
        }

        var page = Need(results.GetProperty("TextResultsPage", Instance), "DisplaySQLResultsControl.TextResultsPage");
        var view = Need(page?.PropertyType.GetProperty("TextView", Instance), "VSTextEditorTabPage.TextView");
        var buffer = Need(view?.PropertyType.GetProperty("TextBuffer", Instance), "ShellTextEditorControl.TextBuffer");
        var length = Need(buffer?.PropertyType.GetProperty("TextLength", Instance), "ShellTextBuffer.TextLength");
        var getText = Need(buffer?.PropertyType.GetMethod("GetText", Instance, null, new[] { typeof(int), typeof(int) }, null), "ShellTextBuffer.GetText(int, int)");
        (PropertyInfo, PropertyInfo, PropertyInfo, PropertyInfo, MethodInfo)? messages = missing.Count == 0 ? (page!, view!, buffer!, length!, getText!) : null;
        if (messages is null) Log.Info($"Query Insights cannot read the Messages tab (use From Clipboard instead): this SSMS has no {string.Join(", ", missing)}.");

        missing.Clear();
        var planPage = Need(results.GetField("m_showPlanPage", Instance), "DisplaySQLResultsControl.m_showPlanPage");
        var planControl = Need(planPage?.FieldType.GetProperty("ShowPlanControl", Instance), "ShowPlanTabPage.ShowPlanControl");
        var xml = Need(planControl?.PropertyType.GetMethod("GetShowPlanXml", Instance, null, Type.EmptyTypes, null), "ShowPlanControl.GetShowPlanXml()");
        (FieldInfo, PropertyInfo, MethodInfo)? plan = missing.Count == 0 && xml!.ReturnType == typeof(string) ? (planPage!, planControl!, xml) : null;
        if (plan is null) Log.Info($"Query Insights cannot read the execution plan tab (use Analyze Plan instead): this SSMS has no {string.Join(", ", missing)}.");

        return s_resolved = new InsightsInternals(resultsControl, rows, messages, plan);
    }

    /// <summary>The rows SSMS counted in the window's last run (its status bar's "N rows"); null when unknown.</summary>
    public long? RowsAffected(object editor)
    {
        try
        {
            return _rowsAffected?.GetValue(_resultsControl.GetValue(editor)) as long?;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>The window's Messages text (Results to Grid), up to 2 million characters; null when it cannot be read.</summary>
    public string? Messages(object editor)
    {
        if (_messages is not { } m) return null;
        try
        {
            var buffer = m.Buffer.GetValue(m.View.GetValue(m.Page.GetValue(_resultsControl.GetValue(editor))));
            var length = (int)m.Length.GetValue(buffer);
            return (string)m.GetText.Invoke(buffer, new object[] { 0, Math.Min(length, MaxMessageChars) });
        }
        catch (Exception ex)
        {
            Log.Error("Query Insights could not read the Messages tab.", ex);
            return null;
        }
    }

    /// <summary>The XML of the plan the window's Execution plan tab shows (every statement of the run); null when it has none.</summary>
    public string? PlanXml(object editor)
    {
        if (_plan is not { } p) return null;
        try
        {
            var page = p.Page.GetValue(_resultsControl.GetValue(editor));
            var control = page is null ? null : p.Control.GetValue(page);
            return control is null ? null : p.Xml.Invoke(control, null) as string;
        }
        catch (Exception ex)
        {
            Log.Error("Query Insights could not read the execution plan tab.", ex);
            return null;
        }
    }
}
