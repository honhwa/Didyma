using System;
using System.Collections.Generic;
using System.Data;
using System.Threading;

namespace Didyma.Core.Results;

/// <summary>
/// Grid rows as an <see cref="IDataReader"/> for SqlBulkCopy, read one at a time as it asks for
/// them, so any row count fits in memory. Each cell is the grid's text converted to its column's
/// SQL type by <see cref="CellValueParser"/>. Only what SqlBulkCopy uses is implemented.
/// </summary>
public sealed class GridDataReader : IDataReader
{
    private readonly IEnumerator<string?[]> _rows;
    private readonly IReadOnlyList<string?> _types;
    private long _read;
    private bool _closed;

    /// <param name="types">Each column's SQL type as SSMS shows it, in the order of the cells in each row.</param>
    public GridDataReader(IEnumerable<string?[]> rows, IReadOnlyList<string?> types)
    {
        _rows = rows.GetEnumerator();
        _types = types;
    }

    /// <summary>Rows handed out so far; safe to read from another thread.</summary>
    public long RowsRead => Interlocked.Read(ref _read);

    public int FieldCount => _types.Count;

    public bool IsClosed => _closed;

    public int Depth => 0;

    public int RecordsAffected => -1;

    public object this[int i] => GetValue(i);

    public object this[string name] => throw new NotSupportedException();

    public bool Read()
    {
        if (_closed || !_rows.MoveNext()) return false;
        Interlocked.Increment(ref _read);
        return true;
    }

    public object GetValue(int i) => CellValueParser.Parse(_rows.Current[i], _types[i]);

    public bool IsDBNull(int i) => _rows.Current[i] is null;

    public int GetValues(object[] values)
    {
        var count = Math.Min(values.Length, FieldCount);
        for (var i = 0; i < count; i++) values[i] = GetValue(i);
        return count;
    }

    public Type GetFieldType(int i) => typeof(object);

    public string GetDataTypeName(int i) => _types[i] ?? "";

    public bool NextResult() => false;

    public void Close()
    {
        _closed = true;
        _rows.Dispose();
    }

    public void Dispose() => Close();

    public DataTable GetSchemaTable() => throw new NotSupportedException();

    public string GetName(int i) => throw new NotSupportedException();

    public int GetOrdinal(string name) => throw new NotSupportedException();

    public bool GetBoolean(int i) => throw new NotSupportedException();

    public byte GetByte(int i) => throw new NotSupportedException();

    public long GetBytes(int i, long fieldOffset, byte[]? buffer, int bufferoffset, int length) => throw new NotSupportedException();

    public char GetChar(int i) => throw new NotSupportedException();

    public long GetChars(int i, long fieldoffset, char[]? buffer, int bufferoffset, int length) => throw new NotSupportedException();

    public IDataReader GetData(int i) => throw new NotSupportedException();

    public DateTime GetDateTime(int i) => throw new NotSupportedException();

    public decimal GetDecimal(int i) => throw new NotSupportedException();

    public double GetDouble(int i) => throw new NotSupportedException();

    public float GetFloat(int i) => throw new NotSupportedException();

    public Guid GetGuid(int i) => throw new NotSupportedException();

    public short GetInt16(int i) => throw new NotSupportedException();

    public int GetInt32(int i) => throw new NotSupportedException();

    public long GetInt64(int i) => throw new NotSupportedException();

    public string GetString(int i) => throw new NotSupportedException();
}
