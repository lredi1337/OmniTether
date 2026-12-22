using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using CamTether.Server.Net;
using OmniTether.Link;

/// <summary>Телефон для тестов: вторая, независимая от сервера сторона протокола OmniLink.</summary>
sealed class TestPhone : IDisposable
{
    public readonly int Port;
    public readonly string Id;
    public string? Token;
    public string Sid = "", Sas = "";
    TcpClient _tcp = new();
    NetworkStream _s = null!;
    FrameCipher? _tx, _rx;
    public byte[] Chan = Array.Empty<byte>();
    public byte[] LastAttach = Array.Empty<byte>();

    public TestPhone(int port, string id, string? token = null) { Port = port; Id = id; Token = token; }

    static async Task<(byte kind, byte[] head, byte[] data)> Frame(Stream s, int ms)
    {
        using var t = new CancellationTokenSource(ms);
        var h = new byte[3];
        await s.ReadExactlyAsync(h, t.Token);
        var d = new byte[BinaryPrimitives.ReadUInt16BigEndian(h.AsSpan(1))];
        await s.ReadExactlyAsync(d, t.Token);
        return (h[0], h, d);
    }

    static JsonObject Parse(byte[] b) => (JsonObject)JsonNode.Parse(Encoding.UTF8.GetString(b))!;

    /// <summary>Рукопожатие. Возвращает ответ сервера: welcome, pending или error.</summary>
    public async Task<JsonObject> Connect(string mode, string? psk, bool badCommit = false, Func<Task>? beforeAuth = null)
    {
        // отвергнутые соединения закрываются через 0,3 с, а сервер держит не больше двух непроверенных с одного адреса
        await Task.Delay(400);
        _tcp.Connect(IPAddress.Loopback, Port);
        _tcp.NoDelay = true;
        _s = _tcp.GetStream();
        using var key = new EcdhKey();
        var nc = Handshake.Random(32);
        var hello = Proto.Json(new JsonObject { ["t"] = "hello", ["proto"] = 1, ["app"] = "test", ["ver"] = "1", ["device"] = "Тест", ["id"] = Id,
            ["commit"] = Proto.B64(badCommit ? Handshake.Random(32) : Handshake.Commit(key.Public, nc)) });
        _s.Write(Proto.MakeFrame(1, hello));
        var (_, _, ch) = await Frame(_s, 3000);
        var c = Parse(ch);
        if ((string?)c["t"] != "challenge") return c;
        var dh = key.Agree(Convert.FromBase64String((string)c["epk"]!));
        var k = LinkCrypto.Derive(dh, mode, psk, Handshake.Transcript(hello, ch, key.Public, nc));
        Sas = k.Sas; Chan = k.Chan;
        if (beforeAuth != null) await beforeAuth();
        _s.Write(Proto.MakeJsonFrame(new JsonObject { ["t"] = "auth", ["mode"] = mode, ["epk"] = Proto.B64(key.Public), ["nc"] = Proto.B64(nc), ["proof"] = Proto.B64(k.Proof) }));
        _tx = new FrameCipher(k.C2S); _rx = new FrameCipher(k.S2C);
        return await Read();
    }

    public async Task<JsonObject> Read(int ms = 3000)
    {
        while (true)
        {
            var (kind, h, d) = await Frame(_s, ms);
            if (kind == 3) { if (!_rx!.TryOpen(h, d, out _, out d)) throw new Exception("сервер прислал неподлинный кадр"); }
            var o = Parse(d);
            if ((string?)o["t"] == "welcome") { Sid = (string)o["sid"]!; Token = (string?)o["token"] ?? Token; }
            if ((string?)o["t"] != "pong") return o;
        }
    }

    public void Send(JsonObject o) => _s.Write(_tx!.Seal(1, Proto.Json(o)));
    public void SendRaw(byte[] b) => _s.Write(b);

    public async Task<(TestChannel? ch, string? error)> Attach(string name, string? sid = null, byte[]? chan = null, byte[]? replay = null)
    {
        var tcp = new TcpClient();
        tcp.Connect(IPAddress.Loopback, Port);
        tcp.NoDelay = true;
        var s = tcp.GetStream();
        sid ??= Sid; chan ??= Chan;
        var nc = Handshake.Random(16);
        string ncs = Proto.B64(nc);
        LastAttach = replay ?? Proto.MakeJsonFrame(new JsonObject { ["t"] = "attach", ["sid"] = sid, ["ch"] = name, ["nc"] = ncs,
            ["mac"] = Proto.B64(HMACSHA256.HashData(chan, Encoding.UTF8.GetBytes($"attach\n{sid}\n{name}\n{ncs}"))) });
        s.Write(LastAttach);
        var r = Parse((await Frame(s, 3000)).data);
        if ((string?)r["t"] == "error") { tcp.Close(); return (null, (string?)r["code"]); }
        uint cid = (uint)(long)r["cid"]!.GetValue<long>();
        string nss = (string)r["ns"]!;
        var mac = HMACSHA256.HashData(chan, Encoding.UTF8.GetBytes($"attached\n{sid}\n{name}\n{ncs}\n{nss}\n{cid}"));
        if (replay == null && Proto.B64(mac) != (string?)r["mac"]) throw new Exception("подпись attached не сошлась");
        var k = LinkCrypto.DeriveChannel(chan, name, nc, Convert.FromBase64String(nss));
        return (new TestChannel(tcp, Port, cid, k), null);
    }

    public bool ClosedByServer(int ms = 2000)
    {
        try { _s.ReadTimeout = ms; while (_s.Read(new byte[4096]) > 0) { } return true; }
        catch (IOException ex) when (ex.InnerException is SocketException { SocketErrorCode: SocketError.TimedOut }) { return false; }
        catch { return true; }
    }

    public void Dispose() { try { _tcp.Close(); } catch { } }
}

sealed class TestChannel : IDisposable
{
    readonly TcpClient _tcp;
    public readonly LinkStream Stream;
    readonly DatagramCipher _utx, _urx;
    public readonly UdpClient Udp = new(0);
    readonly int _port;

    public TestChannel(TcpClient tcp, int port, uint cid, ChannelKeys k)
    {
        _tcp = tcp; _port = port;
        Stream = new LinkStream(tcp.GetStream(), k.S2C, k.C2S);
        _utx = new DatagramCipher(k.UdpC2S, cid); _urx = new DatagramCipher(k.UdpS2C, cid);
    }

    public void SendJson(JsonObject o) => Stream.Write(Proto.MakeJsonFrame(o));
    public void SendFrame(byte kind, byte[] d) => Stream.Write(Proto.MakeFrame(kind, d));

    public async Task<(byte kind, byte[] data)> Read(int ms = 3000)
    {
        using var t = new CancellationTokenSource(ms);
        var h = new byte[3];
        await Stream.ReadExactlyAsync(h, t.Token);
        var d = new byte[BinaryPrimitives.ReadUInt16BigEndian(h.AsSpan(1))];
        await Stream.ReadExactlyAsync(d, t.Token);
        return (h[0], d);
    }

    public async Task<JsonObject> ReadJson(string type, int ms = 3000)
    {
        while (true)
        {
            var (k, d) = await Read(ms);
            if (k == 1 && JsonNode.Parse(Encoding.UTF8.GetString(d)) is JsonObject o && (string?)o["t"] == type) return o;
        }
    }

    public byte[] Datagram(byte[] d) { var s = _utx.Seal(d)!; SendUdpRaw(s); return s; }
    public void SendUdpRaw(byte[] d) => Udp.Send(d, d.Length, new IPEndPoint(IPAddress.Loopback, _port));

    public async Task<byte[]?> ReceiveDatagram(int ms = 3000)
    {
        using var t = new CancellationTokenSource(ms);
        try { return _urx.Open((await Udp.ReceiveAsync(t.Token)).Buffer, out _); } catch (OperationCanceledException) { return null; }
    }

    public void Dispose() { try { _tcp.Close(); } catch { } Udp.Dispose(); }
}
