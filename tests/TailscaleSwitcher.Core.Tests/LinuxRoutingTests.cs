using System.Text.Json.Nodes;
using TailscaleSwitcher.Routing;
using Xunit;

namespace TailscaleSwitcher.Tests;

public class LinuxRoutingTests
{
    [Theory]
    [InlineData("0.0.0.0", "direct", "test")]
    [InlineData("192.168.1.1", "direct", "test")]
    [InlineData("100.80.1.1", "direct", "")]
    [InlineData("100.80.1.1", "https://bad:9000", "test")]
    [InlineData("100.80.1.1", "bad", "test")]
    public void RefuseExposedOrMisconfiguredRelay(string listen, string upstream, string password)
    {
        var settings = Both();
        settings.ClientProfile = null;
        settings.Routing.Relay.Listen = listen;
        settings.Routing.Relay.Upstream = upstream;
        settings.Routing.Relay.Password = password;
        Assert.Throws<InvalidDataException>(() => settings.Build());
    }

    [Fact]
    public void BadClientRulesCannotSilentlyBecomeDirect()
    {
        var settings = Both();
        var profile = settings.Routing.Profiles[0];
        profile.AllTraffic = false;
        profile.Hosts = ["bad!"];
        Assert.Throws<InvalidDataException>(() => settings.Build());
        profile.Hosts = ["example.org"];
        profile.Node = settings.Routing.Relay.Listen;
        Assert.Throws<InvalidDataException>(() => settings.Build());
    }

    [Fact]
    public void SelectiveClientOnlyKeepsAppAndHostRules()
    {
        var settings = Both();
        settings.RelayEnabled = false;
        var profile = settings.Routing.Profiles[0];
        profile.AllTraffic = false;
        profile.Apps = ["/usr/bin/curl", "firefox"];
        profile.Hosts = ["example.org"];
        var root = settings.Build();
        var rules = root["route"]!["rules"]!.ToJsonString();
        Assert.Contains("/usr/bin/curl", rules);
        Assert.Contains("firefox", rules);
        Assert.Contains("example.org", rules);
        Assert.Single(root["inbounds"]!.AsArray());
        Assert.Equal("direct", (string?)root["route"]!["final"]);
    }

    private static LinuxSettings Both() => new()
    {
        ClientProfile = "work", RelayEnabled = true,
        Routing = new()
        {
            Profiles = [new() { Name = "work", Node = "100.80.1.2", Username = "a", Password = "client-test", AllTraffic = true }],
            Relay = new() { Listen = "100.80.1.1", Password = "relay-test", Upstream = "direct" }
        }
    };

    [Theory]
    [InlineData("direct", "direct")]
    [InlineData("http://127.0.0.1:10809", "upstream")]
    [InlineData("socks5://127.0.0.1:10808", "upstream")]
    public void RelayIsRoutedBeforeLocalCatchAll(string upstream, string expected)
    {
        var settings = Both();
        settings.Routing.Relay.Upstream = upstream;
        var root = settings.Build();
        var rules = root["route"]!["rules"]!.AsArray();
        Assert.Equal("relay-in", rules[0]!["inbound"]!.GetValue<string>());
        Assert.Equal(expected, rules[0]!["outbound"]!.GetValue<string>());
        Assert.Equal("club", root["route"]!["final"]!.GetValue<string>());
        var client = root["outbounds"]!.AsArray().Single(o => (string?)o!["tag"] == "club");
        Assert.Equal("tailscale0", (string?)client!["bind_interface"]);
        Assert.Contains("tailscaled", rules.ToJsonString());
        Assert.DoesNotContain(".exe", rules.ToJsonString());
        Assert.Equal(2, root["inbounds"]!.AsArray().Count);
    }
}
