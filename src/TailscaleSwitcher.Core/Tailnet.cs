using System.Diagnostics;
using System.Text.Json;
using TailscaleSwitcher.Routing;

namespace TailscaleSwitcher.Services;

public sealed record ExitNode(string Host, string Ip, bool Online, bool Active);
public sealed record Snapshot(string State, string? Ip, List<ExitNode> Nodes);

public static class Tailnet
{
    private static string Executable => OperatingSystem.IsWindows()
        ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Tailscale", "tailscale.exe")
        : "/usr/bin/tailscale";

    private static string? Address(JsonElement item) => item.TryGetProperty("TailscaleIPs", out var ips)
        && ips.ValueKind == JsonValueKind.Array ? ips.EnumerateArray().Select(i => i.GetString())
            .FirstOrDefault(ip => ip != null && LinuxSettings.IsTailnetIp(ip)) : null;

    public static Snapshot Parse(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        var nodes = new List<ExitNode>();
        if (root.TryGetProperty("Peer", out var peers) && peers.ValueKind == JsonValueKind.Object)
        {
            foreach (var item in peers.EnumerateObject())
            {
                var peer = item.Value;
                bool Flag(string key) => peer.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.True;
                if ((!Flag("ExitNodeOption") && !Flag("ExitNode")) || Address(peer) is not { } ip) continue;
                var name = peer.TryGetProperty("HostName", out var host) ? host.GetString() : null;
                nodes.Add(new ExitNode(name ?? ip, ip, Flag("Online"), Flag("ExitNode")));
            }
        }
        return new Snapshot(root.GetProperty("BackendState").GetString() ?? "—", Address(root),
            nodes.OrderByDescending(n => n.Active).ThenByDescending(n => n.Online).ThenBy(n => n.Host).ToList());
    }

    public static string[] ExitArgs(string target)
    {
        if (target == "off") return ["set", "--exit-node="];
        if (!LinuxSettings.IsTailnetIp(target)) throw new ArgumentException("Укажите IPv4 Tailscale или off.");
        return ["set", "--exit-node=" + target];
    }

    public static async Task<Snapshot> StatusAsync() => Parse(await RunAsync(Executable, "status", "--json"));
    public static Task<string> SetExitAsync(string target) => RunAsync(Executable, ExitArgs(target));

    public static Task<string> ServiceAsync(string action)
    {
        if (!OperatingSystem.IsLinux() || action is not ("start" or "stop" or "restart" or "show"))
            throw new ArgumentException("Недоступная операция systemd.");
        return action == "show"
            ? RunAsync("/usr/bin/systemctl", "show", "--property=ActiveState,UnitFileState,LoadState", "tailscale-switcher.service")
            : RunAsync("/usr/bin/systemctl", "--no-ask-password", action, "tailscale-switcher.service");
    }

    private static async Task<string> RunAsync(string executable, params string[] args)
    {
        if (!File.Exists(executable)) throw new FileNotFoundException($"Не найден {executable}.");
        var start = new ProcessStartInfo(executable)
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true
        };
        foreach (var arg in args) start.ArgumentList.Add(arg);
        using var process = Process.Start(start) ?? throw new IOException("Ошибка запуска.");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        try { await process.WaitForExitAsync(timeout.Token); }
        catch (OperationCanceledException)
        {
            process.Kill(entireProcessTree: true);
            throw new TimeoutException("Истекло время ожидания. Проверьте текущее состояние.");
        }
        if (process.ExitCode != 0) throw new InvalidOperationException((await error).Trim());
        return await output;
    }
}
