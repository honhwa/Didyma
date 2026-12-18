using System;
using System.Collections.Generic;
using System.Linq;

namespace Didyma.Core.Search;

/// <summary>Decides, from a cheap object_id + modify_date reading of a database, what a cached <see cref="CodeIndex"/> must re-read or drop.</summary>
public static class CodeIndexDiff
{
    /// <summary>Changed: new or with a different modify_date than cached. Removed: cached but no longer present.</summary>
    public static (IReadOnlyList<int> Changed, IReadOnlyList<int> Removed) Compare(CodeIndex cached, IReadOnlyList<(int Id, DateTime Modified)> current)
    {
        var cachedModified = cached.Objects.ToDictionary(o => o.ObjectId, o => o.Modified);
        var currentIds = new HashSet<int>();
        var changed = new List<int>();
        foreach (var (id, modified) in current)
        {
            currentIds.Add(id);
            if (!cachedModified.TryGetValue(id, out var was) || was != modified)
            {
                changed.Add(id);
            }
        }

        var removed = cachedModified.Keys.Where(id => !currentIds.Contains(id)).ToList();
        return (changed, removed);
    }
}
