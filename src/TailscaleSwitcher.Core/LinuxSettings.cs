using System.Net;
using System.Text.Json.Nodes;

namespace TailscaleSwitcher.Routing;

public sealed class LinuxSettings
{
    public string? ClientProfile { get; set; }
    public bool RelayEnabled { get; set; }
    public string ProbeUrl { get; set; } = "https://www.gstatic.com/generate_204";
    public RoutingConfig Routing { get; set; } = new();

    public static bool IsTailnetIp(string address) => IPAddress.TryParse(address, out var ip)
        && ip.ToString() == address && IPNetwork.Parse(SingBoxConfigBuilder.TailscaleCgnat).Contains(ip);

    private static void ValidateEndpoint(string ip, int port, string user, string password)
    {
        if (!IsTailnetIp(ip) || port is < 1 or > 65535)
            throw new InvalidDataException("Нужны IPv4 Tailscale и порт 1–65535.");
        if (string.IsNullOrWhiteSpace(user) || string.IsNullOrWhiteSpace(password))
            throw new InvalidDataException("Для SOCKS5 обязательны логин и пароль.");
    }

    private void ValidateClient(RouteProfile profile)
    {
        ValidateEndpoint(profile.Node, profile.Port, profile.Username, profile.Password);
        if (RelayEnabled && profile.Node == Routing.Relay.Listen && profile.Port == Routing.Relay.Port)
            throw new InvalidDataException("Клиент ссылается на собственный relay.");
        if (!profile.AllTraffic && !Routing.HasSelectiveRules(profile))
            throw new InvalidDataException("Не заданы правила выборочной маршрутизации.");
        var hosts = profile.Hosts.Concat(profile.BypassHosts)
            .Concat(Routing.Presets.Where(p => p.Enabled).SelectMany(p => p.Hosts))
            .Concat(Routing.Exclusions.Where(e => e.Enabled).SelectMany(e => e.Hosts));
        if (hosts.Any(h => HostRuleParser.Parse(h).Kind == HostRuleKind.Invalid))
            throw new InvalidDataException("Некорректный адрес в правилах маршрутизации.");
    }

    public JsonObject Build()
    {
        JsonObject? root = null;
        if (ClientProfile is not null)
        {
            var profile = Routing.Find(ClientProfile) ?? throw new InvalidDataException("Профиль не найден.");
            ValidateClient(profile);
            root = JsonNode.Parse(SingBoxConfigBuilder.BuildClient(profile, exclusions: Routing.Exclusions,
                presets: Routing.Presets, linux: true))!.AsObject();
            var tun = root["inbounds"]![0]!;
            tun["address"]!.AsArray().Add("fdfe:1234:5678::1/126");
            // Linux: preserve connected routes (including ARP to the default gateway) and
            // tailscaled's higher-priority policy table. Splitting the default into CIDRs
            // with route_exclude_address would take precedence over connected subnets.
            tun.AsObject().Remove("route_exclude_address");
            root["route"]!["rules"]!.AsArray().Insert(0, new JsonObject
            {
                ["process_name"] = new JsonArray("tailscaled", "tailscale", "sing-box", "sshd", "sshd-session"),
                ["outbound"] = "direct"
            });
        }
        if (!RelayEnabled) return root ?? throw new InvalidDataException("Не выбраны роли.");

        var relay = Routing.Relay;
        ValidateEndpoint(relay.Listen, relay.Port, relay.Username, relay.Password);
        if (!string.Equals(relay.Upstream, "direct", StringComparison.OrdinalIgnoreCase) &&
            (SingBoxConfigBuilder.ParseUpstream(relay.Upstream) is not { } proxy ||
             Uri.CheckHostName(proxy.Host) == UriHostNameType.Unknown ||
             (proxy.Host == relay.Listen && proxy.Port == relay.Port)))
            throw new InvalidDataException("Нужен direct или HTTP/SOCKS5-прокси с портом.");
        var server = JsonNode.Parse(SingBoxConfigBuilder.BuildRelay(relay, relay.Listen))!.AsObject();
        server["inbounds"]![0]!["bind_interface"] = "tailscale0";
        if (root is null) return server;

        // Один sing-box: входящие соединения relay обрабатываем до DNS и правил клиентского TUN.
        root["inbounds"]!.AsArray().Add(server["inbounds"]![0]!.DeepClone());
        foreach (var outbound in server["outbounds"]!.AsArray())
            if ((string?)outbound!["tag"] != "direct") root["outbounds"]!.AsArray().Add(outbound.DeepClone());
        root["route"]!["rules"]!.AsArray().Insert(0, new JsonObject
        {
            ["inbound"] = "relay-in", ["outbound"] = (string?)server["route"]!["final"]
        });
        return root;
    }
}
