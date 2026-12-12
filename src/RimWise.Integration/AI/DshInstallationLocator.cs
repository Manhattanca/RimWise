using System.Diagnostics;
using Microsoft.Win32;
using System.Runtime.Versioning;

namespace RimWise.Integration.AI;

/// <summary>Finds an existing DSH installation from its saved path, running app, or Windows install records.</summary>
public static class DshInstallationLocator
{
    private const string ExecutableName = "DeepSeek Harness.exe";

    public static string FindExecutable(string? preferredPath = null)
    {
        foreach (var candidate in CandidatePaths(preferredPath))
            if (IsDshInstallation(candidate)) return Path.GetFullPath(candidate);
        return "";
    }

    public static bool IsDshInstallation(string? executablePath)
    {
        if (string.IsNullOrWhiteSpace(executablePath)) return false;
        try
        {
            var executable = Path.GetFullPath(executablePath.Trim().Trim('"'));
            if (!File.Exists(executable)) return false;
            var root = Path.GetDirectoryName(executable);
            if (root is null) return false;
            return File.Exists(Path.Combine(root, "resources", "app.asar"))
                && File.Exists(Path.Combine(root, "resources", "runtime", "cli", "bin", "dsh.cmd"));
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }

    private static IEnumerable<string> CandidatePaths(string? preferredPath)
    {
        if (!string.IsNullOrWhiteSpace(preferredPath)) yield return preferredPath;

        if (OperatingSystem.IsWindows())
        {
            foreach (var process in Process.GetProcessesByName(Path.GetFileNameWithoutExtension(ExecutableName)))
            {
                using (process)
                {
                    string? path = null;
                    try { path = process.MainModule?.FileName; }
                    catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException) { }
                    if (!string.IsNullOrWhiteSpace(path)) yield return path;
                }
            }

            foreach (var path in AppPathEntries()) yield return path;
            foreach (var path in UninstallEntries()) yield return path;
        }

        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        var programFilesX86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
        foreach (var root in new[] { local, programFiles, programFilesX86 })
            if (!string.IsNullOrWhiteSpace(root))
            {
                yield return Path.Combine(root, "Programs", "DeepSeek Harness", ExecutableName);
                yield return Path.Combine(root, "DeepSeek Harness", ExecutableName);
            }
    }

    [SupportedOSPlatform("windows")]
    private static IReadOnlyList<string> AppPathEntries()
    {
        var paths = new List<string>();
        foreach (var hive in new[] { RegistryHive.CurrentUser, RegistryHive.LocalMachine })
            foreach (var view in new[] { RegistryView.Registry64, RegistryView.Registry32 })
            {
                try
                {
                    using var root = RegistryKey.OpenBaseKey(hive, view);
                    using var key = root.OpenSubKey($@"Software\Microsoft\Windows\CurrentVersion\App Paths\{ExecutableName}");
                    var executable = key?.GetValue(null) as string;
                    if (!string.IsNullOrWhiteSpace(executable)) paths.Add(executable);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException) { }
            }
        return paths;
    }

    [SupportedOSPlatform("windows")]
    private static IReadOnlyList<string> UninstallEntries()
    {
        const string uninstallPath = @"Software\Microsoft\Windows\CurrentVersion\Uninstall";
        var paths = new List<string>();
        foreach (var hive in new[] { RegistryHive.CurrentUser, RegistryHive.LocalMachine })
            foreach (var view in new[] { RegistryView.Registry64, RegistryView.Registry32 })
            {
                try
                {
                    using var root = RegistryKey.OpenBaseKey(hive, view);
                    using var uninstall = root.OpenSubKey(uninstallPath);
                    if (uninstall is null) continue;
                    foreach (var subKeyName in uninstall.GetSubKeyNames())
                    {
                        try
                        {
                            using var entry = uninstall.OpenSubKey(subKeyName);
                            if (entry is null) continue;
                            var displayName = entry.GetValue("DisplayName") as string;
                            if (displayName?.Contains("DeepSeek Harness", StringComparison.OrdinalIgnoreCase) != true) continue;
                            var installLocation = entry.GetValue("InstallLocation") as string;
                            if (!string.IsNullOrWhiteSpace(installLocation)) paths.Add(Path.Combine(installLocation, ExecutableName));
                            var displayIcon = entry.GetValue("DisplayIcon") as string;
                            if (!string.IsNullOrWhiteSpace(displayIcon)) paths.Add(ExtractExecutablePath(displayIcon));
                        }
                        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException) { }
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException) { }
            }
        return paths;
    }

    private static string ExtractExecutablePath(string value)
    {
        var text = value.Trim();
        if (text.StartsWith('"'))
        {
            var closingQuote = text.IndexOf('"', 1);
            if (closingQuote > 1) return text[1..closingQuote];
        }
        var comma = text.IndexOf(',');
        return (comma >= 0 ? text[..comma] : text).Trim().Trim('"');
    }
}
