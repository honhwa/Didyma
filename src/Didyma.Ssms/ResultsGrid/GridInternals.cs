using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Data.SqlTypes;
using System.Reflection;
using System.Windows.Forms;
using Microsoft.SqlServer.Management.UI.Grid;

namespace Didyma.Ssms.ResultsGrid;

/// <summary>
/// Every SSMS internal the results grid features use, by name, in one place. They live in
/// SQLEditors.dll, which SSMS updates can change: <see cref="Resolve"/> checks them all against
/// the running SSMS once and turns the features off, with one log line, if any is missing.
/// The grid control itself (GridControl, IGridStorage, BlockOfCells) is public API.
/// </summary>
internal sealed class GridInternals
{
    private const string EditorTypeName = "Microsoft.SqlServer.Management.UI.VSIntegration.Editors.SqlScriptEditorControl";
    private const string ResultSetTypeName = "Microsoft.SqlServer.Management.QueryExecution.QEResultSet";
    private const BindingFlags Instance = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;

    private readonly PropertyInfo _columnNames;
    private readonly MethodInfo _typeName;
    private readonly MethodInfo _isNull;
    // Optional, for the cell viewer only: without them it reads the grid text and assumes SSMS's default cap.
    private readonly MethodInfo? _cellData;
    private readonly FieldInfo? _storage;
    private readonly PropertyInfo? _maxCharsToStore;

    private GridInternals(FieldInfo resultsControl, EventInfo executionCompleted, FieldInfo tabHost, Type resultSet, PropertyInfo columnNames, MethodInfo typeName, MethodInfo isNull)
    {
        ResultsControl = resultsControl;
        ExecutionCompleted = executionCompleted;
        TabHost = tabHost;
        ResultSet = resultSet;
        _columnNames = columnNames;
        _typeName = typeName;
        _isNull = isNull;
        _cellData = resultSet.GetMethod("GetCellData", Instance, null, new[] { typeof(long), typeof(int) }, null);
        _storage = resultSet.GetField("m_storage", Instance);
        _maxCharsToStore = _storage?.FieldType.GetProperty("MaxCharsToStore", Instance);
    }

    /// <summary>SqlScriptEditorControl.m_sqlResultsControl: the query window's DisplaySQLResultsControl.</summary>
    public FieldInfo ResultsControl { get; }

    /// <summary>DisplaySQLResultsControl.ScriptExecutionCompleted: raised on the UI thread once a run has made its grids.</summary>
    public EventInfo ExecutionCompleted { get; }

    /// <summary>SqlScriptEditorControl.tabPagesHost: the tab control whose pages hold the grids.</summary>
    public FieldInfo TabHost { get; }

    /// <summary>QEResultSet: a results grid's storage. Its column 0 is the row number; data column i is storage column i + 1.</summary>
    public Type ResultSet { get; }

    /// <summary>The SqlScriptEditorControl type when <paramref name="viewType"/> is (or derives from) it.</summary>
    public static Type? FindEditorType(Type? viewType)
    {
        for (var type = viewType; type is not null; type = type.BaseType)
        {
            if (type.FullName == EditorTypeName) return type;
        }

        return null;
    }

    public static GridInternals? Resolve(Type editorType)
    {
        var missing = new List<string>();
        T? Need<T>(T? member, string name) where T : class
        {
            if (member is null) missing.Add(name);
            return member;
        }

        var resultsControl = Need(editorType.GetField("m_sqlResultsControl", Instance), "SqlScriptEditorControl.m_sqlResultsControl");
        var completed = Need(resultsControl?.FieldType.GetEvent("ScriptExecutionCompleted", Instance), "DisplaySQLResultsControl.ScriptExecutionCompleted");
        var tabHost = Need(editorType.GetField("tabPagesHost", Instance), "SqlScriptEditorControl.tabPagesHost");
        var resultSet = Need(editorType.Assembly.GetType(ResultSetTypeName), "QEResultSet");
        var columnNames = Need(resultSet?.GetProperty("ColumnNames", Instance), "QEResultSet.ColumnNames");
        var typeName = Need(resultSet?.GetMethod("GetFormattedDataTypeName", Instance, null, new[] { typeof(int) }, null), "QEResultSet.GetFormattedDataTypeName(int)");
        var isNull = Need(resultSet?.GetMethod("IsCellDataNull", Instance, null, new[] { typeof(long), typeof(int) }, null), "QEResultSet.IsCellDataNull(long, int)");

        if (tabHost is not null && !typeof(Control).IsAssignableFrom(tabHost.FieldType)) missing.Add("SqlScriptEditorControl.tabPagesHost as a Control");
        if (resultSet is not null && !typeof(IGridStorage).IsAssignableFrom(resultSet)) missing.Add("QEResultSet as IGridStorage");
        if (columnNames is not null && columnNames.PropertyType != typeof(StringCollection)) missing.Add("QEResultSet.ColumnNames as StringCollection");
        if (typeName is not null && typeName.ReturnType != typeof(string)) missing.Add("QEResultSet.GetFormattedDataTypeName returning string");
        if (isNull is not null && isNull.ReturnType != typeof(bool)) missing.Add("QEResultSet.IsCellDataNull returning bool");

        if (missing.Count > 0)
        {
            Log.Info($"The results grid features are off: this SSMS has no {string.Join(", ", missing)}.");
            return null;
        }

        return new GridInternals(resultsControl!, completed!, tabHost!, resultSet!, columnNames!, typeName!, isNull!);
    }

    /// <summary>Calls <paramref name="handler"/> after every run in the query window <paramref name="editor"/>.</summary>
    public void OnExecutionCompleted(object editor, Action handler)
    {
        var results = ResultsControl.GetValue(editor) ?? throw new InvalidOperationException("The query window has no results control.");
        Action<object, EventArgs> callback = (_, _) => handler();
        // The event's delegate type is internal; a method taking (object, EventArgs) binds to it by parameter contravariance.
        ExecutionCompleted.AddEventHandler(results, Delegate.CreateDelegate(ExecutionCompleted.EventHandlerType, callback.Target, callback.Method));
    }

    /// <summary>The SQL type of a storage column (1-based: 0 is the row number) as SSMS shows it, e.g. "decimal(18,2)"; null when SSMS cannot say.</summary>
    public string? TypeName(IGridStorage storage, int storageColumn)
    {
        try
        {
            return _typeName.Invoke(storage, new object[] { storageColumn - 1 }) as string;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>The name of a storage column; "" for an unnamed one.</summary>
    public string ColumnName(IGridStorage storage, int storageColumn) =>
        _columnNames.GetValue(storage) is StringCollection names && storageColumn - 1 < names.Count ? names[storageColumn - 1] ?? "" : "";

    /// <summary>Whether a cell is a real NULL (rather than the text "NULL"), as a fast delegate for one grid's storage.</summary>
    public Func<long, int, bool> NullTest(IGridStorage storage) =>
        (Func<long, int, bool>)Delegate.CreateDelegate(typeof(Func<long, int, bool>), storage, _isNull);

    /// <summary>
    /// A binary cell's bytes as SSMS stored them (QEResultSet.GetCellData gives a SqlBinary): up to the
    /// Maximum Characters Retrieved count, twice what its "0x…" text shows. Null for other cells or when SSMS cannot say.
    /// </summary>
    public byte[]? Bytes(IGridStorage storage, long row, int storageColumn)
    {
        try
        {
            return _cellData?.Invoke(storage, new object[] { row, storageColumn }) switch
            {
                SqlBinary { IsNull: false } binary => binary.Value,
                SqlBytes { IsNull: false } bytes => bytes.Value,
                byte[] bytes => bytes,
                _ => null,
            };
        }
        catch
        {
            return null;
        }
    }

    /// <summary>How many characters (bytes for binary) of a value SSMS keeps per cell: Results to Grid > Maximum Characters Retrieved, at most 10 MB.</summary>
    public int? MaxCharsToStore(IGridStorage storage)
    {
        try
        {
            return _maxCharsToStore?.GetValue(_storage!.GetValue(storage)) as int?;
        }
        catch
        {
            return null;
        }
    }
}
