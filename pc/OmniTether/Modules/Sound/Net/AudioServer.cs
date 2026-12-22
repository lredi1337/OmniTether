using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using SoundTether.Server.Audio;
using SoundTether.Server.Protocol;
using SoundTether.Server.Sys;

namespace SoundTether.Server.Net;

/// <summary>Сервер SoundTether: TCP-управление, UDP-звук, обнаружение, захват и вывод звука.</summary>
public sealed class AudioServer : IDisposable
{
    public AppSettings Settings { get; }
    readonly object _lock = new();
    readonly List<ClientSession> _sessions = new();
    ClientSession[] _speakers = Array.Empty<ClientSession>();
    readonly DeviceWatcher _watcher;
    readonly EndpointMuter _muter;

    TcpListener? _listener;
    Socket? _udp;
    Thread? _udpThread;
    Discovery? _discovery;
    LoopbackSource? _loop;
    CancellationTokenSource? _cts;

    public bool Running { get; private set; }
    public event Action? Changed;
    public event Action<string>? Log;
    /// <summary>Незнакомое устройство просит разрешения подключиться (вызывается не в потоке интерфейса).</summary>
    public event Action<ApprovalRequest>? ApprovalRequested;

    // Ограничения на подключения: чтобы чужое устройство не могло занять все места.
    const int MaxSessions = 32, MaxSessionsPerIp = 4, MaxNotReady = 16, MaxPendingApprovals = 3;
    const int ApprovalTimeoutMs = 60_000;

    public AudioServer(AppSettings settings)
    {
        Settings = settings;
        _watcher = new DeviceWatcher();
        _watcher.DeviceGone += OnDeviceGone;
        _watcher.DeviceActive += OnDeviceActive;
        _muter = new EndpointMuter(settings);
        EndpointMuter.RecoverAfterCrash(settings);
        // прошлый запуск завершился во время трансляции (сбой, выключение) — вернуть устройство вывода
        if (Settings.RestoreDefaultDeviceId != null) lock (_lock) RestoreDefaultLocked();
    }

    public DeviceWatcher Watcher => _watcher;
    public float LoopbackLevelDb => _loop?.LevelDb ?? -100f;
    public string? LoopbackDeviceName => _loop?.DeviceName;

    public ClientSession[] Sessions { get { lock (_lock) return _sessions.ToArray(); } }

    public void LogMsg(string s) => Log?.Invoke($"[{DateTime.Now:HH:mm:ss}] {s}");
    public void NotifyChanged() => Changed?.Invoke();

    // ───────────── Запуск / остановка ─────────────

    public void Start()
    {
        if (Running) return;
        _cts = new CancellationTokenSource();
        int port = Settings.Port;
        if (OmniTether.OmniHost.LegacyPorts) OpenLegacyPorts(port);
        Running = true;
        if (_listener != null) LogMsg($"Порт для старых приложений: {port} (TCP/UDP, без шифрования), обнаружение {Settings.DiscoveryPort}/UDP");
        NotifyChanged();
    }

    /// <summary>Прежний порт SoundTether (звук на нём не шифруется) — только при включённой поддержке старых приложений.</summary>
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
            _udp.ReceiveBufferSize = 1 << 20;
            _udp.SendBufferSize = 1 << 20;
            // не получать ICMP «порт недоступен» как исключение при чтении
            const int SIO_UDP_CONNRESET = -1744830452;
            try { _udp.IOControl(SIO_UDP_CONNRESET, new byte[] { 0 }, null); } catch { }
        }
        catch (Exception ex)
        {
            LogMsg($"Не удалось открыть порт {port}: {ex.Message}");
            StopSockets();
            // с новым приложением звук работает и без этого порта
            OmniTether.OmniHost.Balloon?.Invoke($"Порт {port} занят: старое приложение SoundTether не подключится. Остальное работает.", true);
            return;
        }

        try
        {
            _discovery = new Discovery(Settings);
            _discovery.Start();
        }
        catch (Exception ex) { LogMsg($"Обнаружение недоступно (порт {Settings.DiscoveryPort}): {ex.Message}"); _discovery = null; }

        _udpThread = new Thread(UdpLoop) { IsBackground = true, Name = "SoundTether UDP" };
        _udpThread.Start();
        _ = AcceptLoop(_listener, _cts!.Token);
    }

    /// <summary>Канал «динамик» или «микрофон» от телефона, проверенного общим подключением.</summary>
    public void Attach(OmniTether.Link.LinkChannel link)
    {
        ClientSession s;
        lock (_lock)
        {
            if (!Running) { link.Close(); return; }
            s = new ClientSession(this, link, NewSessionIdLocked());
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
        foreach (var r in Approvals()) Finish(r, false, false, timeout: true);
        foreach (var s in Sessions) s.Shutdown();
        lock (_lock) { _sessions.Clear(); _speakers = Array.Empty<ClientSession>(); UpdateLoopbackLocked(); }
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
            catch (OperationCanceledException) { break; }
            catch (ObjectDisposedException) { break; }
            catch (Exception)
            {
                // Клиент оборвал соединение (RST) раньше, чем мы его приняли, и т.п.
                // Это проблема одного подключения: продолжаем слушать, иначе сервер «глохнет».
                if (ct.IsCancellationRequested) break;
                continue;
            }
            try
            {
                ClientSession s;
                var ip = ((IPEndPoint)c.Client.RemoteEndPoint!).Address;
                lock (_lock)
                {
                    bool lo = IPAddress.IsLoopback(ip);
                    if (_sessions.Count >= MaxSessions
                        || _sessions.Count(x => !x.Ready) >= MaxNotReady
                        || (!lo && _sessions.Count(x => x.Remote.Address.Equals(ip)) >= MaxSessionsPerIp))
                    { c.Close(); continue; }
                    s = new ClientSession(this, c, NewSessionIdLocked());
                    _sessions.Add(s);
                }
                s.Run();
                NotifyChanged();
            }
            catch (Exception) { try { c.Close(); } catch { } }
        }
    }

    /// <summary>Случайный id сессии: по нему принимаются UDP-пакеты, поэтому его не должно быть легко угадать.</summary>
    uint NewSessionIdLocked()
    {
        Span<byte> b = stackalloc byte[4];
        while (true)
        {
            RandomNumberGenerator.Fill(b);
            uint id = BitConverter.ToUInt32(b);
            if (id != 0 && !_sessions.Exists(x => x.Id == id)) return id;
        }
    }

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
            HandleAudio(null, buf.AsSpan(0, n), (IPEndPoint)from);
        }
    }

    public void SendUdp(ReadOnlySpan<byte> packet, IPEndPoint ep)
    {
        try { _udp?.SendTo(packet, SocketFlags.None, ep); } catch { }
    }

    // ───────────── Звук ─────────────

    /// <summary>Аудиопакет из UDP (from != null) или из TCP-кадра (session != null).</summary>
    public void HandleAudio(ClientSession? session, ReadOnlySpan<byte> data, IPEndPoint? from)
    {
        if (!Proto.TryParseHeader(data, out var h)) return;
        if (session == null)
        {
            lock (_lock) session = _sessions.Find(s => s.Id == h.Session);
            if (session == null) return;
            // пакет должен прийти с того же IP, что и TCP-соединение
            if (from != null && !from.Address.Equals(session.Remote.Address)) return;
        }
        if (h.Session != session.Id || !session.Ready) return;

        if (h.Type == Proto.TypeUdpHello && from != null)
        {
            var old = session.UdpEndpoint;
            if (old == null || !old.Equals(from)) session.UdpEndpoint = new IPEndPoint(from.Address, from.Port);
        }
        else if (h.Type == Proto.TypeAudio)
        {
            session.CountIn(data.Length);
            session.Receiver?.Put(h.Seq, data[Proto.HeaderSize..]);
        }
    }

    /// <summary>Запуск потока для сессии. Возвращает текст ошибки или null.</summary>
    public string? StartStream(ClientSession s, StreamParams p)
    {
        lock (_lock)
        {
            StopStreamLocked(s);
            s.Params = p;
            if (p.IsSpeaker)
            {
                var sender = new AudioSender(p, s.Id, s.SendAudio);
                sender.Failed += msg => LogMsg($"{s.DeviceName}: звук не кодируется — {msg}");
                s.Sender = sender;
                _speakers = _sessions.Where(x => x.Sender != null).ToArray();
                UpdateLoopbackLocked();
                LogMsg($"{s.DeviceName}: динамик, {Describe(p)}");
            }
            else
            {
                var rx = new AudioReceiver(p.Codec, p.Channels, p.FrameSamples, Settings.MicBufferMs) { GainDb = Settings.MicGainDb };
                try
                {
                    var sink = new MicSink(MicDeviceId(), rx);
                    sink.Failed += msg => { LogMsg("Вывод микрофона: " + msg); RestartMic(s); };
                    s.Receiver = rx;
                    s.Sink = sink;
                    LogMsg($"{s.DeviceName}: микрофон → {sink.DeviceName}, {Describe(p)}");
                }
                catch (Exception ex)
                {
                    s.Params = null;
                    LogMsg("Не удалось открыть устройство вывода микрофона: " + ex.Message);
                    return "Output device error: " + ex.Message;
                }
            }
        }
        NotifyChanged();
        return null;
    }

    static string Describe(StreamParams p) =>
        $"{(p.Codec == Proto.CodecOpus ? $"Opus {p.Bitrate / 1000} кбит/с" : "PCM")}, {p.FrameMs} мс, {(p.Channels == 2 ? "стерео" : "моно")}, {p.Transport.ToUpperInvariant()}";

    public void StopStream(ClientSession s)
    {
        lock (_lock) StopStreamLocked(s);
        NotifyChanged();
    }

    void StopStreamLocked(ClientSession s)
    {
        if (s.Sender != null)
        {
            s.Sender.Close();
            s.Sender = null;
            _speakers = _sessions.Where(x => x.Sender != null).ToArray();
            UpdateLoopbackLocked();
        }
        if (s.Sink != null) { s.Sink.Dispose(); s.Sink = null; }
        s.Receiver = null;
        s.Params = null;
        s.UdpEndpoint = null;
    }

    void RestartMic(ClientSession s)
    {
        Task.Run(async () =>
        {
            await Task.Delay(500);
            var p = s.Params;
            if (p == null || p.IsSpeaker || !Sessions.Contains(s)) return;
            // не получилось открыть вывод — сообщаем телефону, иначе он так и шлёт звук «в никуда»
            string? err = StartStream(s, p);
            if (err != null) s.SendJson(new System.Text.Json.Nodes.JsonObject { ["t"] = "error", ["code"] = "start", ["msg"] = err });
        });
    }

    public void RemoveSession(ClientSession s, string reason)
    {
        bool removed;
        lock (_lock)
        {
            StopStreamLocked(s);
            removed = _sessions.Remove(s);
        }
        if (removed)
        {
            if (s.Ready) LogMsg($"Отключено: {s.DeviceName} ({reason})");
            NotifyChanged();
        }
    }

    string? MicDeviceId() => Settings.MicOutputDeviceId ?? Devices.FindVbCable()?.Id;

    void UpdateLoopbackLocked()
    {
        bool need = _speakers.Length > 0;
        if (need && _loop == null) StartLoopLocked();
        else if (!need && _loop != null) StopLoopLocked();
    }

    void StartLoopLocked()
    {
        SwitchDefaultLocked();
        _loop = new LoopbackSource(Settings.LoopbackDeviceId, _watcher);
        _loop.Log += LogMsg;
        _loop.Audio += OnLoopbackAudio;
        _loop.DeviceStarted += OnLoopDeviceStarted;
        _loop.Start();
        if (Settings.MutePcWhileStreaming && _switchedTo == null) _muter.Mute(_loop.ActiveDeviceId);
    }

    void StopLoopLocked()
    {
        var l = _loop;
        _loop = null;
        if (l != null)
        {
            l.Audio -= OnLoopbackAudio;
            l.DeviceStarted -= OnLoopDeviceStarted;
            l.Dispose();
        }
        _muter.Restore();
        RestoreDefaultLocked();
    }

    // ── Автопереключение устройства вывода Windows на время трансляции ──
    string? _switchedTo;

    void SwitchDefaultLocked()
    {
        string? target = Settings.LoopbackDeviceId;
        if (!Settings.SwitchDefaultWhileStreaming || target == null || !DefaultDevice.IsActive(target)) return;
        string? prev = DefaultDevice.GetDefaultRenderId();
        if (prev == null || prev == target) return;
        if (target == MicDeviceId())
            LogMsg("Внимание: устройство динамика совпадает с выводом микрофона — звук микрофона вернётся на телефон");
        if (!DefaultDevice.SetDefaultRender(target)) { LogMsg("Не удалось сменить устройство вывода Windows"); return; }
        _switchedTo = target;
        Settings.RestoreDefaultDeviceId = prev;
        Settings.Save();
        LogMsg($"Устройство вывода Windows на время трансляции: {DeviceName(target)} (было {DeviceName(prev)})");
    }

    void RestoreDefaultLocked()
    {
        string? prev = Settings.RestoreDefaultDeviceId;
        string? switched = _switchedTo;
        _switchedTo = null;
        if (prev == null) return;
        // если пользователь за это время сам выбрал другое устройство — не трогаем
        string? cur = DefaultDevice.GetDefaultRenderId();
        bool done = (switched != null && cur != switched) || cur == prev;
        if (!done && DefaultDevice.IsActive(prev) && DefaultDevice.SetDefaultRender(prev))
        {
            LogMsg($"Устройство вывода Windows возвращено: {DeviceName(prev)}");
            done = true;
        }
        // Прежнее устройство сейчас отключено (наушники вынуты и т. п.) — запись оставляем, вернём при следующем запуске.
        if (!done) { LogMsg($"Не удалось вернуть устройство вывода {DeviceName(prev)}: оно недоступно"); return; }
        Settings.RestoreDefaultDeviceId = null;
        Settings.Save();
    }

    static string DeviceName(string id) => Devices.RenderDevices().FirstOrDefault(d => d.Id == id)?.Name ?? id;

    void OnLoopbackAudio(float[] stereo, int frames)
    {
        foreach (var s in _speakers) s.Sender?.Push(stereo, frames);
    }

    // Захват переключился на другое устройство (сменили вывод по умолчанию) — приглушаем уже его.
    void OnLoopDeviceStarted(string id)
    {
        Task.Run(() =>
        {
            lock (_lock)
                if (_loop != null && Settings.MutePcWhileStreaming && _switchedTo == null) _muter.Mute(id);
        });
    }

    // Устройство подключили снова: вернуть звук тому, которое осталось приглушённым, и вывод микрофона на его место.
    void OnDeviceActive(string id)
    {
        _ = Task.Run(async () =>
        {
            await Task.Delay(700); // устройству нужно время, чтобы заработать
            lock (_lock) _muter.RestorePending();
            if (MicDeviceId() != id) return;
            foreach (var s in Sessions)
                if (s.Params is { IsSpeaker: false } && s.Sink is { } sink && sink.DeviceId != id) RestartMic(s);
        });
    }

    void OnDeviceGone(string id)
    {
        // пропало именно устройство вывода микрофона — пересоздаём вывод (уйдёт на устройство по умолчанию).
        // Чужие устройства (выдернули наушники) микрофон не трогают, иначе в Discord был бы провал звука.
        foreach (var s in Sessions)
            if (s.Params is { IsSpeaker: false } && s.Sink?.DeviceId == id) RestartMic(s);
    }

    /// <summary>Применить изменённые настройки к работающим потокам.</summary>
    public void ApplyAudioSettings(bool loopbackChanged, bool micDeviceChanged)
    {
        lock (_lock)
        {
            if (loopbackChanged && _loop != null)
            {
                StopLoopLocked();
                UpdateLoopbackLocked();
            }
            else if (_loop != null)
            {
                if (Settings.MutePcWhileStreaming && _switchedTo == null) _muter.Mute(_loop.ActiveDeviceId);
                else _muter.Restore();
            }
            foreach (var s in _sessions)
            {
                if (s.Receiver != null) { s.Receiver.TargetMs = Settings.MicBufferMs; s.Receiver.GainDb = Settings.MicGainDb; }
            }
        }
        if (micDeviceChanged)
            foreach (var s in Sessions)
                if (s.Params is { IsSpeaker: false } p && StartStream(s, p) is string err)
                    s.SendJson(new System.Text.Json.Nodes.JsonObject { ["t"] = "error", ["code"] = "start", ["msg"] = err });
    }

    // ───────────── Разрешение на подключение ─────────────

    readonly List<ApprovalRequest> _approvals = new();
    readonly Dictionary<string, long> _tempAllow = new(), _tempDeny = new();

    /// <summary>Решить, пускать ли устройство. Вызывается сессией после hello (и auth у новых версий приложения).</summary>
    internal void Authorize(ClientSession s, string? proof)
    {
        // По USB (adb reverse) подключение идёт с 127.0.0.1: телефон физически подключён кабелем к этому ПК.
        if (IPAddress.IsLoopback(s.Remote.Address) || !Settings.AskNewDevices) { s.Accept(null); return; }

        // Знакомое устройство доказывает, что знает выданный ему ключ. Сам ключ по сети не передаётся,
        // а доказательство привязано к nonce этой сессии и к адресу ПК, на который подключился телефон.
        var t = s.ClientId.Length > 0 ? Settings.FindTrusted(s.ClientId) : null;
        if (t?.TokenHash != null && proof != null && s.Nonce != null
            && AuthProof.Verify(t.TokenHash, proof, Settings.ServerId, s.Nonce, s.ClientId, s.LocalAddress.ToString()))
        { s.Accept(null); return; }

        ApprovalRequest? req = null;
        bool created = false;
        lock (_lock)
        {
            long now = Environment.TickCount64;
            Expire(_tempAllow, now); Expire(_tempDeny, now);
            string key = TempKey(s.ClientId, s.Remote.Address);
            // Только для старого приложения: оно не дожидается ответа и переподключается, а новое ждёт ответа в той же сессии.
            if (s.Legacy && s.ClientId.Length > 0 && _tempAllow.ContainsKey(key)) { }
            else if (s.ClientId.Length > 0 && _tempDeny.ContainsKey(key)) { s.Deny("denied", "Connection rejected on the PC"); return; }
            else
            {
                // Присоединиться к уже открытому запросу можно только с того же IP: иначе чужое устройство,
                // подсмотревшее id телефона, получило бы доступ (и ключ) вместе с ним.
                if (s.ClientId.Length > 0 && _approvals.Exists(r => r.ClientId == s.ClientId && !r.Address.Equals(s.Remote.Address)))
                { s.Deny("busy", "Another device is waiting for approval on the PC"); return; }
                req = _approvals.Find(r => s.ClientId.Length > 0 && r.ClientId == s.ClientId);
                if (req == null)
                {
                    if (_approvals.Count >= MaxPendingApprovals || _approvals.Exists(r => r.Address.Equals(s.Remote.Address)))
                    { s.Deny("busy", "Another device is waiting for approval on the PC"); return; }
                    req = new ApprovalRequest(this, s.ClientId, s.DeviceName, s.Remote.Address, canRemember: s.ClientId.Length > 0 && !s.Legacy);
                    _approvals.Add(req);
                    created = true;
                }
                req.Sessions.Add(s);
            }
        }
        if (req == null) { s.Accept(null); return; }
        s.SendPending();
        if (created)
        {
            LogMsg($"{s.DeviceName} ({s.Remote.Address}) просит разрешения подключиться");
            var r = req;
            _ = Task.Delay(ApprovalTimeoutMs).ContinueWith(_ => Finish(r, false, false, timeout: true));
            ApprovalRequested?.Invoke(req);
        }
    }

    /// <summary>Ответ пользователя на запрос разрешения.</summary>
    public void Resolve(ApprovalRequest r, bool allow, bool remember) => Finish(r, allow, remember, timeout: false);

    void Finish(ApprovalRequest r, bool allow, bool remember, bool timeout)
    {
        List<ClientSession> live;
        lock (_lock)
        {
            if (r.Done) return;
            r.Done = true;
            _approvals.Remove(r);
            live = r.Sessions.Where(_sessions.Contains).ToList();
            long now = Environment.TickCount64;
            // Старое приложение не ждёт ответа и переподключается: следующая попытка пройдёт (или будет отклонена) без нового вопроса.
            if (!timeout && r.ClientId.Length > 0)
            {
                string key = TempKey(r.ClientId, r.Address);
                if (allow) _tempAllow[key] = now + 120_000;
                else _tempDeny[key] = now + 60_000;
            }
        }
        // Запоминаем устройство только вместе с ключом и только если есть кому его выдать: запись без ключа
        // пускала бы любого, кто знает id телефона (он передаётся по сети открытым текстом).
        string? token = null;
        if (allow && remember && r.ClientId.Length > 0 && live.Any(x => !x.Legacy))
        {
            token = NewToken();
            Settings.Trust(r.ClientId, r.DeviceName, Hash(token));
        }
        foreach (var s in live)
        {
            if (allow) s.Accept(s.Legacy ? null : token);
            else if (timeout) s.Deny("approval", "No answer on the PC");
            else s.Deny("denied", "Connection rejected on the PC");
        }
        LogMsg(timeout ? $"{r.DeviceName}: нет ответа на запрос подключения"
            : allow ? $"{r.DeviceName}: подключение разрешено{(token != null ? " и запомнено" : "")}" : $"{r.DeviceName}: подключение отклонено");
        r.RaiseFinished();
    }

    ApprovalRequest[] Approvals() { lock (_lock) return _approvals.ToArray(); }

    static void Expire(Dictionary<string, long> d, long now)
    {
        foreach (var k in d.Where(kv => kv.Value <= now).Select(kv => kv.Key).ToList()) d.Remove(k);
    }

    static string TempKey(string clientId, IPAddress ip) => clientId + "|" + ip;

    static string NewToken() => Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    /// <summary>Что хранится на ПК: ключ HMAC для проверки доказательства (SHA-256 ключа доступа, hex).</summary>
    static string Hash(string token) => Convert.ToHexString(AuthProof.Key(token));

    public void Dispose()
    {
        Stop();
        lock (_lock) { _speakers = Array.Empty<ClientSession>(); UpdateLoopbackLocked(); }
        _muter.Restore();
        _watcher.Dispose();
    }
}

/// <summary>Запрос разрешения на подключение незнакомого устройства.</summary>
public sealed class ApprovalRequest
{
    readonly AudioServer _server;
    public string ClientId { get; }
    public string DeviceName { get; }
    public IPAddress Address { get; }
    /// <summary>Можно ли запомнить устройство: у приложения есть id и оно понимает ключи доступа.</summary>
    public bool CanRemember { get; }
    internal readonly List<ClientSession> Sessions = new();
    internal bool Done;
    /// <summary>Запрос закрыт: ответом, по таймауту или остановкой сервера.</summary>
    public event Action? Finished;

    internal ApprovalRequest(AudioServer server, string clientId, string name, IPAddress address, bool canRemember)
    {
        _server = server; ClientId = clientId; DeviceName = name; Address = address; CanRemember = canRemember;
    }

    public void Resolve(bool allow, bool remember) => _server.Resolve(this, allow, remember);
    internal void RaiseFinished() => Finished?.Invoke();
}
