using System.Net;
using System.Net.Sockets;
using MouseTether.Server.Input;

namespace MouseTether.Server.Net;

/// <summary>Сервер MouseTether: TCP-управление, UDP-движение, обнаружение.</summary>
public sealed class InputServer : IDisposable
{
    public AppSettings Settings { get; }
    readonly IInputSink _sink;
    readonly object _lock = new();
    readonly List<ClientSession> _sessions = new();
    TcpListener? _listener;
    Socket? _udp;
    Thread? _udpThread;
    Discovery? _discovery;
    CancellationTokenSource? _cts;
    Timer? _watchdog;
    readonly Dictionary<IPAddress, long> _deniedUntil = new();

    public bool Running { get; private set; }
    public event Action? Changed;
    public event Action<string>? Log;

    /// <summary>Спросить пользователя, пускать ли новое устройство. Без обработчика — отказ.</summary>
    public Func<ClientSession, Task<bool>>? ApprovalHandler { get; set; }

    public InputServer(AppSettings settings, IInputSink? sink = null)
    {
        Settings = settings;
        _sink = sink ?? WinInput.Instance;
    }

    public ClientSession[] Sessions { get { lock (_lock) return _sessions.ToArray(); } }

    public void LogMsg(string s) => Log?.Invoke($"[{DateTime.Now:HH:mm:ss}] {s}");
    public void NotifyChanged() => Changed?.Invoke();

    public Task<bool> Approve(ClientSession s) => ApprovalHandler?.Invoke(s) ?? Task.FromResult(false);

    public void Start()
    {
        if (Running) return;
        _cts = new CancellationTokenSource();
        int port = Settings.Port;
        if (OmniTether.OmniHost.LegacyPorts) OpenLegacyPorts(port);
        _watchdog = new Timer(_ => Watchdog(), null, 1000, 1000);

        Running = true;
        if (_listener != null) LogMsg($"Порт для старых приложений: {port} (TCP/UDP), обнаружение {Settings.DiscoveryPort}/UDP");
        NotifyChanged();
    }

    /// <summary>Прежний порт MouseTether со своим сопряжением — только при включённой поддержке старых приложений.</summary>
    void OpenLegacyPorts(int port)
    {
        try
        {
            _listener = new TcpListener(IPAddress.Any, port);
            _listener.Server.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ExclusiveAddressUse, true);
            _listener.Start();

            _udp = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            _udp.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ExclusiveAddressUse, true);
            _udp.Bind(new IPEndPoint(IPAddress.Any, port));
            _udp.ReceiveBufferSize = 1 << 18;
            const int SIO_UDP_CONNRESET = -1744830452;
            try { _udp.IOControl(SIO_UDP_CONNRESET, new byte[] { 0 }, null); } catch { }
        }
        catch (Exception ex)
        {
            LogMsg($"Не удалось открыть порт {port}: {ex.Message}");
            StopSockets();
            // с новым приложением мышь и клавиатура работают и без этого порта
            OmniTether.OmniHost.Balloon?.Invoke($"Порт {port} занят: старое приложение MouseTether не подключится. Остальное работает.", true);
            return;
        }

        try
        {
            _discovery = new Discovery(Settings);
            _discovery.Start();
        }
        catch (Exception ex) { LogMsg($"Обнаружение недоступно (порт {Settings.DiscoveryPort}): {ex.Message}"); _discovery = null; }

        _udpThread = new Thread(UdpLoop) { IsBackground = true, Name = "MouseTether UDP", Priority = ThreadPriority.AboveNormal };
        _udpThread.Start();
        _ = AcceptLoop(_listener, _cts!.Token);
    }

    /// <summary>Канал от телефона, проверенного общим подключением.</summary>
    public void Attach(OmniTether.Link.LinkChannel link)
    {
        ClientSession s;
        lock (_lock)
        {
            if (!Running) { link.Close(); return; }
            uint id;
            do id = BitConverter.ToUInt32(System.Security.Cryptography.RandomNumberGenerator.GetBytes(4));
            while (id == 0 || _sessions.Exists(x => x.Id == id));
            s = new ClientSession(this, link, id, _sink);
            _sessions.Add(s);
        }
        s.Run();
        NotifyChanged();
    }

    public void Stop()
    {
        if (!Running) return;
        Running = false;
        _cts?.Cancel();
        _watchdog?.Dispose(); _watchdog = null;
        foreach (var s in Sessions) s.Shutdown();
        lock (_lock) _sessions.Clear();
        StopSockets();
        _discovery?.Dispose(); _discovery = null;
        _cts?.Dispose(); _cts = null;
        NotifyChanged();
    }

    void StopSockets()
    {
        try { _listener?.Stop(); } catch { }
        _listener = null;
        try { _udp?.Close(); } catch { }
        _udp = null;
        _udpThread?.Join(500);
        _udpThread = null;
    }

    async Task AcceptLoop(TcpListener listener, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            TcpClient c;
            try { c = await listener.AcceptTcpClientAsync(ct); }
            catch { break; }
            ClientSession s;
            lock (_lock)
            {
                var ip = ((IPEndPoint)c.Client.RemoteEndPoint!).Address;
                // неподтверждённые соединения не должны занимать все места
                int unauth = _sessions.Count(x => !x.Ready && x.Remote.Address.Equals(ip));
                if (_sessions.Count >= 8 || unauth >= 2) { c.Close(); continue; }
                uint id;
                do id = BitConverter.ToUInt32(System.Security.Cryptography.RandomNumberGenerator.GetBytes(4));
                while (id == 0 || _sessions.Exists(x => x.Id == id));
                s = new ClientSession(this, c, id, _sink);
                _sessions.Add(s);
            }
            s.Run();
            NotifyChanged();
        }
    }

    void UdpLoop()
    {
        var sock = _udp;
        if (sock == null) return;
        var buf = new byte[2048];
        EndPoint from = new IPEndPoint(IPAddress.Any, 0);
        while (sock == _udp)
        {
            int n;
            try { n = sock.ReceiveFrom(buf, ref from); }
            catch (SocketException) { if (_udp != sock) break; continue; }
            catch { break; }
            if (!Proto.TryHeader(buf.AsSpan(0, n), out uint session, out _)) continue;
            ClientSession? s;
            lock (_lock) s = _sessions.Find(x => x.Id == session);
            // подлинность проверяет ключ сессии (AES-GCM), а не адрес отправителя
            if (s != null && s.HandlePacket(buf.AsSpan(0, n))) s.MarkUdp();
        }
    }

    void Watchdog()
    {
        long now = Environment.TickCount64;
        foreach (var s in Sessions)
        {
            if (now - s.LastRxTicks > 6000) s.Shutdown(); // RemoveSession вызовет цикл чтения
            // без hello за 5 с — не клиент MouseTether (или попытка занять место)
            else if (!s.HelloSeen && (DateTime.Now - s.ConnectedAt).TotalMilliseconds > 5000) s.Shutdown();
            // рукопожатие (hello → challenge → auth) должно завершиться за 10 с
            else if (!s.Keyed && (DateTime.Now - s.ConnectedAt).TotalMilliseconds > 10000) s.Shutdown();
        }
    }

    public void RemoveSession(ClientSession s, string reason)
    {
        bool removed;
        lock (_lock) removed = _sessions.Remove(s);
        if (!removed) return;
        if (s.Ready) LogMsg($"Отключено: {s.DeviceName} ({reason})");
        NotifyChanged();
    }

    /// <summary>Можно ли показать окно «Разрешить» для этого соединения: одно на IP, не чаще раза в 30 с после отказа.</summary>
    public bool TryBeginPending(ClientSession s)
    {
        lock (_lock)
        {
            var ip = s.Remote.Address;
            if (_deniedUntil.TryGetValue(ip, out var until) && Environment.TickCount64 < until) return false;
            if (_sessions.Exists(x => x != s && x.Pending && x.Remote.Address.Equals(ip))) return false;
            if (_sessions.Count(x => x.Pending) >= 3) return false;
            return true;
        }
    }

    public void EndPending(ClientSession s, bool approved)
    {
        lock (_lock)
        {
            if (approved) _deniedUntil.Remove(s.Remote.Address);
            else _deniedUntil[s.Remote.Address] = Environment.TickCount64 + 30_000;
        }
    }

    /// <summary>Закрыть соединения устройства (после «Забыть»).</summary>
    public void Kick(string deviceId)
    {
        foreach (var s in Sessions) if (s.DeviceId == deviceId) s.Kick();
    }

    public void Dispose() => Stop();
}
