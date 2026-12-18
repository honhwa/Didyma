using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace Didyma.Ssms.Assistant;

/// <summary>
/// The Gemini API key, encrypted with DPAPI for the current Windows user in
/// %APPDATA%\Didyma\assistant.key. A file that does not decrypt (another user or machine) reads
/// as no key. The key is never logged.
/// </summary>
internal static class AssistantKey
{
    public static readonly string FilePath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Didyma", "assistant.key");

    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("Didyma.Assistant");

    /// <summary>Whether a key is stored that this user can read.</summary>
    public static bool Exists => Load() is not null;

    /// <summary>The stored key, or null when there is none or it does not decrypt; never throws.</summary>
    public static string? Load()
    {
        try
        {
            if (!File.Exists(FilePath)) return null;
            var key = Encoding.UTF8.GetString(ProtectedData.Unprotect(File.ReadAllBytes(FilePath), Entropy, DataProtectionScope.CurrentUser));
            return key.Length == 0 ? null : key;
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>Encrypts and stores the trimmed key in place of any earlier one; an empty key is refused.</summary>
    public static void Save(string key)
    {
        key = key.Trim();
        if (key.Length == 0) throw new ArgumentException("The API key is empty.", nameof(key));
        Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
        var temp = FilePath + ".tmp";
        File.WriteAllBytes(temp, ProtectedData.Protect(Encoding.UTF8.GetBytes(key), Entropy, DataProtectionScope.CurrentUser));
        if (File.Exists(FilePath)) File.Replace(temp, FilePath, destinationBackupFileName: null);
        else File.Move(temp, FilePath);
    }

    /// <summary>The key was removed; raised on the thread that removed it (the UI thread).</summary>
    public static event Action? Removed;

    /// <summary>Deletes the stored key, if any, and raises <see cref="Removed"/>.</summary>
    public static void Remove()
    {
        if (File.Exists(FilePath)) File.Delete(FilePath);
        Removed?.Invoke();
    }
}
