using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using SoundTether.Server.Protocol;

namespace SoundTether.Server.Net;

/// <summary>Отвечает на широковещательные запросы обнаружения (UDP, порт DiscoveryPort).</summary>
public sealed class Discovery : IDisposable
{
    readonly AppSettings _s;
    Socket? _sock;
    Thread? _thread;

    public Discovery(AppSettings s) => _s = s;

    public void Start()
    {
        _sock = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        _sock.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
        _sock.EnableBroadcast = true;
        const int SIO_UDP_CONNRESET = -1744830452;
        try { _sock.IOControl(SIO_UDP_CONNRESET, new byte[] { 0 }, null); } catch { }
        _sock.Bind(new IPEndPoint(IPAddress.Any, _s.DiscoveryPort));
        _thread = new Thread(Loop) { IsBackground = true, Name = "SoundTether discovery" };
        _thread.Start();
    }

    void Loop()
    {
        var sock = _sock!;
        var buf = new byte[512];
        EndPoint from = new IPEndPoint(IPAddress.Any, 0);
        while (true)
        {
            int n;
            try { n = sock.ReceiveFrom(buf, ref from); }
            catch (SocketException) { if (_sock == null) break; continue; }
            catch { break; }
            string req = Encoding.ASCII.GetString(buf, 0, n).Trim();
            if (!req.StartsWith("SOUNDTETHER_DISCOVER", StringComparison.Ordinal)) continue;
            var reply = new JsonObject
            {
                ["t"] = "server", ["proto"] = Proto.Version, ["name"] = _s.EffectiveName, ["id"] = _s.ServerId,
                ["port"] = _s.Port, ["modes"] = new JsonArray("speaker", "mic"),
            };
            try { sock.SendTo(Encoding.UTF8.GetBytes(reply.ToJsonString()), from); } catch { }
        }
    }

    public void Dispose()
    {
        var s = _sock;
        _sock = null;
        try { s?.Close(); } catch { }
        _thread?.Join(500);
    }
}

public static class NetUtil
{
    /// <summary>IPv4-адреса компьютера в локальных сетях (сначала интерфейсы со шлюзом).</summary>
    public static List<IPAddress> LocalAddresses()
    {
        var res = new List<(IPAddress ip, int prio)>();
        try
        {
            foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.OperationalStatus != OperationalStatus.Up) continue;
                if (ni.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel) continue;
                var props = ni.GetIPProperties();
                bool gw = props.GatewayAddresses.Any(g => g.Address.AddressFamily == AddressFamily.InterNetwork && !g.Address.Equals(IPAddress.Any));
                string d = (ni.Description + " " + ni.Name).ToLowerInvariant();
                bool virt = d.Contains("virtual") || d.Contains("vmware") || d.Contains("hyper-v") || d.Contains("vethernet") || d.Contains("wsl") || d.Contains("tap");
                foreach (var ua in props.UnicastAddresses)
                {
                    if (ua.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                    var b = ua.Address.GetAddressBytes();
                    if (b[0] == 169 && b[1] == 254) continue;
                    res.Add((ua.Address, (gw ? 0 : 2) + (virt ? 1 : 0)));
                }
            }
        }
        catch { }
        return res.OrderBy(r => r.prio).Select(r => r.ip).Distinct().ToList();
    }
}
