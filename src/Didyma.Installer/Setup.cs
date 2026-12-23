using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

namespace Didyma.Installer;

/// <summary>One SSMS 22 installation: its Common7\IDE folder, version, channel and VSIX instance id.</summary>
internal sealed record SsmsInstall(string IdeDir, string Version, string Channel, string InstanceId)
{
    /// <summary>"SSMS 22.1", with the channel when it is not Release: short enough to sit beside Update to 1.2.0.</summary>
    public string Label => "SSMS " + string.Join(".", Version.Split('.').Take(2)) + (Channel == "Release" ? "" : " · " + Channel);

    public string Installer => Path.Combine(IdeDir, "VSIXInstaller.exe");

    public string Executable => Path.Combine(IdeDir, "SSMS.exe");

    public bool HasDidyma => DidymaVersion is not null;

    /// <summary>
    /// The version of Didyma this SSMS has, from its installed manifest; null when it has none. Per-user
    /// extensions land in %LOCALAPPDATA%\Microsoft\SSMS\22.0_&lt;id&gt;\Extensions\&lt;random&gt;. Read each time: installing changes it.
    /// </summary>
    public string? DidymaVersion => Directory.Exists(ExtensionsDir)
        ? Directory.EnumerateFiles(ExtensionsDir, "extension.vsixmanifest", SearchOption.AllDirectories)
            .Select(file => Regex.Match(File.ReadAllText(file), "<Identity [^>]*Id=\"" + Regex.Escape(Setup.ExtensionId) + "\"[^>]*Version=\"([^\"]+)\""))
            .Where(match => match.Success)
            .Select(match => match.Groups[1].Value)
            .FirstOrDefault()
        : null;


    private string ExtensionsDir => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Microsoft", "SSMS", "22.0_" + InstanceId, "Extensions");
}

/// <summary>
/// Finds SSMS 22, and installs or removes the embedded VSIX with the VSIXInstaller that ships with
/// SSMS. Per user, so no administrator rights; SSMS must be closed while it runs.
/// </summary>
internal static class Setup
{
    public const string ExtensionId = "Didyma.c151ff0d-c9f3-4373-b254-b890153343cf";

    /// <summary>The SSMS.exe that started this program to update Didyma: it may be installed outside Program Files.</summary>
    public static string? StartedBy { get; set; }

    public static IReadOnlyList<SsmsInstall> FindSsms()
    {
        var found = new List<SsmsInstall>();
        var root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Microsoft SQL Server Management Studio 22");
        var folders = (Directory.Exists(root) ? Directory.GetDirectories(root) : Array.Empty<string>()).Select(channel => Path.Combine(channel, "Common7", "IDE"));
        if (StartedBy is not null) folders = folders.Append(Path.GetDirectoryName(StartedBy)!);
        foreach (var ide in folders.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var exe = Path.Combine(ide, "SSMS.exe");
            var ini = Path.Combine(ide, "SSMS.isolation.ini");
            if (!File.Exists(exe) || !File.Exists(ini)) continue;
            var id = Regex.Match(File.ReadAllText(ini), @"^InstallationID=(\w+)", RegexOptions.Multiline).Groups[1].Value;
            if (id.Length == 0) continue;
            var version = FileVersionInfo.GetVersionInfo(exe).ProductVersion ?? "22";
            found.Add(new SsmsInstall(ide, version.Split(' ')[0], new DirectoryInfo(ide).Parent?.Parent?.Name ?? "", id));
        }

        return found;
    }

    /// <summary>Whether this user has an SSMS 22 open; an older SSMS, or another user's on the same machine, is not in the way.</summary>
    public static bool SsmsIsRunning()
    {
        using var self = Process.GetCurrentProcess();
        return Process.GetProcessesByName("SSMS").Any(ssms => ssms.SessionId == self.SessionId && IsVersion22(ssms));
    }

    /// <summary>Whether Windows is shutting down or the user signing out: no time to start installing.</summary>
    public static bool WindowsIsClosing() => GetSystemMetrics(0x2000) != 0; // SM_SHUTTINGDOWN

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int index);

    private static bool IsVersion22(Process ssms)
    {
        try
        {
            return ssms.MainModule.FileVersionInfo.FileMajorPart == 22;
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            // Run as administrator, or just closing: taken for one, and looked at again.
            return true;
        }
    }

    /// <summary>The version inside the embedded VSIX, read from its manifest.</summary>
    public static string PackageVersion()
    {
        using var vsix = new ZipArchive(OpenVsix(), ZipArchiveMode.Read);
        using var reader = new StreamReader(vsix.GetEntry("extension.vsixmanifest")!.Open());
        return Regex.Match(reader.ReadToEnd(), "<Identity [^>]*Version=\"([^\"]+)\"").Groups[1].Value;
    }

    /// <summary>Whether this SSMS has a Didyma older than the one inside.</summary>
    public static bool IsBehind(SsmsInstall ssms) =>
        Version.TryParse(ssms.DidymaVersion, out var have) && Version.TryParse(PackageVersion(), out var bring) && have < bring;

    public static async Task InstallAsync(SsmsInstall ssms)
    {
        var path = Path.Combine(Path.GetTempPath(), $"Didyma-{PackageVersion()}.vsix");
        using (var source = OpenVsix())
        using (var target = File.Create(path))
        {
            await source.CopyToAsync(target);
        }

        // VSIXInstaller replaces an older version by itself, in half the time, and keeps it when that fails. Only the same version (a repair) and a newer one have to go first.
        if (ssms.HasDidyma && !IsBehind(ssms)) await RunAsync(ssms, "/quiet", $"/instanceIds:{ssms.InstanceId}", $"/uninstall:{ExtensionId}");
        var exit = await RunAsync(ssms, "/quiet", $"/instanceIds:{ssms.InstanceId}", $"\"{path}\"");
        if (exit != 0) throw new InvalidOperationException($"VSIXInstaller exit code {exit}");
    }

    public static async Task UninstallAsync(SsmsInstall ssms)
    {
        var exit = await RunAsync(ssms, "/quiet", $"/instanceIds:{ssms.InstanceId}", $"/uninstall:{ExtensionId}");
        if (exit != 0 && ssms.HasDidyma) throw new InvalidOperationException($"VSIXInstaller exit code {exit}");
    }

    public static void Launch(SsmsInstall ssms) => Process.Start(ssms.Executable);

    /// <summary>VSIXInstaller writes dd_VSIXInstaller_*.log files here.</summary>
    public static void OpenLogFolder() => Process.Start("explorer.exe", "\"" + Path.GetTempPath() + "\"");

    private static Stream OpenVsix() =>
        typeof(Setup).Assembly.GetManifestResourceStream("Didyma.vsix") ?? throw new InvalidOperationException("The setup program does not contain the extension.");

    private static Task<int> RunAsync(SsmsInstall ssms, params string[] arguments) => Task.Run(() =>
    {
        using var process = Process.Start(new ProcessStartInfo(ssms.Installer, string.Join(" ", arguments)) { UseShellExecute = false });
        process!.WaitForExit();
        return process.ExitCode;
    });
}
