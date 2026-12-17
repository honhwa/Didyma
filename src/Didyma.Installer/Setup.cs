using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

namespace Didyma.Installer;

/// <summary>One SSMS 22 installation: its Common7\IDE folder, version, channel and VSIX instance id.</summary>
internal sealed record SsmsInstall(string IdeDir, string Version, string Channel, string InstanceId)
{
    public string Label => $"SSMS {Version} · {Channel}";

    public string Installer => Path.Combine(IdeDir, "VSIXInstaller.exe");

    /// <summary>Per-user extensions land in %LOCALAPPDATA%\Microsoft\SSMS\22.0_&lt;id&gt;\Extensions\&lt;random&gt;.</summary>
    public bool HasDidyma =>
        Directory.Exists(ExtensionsDir) &&
        Directory.EnumerateFiles(ExtensionsDir, "Didyma.Ssms.dll", SearchOption.AllDirectories).Any();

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

    public static IReadOnlyList<SsmsInstall> FindSsms()
    {
        var found = new List<SsmsInstall>();
        var root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Microsoft SQL Server Management Studio 22");
        if (!Directory.Exists(root)) return found;
        foreach (var channel in Directory.GetDirectories(root))
        {
            var ide = Path.Combine(channel, "Common7", "IDE");
            var exe = Path.Combine(ide, "SSMS.exe");
            var ini = Path.Combine(ide, "SSMS.isolation.ini");
            if (!File.Exists(exe) || !File.Exists(ini)) continue;
            var id = Regex.Match(File.ReadAllText(ini), @"^InstallationID=(\w+)", RegexOptions.Multiline).Groups[1].Value;
            if (id.Length == 0) continue;
            var version = FileVersionInfo.GetVersionInfo(exe).ProductVersion ?? "22";
            found.Add(new SsmsInstall(ide, version.Split(' ')[0], Path.GetFileName(channel), id));
        }

        return found;
    }

    public static bool SsmsIsRunning() => Process.GetProcessesByName("SSMS").Length > 0;

    /// <summary>The version inside the embedded VSIX, read from its manifest.</summary>
    public static string PackageVersion()
    {
        using var vsix = new ZipArchive(OpenVsix(), ZipArchiveMode.Read);
        using var reader = new StreamReader(vsix.GetEntry("extension.vsixmanifest")!.Open());
        return Regex.Match(reader.ReadToEnd(), "<Identity [^>]*Version=\"([^\"]+)\"").Groups[1].Value;
    }

    public static async Task InstallAsync(SsmsInstall ssms)
    {
        var path = Path.Combine(Path.GetTempPath(), $"Didyma-{PackageVersion()}.vsix");
        using (var source = OpenVsix())
        using (var target = File.Create(path))
        {
            await source.CopyToAsync(target);
        }

        // Removing first lets the same version be installed again (a repair).
        await RunAsync(ssms, "/quiet", $"/instanceIds:{ssms.InstanceId}", $"/uninstall:{ExtensionId}");
        var exit = await RunAsync(ssms, "/quiet", $"/instanceIds:{ssms.InstanceId}", $"\"{path}\"");
        if (exit != 0) throw new InvalidOperationException($"VSIXInstaller exit code {exit}");
    }

    public static async Task UninstallAsync(SsmsInstall ssms)
    {
        var exit = await RunAsync(ssms, "/quiet", $"/instanceIds:{ssms.InstanceId}", $"/uninstall:{ExtensionId}");
        if (exit != 0 && ssms.HasDidyma) throw new InvalidOperationException($"VSIXInstaller exit code {exit}");
    }

    public static void Launch(SsmsInstall ssms) => Process.Start(Path.Combine(ssms.IdeDir, "SSMS.exe"));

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
