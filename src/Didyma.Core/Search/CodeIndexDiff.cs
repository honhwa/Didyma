using System;
using System.Collections.Generic;
using System.Linq;

namespace Didyma.Core.Search;

/// <summary>Decides, from a cheap object_id + modify_date reading of a database, what a cached <see cref="CodeIndex"/> must re-read or drop.</summary>
public static class CodeIndexDiff
{
    /// <summary>Changed: new or with a different modify_date than cached. Removed: cached but no longer present.</summary>
    /// <param name="hiddenToo">Also what was cached without code: a permission to see it given since leaves modify_date as it was.</param>
    public static (IReadOnlyList<long> Changed, IReadOnlyList<long> Removed) Compare(CodeIndex cached, IReadOnlyList<(long Id, DateTime Modified)> current, bool hiddenToo = false)
    {
        // One id twice, from a server read while it changed, must not keep the database from ever refreshing again.
        var byId = new Dictionary<long, CodeObject>();
        foreach (var o in cached.Objects) byId[o.ObjectId] = o;
        var currentIds = new HashSet<long>();
        var changed = new List<long>();
        foreach (var (id, modified) in current)
        {
            currentIds.Add(id);
            if (!byId.TryGetValue(id, out var was) || was.Modified != modified || (hiddenToo && was.Definition is null))
            {
                changed.Add(id);
            }
        }

        var removed = byId.Keys.Where(id => !currentIds.Contains(id)).ToList();
        return (changed, removed);
    }
}
