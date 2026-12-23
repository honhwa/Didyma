using System;
using System.Collections.Generic;

namespace Didyma.Core.Search;

/// <summary>One database's indexed code, as of the last refresh.</summary>
public sealed class CodeIndex
{
    public CodeIndex(string database, IReadOnlyList<CodeObject> objects, DateTime refreshedUtc, int formatVersion)
    {
        Database = database;
        Objects = objects;
        RefreshedUtc = refreshedUtc;
        FormatVersion = formatVersion;
    }

    public string Database { get; }

    public IReadOnlyList<CodeObject> Objects { get; }

    public DateTime RefreshedUtc { get; }

    public int FormatVersion { get; }
}
