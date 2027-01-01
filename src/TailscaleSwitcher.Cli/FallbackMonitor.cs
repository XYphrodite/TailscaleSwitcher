using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text.Json.Nodes;
using TailscaleSwitcher.Routing;

namespace TailscaleSwitcher.Cli;

// Change only the selected outbound. Restarting a TUN to switch paths would leak other profiles' traffic.
internal sealed class FallbackMonitor : IDisposable
{
    private readonly List<string> _selectors = [];
    private readonly HttpClient _api = new(new HttpClientHandler { UseProxy = false, AllowAutoRedirect = false })
    {
        Timeout = TimeSpan.FromSeconds(6)
    };
    private readonly string _probe;

    public FallbackMonitor(LinuxSettings settings, JsonObject plan)
    {
        _probe = Uri.EscapeDataString(settings.ProbeUrl);
        if (settings.Routing.Find(settings.ClientProfile)?.DirectOnFailure == true) _selectors.Add("club");
        if (settings.RelayEnabled && settings.Routing.Relay.DirectOnFailure &&
            SingBoxConfigBuilder.ParseUpstream(settings.Routing.Relay.Upstream) != null) _selectors.Add("upstream");
        if (_selectors.Count == 0) return;
        if (!Uri.TryCreate(settings.ProbeUrl, UriKind.Absolute, out var url) ||
            url.Scheme != Uri.UriSchemeHttps || url.UserInfo.Length != 0)
            throw new InvalidDataException("Некорректный URL проверки доступности.");

        var outbounds = plan["outbounds"]!.AsArray();
        foreach (var tag in _selectors)
        {
            var primary = tag + "-primary";
            outbounds.Single(o => (string?)o!["tag"] == tag)!["tag"] = primary;
            outbounds.Add(new JsonObject
            {
                ["type"] = "selector", ["tag"] = tag, ["default"] = primary,
                ["outbounds"] = new JsonArray(primary, "direct"), ["interrupt_exist_connections"] = true
            });
        }
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var address = listener.LocalEndpoint.ToString();
        var secret = SecretGenerator.NewPassword(32);
        plan["experimental"] = new JsonObject
        {
            ["clash_api"] = new JsonObject { ["external_controller"] = address, ["secret"] = secret }
        };
        _api.BaseAddress = new Uri($"http://{address}/proxies/");
        _api.DefaultRequestHeaders.Authorization = new("Bearer", secret);
    }

    public Task RunAsync(CancellationToken token) => Task.WhenAll(_selectors.Select(tag => WatchAsync(tag, token)));

    private async Task WatchAsync(string tag, CancellationToken token)
    {
        var primary = tag + "-primary";
        await Task.Delay(TimeSpan.FromMilliseconds(500), token);
        var current = primary;
        var failures = 0;
        while (!token.IsCancellationRequested)
        {
            try
            {
                using var result = await _api.GetAsync($"{primary}/delay?url={_probe}&timeout=4000", token);
                // A failed control request is not permission to bypass the proxy.
                if (result.IsSuccessStatusCode) failures = 0;
                else if (result.StatusCode is HttpStatusCode.ServiceUnavailable or HttpStatusCode.GatewayTimeout)
                    failures++;
                else result.EnsureSuccessStatusCode();
                var target = failures >= 2 ? "direct" : primary;
                if (target != current)
                {
                    using var change = await _api.PutAsJsonAsync(tag, new { name = target }, token);
                    change.EnsureSuccessStatusCode();
                    current = target;
                    Console.Error.WriteLine($"{tag}: {current}");
                }
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
            {
                if (token.IsCancellationRequested) return;
                Console.Error.WriteLine($"{tag}: проверка через API sing-box недоступна.");
            }
            await Task.Delay(TimeSpan.FromSeconds(4), token);
        }
    }

    public void Dispose() => _api.Dispose();
}
