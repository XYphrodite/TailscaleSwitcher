using System.Diagnostics;
using System.Globalization;
using System.Net.NetworkInformation;
using TailscaleSwitcher.Routing;

namespace TailscaleSwitcher.Services;

public readonly record struct InterfaceTrafficSnapshot(
    string Id,
    string Name,
    string Description,
    NetworkInterfaceType Type,
    bool HasGateway,
    long BytesReceived,
    long BytesSent);

public readonly record struct SpeedSample(
    string InterfaceName,
    double DownloadBitsPerSec,
    double UploadBitsPerSec);

/// <summary>Измеряет живую скорость приёма и отдачи по активному туннелю или основному сетевому адаптеру.</summary>
internal sealed class NetworkSpeedMonitor
{
    private static readonly string[] VirtualAdapterHints =
    [
        "vEthernet",
        "Hyper-V",
        "VMware",
        "VirtualBox",
        "TAP-Windows",
        "Wintun",
        "sing-tun",
        "Tailscale",
        "happ-default-tun"
    ];

    private readonly Func<IReadOnlyList<InterfaceTrafficSnapshot>> _snapshotProvider;
    private readonly Func<long> _timestampProvider;
    private readonly double _tickFrequency;

    private string? _lastInterfaceId;
    private long _lastRxBytes;
    private long _lastTxBytes;
    private long _lastTimestamp;

    public NetworkSpeedMonitor(
        Func<IReadOnlyList<InterfaceTrafficSnapshot>>? snapshotProvider = null,
        Func<long>? timestampProvider = null,
        double? tickFrequency = null)
    {
        _snapshotProvider = snapshotProvider ?? CaptureSnapshots;
        _timestampProvider = timestampProvider ?? Stopwatch.GetTimestamp;
        _tickFrequency = tickFrequency ?? Stopwatch.Frequency;
    }

    public SpeedSample? Sample(bool preferTailscale)
    {
        var snapshots = _snapshotProvider();
        var target = SelectTargetInterface(snapshots, preferTailscale);
        if (target == null)
        {
            Reset();
            return null;
        }

        var now = _timestampProvider();
        var t = target.Value;

        if (!string.Equals(t.Id, _lastInterfaceId, StringComparison.Ordinal) ||
            _lastTimestamp <= 0 ||
            now <= _lastTimestamp ||
            t.BytesReceived < _lastRxBytes ||
            t.BytesSent < _lastTxBytes)
        {
            _lastInterfaceId = t.Id;
            _lastRxBytes = t.BytesReceived;
            _lastTxBytes = t.BytesSent;
            _lastTimestamp = now;
            return new SpeedSample(t.Name, 0, 0);
        }

        var elapsedSeconds = (now - _lastTimestamp) / _tickFrequency;
        var downBps = elapsedSeconds > 0 ? Math.Max(0, (t.BytesReceived - _lastRxBytes) * 8.0 / elapsedSeconds) : 0;
        var upBps = elapsedSeconds > 0 ? Math.Max(0, (t.BytesSent - _lastTxBytes) * 8.0 / elapsedSeconds) : 0;

        _lastRxBytes = t.BytesReceived;
        _lastTxBytes = t.BytesSent;
        _lastTimestamp = now;

        return new SpeedSample(t.Name, downBps, upBps);
    }

    public void Reset()
    {
        _lastInterfaceId = null;
        _lastRxBytes = 0;
        _lastTxBytes = 0;
        _lastTimestamp = 0;
    }

    internal static InterfaceTrafficSnapshot? SelectTargetInterface(
        IReadOnlyList<InterfaceTrafficSnapshot> candidates,
        bool preferTailscale)
    {
        if (candidates.Count == 0) return null;

        var phoneTun = FindByName(candidates, SingBoxConfigBuilder.PhoneTunInterfaceName);
        if (phoneTun != null) return phoneTun;

        var routeTun = FindByName(candidates, SingBoxConfigBuilder.TunInterfaceName);
        if (routeTun != null) return routeTun;

        var tailscale = FindTailscale(candidates);
        if (preferTailscale && tailscale != null) return tailscale;

        var primary = candidates
            .Where(c => !IsVirtualOrTunnel(c))
            .OrderByDescending(c => c.HasGateway)
            .ThenByDescending(c => c.BytesReceived + c.BytesSent)
            .Cast<InterfaceTrafficSnapshot?>()
            .FirstOrDefault();

        if (primary != null) return primary;
        if (tailscale != null) return tailscale;

        return candidates
            .Where(c => c.Type != NetworkInterfaceType.Loopback)
            .Cast<InterfaceTrafficSnapshot?>()
            .FirstOrDefault();
    }

    internal static string FormatBitsPerSec(double bitsPerSec)
    {
        if (!double.IsFinite(bitsPerSec) || bitsPerSec <= 0)
            return "0 Кбит/с";

        if (bitsPerSec < 1_000_000.0)
            return string.Create(CultureInfo.InvariantCulture, $"{Math.Round(bitsPerSec / 1_000.0):0} Кбит/с");

        if (bitsPerSec < 1_000_000_000.0)
            return string.Create(CultureInfo.InvariantCulture, $"{bitsPerSec / 1_000_000.0:0.0} Мбит/с");

        return string.Create(CultureInfo.InvariantCulture, $"{bitsPerSec / 1_000_000_000.0:0.00} Гбит/с");
    }

    internal static string FormatPillText(SpeedSample? sample) =>
        sample is { } s
            ? $"↓ {FormatBitsPerSec(s.DownloadBitsPerSec)}  ↑ {FormatBitsPerSec(s.UploadBitsPerSec)}"
            : "↓ —  ↑ —";

    internal static string FormatTooltip(SpeedSample? sample) =>
        sample is { } s
            ? $"Адаптер: {s.InterfaceName}\nПриём: {FormatBitsPerSec(s.DownloadBitsPerSec)}\nОтдача: {FormatBitsPerSec(s.UploadBitsPerSec)}"
            : "Скорость приёма и отдачи";

    private static InterfaceTrafficSnapshot? FindByName(IReadOnlyList<InterfaceTrafficSnapshot> candidates, string name)
    {
        foreach (var c in candidates)
        {
            if (string.Equals(c.Name, name, StringComparison.OrdinalIgnoreCase))
                return c;
        }
        return null;
    }

    private static InterfaceTrafficSnapshot? FindTailscale(IReadOnlyList<InterfaceTrafficSnapshot> candidates)
    {
        foreach (var c in candidates)
        {
            if (string.Equals(c.Name, "Tailscale", StringComparison.OrdinalIgnoreCase) ||
                c.Description.Contains("Tailscale", StringComparison.OrdinalIgnoreCase))
                return c;
        }
        return null;
    }

    private static bool IsVirtualOrTunnel(InterfaceTrafficSnapshot c)
    {
        if (c.Type is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel or (NetworkInterfaceType)53)
            return true;

        foreach (var hint in VirtualAdapterHints)
        {
            if (c.Name.Contains(hint, StringComparison.OrdinalIgnoreCase) ||
                c.Description.Contains(hint, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    private static IReadOnlyList<InterfaceTrafficSnapshot> CaptureSnapshots()
    {
        var list = new List<InterfaceTrafficSnapshot>();
        foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (ni.OperationalStatus != OperationalStatus.Up ||
                ni.NetworkInterfaceType == NetworkInterfaceType.Loopback)
                continue;

            try
            {
                var stats = ni.GetIPStatistics();
                var hasGw = ni.GetIPProperties().GatewayAddresses.Any(g => g.Address != null);
                list.Add(new InterfaceTrafficSnapshot(
                    ni.Id,
                    ni.Name,
                    ni.Description,
                    ni.NetworkInterfaceType,
                    hasGw,
                    stats.BytesReceived,
                    stats.BytesSent));
            }
            catch
            {
                // Адаптер мог отключиться в момент опроса.
            }
        }
        return list;
    }
}
