using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.SqlServer.Management.UI.Grid;
using Microsoft.VisualStudio.Shell;
using Didyma.Core.Results;

namespace Didyma.Ssms.ResultsGrid;

/// <summary>
/// The selected cells of one results grid: captured on the UI thread (block bounds, storage
/// columns, SQL types), read on any thread. Reads go through the grid's own storage, which locks
/// around each cell; no storage view of our own is opened, so nothing can block the next run.
/// </summary>
internal sealed class GridSelection
{
    private readonly IGridStorage _storage;
    private readonly List<Block> _blocks;

    private GridSelection(IGridStorage storage, List<Block> blocks)
    {
        _storage = storage;
        _blocks = blocks;
    }

    /// <param name="Columns">Storage column indexes, row number column left out.</param>
    private sealed record Block(long Top, long Bottom, int[] Columns, string?[] Types);

    /// <summary>Null when nothing is selected or the grid is not a results grid.</summary>
    public static GridSelection? Capture(GridControl grid, BlockOfCellsCollection? blocks, GridInternals internals)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        var storage = grid.GridStorage;
        if (blocks is null || !internals.ResultSet.IsInstanceOfType(storage)) return null;

        var rows = storage.NumRows();
        var lastColumn = grid.ColumnsNumber - 1;
        // SingleCell and SingleColumn grids report storage indexes; the other selection types report UI (display order) indexes.
        var storageIndexes = grid.SelectionType is GridSelectionType.SingleCell or GridSelectionType.SingleColumn;
        var captured = new List<Block>();
        foreach (BlockOfCells block in blocks)
        {
            if (block.IsEmpty) continue;
            var top = Math.Max(0, block.Y);
            var bottom = Math.Min(block.Bottom, rows - 1);
            var columns = new List<int>();
            for (var x = Math.Max(0, block.X); x <= Math.Min(block.Right, lastColumn); x++)
            {
                var column = storageIndexes ? x : grid.GetStorageColumnIndexByUIIndex(x);
                if (column > 0) columns.Add(column);
            }

            if (top > bottom || columns.Count == 0) continue;
            captured.Add(new Block(top, bottom, columns.ToArray(), columns.Select(c => internals.TypeName(storage, c)).ToArray()));
        }

        return captured.Count == 0 ? null : new GridSelection(storage, captured);
    }

    /// <summary>Every row of the grid as it is now and every column in display order; null when the grid is not a results grid.</summary>
    public static GridSelection? Whole(GridControl grid, GridInternals internals)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        var storage = grid.GridStorage;
        if (!internals.ResultSet.IsInstanceOfType(storage)) return null;
        var columns = Enumerable.Range(0, grid.ColumnsNumber).Select(grid.GetStorageColumnIndexByUIIndex).Where(column => column > 0).ToArray();
        return new GridSelection(storage, new List<Block> { new(0, storage.NumRows() - 1, columns, columns.Select(c => internals.TypeName(storage, c)).ToArray()) });
    }

    /// <summary>Each selected cell's text (null or "NULL" for NULL) and SQL type, block by block, row by row.</summary>
    // shortcut: overlapping blocks (Ctrl+click on a selected cell) yield their shared cells twice; dedupe if users notice.
    public IEnumerable<(string? Text, string? SqlType)> Cells()
    {
        foreach (var block in _blocks)
        {
            for (var row = block.Top; row <= block.Bottom; row++)
            {
                for (var i = 0; i < block.Columns.Length; i++)
                {
                    yield return (_storage.GetCellDataAsString(row, block.Columns[i]), block.Types[i]);
                }
            }
        }
    }

    public bool IsSingleCell => _blocks.Count == 1 && _blocks[0].Top == _blocks[0].Bottom && _blocks[0].Columns.Length == 1;

    /// <summary>Rows in <see cref="ReadTable"/>'s table.</summary>
    public long RowCount => RowRanges().Sum(range => range.Bottom - range.Top + 1);

    /// <summary>Cells in <see cref="ReadTable"/>'s table.</summary>
    public long TableCellCount => RowCount * TableColumns().Count;

    /// <summary>
    /// The selection as one table: every selected column in selection order, every selected row in
    /// grid order, with real NULLs as null. For a single block (the usual case) that is exactly the selection.
    /// </summary>
    // shortcut: with several blocks, cells between them that were not selected come along; copy per block if users need it.
    public ResultTable ReadTable(GridInternals internals) => ReadHeader(internals) with { Rows = Rows(internals).ToList() };

    /// <summary><see cref="ReadTable"/>'s rows, each read from the grid when it is asked for, so any row count fits in memory.</summary>
    public IEnumerable<string?[]> Rows(GridInternals internals)
    {
        var columns = TableColumns();
        var isNull = internals.NullTest(_storage);
        foreach (var (top, bottom) in RowRanges())
        {
            for (var row = top; row <= bottom; row++)
            {
                var cells = new string?[columns.Count];
                for (var i = 0; i < cells.Length; i++)
                {
                    var column = columns[i].Column;
                    cells[i] = isNull(row, column) ? null : _storage.GetCellDataAsString(row, column);
                }

                yield return cells;
            }
        }
    }

    /// <summary>
    /// The top-left cell of the first selected block: its text, or its bytes when it is binary and SSMS hands
    /// them over (both null for NULL), column name, SQL type, and how much of a value SSMS keeps per cell.
    /// </summary>
    public (string? Text, byte[]? Bytes, string Column, string? Type, int? Cap) FirstCell(GridInternals internals)
    {
        var block = _blocks[0];
        var column = block.Columns[0];
        var type = block.Types[0];
        var name = internals.ColumnName(_storage, column);
        var cap = internals.MaxCharsToStore(_storage);
        if (internals.NullTest(_storage)(block.Top, column)) return (null, null, name, type, cap);
        var bytes = BinaryValue.IsBinaryType(type) ? internals.Bytes(_storage, block.Top, column) : null;
        return (bytes is null ? _storage.GetCellDataAsString(block.Top, column) : null, bytes, name, type, cap);
    }

    /// <summary><see cref="ReadTable"/>'s columns without reading a row, so any selection size is quick.</summary>
    public ResultTable ReadHeader(GridInternals internals)
    {
        var columns = TableColumns();
        return new ResultTable(columns.Select(c => internals.ColumnName(_storage, c.Column)).ToArray(), columns.Select(c => c.Type).ToArray(), Array.Empty<string?[]>());
    }

    private List<(int Column, string? Type)> TableColumns()
    {
        var seen = new HashSet<int>();
        var columns = new List<(int, string?)>();
        foreach (var block in _blocks)
        {
            for (var i = 0; i < block.Columns.Length; i++)
            {
                if (seen.Add(block.Columns[i])) columns.Add((block.Columns[i], block.Types[i]));
            }
        }

        return columns;
    }

    private List<(long Top, long Bottom)> RowRanges()
    {
        var merged = new List<(long Top, long Bottom)>();
        foreach (var block in _blocks.OrderBy(b => b.Top))
        {
            if (merged.Count > 0 && block.Top <= merged[merged.Count - 1].Bottom + 1)
            {
                var last = merged[merged.Count - 1];
                merged[merged.Count - 1] = (last.Top, Math.Max(last.Bottom, block.Bottom));
            }
            else
            {
                merged.Add((block.Top, block.Bottom));
            }
        }

        return merged;
    }
}
