using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using TailscaleSwitcher.Routing;
using TailscaleSwitcher.Cli;
using TailscaleSwitcher.Services;

try
{
    if (args is [] or ["--help"])
    {
        Console.WriteLine("tss status | exit <100.x.y.z|off> | check|run <settings.json> [--sing-box /path/to/sing-box]");
        return 0;
    }
    if (args is ["status"] or ["exit", _])
    {
        if (args[0] == "exit") await Tailnet.SetExitAsync(args[1]);
        var status = await Tailnet.StatusAsync();
        Console.WriteLine($"{status.State}  {status.Ip}");
        foreach (var node in status.Nodes)
            Console.WriteLine($"{(node.Active ? "*" : " ")} {node.Ip}  {node.Host}  {(node.Online ? "online" : "offline")}");
        return 0;
    }
    if (args is not (["check" or "run", _] or ["check" or "run", _, "--sing-box", _]))
        throw new InvalidDataException("Неизвестная команда. См. tss --help.");
    if (!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException("Для TUN нужен Linux.");
    var executable = args.Length == 4 ? args[3] : "/usr/bin/sing-box";
    if (!Path.IsPathFullyQualified(executable)) throw new InvalidDataException("Укажите абсолютный путь к sing-box.");
    using var file = File.OpenRead(args[1]);
    if (OperatingSystem.IsLinux() && (File.GetUnixFileMode(file.SafeFileHandle) & (UnixFileMode)0x3f) != 0)
        throw new InvalidDataException("Файл содержит пароли. Ограничьте доступ: chmod 600.");
    var settings = JsonSerializer.Deserialize<LinuxSettings>(file, new JsonSerializerOptions
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        RespectNullableAnnotations = true
    }) ?? throw new InvalidDataException("Пустой файл настроек.");
    var plan = settings.Build();
    using var monitor = new FallbackMonitor(settings, plan);
    var start = new ProcessStartInfo(executable)
    {
        UseShellExecute = false, RedirectStandardInput = true,
        ArgumentList = { args[0], "-c", "stdin", "--disable-color" }
    };
    using var stopping = new CancellationTokenSource();
    void Stop(PosixSignalContext signal)
    {
        signal.Cancel = true;
        stopping.Cancel();
    }
    using var term = PosixSignalRegistration.Create(PosixSignal.SIGTERM, Stop);
    using var interrupt = PosixSignalRegistration.Create(PosixSignal.SIGINT, Stop);
    using var child = Process.Start(start) ?? throw new IOException("Не запущен sing-box.");
    try
    {
        using var onStop = stopping.Token.Register(() =>
        {
            if (!child.HasExited) Kill(child.Id, 15); // SIGTERM lets sing-box remove its policy rules.
        });
        await child.StandardInput.WriteAsync(plan.ToJsonString());
        child.StandardInput.Close();
        using var cancellation = new CancellationTokenSource();
        var watch = args[0] == "run" ? monitor.RunAsync(cancellation.Token) : Task.CompletedTask;
        await child.WaitForExitAsync();
        await cancellation.CancelAsync();
        try { await watch; } catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        if (args[0] == "check" && child.ExitCode == 0) Console.WriteLine("Конфигурация проверена.");
        return stopping.IsCancellationRequested ? 0 : child.ExitCode;
    }
    finally
    {
        if (!child.HasExited) child.Kill(entireProcessTree: true);
    }
}
catch (JsonException ex)
{
    Console.Error.WriteLine($"Некорректная конфигурация: {ex.Path}.");
    return 2;
}
catch (Exception ex)
{
    Console.Error.WriteLine(ex.Message);
    return 1;
}

[DllImport("libc", EntryPoint = "kill")]
static extern int Kill(int pid, int signal);
