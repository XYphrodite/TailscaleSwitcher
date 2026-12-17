using System.Text.Json.Nodes;
using TailscaleSwitcher.Routing;
using Xunit;

namespace TailscaleSwitcher.Tests;

public class RoutingTests
{
    [Theory]
    [InlineData("example.com", HostRuleKind.DomainSuffix, "example.com")]
    [InlineData("*.Example.com", HostRuleKind.DomainSuffix, "example.com")]
    [InlineData(".example.com", HostRuleKind.DomainSuffix, "example.com")]
    [InlineData("https://sub.example.com/path", HostRuleKind.DomainSuffix, "sub.example.com")]
    [InlineData("full:api.example.com", HostRuleKind.Domain, "api.example.com")]
    [InlineData("1.2.3.4", HostRuleKind.IpCidr, "1.2.3.4/32")]
    [InlineData("10.0.0.0/8", HostRuleKind.IpCidr, "10.0.0.0/8")]
    [InlineData("::1", HostRuleKind.IpCidr, "::1/128")]
    [InlineData("10.0.0.0/33", HostRuleKind.Invalid, "10.0.0.0/33")]
    [InlineData("nodots", HostRuleKind.Invalid, "nodots")]
    [InlineData("bad_host!.com", HostRuleKind.Invalid, "bad_host!.com")]
    public void HostRuleParser_Classifies(string raw, HostRuleKind kind, string value)
    {
        var r = HostRuleParser.Parse(raw);
        Assert.Equal(kind, r.Kind);
        Assert.Equal(value, r.Value);
    }

    private static RouteProfile Profile() => new()
    {
        Name = "club",
        Node = "100.89.154.125",
        Port = 1081,
        Username = "u",
        Password = "p",
        Apps = ["chrome.exe", @"C:\Tools\app.exe"],
        Hosts = ["example.com", "full:api.test.org", "8.8.8.8", "10.0.0.0/8"]
    };

    [Fact]
    public void BuildClient_ProducesExpectedRules()
    {
        var root = JsonNode.Parse(SingBoxConfigBuilder.BuildClient(Profile()))!;
        var rules = root["route"]!["rules"]!.AsArray();

        var proc = rules.First(r => r!["process_name"] != null)!;
        Assert.Equal("chrome.exe", proc["process_name"]![0]!.GetValue<string>());
        Assert.Equal("club", proc["outbound"]!.GetValue<string>());

        Assert.Equal(@"C:\Tools\app.exe", rules.First(r => r!["process_path"] != null)!["process_path"]![0]!.GetValue<string>());
        Assert.Equal("example.com", rules.First(r => r!["domain_suffix"] != null)!["domain_suffix"]![0]!.GetValue<string>());
        Assert.Equal("api.test.org", rules.First(r => r!["domain"] != null)!["domain"]![0]!.GetValue<string>());
        var cidr = rules.First(r => r!["ip_cidr"] != null)!["ip_cidr"]!.AsArray().Select(x => x!.GetValue<string>()).ToList();
        Assert.Contains("8.8.8.8/32", cidr);
        Assert.Contains("10.0.0.0/8", cidr);

        Assert.Equal("direct", root["route"]!["final"]!.GetValue<string>());
    }

    [Fact]
    public void BuildClient_ExcludesTailscaleAndBindsRelayToTailscaleInterface()
    {
        var root = JsonNode.Parse(SingBoxConfigBuilder.BuildClient(Profile()))!;
        var tun = root["inbounds"]![0]!;
        Assert.Equal("tun", tun["type"]!.GetValue<string>());
        Assert.Equal(SingBoxConfigBuilder.TailscaleCgnat, tun["route_exclude_address"]![0]!.GetValue<string>());

        var club = root["outbounds"]!.AsArray().First(o => o!["tag"]!.GetValue<string>() == "club")!;
        Assert.Equal("100.89.154.125", club["server"]!.GetValue<string>());
        Assert.Equal("Tailscale", club["bind_interface"]!.GetValue<string>());
        Assert.Equal("u", club["username"]!.GetValue<string>());
    }

    [Fact]
    public void BuildClient_AllTraffic_RoutesEverythingExceptTailscaleLanAndBypass()
    {
        var p = Profile();
        p.AllTraffic = true;
        p.BypassApps = ["steam.exe"];
        p.BypassHosts = ["bank.ru", "192.0.2.0/24"];
        var root = JsonNode.Parse(SingBoxConfigBuilder.BuildClient(p))!;

        Assert.Equal("club", root["route"]!["final"]!.GetValue<string>());
        var rules = root["route"]!["rules"]!.AsArray();

        var direct = rules.Where(r => r!["outbound"]?.GetValue<string>() == "direct").ToList();
        var procs = direct.SelectMany(r => r!["process_name"]?.AsArray().Select(x => x!.GetValue<string>()) ?? []).ToList();
        Assert.Contains("tailscaled.exe", procs);
        Assert.Contains("sing-box.exe", procs);
        Assert.Contains("steam.exe", procs);
        Assert.Contains(direct, r => r!["domain_suffix"]?[0]?.GetValue<string>() == "bank.ru");
        Assert.Contains(direct, r => r!["ip_cidr"]?[0]?.GetValue<string>() == "192.0.2.0/24");
        Assert.Contains(direct, r => r!["ip_is_private"]?.GetValue<bool>() == true);

        // правила «через узел» из Apps/Hosts в этом режиме не применяются
        Assert.DoesNotContain(rules, r => r!["outbound"]?.GetValue<string>() == "club");

        Assert.Equal("remote", root["dns"]!["final"]!.GetValue<string>());
        var localSuffixes = root["dns"]!["rules"]![0]!["domain_suffix"]!.AsArray().Select(x => x!.GetValue<string>()).ToList();
        Assert.Contains("ts.net", localSuffixes);
        Assert.Contains("bank.ru", localSuffixes);
    }

    [Fact]
    public async Task Cli_ModeAndBypassCommands()
    {
        var dir = Path.Combine(Path.GetTempPath(), "tss-test-" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new RoutingConfigStore(Path.Combine(dir, "routing.json"));
            var cli = new RoutingCli(store, new StringWriter(), new StringWriter());

            Assert.Equal(0, await cli.RunAsync(["route", "profile", "add", "club", "--node", "100.89.154.125", "--all"]));
            Assert.True(store.Load().Profiles[0].AllTraffic);

            Assert.Equal(0, await cli.RunAsync(["route", "bypass", "app", "add", "steam.exe"]));
            Assert.Equal(0, await cli.RunAsync(["route", "bypass", "host", "add", "bank.ru"]));
            Assert.Equal(1, await cli.RunAsync(["route", "bypass", "host", "add", "nodots"]));
            var prof = store.Load().Profiles[0];
            Assert.Equal(["steam.exe"], prof.BypassApps);
            Assert.Equal(["bank.ru"], prof.BypassHosts);
            Assert.Empty(prof.Apps);

            Assert.Equal(0, await cli.RunAsync(["route", "mode", "selective"]));
            Assert.False(store.Load().Profiles[0].AllTraffic);
            Assert.Equal(1, await cli.RunAsync(["route", "mode", "weird"]));
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    [Fact]
    public void BuildClient_RemoteDnsOnlyForDomainRules()
    {
        var p = Profile();
        var withDns = JsonNode.Parse(SingBoxConfigBuilder.BuildClient(p))!;
        Assert.NotNull(withDns["dns"]!["rules"]);

        p.Hosts = ["8.8.8.8"];
        var ipOnly = JsonNode.Parse(SingBoxConfigBuilder.BuildClient(p))!;
        Assert.Null(ipOnly["dns"]!["rules"]);

        p.Hosts = ["example.com"];
        p.RemoteDns = false;
        var local = JsonNode.Parse(SingBoxConfigBuilder.BuildClient(p))!;
        Assert.Null(local["dns"]!["rules"]);
    }

    [Theory]
    [InlineData("127.0.0.1:10809", "http", "127.0.0.1", 10809)]
    [InlineData("http://127.0.0.1:10809/", "http", "127.0.0.1", 10809)]
    [InlineData("socks://127.0.0.1:10808", "socks", "127.0.0.1", 10808)]
    [InlineData("SOCKS5://h:1", "socks", "h", 1)]
    public void ParseUpstream_ParsesTypeAndEndpoint(string spec, string type, string host, int port)
    {
        var u = SingBoxConfigBuilder.ParseUpstream(spec);
        Assert.NotNull(u);
        Assert.Equal((type, host, port), u!.Value);
    }

    [Theory]
    [InlineData("")]
    [InlineData("direct")]
    [InlineData("garbage")]
    public void ParseUpstream_NullForDirectOrInvalid(string spec) =>
        Assert.Null(SingBoxConfigBuilder.ParseUpstream(spec));

    [Fact]
    public void BuildRelay_ChainsToHappUpstream()
    {
        var relay = new RelaySettings { Username = "club", Password = "secret", Port = 1081, Upstream = "127.0.0.1:10809" };
        var root = JsonNode.Parse(SingBoxConfigBuilder.BuildRelay(relay, "100.89.154.125"))!;
        var inbound = root["inbounds"]![0]!;
        Assert.Equal("100.89.154.125", inbound["listen"]!.GetValue<string>());
        Assert.Equal(1081, inbound["listen_port"]!.GetValue<int>());
        Assert.Equal("secret", inbound["users"]![0]!["password"]!.GetValue<string>());
        Assert.Equal("upstream", root["route"]!["final"]!.GetValue<string>());
        var up = root["outbounds"]!.AsArray().First(o => o!["tag"]!.GetValue<string>() == "upstream")!;
        Assert.Equal("http", up["type"]!.GetValue<string>());
        Assert.Equal(10809, up["server_port"]!.GetValue<int>());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void BuildTaskXml_IsValidXmlAndEscapesPaths(bool persist)
    {
        var xml = SingBoxRunner.BuildTaskXml(@"C:\Tools & Co\sing-box.exe", @"C:\Users\a&b\run\relay.config.json", persist);
        var doc = System.Xml.Linq.XDocument.Parse(xml);
        XNamespaceCheck(doc, persist);
        Assert.Equal(@"C:\Tools & Co\sing-box.exe", doc.Descendants(doc.Root!.Name.Namespace + "Command").Single().Value);
    }

    private static void XNamespaceCheck(System.Xml.Linq.XDocument doc, bool persist)
    {
        var ns = doc.Root!.Name.Namespace;
        Assert.Equal(persist, doc.Descendants(ns + "BootTrigger").Any());
        Assert.Equal(persist, doc.Descendants(ns + "RestartOnFailure").Any());
        Assert.Equal("S-1-5-18", doc.Descendants(ns + "UserId").Single().Value);
    }

    [Fact]
    public void BuildRelay_DirectWhenNoUpstream()
    {
        var relay = new RelaySettings { Upstream = "direct", Password = "x" };
        var root = JsonNode.Parse(SingBoxConfigBuilder.BuildRelay(relay, "100.1.1.1"))!;
        Assert.Equal("direct", root["route"]!["final"]!.GetValue<string>());
    }

    [Fact]
    public async Task Cli_ProfileAppHostLifecycle()
    {
        var dir = Path.Combine(Path.GetTempPath(), "tss-test-" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new RoutingConfigStore(Path.Combine(dir, "routing.json"));
            var o = new StringWriter();
            var e = new StringWriter();
            var cli = new RoutingCli(store, o, e);

            Assert.Equal(0, await cli.RunAsync(["route", "profile", "add", "club", "--node", "100.89.154.125", "--user", "u", "--pass", "p"]));
            Assert.Equal(0, await cli.RunAsync(["route", "app", "add", "chrome.exe"]));
            Assert.Equal(0, await cli.RunAsync(["route", "host", "add", "example.com"]));
            Assert.Equal(1, await cli.RunAsync(["route", "host", "add", "nodots"]));

            var cfg = store.Load();
            Assert.Equal("club", cfg.Active);
            Assert.Equal(["chrome.exe"], cfg.Profiles[0].Apps);
            Assert.Equal(["example.com"], cfg.Profiles[0].Hosts);

            Assert.Equal(0, await cli.RunAsync(["route", "app", "remove", "CHROME.EXE"]));
            Assert.Empty(store.Load().Profiles[0].Apps);

            Assert.Equal(1, await cli.RunAsync(["route", "profile", "add", "club", "--node", "1.1.1.1"]));
            Assert.Equal(0, await cli.RunAsync(["route", "profile", "remove", "club"]));
            Assert.Null(store.Load().Active);
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    [Fact]
    public async Task Cli_RelayInitGeneratesPassword()
    {
        var dir = Path.Combine(Path.GetTempPath(), "tss-test-" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new RoutingConfigStore(Path.Combine(dir, "routing.json"));
            var cli = new RoutingCli(store, new StringWriter(), new StringWriter());
            Assert.Equal(0, await cli.RunAsync(["relay", "init", "--listen", "100.89.154.125", "--port", "1090"]));
            var r = store.Load().Relay;
            Assert.Equal(1090, r.Port);
            Assert.False(string.IsNullOrEmpty(r.Password));
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    [Fact]
    public void ParseConnectedClients_GroupsEstablishedByPeer()
    {
        const string netstat = """
            TCP    100.89.154.125:1081    100.82.188.11:1    ESTABLISHED
            TCP    100.89.154.125:1081    100.82.188.11:2    ESTABLISHED
            TCP    100.89.154.125:1081    100.105.87.52:3    TIME_WAIT
            TCP    100.89.154.125:1081    100.105.87.52:4    ESTABLISHED
            TCP    127.0.0.1:10809        127.0.0.1:9        ESTABLISHED
            """;
        var names = RoutingCli.ParseTailscaleNames("100.82.188.11  xy-mobdesk-r7  user  windows\n100.105.87.52  mks68i7rtx  user  windows\n");
        var clients = RoutingCli.ParseConnectedClients(netstat, "100.89.154.125", 1081, names);
        Assert.Equal(2, clients.Count);
        Assert.Equal("mks68i7rtx", clients[0].Name);
        Assert.Equal(1, clients[0].Connections);
        Assert.Equal("xy-mobdesk-r7", clients[1].Name);
        Assert.Equal(2, clients[1].Connections);
    }

    [Fact]
    public void BuildClient_EnabledExclusionGoesDirect()
    {
        var p = Profile();
        p.AllTraffic = true;
        p.Apps.Clear();
        p.Hosts.Clear();
        var root = JsonNode.Parse(SingBoxConfigBuilder.BuildClient(p, exclusions: [ExclusionPresets.DiscordPreset(true)]))!;
        var rules = root["route"]!["rules"]!.AsArray();
        Assert.Contains(rules, r => r!["process_name"]?.ToJsonString().Contains("Discord.exe") == true);
        Assert.Contains(rules, r => r!["port_range"]?.ToString() == "19294:19344");
    }

    [Fact]
    public void BuildClient_EnabledYouTubePresetRoutesDomainsAndRejectsQuic()
    {
        var p = Profile();
        p.AllTraffic = false;
        p.Apps.Clear();
        p.Hosts.Clear();

        var root = JsonNode.Parse(SingBoxConfigBuilder.BuildClient(p, presets: [RoutePresets.YouTubePreset(true)]))!;
        var rules = root["route"]!["rules"]!.AsArray();

        Assert.Contains(rules, r =>
            r!["outbound"]?.GetValue<string>() == "club" &&
            r["domain_suffix"]?.ToJsonString().Contains("youtube.com") == true &&
            r["domain_suffix"]?.ToJsonString().Contains("googlevideo.com") == true);

        Assert.Contains(rules, r =>
            r!["action"]?.GetValue<string>() == "reject" &&
            r["network"]?.GetValue<string>() == "udp" &&
            r["port"]?.GetValue<int>() == 443 &&
            r["domain_suffix"]?.ToJsonString().Contains("youtube.com") == true);

        Assert.NotNull(root["dns"]!["rules"]);
        Assert.Contains("youtube.com", root["dns"]!["rules"]![0]!["domain_suffix"]!.ToJsonString());
        Assert.Equal("direct", root["route"]!["final"]!.GetValue<string>());
    }

    [Fact]
    public void BuildClient_DisabledYouTubePresetIsIgnored()
    {
        var p = Profile();
        p.AllTraffic = false;
        p.Apps.Clear();
        p.Hosts.Clear();

        var root = JsonNode.Parse(SingBoxConfigBuilder.BuildClient(p, presets: [RoutePresets.YouTubePreset(false)]))!;
        var rules = root["route"]!["rules"]!.AsArray();

        Assert.DoesNotContain(rules, r => r!["outbound"]?.GetValue<string>() == "club");
        Assert.Null(root["dns"]!["rules"]);
    }

    [Fact]
    public async Task Cli_PresetCommandsAndConfig()
    {
        var dir = Path.Combine(Path.GetTempPath(), "tss-test-" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new RoutingConfigStore(Path.Combine(dir, "routing.json"));
            var o = new StringWriter();
            var e = new StringWriter();
            var cli = new RoutingCli(store, o, e);

            Assert.Equal(0, await cli.RunAsync(["route", "profile", "add", "xeon", "--node", "100.119.48.15"]));
            Assert.Equal(0, await cli.RunAsync(["route", "preset", "list"]));
            Assert.Contains("YouTube", o.ToString());

            Assert.Equal(0, await cli.RunAsync(["route", "preset", "on", "youtube"]));
            var cfg = store.Load();
            Assert.True(cfg.FindPreset("YouTube")!.Enabled);
            Assert.True(cfg.HasSelectiveRules(cfg.Profiles[0]));

            var cfgOut = new StringWriter();
            var cliCfg = new RoutingCli(store, cfgOut, new StringWriter());
            Assert.Equal(0, await cliCfg.RunAsync(["route", "config"]));
            Assert.Contains("youtube.com", cfgOut.ToString());
            Assert.Contains("googlevideo.com", cfgOut.ToString());

            Assert.Equal(0, await cli.RunAsync(["route", "preset", "off", "YouTube"]));
            Assert.False(store.Load().FindPreset("YouTube")!.Enabled);
            Assert.Equal(1, await cli.RunAsync(["route", "preset", "on", "unknown"]));
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    [Fact]
    public void ConfigStore_UpdatePreservesExternalEdits()
    {
        var dir = Path.Combine(Path.GetTempPath(), "tss-test-" + Guid.NewGuid().ToString("N"));
        try
        {
            var path = Path.Combine(dir, "routing.json");
            var guiStore = new RoutingConfigStore(path);
            var cliStore = new RoutingConfigStore(path);

            var initial = new RoutingConfig
            {
                Active = "xeon",
                Profiles = [new RouteProfile { Name = "xeon", Node = "100.119.48.15", AllTraffic = false }]
            };
            guiStore.Save(initial);

            // Внешний процесс (CLI) добавляет хост
            cliStore.Update(c => c.Find("xeon")!.Hosts.Add("youtube.com"));

            // GUI делает правку через Update — внешний хост не затирается
            var updated = guiStore.Update(c => c.Find("xeon")!.AllTraffic = true);
            Assert.Contains("youtube.com", updated.Find("xeon")!.Hosts);
            Assert.True(updated.Find("xeon")!.AllTraffic);
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    [Fact]
    public async Task ConfigWatcher_DetectsExternalChangeAndIgnoresSelfSave()
    {
        var dir = Path.Combine(Path.GetTempPath(), "tss-test-" + Guid.NewGuid().ToString("N"));
        try
        {
            var path = Path.Combine(dir, "routing.json");
            var store = new RoutingConfigStore(path);
            store.Save(new RoutingConfig { Active = "xeon" });

            using var watcher = new RoutingConfigWatcher(path, debounceMs: 50);
            var fired = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var fireCount = 0;
            watcher.ExternalChangeDetected += () =>
            {
                Interlocked.Increment(ref fireCount);
                fired.TrySetResult(true);
            };

            // Собственное сохранение + MarkSynced не должно триггерить событие
            store.Update(c => c.Active = "self");
            watcher.MarkSynced();
            await Task.Delay(150);
            Assert.Equal(0, fireCount);

            // Внешнее изменение без MarkSynced должно поднять событие
            var external = new RoutingConfigStore(path);
            external.Update(c => c.Active = "cli-edited");

            var completed = await Task.WhenAny(fired.Task, Task.Delay(3000));
            Assert.Same(fired.Task, completed);
            Assert.True(fireCount >= 1);
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    [Theory]
    [InlineData(true, true, System.Windows.WindowState.Normal, true, true)]
    [InlineData(true, true, System.Windows.WindowState.Maximized, true, true)]
    [InlineData(false, true, System.Windows.WindowState.Normal, true, false)]
    [InlineData(true, false, System.Windows.WindowState.Normal, true, false)]
    [InlineData(true, true, System.Windows.WindowState.Minimized, true, false)]
    [InlineData(true, true, System.Windows.WindowState.Normal, false, false)]
    public void ShouldRunRelayAutoRefresh_ChecksVisibilityWindowStateAndActiveTab(
        bool initialized,
        bool isVisible,
        System.Windows.WindowState windowState,
        bool isRelayTabActive,
        bool expected)
    {
        Assert.Equal(expected, TailscaleSwitcher.MainWindow.ShouldRunRelayAutoRefresh(initialized, isVisible, windowState, isRelayTabActive));
    }

    [Fact]
    public void FormatRelayListenSummary_AndClientItems_FormatExpectedStrings()
    {
        var listenSummary = TailscaleSwitcher.MainWindow.FormatRelayListenSummary(
            "100.119.48.15",
            new RelaySettings { Port = 1081, Upstream = "127.0.0.1:10809" });
        Assert.Equal("Слушает: 100.119.48.15:1081, апстрим: 127.0.0.1:10809", listenSummary);

        var directSummary = TailscaleSwitcher.MainWindow.FormatRelayListenSummary(
            null,
            new RelaySettings { Port = 1081, Upstream = "  " });
        Assert.Equal("Слушает: ?:1081, апстрим: direct", directSummary);

        var items = TailscaleSwitcher.MainWindow.FormatRelayClientItems([
            new RoutingCli.RelayClient("100.105.87.52", "mks68i7rtx", 84)
        ]);
        Assert.Equal(["mks68i7rtx  —  100.105.87.52   ·   84 соед."], items);
    }

    [Fact]
    public void SyncItems_UpdatesInPlaceWithoutMutatingUnchangedElements()
    {
        var list = new System.Collections.ArrayList();

        Assert.True(TailscaleSwitcher.MainWindow.SyncItems(list, ["a", "b"]));
        Assert.Equal(["a", "b"], list.Cast<string>().ToArray());

        Assert.False(TailscaleSwitcher.MainWindow.SyncItems(list, ["a", "b"]));

        Assert.True(TailscaleSwitcher.MainWindow.SyncItems(list, ["a", "b2", "c"]));
        Assert.Equal(["a", "b2", "c"], list.Cast<string>().ToArray());

        Assert.True(TailscaleSwitcher.MainWindow.SyncItems(list, ["a"]));
        Assert.Equal(["a"], list.Cast<string>().ToArray());

        Assert.True(TailscaleSwitcher.MainWindow.SyncItems(list, []));
        Assert.Empty(list);
    }
}
