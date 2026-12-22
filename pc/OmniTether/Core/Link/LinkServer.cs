using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using CamTether.Server.Net;
using OmniTether.Core;
using static OmniTether.Link.LinkProto;

namespace OmniTether.Link;

/// <summary>Единственный порт OmniTether: TCP (управление и каналы функций), UDP (датаграммы каналов и обнаружение).</summary>
public sealed class LinkServer : IDisposable
{
    public OmniSettings Settings { get; }
    readonly object _lock = new();
    readonly List<LinkSession> _sessions = new();
    readonly Dictionary<uint, LinkChannel> _channels = new();
    readonly Dictionary<IPAddress, int> _opening = new(); // соединения, которые ещё не представились
    readonly Dictionary<IPAddress, long> _deniedUntil = new();
    readonly Dictionary<IPAddress, List<long>> _aborted = new(), _unfinished = new(); // когда бросили сверку кода и рукопожатие
    const int MaxAbortedPerMinute = 3, MaxUnfinishedPerMinute = 30;
    const int MaxSessions = 16, MaxOpening = 32, MaxOpeningPerIp = 8, MaxUnauthPerIp = 2, MaxPending = 3;

    TcpListener? _listener;
    Socket? _udp;
    Thread? _udpThread;
    CancellationTokenSource? _cts;
    Timer? _watchdog;

    public bool Running { get; private set; }
    public event Action? Changed;
    public event Action<string>? Log;

    /// <summary>Спросить пользователя, пускать ли новый телефон. Без обработчика — отказ.</summary>
    public Func<LinkSession, Task<bool>>? ApprovalHandler { get; set; }
    /// <summary>Отдать открытый канал модулю. false — функция на компьютере выключена.</summary>
    public Func<string, bool>? ChannelAvailable { get; set; }
    public Action<LinkChannel>? ChannelOpened { get; set; }

    public LinkServer(OmniSettings settings) => Settings = settings;

    public LinkSession[] Sessions { get { lock (_lock) return _sessions.ToArray(); } }

    public void LogMsg(string s) => Log?.Invoke($"[{DateTime.Now:HH:mm:ss}] {s}");
    public void NotifyChanged() => Changed?.Invoke();
    internal Task<bool> Approve(LinkSession s) => ApprovalHandler?.Invoke(s) ?? Task.FromResult(false);

    // ───────── запуск ─────────

    public void Start()
    {
        if (Running) return;
        int port = Settings.Port;
        try
        {
            _listener = new TcpListener(IPAddress.Any, port);
            _listener.Server.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ExclusiveAddressUse, true);
            _listener.Start();
            _udp = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            _udp.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ExclusiveAddressUse, true);
            _udp.EnableBroadcast = true;
            _udp.Bind(new IPEndPoint(IPAddress.Any, port));
            _udp.ReceiveBufferSize = 1 << 20;
            _udp.SendBufferSize = 1 << 20;
            const int SIO_UDP_CONNRESET = -1744830452; // ICMP «порт недоступен» — не ошибка чтения
            try { _udp.IOControl(SIO_UDP_CONNRESET, new byte[] { 0 }, null); } catch { }
        }
        catch (Exception ex)
        {
            LogMsg($"Не удалось открыть порт {port}: {ex.Message}");
            CloseSockets();
            throw;
        }
        _cts = new CancellationTokenSource();
        Running = true;
        _udpThread = new Thread(UdpLoop) { IsBackground = true, Name = "OmniLink UDP", Priority = ThreadPriority.AboveNormal };
        _udpThread.Start();
        _ = AcceptLoop(_listener, _cts.Token);
        _watchdog = new Timer(_ => Watchdog(), null, 1000, 1000);
        LogMsg($"Сервер запущен: порт {port} (TCP и UDP)");
        NotifyChanged();
    }

    public void Stop()
    {
        if (!Running) return;
        Running = false;
        _cts?.Cancel();
        _watchdog?.Dispose(); _watchdog = null;
        LinkChannel[] ch;
        lock (_lock) ch = _channels.Values.ToArray();
        // телефон увидит «OmniTether на компьютере остановлен», а не просто обрыв
        if (Sessions.Where(x => x.Ready).ToList() is { Count: > 0 } ready)
        {
            foreach (var s in ready) s.SayBye();
            Thread.Sleep(120);
        }
        foreach (var s in Sessions) s.Shutdown();
        foreach (var c in ch) c.Close();
        lock (_lock) { _sessions.Clear(); _channels.Clear(); }
        CloseSockets();
        _cts?.Dispose(); _cts = null;
        LogMsg("Сервер остановлен");
        NotifyChanged();
    }

    void CloseSockets()
    {
        try { _listener?.Stop(); } catch { }
        _listener = null;
        var u = _udp;
        _udp = null;
        try { u?.Close(); } catch { }
        _udpThread?.Join(500);
        _udpThread = null;
    }

    public void Dispose() => Stop();

    // ───────── TCP ─────────

    async Task AcceptLoop(TcpListener listener, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            TcpClient c;
            try { c = await listener.AcceptTcpClientAsync(ct); }
            catch (OperationCanceledException) { break; }
            catch (ObjectDisposedException) { break; }
            catch { if (ct.IsCancellationRequested) break; continue; } // клиент оборвал связь раньше, чем мы её приняли
            IPAddress ip;
            try { ip = ((IPEndPoint)c.Client.RemoteEndPoint!).Address; } catch { c.Close(); continue; }
            lock (_lock)
            {
                // не представившиеся соединения не занимают все места
                _opening.TryGetValue(ip, out int mine);
                if (mine >= MaxOpeningPerIp || _opening.Values.Sum() >= MaxOpening) { c.Close(); continue; }
                _opening[ip] = mine + 1;
            }
            _ = Task.Run(() => Greet(c, ip, ct));
        }
    }

    /// <summary>Первый кадр решает, что это за соединение: управление, канал или вопрос «кто ты».</summary>
    async Task Greet(TcpClient c, IPAddress ip, CancellationToken ct)
    {
        bool counted = true;
        void Done()
        {
            if (!counted) return;
            counted = false;
            lock (_lock) { if (_opening.TryGetValue(ip, out int n) && n > 1) _opening[ip] = n - 1; else _opening.Remove(ip); }
        }
        bool keep = false;
        try
        {
            c.NoDelay = true;
            var stream = c.GetStream();
            stream.WriteTimeout = 3000;
            byte[] raw;
            using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                timeout.CancelAfter(5000);
                var head = new byte[3];
                await stream.ReadExactlyAsync(head, timeout.Token);
                int len = BinaryPrimitives.ReadUInt16BigEndian(head.AsSpan(1));
                if (head[0] != FrameJson || len > 4096) return;
                raw = new byte[len];
                await stream.ReadExactlyAsync(raw, timeout.Token);
            }
            if (JsonNode.Parse(Encoding.UTF8.GetString(raw)) is not JsonObject o) return;
            switch (Str(o, "t"))
            {
                case "who":
                    stream.Write(Proto.MakeJsonFrame(Announce()));
                    try { c.Client.Shutdown(SocketShutdown.Send); } catch { }
                    await Task.Delay(200, ct);
                    return;

                case "attach":
                    keep = await Attach(c, stream, o);
                    return;

                case "hello":
                    var s = new LinkSession(this, c);
                    lock (_lock)
                    {
                        // иначе код сверки можно незаметно подбирать, бросая попытку за попыткой
                        var tries = Recent(_unfinished, ip);
                        if (tries.Count >= MaxUnfinishedPerMinute)
                        {
                            if (tries.Count == MaxUnfinishedPerMinute)
                            {
                                tries.Add(Environment.TickCount64);
                                LogMsg($"{ip}: слишком много незавершённых подключений, пауза до минуты");
                            }
                            return;
                        }
                        if (!Running || _sessions.Count >= MaxSessions || _sessions.Count(x => !x.Ready && x.Remote.Address.Equals(ip)) >= MaxUnauthPerIp) return;
                        _sessions.Add(s);
                    }
                    keep = true;
                    Done();
                    await s.Run(o, raw);
                    if (!s.Keyed) lock (_lock) Recent(_unfinished, ip).Add(Environment.TickCount64);
                    return;
            }
        }
        catch { } // чужой клиент, обрыв или мусор вместо JSON
        finally
        {
            Done();
            if (!keep) try { c.Close(); } catch { }
        }
    }

    async Task<bool> Attach(TcpClient c, NetworkStream stream, JsonObject o)
    {
        string sid = Str(o, "sid") ?? "", name = Str(o, "ch") ?? "", ncText = Str(o, "nc") ?? "";
        LinkSession? s;
        lock (_lock) s = _sessions.Find(x => x.Ready && x.Sid == sid);
        var nc = Proto.FromB64(ncText, LinkCrypto.ChannelNonceLen);
        var mac = Proto.FromB64(Str(o, "mac"), 32);
        string? error = null;
        if (s == null || nc == null || mac == null || !LinkProto.Channels.Contains(name)
            || !CryptographicOperations.FixedTimeEquals(LinkCrypto.Mac(s.ChanKey, "attach", sid, name, ncText), mac) || !s.TakeNonce(ncText)) error = "session";
        else if (ChannelAvailable?.Invoke(name) != true) error = "off";
        if (error != null)
        {
            stream.Write(Proto.MakeJsonFrame(new JsonObject { ["t"] = "error", ["code"] = error }));
            try { c.Client.Shutdown(SocketShutdown.Send); } catch { }
            await Task.Delay(200);
            return false;
        }

        var ns = Handshake.Random(LinkCrypto.ChannelNonceLen);
        string nsText = Proto.B64(ns);
        LinkChannel ch;
        LinkChannel? old;
        lock (_lock)
        {
            if (!Running || !s!.Ready) return false;
            uint cid;
            do cid = BitConverter.ToUInt32(RandomNumberGenerator.GetBytes(4)); while (cid == 0 || _channels.ContainsKey(cid));
            ch = new LinkChannel(this, s, c, name, cid, LinkCrypto.DeriveChannel(s.ChanKey, name, nc!, ns));
            old = _channels.Values.FirstOrDefault(x => x.Session == s && x.Name == name);
            _channels[cid] = ch;
        }
        old?.Close(); // телефон переоткрыл канал — прежнее соединение уже мёртвое
        stream.Write(Proto.MakeJsonFrame(new JsonObject
        {
            ["t"] = "attached", ["cid"] = ch.Cid, ["ns"] = nsText,
            ["mac"] = Proto.B64(LinkCrypto.Mac(s.ChanKey, "attached", sid, name, ncText, nsText, ch.Cid.ToString(System.Globalization.CultureInfo.InvariantCulture))),
        }));
        try { ChannelOpened?.Invoke(ch); }
        catch (Exception ex) { LogMsg($"{s.DeviceName}: канал {name}: {ex.Message}"); ch.Close(); }
        return true;
    }

    // ───────── UDP ─────────

    void UdpLoop()
    {
        var sock = _udp;
        if (sock == null) return;
        var buf = new byte[65536];
        EndPoint from = new IPEndPoint(IPAddress.Any, 0);
        while (sock == _udp)
        {
            int n;
            try { n = sock.ReceiveFrom(buf, ref from); }
            catch (SocketException) { if (_udp != sock) break; continue; }
            catch { break; }
            var d = buf.AsSpan(0, n);
            if (DatagramCipher.TryHeader(d, out uint cid))
            {
                LinkChannel? ch;
                lock (_lock) _channels.TryGetValue(cid, out ch);
                try { ch?.OnDatagram(d, (IPEndPoint)from); } catch { } // ошибка одного канала не останавливает остальные
            }
            else if (n is > 0 and < 64 && d[0] == (byte)'O' && Encoding.ASCII.GetString(d).StartsWith(DiscoverRequest, StringComparison.Ordinal))
                SendUdp(Proto.Json(Announce()), (IPEndPoint)from);
        }
    }

    JsonObject Announce() => new()
    {
        ["t"] = "server", ["proto"] = LinkProto.Version, ["name"] = Settings.EffectiveName, ["id"] = Settings.ServerId, ["port"] = Settings.Port,
    };

    internal void SendUdp(ReadOnlySpan<byte> d, IPEndPoint to) { try { _udp?.SendTo(d, SocketFlags.None, to); } catch { } }

    // ───────── сессии ─────────

    void Watchdog()
    {
        long now = Environment.TickCount64;
        foreach (var s in Sessions)
            if (now - s.LastRxTicks > 6000 || (!s.Keyed && (DateTime.Now - s.ConnectedAt).TotalSeconds > 10)) s.Shutdown();
    }

    internal void RemoveSession(LinkSession s, string reason)
    {
        bool removed;
        LinkChannel[] ch;
        lock (_lock)
        {
            removed = _sessions.Remove(s);
            ch = _channels.Values.Where(x => x.Session == s).ToArray();
        }
        foreach (var c in ch) c.Close();
        if (!removed) return;
        if (s.Keyed && s.PairCode == null || s.On.Count > 0) LogMsg($"Отключено: {s.DeviceName} ({reason})");
        NotifyChanged();
    }

    internal void RemoveChannel(LinkChannel c) { lock (_lock) _channels.Remove(c.Cid); }

    /// <summary>У телефона одна сессия: новая заменяет прежнюю (та могла зависнуть после смены сети).</summary>
    internal void ReplaceOthers(LinkSession s)
    {
        foreach (var x in Sessions) if (x != s && x.Ready && x.DeviceId == s.DeviceId) x.Kick("replaced");
    }

    /// <summary>Подключение того же телефона, начатое позже этого: значит, это — запоздавшее.</summary>
    internal bool HasNewer(LinkSession s) => Sessions.Any(x => x.Ready && x.DeviceId == s.DeviceId && x.Number > s.Number);

    /// <summary>Сказать телефонам, что на компьютере включили функцию: пусть откроют её канал заново.</summary>
    public void AnnounceAvailable() { foreach (var s in Sessions) s.SayAvailable(); }

    /// <summary>События адреса за последнюю минуту. Под _lock.</summary>
    static List<long> Recent(Dictionary<IPAddress, List<long>> d, IPAddress ip)
    {
        long old = Environment.TickCount64 - 60_000;
        foreach (var k in d.Where(x => x.Value.TrueForAll(t => t < old)).Select(x => x.Key).ToList()) d.Remove(k);
        if (!d.TryGetValue(ip, out var list)) d[ip] = list = new();
        list.RemoveAll(t => t < old);
        return list;
    }

    /// <summary>Одно окно «Разрешить» на адрес, не чаще раза в 30 с после отказа.</summary>
    internal bool TryBeginPending(LinkSession s)
    {
        lock (_lock)
        {
            var ip = s.Remote.Address;
            if (_deniedUntil.TryGetValue(ip, out var until) && Environment.TickCount64 < until) return false;
            if (_sessions.Exists(x => x != s && x.Pending && x.Remote.Address.Equals(ip)) || _sessions.Count(x => x.Pending) >= MaxPending) return false;
            s.SetPending(true);
            return true;
        }
    }

    /// <summary>answered — ответил человек; false — телефон отменил сам, связь пропала или вышло время.</summary>
    internal void EndPending(LinkSession s, bool approved, bool answered)
    {
        lock (_lock)
        {
            s.SetPending(false);
            var ip = s.Remote.Address;
            if (approved) { _deniedUntil.Remove(ip); _aborted.Remove(ip); return; }
            // без ответа можно сразу пробовать снова, но не засыпать экран окнами
            if (!answered)
            {
                var list = Recent(_aborted, ip);
                list.Add(Environment.TickCount64);
                if (list.Count < MaxAbortedPerMinute) return;
            }
            _deniedUntil[ip] = Environment.TickCount64 + 30_000;
        }
    }

    /// <summary>Отключить телефон («Забыть»).</summary>
    public void Kick(string deviceId) { foreach (var s in Sessions) if (s.DeviceId == deviceId) s.Kick("kicked"); }
}
