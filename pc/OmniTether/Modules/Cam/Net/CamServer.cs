using System.Net;
using System.Net.Sockets;
using CamTether.Server.Video;

namespace CamTether.Server.Net;

/// <summary>Сервер CamTether: TCP (управление и видео) и обнаружение по UDP.</summary>
public sealed class CamServer : IDisposable
{
    public AppSettings Settings { get; }
    readonly object _lock = new();
    readonly List<ClientSession> _sessions = new();
    TcpListener? _listener;
    Discovery? _discovery;
    CancellationTokenSource? _cts;
    Timer? _watchdog, _demandTimer;
    long _lastDemandTicks;

    /// <summary>Окно программы с превью открыто — видео нужно, даже если камеру не открыла ни одна программа.</summary>
    public volatile bool PreviewWanted;
    readonly Dictionary<IPAddress, long> _deniedUntil = new();
    uint _activeId;
    const int MaxSessions = 16;

    public bool Running { get; private set; }
    public event Action? Changed;
    public event Action<string>? Log;

    /// <summary>Спросить пользователя, пускать ли новое устройство. Без обработчика — отказ.</summary>
    public Func<ClientSession, Task<bool>>? ApprovalHandler { get; set; }

    public CamServer(AppSettings settings) => Settings = settings;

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
        _lastDemandTicks = Environment.TickCount64;
        _demandTimer = new Timer(_ => UpdateDemand(), null, 250, 250);

        Running = true;
        if (_listener != null) LogMsg($"Порт для старых приложений: {port}/TCP, обнаружение {Settings.DiscoveryPort}/UDP");
        NotifyChanged();
    }

    /// <summary>Прежний порт CamTether со своим сопряжением — только при включённой поддержке старых приложений.</summary>
    void OpenLegacyPorts(int port)
    {
        try
        {
            _listener = new TcpListener(IPAddress.Any, port);
            _listener.Server.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ExclusiveAddressUse, true);
            _listener.Start();
        }
        catch (Exception ex)
        {
            LogMsg($"Не удалось открыть порт {port}: {ex.Message}");
            try { _listener?.Stop(); } catch { }
            _listener = null;
            // с новым приложением камера работает и без этого порта
            OmniTether.OmniHost.Balloon?.Invoke($"Порт {port} занят: старое приложение CamTether не подключится. Остальное работает.", true);
            return;
        }

        try
        {
            _discovery = new Discovery(Settings);
            _discovery.Start();
        }
        catch (Exception ex) { LogMsg($"Обнаружение недоступно (порт {Settings.DiscoveryPort}): {ex.Message}"); _discovery = null; }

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
            s = new ClientSession(this, link, id);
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
        _demandTimer?.Dispose(); _demandTimer = null;
        foreach (var s in Sessions) s.Shutdown();
        lock (_lock) { _sessions.Clear(); _activeId = 0; }
        VirtualCam.Output.Idle();
        try { _listener?.Stop(); } catch { }
        _listener = null;
        _discovery?.Dispose(); _discovery = null;
        _cts?.Dispose(); _cts = null;
        NotifyChanged();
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
                // неподтверждённые соединения не должны занимать все места: не больше 2 с одного IP и не больше
                // половины мест всего — остальные всегда свободны для сопряжённых телефонов
                int unauthAll = _sessions.Count(x => !x.Ready);
                int unauth = _sessions.Count(x => !x.Ready && x.Remote.Address.Equals(ip));
                if (_sessions.Count >= MaxSessions || unauthAll >= MaxSessions / 2 || unauth >= 2) { c.Close(); continue; }
                uint id;
                do id = BitConverter.ToUInt32(System.Security.Cryptography.RandomNumberGenerator.GetBytes(4));
                while (id == 0 || _sessions.Exists(x => x.Id == id));
                s = new ClientSession(this, c, id);
                _sessions.Add(s);
            }
            s.Run();
            NotifyChanged();
        }
    }

    void Watchdog()
    {
        long now = Environment.TickCount64;
        foreach (var s in Sessions)
        {
            if (now - s.LastRxTicks > 6000) s.Shutdown(); // RemoveSession вызовет цикл чтения
            // без hello за 5 с — не клиент CamTether (или попытка занять место)
            else if (!s.HelloSeen && (DateTime.Now - s.ConnectedAt).TotalMilliseconds > 5000) s.Shutdown();
            // рукопожатие (hello → challenge → auth) должно завершиться за 10 с
            else if (!s.Keyed && (DateTime.Now - s.ConnectedAt).TotalMilliseconds > 10000) s.Shutdown();
        }
        UpdateActive();
    }

    /// <summary>
    /// Снимать ли телефону. Активный телефон снимает, пока камеру читает хоть одна программа (фильтр ставит
    /// отметку) или открыто окно с превью, и ещё 5 с после этого; остальные телефоны — на паузе.
    /// Так телефон не греется и не тратит батарею, пока камера на ПК никому не нужна.
    /// </summary>
    void UpdateDemand()
    {
        if (!Running) return;
        long now = Environment.TickCount64;
        long age = VirtualCam.Output.ReaderAgeMs;
        if ((age >= 0 && age < 1500) || PreviewWanted) _lastDemandTicks = now;
        bool demand = !Settings.PhoneStandby || now - _lastDemandTicks < 5000;
        uint active = ActiveId;
        bool hasActive = false;
        foreach (var s in Sessions)
        {
            if (!s.Ready) continue;
            bool isActive = s.Id == active;
            if (isActive && s.Streaming) hasActive = true;
            // телефон ещё не сообщил о камере (активного нет) — не гасим её, иначе она включится, погаснет и включится снова
            s.SetDemand(demand && (isActive || active == 0));
        }
        // пока кадров нет, камера показывает «Включаем камеру телефона…», если телефон подключён
        VirtualCam.Output.SetState(hasActive ? 1 : 0);
    }

    // ───────── какой телефон сейчас — камера ─────────

    public uint ActiveId { get { lock (_lock) return _activeId; } }

    /// <summary>Сделать этот телефон источником виртуальной камеры.</summary>
    public void SetActive(ClientSession s)
    {
        lock (_lock) _activeId = s.Id;
        UpdateActive();
        NotifyChanged();
    }

    /// <summary>Если активный телефон ушёл — берём следующий, который снимает; никого — заставка.</summary>
    public void UpdateActive()
    {
        bool changed = false, idle = false;
        lock (_lock)
        {
            var cur = _sessions.Find(x => x.Id == _activeId && x.Ready);
            if (cur == null || !cur.Streaming)
            {
                var next = _sessions.Find(x => x.Ready && x.Streaming);
                uint id = next?.Id ?? (cur?.Id ?? 0);
                if (id != _activeId) { _activeId = id; changed = true; }
            }
            foreach (var s in _sessions) s.Video.Active = s.Id == _activeId && s.Streaming;
            idle = !_sessions.Exists(x => x.Id == _activeId && x.Streaming);
        }
        if (idle) VirtualCam.Output.Idle();
        if (changed) NotifyChanged();
    }

    public void RemoveSession(ClientSession s, string reason)
    {
        bool removed;
        lock (_lock) removed = _sessions.Remove(s);
        if (!removed) return;
        if (s.Ready) LogMsg($"Отключено: {s.DeviceName} ({reason})");
        UpdateActive();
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
