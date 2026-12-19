using System.Net.NetworkInformation;
using TailscaleSwitcher.Routing;
using TailscaleSwitcher.Services;
using Xunit;

namespace TailscaleSwitcher.Tests;

public class NetworkSpeedMonitorTests
{
    private static InterfaceTrafficSnapshot Nic(
        string id,
        string name,
        string desc,
        NetworkInterfaceType type,
        bool gw,
        long rx = 0,
        long tx = 0) =>
        new(id, name, desc, type, gw, rx, tx);

    [Fact]
    public void SelectTargetInterface_PrioritizesTunnelsThenTailscaleThenPrimaryPhysical()
    {
        var ethernet = Nic("eth", "Ethernet", "Realtek PCIe", NetworkInterfaceType.Ethernet, true, 1000, 500);
        var hyperV = Nic("hv", "vEthernet (Default Switch)", "Hyper-V Virtual Ethernet Adapter", NetworkInterfaceType.Ethernet, false, 0, 100);
        var tailscale = Nic("ts", "Tailscale", "Tailscale Tunnel", (NetworkInterfaceType)53, false, 500, 200);
        var routeTun = Nic("rt", SingBoxConfigBuilder.TunInterfaceName, "sing-tun Tunnel", (NetworkInterfaceType)53, false, 200, 100);
        var phoneTun = Nic("pt", SingBoxConfigBuilder.PhoneTunInterfaceName, "sing-tun Tunnel", (NetworkInterfaceType)53, false, 100, 50);

        // Phone TUN wins over everything
        Assert.Equal("pt", NetworkSpeedMonitor.SelectTargetInterface([ethernet, hyperV, tailscale, routeTun, phoneTun], preferTailscale: true)?.Id);

        // Route TUN wins when Phone TUN is absent
        Assert.Equal("rt", NetworkSpeedMonitor.SelectTargetInterface([ethernet, hyperV, tailscale, routeTun], preferTailscale: false)?.Id);

        // Tailscale wins when preferTailscale is true
        Assert.Equal("ts", NetworkSpeedMonitor.SelectTargetInterface([ethernet, hyperV, tailscale], preferTailscale: true)?.Id);

        // Primary physical wins over Tailscale and Hyper-V when direct output
        Assert.Equal("eth", NetworkSpeedMonitor.SelectTargetInterface([hyperV, tailscale, ethernet], preferTailscale: false)?.Id);
    }

    [Fact]
    public void Sample_ComputesBitsPerSecAndResetsWithoutSpikeOnSwitch()
    {
        long now = 1000;
        var current = new[]
        {
            Nic("eth", "Ethernet", "Realtek PCIe", NetworkInterfaceType.Ethernet, true, rx: 1_000_000, tx: 500_000)
        };

        var monitor = new NetworkSpeedMonitor(
            () => current,
            () => now,
            tickFrequency: 1000);

        // Initial baseline -> 0
        var first = monitor.Sample(preferTailscale: false);
        Assert.NotNull(first);
        Assert.Equal("Ethernet", first.Value.InterfaceName);
        Assert.Equal(0, first.Value.DownloadBitsPerSec);
        Assert.Equal(0, first.Value.UploadBitsPerSec);

        // +1s: +2_500_000 bytes rx (20 Mbit/s), +125_000 bytes tx (1 Mbit/s)
        now = 2000;
        current[0] = Nic("eth", "Ethernet", "Realtek PCIe", NetworkInterfaceType.Ethernet, true, rx: 3_500_000, tx: 625_000);
        var second = monitor.Sample(preferTailscale: false);
        Assert.NotNull(second);
        Assert.Equal(20_000_000, second.Value.DownloadBitsPerSec, precision: 3);
        Assert.Equal(1_000_000, second.Value.UploadBitsPerSec, precision: 3);

        // Switch adapter -> baseline reset, no bogus spike
        now = 3000;
        current =
        [
            Nic("rt", SingBoxConfigBuilder.TunInterfaceName, "sing-tun Tunnel", (NetworkInterfaceType)53, false, rx: 99_000_000, tx: 88_000_000)
        ];
        var switched = monitor.Sample(preferTailscale: false);
        Assert.NotNull(switched);
        Assert.Equal(SingBoxConfigBuilder.TunInterfaceName, switched.Value.InterfaceName);
        Assert.Equal(0, switched.Value.DownloadBitsPerSec);
        Assert.Equal(0, switched.Value.UploadBitsPerSec);
    }

    [Fact]
    public void FormattingAndLifecycleHelpers_ReturnExpectedText()
    {
        Assert.Equal("0 Кбит/с", NetworkSpeedMonitor.FormatBitsPerSec(0));
        Assert.Equal("450 Кбит/с", NetworkSpeedMonitor.FormatBitsPerSec(450_000));
        Assert.Equal("12.5 Мбит/с", NetworkSpeedMonitor.FormatBitsPerSec(12_500_000));
        Assert.Equal("1.25 Гбит/с", NetworkSpeedMonitor.FormatBitsPerSec(1_250_000_000));

        var sample = new SpeedSample("TSS-route", 15_200_000, 800_000);
        Assert.Equal("↓ 15.2 Мбит/с  ↑ 800 Кбит/с", NetworkSpeedMonitor.FormatPillText(sample));
        Assert.Contains("Адаптер: TSS-route", NetworkSpeedMonitor.FormatTooltip(sample));
        Assert.Equal("↓ —  ↑ —", NetworkSpeedMonitor.FormatPillText(null));

        Assert.True(MainWindow.ShouldRunSpeedMonitor(true, true, System.Windows.WindowState.Normal));
        Assert.False(MainWindow.ShouldRunSpeedMonitor(true, false, System.Windows.WindowState.Normal));
        Assert.False(MainWindow.ShouldRunSpeedMonitor(true, true, System.Windows.WindowState.Minimized));
    }
}
