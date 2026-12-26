using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using PhoneLink.Windows.Config;
using PhoneLink.Windows.Services;

namespace PhoneLink.Windows.Network;

public sealed class DiscoveryService : IDisposable
{
    private readonly AppSettings _settings;
    private UdpClient? _udp;
    private CancellationTokenSource? _cts;
    private Task? _loopTask;

    public DiscoveryService(AppSettings settings)
    {
        _settings = settings;
    }

    public void Start()
    {
        if (_cts is not null) return;
        _cts = new CancellationTokenSource();
        try
        {
            _udp = new UdpClient();
            _udp.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
            _udp.Client.Bind(new IPEndPoint(IPAddress.Any, _settings.DiscoveryPort));
            _udp.EnableBroadcast = true;
            _loopTask = Task.Run(() => RunLoopAsync(_cts.Token));
        }
        catch
        {
            // Non-fatal if discovery port is busy; direct IP / WAN still works
        }
    }

    private async Task RunLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested && _udp is not null)
        {
            try
            {
                var result = await _udp.ReceiveAsync(ct);
                string text = Encoding.UTF8.GetString(result.Buffer);
                using var doc = JsonDocument.Parse(text);
                if (!doc.RootElement.TryGetProperty("magic", out var magic) ||
                    magic.GetString() != "PHONELINK_DISCOVER")
                {
                    continue;
                }

                var reply = new
                {
                    magic = "PHONELINK_HOST",
                    v = 1,
                    pcName = _settings.PcName,
                    tcpPort = _settings.TcpPort,
                    hostId = _settings.HostId,
                    appVersion = GitHubUpdateService.CurrentVersion
                };
                byte[] replyBytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(reply));
                await _udp.SendAsync(replyBytes, replyBytes.Length, result.RemoteEndPoint);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch
            {
                // Ignore malformed packets
            }
        }
    }

    public static List<string> GetLocalLanAddresses()
    {
        var list = new List<string>();
        foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (ni.OperationalStatus != OperationalStatus.Up) continue;
            if (ni.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel) continue;
            string desc = (ni.Description + " " + ni.Name).ToLowerInvariant();
            if (desc.Contains("virtual") || desc.Contains("hyper-v") || desc.Contains("vethernet") || desc.Contains("wsl") || desc.Contains("radmin"))
                continue;

            foreach (var ua in ni.GetIPProperties().UnicastAddresses)
            {
                if (ua.Address.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(ua.Address))
                {
                    list.Add(ua.Address.ToString());
                }
            }
        }
        return list.OrderByDescending(ip => ip.StartsWith("192.168.")).ThenByDescending(ip => ip.StartsWith("10.")).ToList();
    }

    public void Dispose()
    {
        _cts?.Cancel();
        try { _udp?.Close(); } catch { }
        _udp?.Dispose();
        _cts?.Dispose();
        _cts = null;
    }
}
