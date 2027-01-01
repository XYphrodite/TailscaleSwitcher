using TailscaleSwitcher.Services;
using Xunit;

namespace TailscaleSwitcher.Tests;

public class TailnetTests
{
    [Fact]
    public void ListOnlyExitNodesAndDistinguishTheActiveOne()
    {
        var snapshot = Tailnet.Parse("""
            {"BackendState":"Running", "TailscaleIPs":["100.80.1.1"], "Peer":{
              "one":{"HostName":"desk","TailscaleIPs":["100.80.1.2"],"Online":true},
              "two":{"HostName":"gw","TailscaleIPs":["fd7a::2","100.80.1.3"],"Online":true,"ExitNodeOption":true},
              "three":{"HostName":"old","TailscaleIPs":["100.80.1.4"],"ExitNode":true,"Online":false}
            }}
            """);
        Assert.Equal("100.80.1.1", snapshot.Ip);
        Assert.Equal(2, snapshot.Nodes.Count);
        Assert.Contains(snapshot.Nodes, n => n.Ip == "100.80.1.3" && !n.Active && n.Online);
        Assert.Contains(snapshot.Nodes, n => n.Host == "old" && n.Active && !n.Online);
    }

    [Theory]
    [InlineData("100.80.1.2 --reset")]
    [InlineData("127.0.0.1")]
    [InlineData("")]
    public void InvalidExitTargetsAreRejectedBeforeRunningTailscale(string ip) =>
        Assert.Throws<ArgumentException>(() => Tailnet.ExitArgs(ip));

    [Fact]
    public void OffDoesNotResetUnrelatedPreferences() =>
        Assert.Equal(["set", "--exit-node="], Tailnet.ExitArgs("off"));
}
