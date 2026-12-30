using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using CarWashMonitor.Models;

namespace CarWashMonitor.Services;

/// <summary>
/// Scans the local Wi-Fi/LAN /24 subnet to help users quickly find their CCTV cameras' IP addresses.
/// </summary>
public sealed class NetworkScanner
{
    private static readonly int[] CctvPorts = [554, 8554, 6036, 8000, 37777, 8899, 80, 8080];

    public async Task<(string Subnet, List<DiscoveredDeviceDto> Devices)> ScanLocalSubnetAsync(CancellationToken ct)
    {
        var localIp = GetPrimaryLanIp();
        if (localIp == null) return ("unknown", []);

        var octets = localIp.GetAddressBytes();
        var prefix = $"{octets[0]}.{octets[1]}.{octets[2]}";

        var found = new List<DiscoveredDeviceDto>();
        var gate = new SemaphoreSlim(48);
        var lockObj = new object();

        var tasks = Enumerable.Range(1, 254).Select(async host =>
        {
            await gate.WaitAsync(ct);
            try
            {
                var ip = $"{prefix}.{host}";
                var openPorts = new List<int>();
                foreach (var port in CctvPorts)
                {
                    if (await IsPortOpenAsync(ip, port, 260, ct))
                        openPorts.Add(port);
                }

                if (openPorts.Count > 0)
                {
                    var hasRtsp = openPorts.Contains(554) || openPorts.Contains(8554);
                    var (hint, suggested) = GuessBrand(ip, openPorts);
                    lock (lockObj)
                    {
                        found.Add(new DiscoveredDeviceDto
                        {
                            Ip = ip,
                            OpenPorts = openPorts,
                            Hint = hint,
                            HasRtsp = hasRtsp,
                            SuggestedRtspUrl = suggested
                        });
                    }
                }
            }
            catch
            {
                // Ignore host timeouts
            }
            finally
            {
                gate.Release();
            }
        });

        await Task.WhenAll(tasks);

        var ordered = found
            .OrderByDescending(d => d.HasRtsp)
            .ThenByDescending(d => d.OpenPorts.Contains(6036) || d.OpenPorts.Contains(8000) || d.OpenPorts.Contains(37777) || d.OpenPorts.Contains(8899))
            .ThenBy(d => d.Ip)
            .ToList();

        return ($"{prefix}.0/24", ordered);
    }

    public static List<string> GetLocalLanAddresses()
    {
        var list = new List<string>();
        foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (ni.OperationalStatus != OperationalStatus.Up) continue;
            if (ni.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel) continue;
            foreach (var addr in ni.GetIPProperties().UnicastAddresses)
            {
                if (addr.Address.AddressFamily == AddressFamily.InterNetwork &&
                    !IPAddress.IsLoopback(addr.Address) &&
                    !addr.Address.ToString().StartsWith("169.254."))
                {
                    list.Add(addr.Address.ToString());
                }
            }
        }
        return list.Distinct().ToList();
    }

    private static IPAddress? GetPrimaryLanIp()
    {
        var ipStr = GetLocalLanAddresses().FirstOrDefault();
        return ipStr != null ? IPAddress.Parse(ipStr) : null;
    }

    private static async Task<bool> IsPortOpenAsync(string host, int port, int timeoutMs, CancellationToken ct)
    {
        try
        {
            using var tcp = new TcpClient();
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
            linked.CancelAfter(timeoutMs);
            await tcp.ConnectAsync(host, port, linked.Token);
            return tcp.Connected;
        }
        catch
        {
            return false;
        }
    }

    private static (string hint, string rtsp) GuessBrand(string ip, List<int> ports)
    {
        if (ports.Contains(6036))
            return ("TVT / Secureye / Provision DVR (likely)", $"rtsp://USER:PASSWORD@{ip}:554/chID=1&streamType=main");
        if (ports.Contains(8000))
            return ("Hikvision / EZVIZ Camera or NVR (likely)", $"rtsp://USER:PASSWORD@{ip}:554/Streaming/Channels/101");
        if (ports.Contains(37777))
            return ("Dahua / CP Plus Camera or DVR (likely)", $"rtsp://USER:PASSWORD@{ip}:554/cam/realmonitor?channel=1&subtype=0");
        if (ports.Contains(8899) && ports.Contains(554))
            return ("ONVIF IP Camera", $"rtsp://USER:PASSWORD@{ip}:554/stream1");
        if (ports.Contains(554))
            return ("RTSP Camera / DVR / NVR", $"rtsp://USER:PASSWORD@{ip}:554/stream1");
        if (ports.Contains(8554))
            return ("RTSP Stream (8554)", $"rtsp://{ip}:8554/live");
        return ("Web Device (check if camera)", $"rtsp://USER:PASSWORD@{ip}:554/stream1");
    }
}
