using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Didyma.Core.Snippets;

namespace Didyma.Ssms;

/// <summary>
/// The library: one .sql file per snippet under %APPDATA%\Didyma\Snippets, one folder per
/// category. Didyma's own snippets are written in once and topped up when a release adds more;
/// files the user changed are never overwritten. Edits are picked up on the next use without
/// restarting SSMS. The same files feed Tab, the completion list and the Pocket's Library.
/// </summary>
internal static class SnippetStore
{
    public static readonly string Folder = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Didyma", "Snippets");

    private static readonly string VersionFile = Path.Combine(Folder, ".defaults-version");
    private static readonly object Gate = new();
    private static IReadOnlyList<Snippet> s_snippets = Array.Empty<Snippet>();
    private static DateTime s_loadedStamp = DateTime.MinValue;

    public static IReadOnlyList<Snippet> All
    {
        get
        {
            lock (Gate)
            {
                try
                {
                    EnsureFolder();
                    var stamp = Stamp();
                    if (stamp != s_loadedStamp)
                    {
                        s_snippets = Load();
                        s_loadedStamp = stamp;
                    }
                }
                catch (Exception ex)
                {
                    Log.Error($"Snippets could not be read from {Folder}.", ex);
                }

                return s_snippets;
            }
        }
    }

    public static IReadOnlyList<string> Categories =>
        All.Select(s => s.Category).Where(c => c.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(c => c).ToList();

    /// <summary>Saves a snippet into its category folder; an existing one of that name in that category is replaced.</summary>
    public static string Save(Snippet snippet)
    {
        var folder = string.IsNullOrWhiteSpace(snippet.Category) ? Folder : Path.Combine(Folder, SafeName(snippet.Category));
        Directory.CreateDirectory(folder);
        var path = Path.Combine(folder, SafeName(snippet.Name) + ".sql");
        File.WriteAllText(path, snippet.ToFileText().Replace("\n", "\r\n"));
        return path;
    }

    /// <summary>
    /// Creates the folder with the defaults, or tops an older one up: a default the user never
    /// changed is moved into its category folder, a missing one is added, a changed one is left alone.
    /// </summary>
    public static void EnsureFolder()
    {
        if (Directory.Exists(Folder) && File.Exists(VersionFile) && File.ReadAllText(VersionFile).Trim() == DefaultSnippets.Version.ToString()) return;
        Directory.CreateDirectory(Folder);
        var existing = Directory.GetFiles(Folder, "*.sql", SearchOption.AllDirectories)
            .ToLookup(f => Path.GetFileNameWithoutExtension(f), StringComparer.OrdinalIgnoreCase);

        foreach (var snippet in DefaultSnippets.All)
        {
            var text = snippet.ToFileText().Replace("\n", "\r\n");
            var target = Path.Combine(Folder, SafeName(snippet.Category), snippet.Name + ".sql");
            var copies = existing[snippet.Name].ToList();
            if (copies.Count == 0)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                File.WriteAllText(target, text);
            }
            else if (copies.Count == 1 && !File.Exists(target) && Path.GetDirectoryName(copies[0]) == Folder && Unchanged(copies[0], snippet))
            {
                // A default from the flat first release: move it into its category.
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                File.Move(copies[0], target);
            }
            else if (copies.Count == 1 && DefaultSnippets.Replaced.TryGetValue(snippet.Name, out var previous) &&
                     Snippet.Parse(snippet.Name, File.ReadAllText(copies[0])).Body == previous)
            {
                // Still the earlier built-in body, never edited: it takes the improved one.
                File.WriteAllText(copies[0], text);
            }
        }

        File.WriteAllText(VersionFile, DefaultSnippets.Version.ToString());
    }

    private static bool Unchanged(string path, Snippet snippet)
    {
        var onDisk = Snippet.Parse(snippet.Name, File.ReadAllText(path));
        return onDisk.Body == snippet.Body || onDisk.Description == snippet.Description;
    }

    private static IReadOnlyList<Snippet> Load() =>
        Directory.GetFiles(Folder, "*.sql", SearchOption.AllDirectories)
            .Select(f =>
            {
                var folder = Path.GetDirectoryName(f)!;
                var category = string.Equals(folder, Folder, StringComparison.OrdinalIgnoreCase) ? "" : Path.GetFileName(folder);
                return Snippet.Parse(Path.GetFileNameWithoutExtension(f), File.ReadAllText(f), category);
            })
            .GroupBy(s => s.Name, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.First())
            .OrderBy(s => CategoryOrder(s.Category)).ThenBy(s => s.Category).ThenBy(s => s.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();

    /// <summary>Didyma's categories in the order it ships them, the user's own after them.</summary>
    private static int CategoryOrder(string category)
    {
        var index = DefaultSnippets.All.Select(s => s.Category).Distinct().ToList().IndexOf(category);
        return index < 0 ? 1000 : index;
    }

    private static string SafeName(string name) =>
        string.Concat(name.Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c)).Trim();

    /// <summary>Changes when a file is added, removed or saved anywhere in the tree.</summary>
    private static DateTime Stamp()
    {
        var files = new DirectoryInfo(Folder).GetFiles("*.sql", SearchOption.AllDirectories);
        return files.Length == 0 ? DateTime.MinValue : files.Max(f => f.LastWriteTimeUtc).AddTicks(files.Length);
    }
}
