using System;
using System.Collections.Generic;
using Didyma.Core.Catalog;

namespace Didyma.Core.Completion;

/// <summary>A catalog with nothing in it, for a window with no connection: snippets still expand.</summary>
public sealed class EmptyCatalog : ICatalogSource
{
    public static EmptyCatalog Instance { get; } = new();

    public IReadOnlyList<string>? Databases => Array.Empty<string>();

    public IReadOnlyList<string>? LinkedServers => Array.Empty<string>();

    public DatabaseCatalog? GetDatabase(string name) => null;

    public IReadOnlyList<string>? GetLinkedDatabases(string server) => null;

    public DatabaseCatalog? GetLinkedDatabase(string server, string database) => null;

    public IReadOnlyList<ColumnInfo>? GetLinkedColumns(string server, string database, string schema, string table) => null;
}
