using System.Collections.Generic;
using Didyma.Core.Catalog;

namespace Didyma.Core.Completion;

/// <summary>
/// The catalog as the completion engine sees it. Every member answers immediately from what is
/// loaded; null means "not loaded yet", and the host starts loading it in the background.
/// </summary>
public interface ICatalogSource
{
    IReadOnlyList<string>? Databases { get; }

    IReadOnlyList<string>? LinkedServers { get; }

    DatabaseCatalog? GetDatabase(string name);

    IReadOnlyList<string>? GetLinkedDatabases(string server);

    DatabaseCatalog? GetLinkedDatabase(string server, string database);

    IReadOnlyList<ColumnInfo>? GetLinkedColumns(string server, string database, string schema, string table);
}
