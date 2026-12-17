using System;
using System.Collections.Generic;
using System.Data;
using System.Reflection;
using Microsoft.Data.SqlClient;

namespace Didyma.Ssms.Execution;

/// <summary>
/// The SSMS internals that tell when a query window's run starts and ends, and which session it
/// runs on, by name, in one place (SQLEditors.dll, which SSMS updates can change).
/// <see cref="Resolve"/> checks them once and turns the run features off, with one log line, if
/// any is missing.
/// </summary>
internal sealed class RunInternals
{
    private const BindingFlags Instance = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly;

    private readonly FieldInfo _resultsControl;
    private readonly EventInfo _started;
    private readonly EventInfo _completed;
    private readonly FieldInfo _connection;
    private PropertyInfo? _result;

    private RunInternals(FieldInfo resultsControl, EventInfo started, EventInfo completed, FieldInfo connection)
    {
        _resultsControl = resultsControl;
        _started = started;
        _completed = completed;
        _connection = connection;
    }

    /// <param name="editorType">SqlScriptEditorControl, see <see cref="ResultsGrid.GridInternals.FindEditorType"/>.</param>
    public static RunInternals? Resolve(Type editorType)
    {
        var missing = new List<string>();
        T? Need<T>(T? member, string name) where T : class
        {
            if (member is null) missing.Add(name);
            return member;
        }

        // SqlScriptEditorControl.m_sqlResultsControl: the DisplaySQLResultsControl that runs the window's queries.
        var resultsControl = Need(editorType.GetField("m_sqlResultsControl", Instance), "SqlScriptEditorControl.m_sqlResultsControl");
        var started = Need(resultsControl?.FieldType.GetEvent("ScriptExecutionStarted", Instance), "DisplaySQLResultsControl.ScriptExecutionStarted");
        var completed = Need(resultsControl?.FieldType.GetEvent("ScriptExecutionCompleted", Instance), "DisplaySQLResultsControl.ScriptExecutionCompleted");
        // ScriptAndResultsEditorControl.m_connection: the window's own live connection (its session).
        FieldInfo? connection = null;
        for (var type = editorType; type is not null && connection is null; type = type.BaseType)
        {
            connection = type.GetField("m_connection", Instance);
        }

        Need(connection, "ScriptAndResultsEditorControl.m_connection");
        if (started is not null && started.EventHandlerType != typeof(EventHandler)) missing.Add("ScriptExecutionStarted as EventHandler");
        if (connection is not null && !typeof(IDbConnection).IsAssignableFrom(connection.FieldType)) missing.Add("m_connection as IDbConnection");

        if (missing.Count > 0)
        {
            Log.Info($"Run notices are off: this SSMS has no {string.Join(", ", missing)}.");
            return null;
        }

        return new RunInternals(resultsControl!, started!, completed!, connection!);
    }

    /// <summary>
    /// Calls <paramref name="started"/> when a run of <paramref name="editor"/> starts and
    /// <paramref name="completed"/> with SSMS's ScriptExecutionResult as text ("Success", "Failure,
    /// Cancel"…) when it ends; both possibly off the UI thread.
    /// </summary>
    public void Subscribe(object editor, Action started, Action<string> completed)
    {
        var results = _resultsControl.GetValue(editor) ?? throw new InvalidOperationException("The query window has no results control.");
        _started.AddEventHandler(results, new EventHandler((_, _) => started()));

        Action<object, EventArgs> onCompleted = (_, args) =>
        {
            _result ??= args.GetType().GetProperty("ExecutionResult");
            completed(_result?.GetValue(args)?.ToString() ?? "");
        };
        // The event's delegate type is internal; a method taking (object, EventArgs) binds to it by parameter contravariance.
        _completed.AddEventHandler(results, Delegate.CreateDelegate(_completed.EventHandlerType, onCompleted.Target, onCompleted.Method));
    }

    /// <summary>The session id (SPID) of the window's own connection; null when it has none open.</summary>
    public int? SessionId(object editor) => Connection(editor)?.ServerProcessId;

    /// <summary>The window's own connection, its session; null when it has none open.</summary>
    public SqlConnection? Connection(object editor) =>
        _connection.GetValue(editor) is SqlConnection { State: ConnectionState.Open } connection ? connection : null;
}
