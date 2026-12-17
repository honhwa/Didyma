using System;
using System.IO;
using Didyma.Core.Settings;

namespace Didyma.Ssms.Options;

/// <summary>
/// The settings every part reads, from %APPDATA%\Didyma\settings.ini. Read on first use, so the
/// editor parts work before the package loads. The object handed out is never changed: saving
/// replaces it, which keeps it safe to read from any thread.
/// </summary>
internal static class UserSettings
{
    public static readonly string FilePath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Didyma", "settings.ini");

    private static volatile DidymaSettings? s_current;

    public static DidymaSettings Current => s_current ??= Load();

    public static void Save(DidymaSettings settings)
    {
        s_current = settings.Clone();
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            File.WriteAllText(FilePath, s_current.ToText());
        }
        catch (Exception ex)
        {
            Log.Error("Settings could not be saved; they apply until SSMS closes.", ex);
        }
    }

    private static DidymaSettings Load()
    {
        try
        {
            return File.Exists(FilePath) ? DidymaSettings.Parse(File.ReadAllText(FilePath)) : new DidymaSettings();
        }
        catch (Exception ex)
        {
            Log.Error("Settings could not be read; the defaults apply.", ex);
            return new DidymaSettings();
        }
    }
}
