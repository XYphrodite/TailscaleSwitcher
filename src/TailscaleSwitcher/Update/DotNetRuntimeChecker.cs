using System.Diagnostics;
using System.IO;
using System.Text.RegularExpressions;

namespace TailscaleSwitcher.Update;

internal sealed class MissingDesktopRuntimeException : InvalidOperationException
{
    public int RequiredMajor { get; }
    public string WingetId => DotNetRuntimeChecker.WingetPackageId(RequiredMajor);
    public string DownloadUrl => DotNetRuntimeChecker.DownloadUrl(RequiredMajor);

    public MissingDesktopRuntimeException(int requiredMajor)
        : base($"На этом ПК не установлен .NET {requiredMajor} Desktop Runtime (Microsoft.WindowsDesktop.App {requiredMajor}.x). " +
               $"Установите: winget install {DotNetRuntimeChecker.WingetPackageId(requiredMajor)} " +
               $"или скачайте: {DotNetRuntimeChecker.DownloadUrl(requiredMajor)}")
    {
        RequiredMajor = requiredMajor;
    }
}

/// <summary>Проверяет наличие установленного .NET Desktop Runtime (Microsoft.WindowsDesktop.App) для лёгких сборок.</summary>
internal static class DotNetRuntimeChecker
{
    public const string DesktopFrameworkName = "Microsoft.WindowsDesktop.App";

    public static int RequiredMajor => Environment.Version.Major;

    public static string WingetPackageId(int major) => $"Microsoft.DotNet.DesktopRuntime.{major}";

    public static string DownloadUrl(int major) => $"https://dotnet.microsoft.com/download/dotnet/{major}.0";

    public static bool IsDesktopRuntimeInstalled(int major, IEnumerable<string>? dotnetRoots = null)
    {
        if (FindInstalledVersions(major, dotnetRoots).Count > 0)
            return true;

        if (dotnetRoots is not null)
            return false;

        return HasDesktopRuntimeViaDotnetCli(major);
    }

    public static IReadOnlyList<string> FindInstalledVersions(int major, IEnumerable<string>? dotnetRoots = null)
    {
        var roots = dotnetRoots ?? DefaultDotNetRoots();
        var found = new List<string>();
        foreach (var root in roots)
        {
            if (string.IsNullOrWhiteSpace(root)) continue;
            var sharedDir = Path.Combine(root, "shared", DesktopFrameworkName);
            if (!Directory.Exists(sharedDir)) continue;
            IEnumerable<string> dirs;
            try { dirs = Directory.EnumerateDirectories(sharedDir); }
            catch (IOException) { continue; }
            catch (UnauthorizedAccessException) { continue; }

            foreach (var dir in dirs)
            {
                var name = Path.GetFileName(dir);
                if (IsMatchingMajorVersion(name, major) && !found.Contains(name, StringComparer.OrdinalIgnoreCase))
                    found.Add(name);
            }
        }
        return found;
    }

    public static IReadOnlyList<string> ParseListRuntimesOutput(string? output, int major)
    {
        if (string.IsNullOrWhiteSpace(output)) return [];
        var found = new List<string>();
        foreach (var rawLine in output.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            var line = rawLine.Trim();
            if (!line.StartsWith(DesktopFrameworkName + " ", StringComparison.OrdinalIgnoreCase))
                continue;
            var rest = line[(DesktopFrameworkName.Length + 1)..].TrimStart();
            var space = rest.IndexOf(' ');
            var ver = space > 0 ? rest[..space] : rest;
            if (IsMatchingMajorVersion(ver, major) && !found.Contains(ver, StringComparer.OrdinalIgnoreCase))
                found.Add(ver);
        }
        return found;
    }

    public static bool TryDetectMissingDesktopRuntimeMajor(string? stderr, out int major)
    {
        major = RequiredMajor;
        if (string.IsNullOrWhiteSpace(stderr)) return false;

        var mentionsRuntime =
            stderr.Contains(DesktopFrameworkName, StringComparison.OrdinalIgnoreCase) ||
            stderr.Contains("You must install or update .NET", StringComparison.OrdinalIgnoreCase) ||
            stderr.Contains("hostfxr", StringComparison.OrdinalIgnoreCase);

        if (!mentionsRuntime) return false;

        var m = Regex.Match(stderr, @"version\s+'?(?<maj>\d+)\.\d+", RegexOptions.IgnoreCase);
        if (m.Success && int.TryParse(m.Groups["maj"].Value, out var parsed) && parsed > 0)
            major = parsed;

        return true;
    }

    private static bool IsMatchingMajorVersion(string? versionText, int major)
    {
        if (string.IsNullOrWhiteSpace(versionText)) return false;
        var core = versionText.Split('-', '+')[0];
        return Version.TryParse(core, out var v) && v.Major == major;
    }

    private static IEnumerable<string> DefaultDotNetRoots()
    {
        var list = new List<string>();
        void AddIfSet(string? path)
        {
            if (string.IsNullOrWhiteSpace(path)) return;
            var full = Path.GetFullPath(path.Trim());
            if (!list.Contains(full, StringComparer.OrdinalIgnoreCase)) list.Add(full);
        }

        AddIfSet(Environment.GetEnvironmentVariable("DOTNET_ROOT"));
        AddIfSet(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "dotnet"));
        AddIfSet(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Microsoft", "dotnet"));
        return list;
    }

    private static bool HasDesktopRuntimeViaDotnetCli(int major)
    {
        try
        {
            var psi = new ProcessStartInfo("dotnet", "--list-runtimes")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            using var p = Process.Start(psi);
            if (p is null) return false;
            var output = p.StandardOutput.ReadToEnd();
            if (!p.WaitForExit(3000))
            {
                try { p.Kill(entireProcessTree: true); } catch { }
                return false;
            }
            return p.ExitCode == 0 && ParseListRuntimesOutput(output, major).Count > 0;
        }
        catch
        {
            return false;
        }
    }
}
