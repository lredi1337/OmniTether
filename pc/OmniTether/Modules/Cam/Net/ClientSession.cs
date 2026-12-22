using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using CamTether.Server.Video;
using OmniTether.Link;

namespace CamTether.Server.Net;

/// <summary>Подключённый телефон: сопряжение, управление и приём видео.</summary>
public sealed class ClientSession
{
    readonly CamServer _server;
    readonly TcpClient? _tcp;
    /// <summary>Канал общего подключения OmniTether: телефон уже проверен, шифрует сам поток. null — старое приложение.</summary>
    readonly LinkChannel? _link;
    readonly Stream _stream;
    readonly object _writeLock = new();
    readonly CancellationTokenSource _closed = new();
    int _shutdown;

    public uint Id { get; }
    public IPEndPoint Remote { get; }
    public string DeviceName { get; private set; } = "?";
    public string DeviceId { get; private set; } = "";
    public string AppVersion { get; private set; } = "";
    public bool Ready { get; private set; }
    /// <summary>
    /// welcome уже уходит: входящие stream и видео принимаются с этого момента. Ready (для исходящих команд) ставится
    /// после отправки welcome — иначе команда могла бы уйти раньше него, а stream, присланный сразу после welcome, — потеряться.
    /// </summary>
    volatile bool _acceptIn;
    public bool Pending { get; private set; }
    /// <summary>Рукопожатие пройдено: кадры шифруются в обе стороны.</summary>
    /// <summary>Телефон пришёл через общее подключение OmniTether.</summary>
    public bool Linked => _link != null;
    public bool Keyed => _link != null || _rx != null;
    /// <summary>Код сверки для первого сопряжения (тот же показан на телефоне).</summary>
    public string? PairCode { get; private set; }
    public DateTime ConnectedAt { get; } = DateTime.Now;
    public long LastRxTicks { get; private set; } = Environment.TickCount64;

    public VideoPipeline Video { get; } = new();

    // состояние камеры телефона (из сообщения stream)
    public bool Streaming { get; private set; }
    /// <summary>Телефон на паузе: камера на ПК никому не нужна (см. CamServer.UpdateDemand).</summary>
    public bool Standby { get; private set; }
    /// <summary>Почему телефон не снимает (нет доступа, камера занята); null — не сообщал.</summary>
    public string? StreamError { get; private set; }
    bool _demand = true; // телефон после подключения снимает сам, пока ПК не скажет иначе
    /// <summary>Что последним сказали телефону: снимать (true) или пауза.</summary>
    public bool Demand => _demand;
    public string Camera { get; private set; } = "back";
    public bool HasFront { get; private set; }
    public bool HasTorch { get; private set; }
    public bool Torch { get; private set; }
    public int StreamWidth { get; private set; }
    public int StreamHeight { get; private set; }
    public int StreamFps { get; private set; }
    public int Bitrate { get; private set; }
    public int RttMs { get; private set; } = -1;
    public int Battery { get; private set; } = -1;

    // сборка видеокадра из частей
    byte[] _au = new byte[256 * 1024];
    int _auLen;
    uint _auFrame;
    bool _auOk;

    // рукопожатие и шифрование
    byte[]? _helloBytes, _challengeBytes, _commit, _ns;
    EcdhKey? _ecdh;
    bool _authSeen;
    FrameCipher? _rx, _tx;      // _rx — только поток чтения, _tx — под _writeLock

    public CancellationToken Closed => _closed.Token;

    public ClientSession(CamServer server, TcpClient tcp, uint id)
    {
        _server = server;
        _tcp = tcp;
        _tcp.NoDelay = true;
        _tcp.ReceiveBufferSize = 1 << 20;
        _stream = tcp.GetStream();
        _stream.WriteTimeout = 3000;
        Id = id;
        Remote = (IPEndPoint)tcp.Client.RemoteEndPoint!;
        InitVideo();
    }

    public ClientSession(CamServer server, LinkChannel link, uint id)
    {
        _server = server;
        _link = link;
        _stream = link.Stream;
        Id = id;
        Remote = link.Remote;
        DeviceName = link.Session.DeviceName;
        DeviceId = link.Session.DeviceId;
        AppVersion = link.Session.AppVersion;
        _helloSeen = true;
        InitVideo();
    }

    void InitVideo()
    {
        Video.UserTransform = () => (_server.Settings.UserRotation, _server.Settings.Mirror);
        Video.KeyframeNeeded += () => { if (Ready) Send(new JsonObject { ["t"] = "keyframe" }); };
        Video.Log += m => _server.LogMsg($"{DeviceName}: {m}");
    }

    public void Run()
    {
        if (_link != null) Accept(null, "общее подключение");
        _ = Task.Run(ReadLoop);
    }

    async Task ReadLoop()
    {
        var head = new byte[3];
        var buf = new byte[65536];
        string reason = "соединение закрыто";
        try
        {
            while (!_closed.IsCancellationRequested)
            {
                await _stream.ReadExactlyAsync(head, _closed.Token);
                int len = BinaryPrimitives.ReadUInt16BigEndian(head.AsSpan(1));
                await _stream.ReadExactlyAsync(buf.AsMemory(0, len), _closed.Token);
                LastRxTicks = Environment.TickCount64;
                byte kind = head[0];
                byte[] data;
                if (_link != null) data = buf[..len];
                else if (_rx != null)
                {
                    // после рукопожатия — только зашифрованные кадры; подделка или пропуск кадра рвёт соединение
                    if (kind != Proto.FrameSealed || !_rx.TryOpen(head, buf.AsSpan(0, len), out kind, out data))
                    { reason = "кадр не прошёл проверку подлинности"; break; }
                }
                else if (kind == Proto.FrameJson) data = buf[..len];
                else continue; // до рукопожатия — только JSON hello/auth

                if (kind == Proto.FrameJson)
                {
                    JsonObject? o = null;
                    try { o = JsonNode.Parse(Encoding.UTF8.GetString(data)) as JsonObject; } catch { }
                    bool keep = true;
                    if (o != null)
                    {
                        try { keep = Keyed ? HandleJson(o) : HandlePlain(o, data); }
                        catch (Exception ex) when (ex is InvalidOperationException or FormatException or ArgumentException)
                        { /* поле не того типа — пропускаем сообщение */ }
                    }
                    if (!keep) { reason = "до свидания"; break; }
                }
                else if (kind == Proto.FrameVideo && _acceptIn && Keyed) OnVideoChunk(data);
            }
        }
        catch (EndOfStreamException) { reason = "телефон отключился"; }
        catch (OperationCanceledException) { reason = "закрыто"; }
        catch (IOException) { reason = "связь прервалась"; }
        catch (ObjectDisposedException) { }
        catch (Exception ex) { reason = ex.Message; }
        Shutdown();
        _server.RemoveSession(this, reason);
    }

    /// <summary>Часть кадра H.264: [frameNo u32][flags u8][ptsUs u64][данные]. TCP сохраняет порядок — части идут подряд.</summary>
    void OnVideoChunk(byte[] d)
    {
        if (d.Length < Proto.VideoHeader) return;
        uint frame = BinaryPrimitives.ReadUInt32BigEndian(d);
        byte flags = d[4];
        ulong pts = BinaryPrimitives.ReadUInt64BigEndian(d.AsSpan(5));
        int n = d.Length - Proto.VideoHeader;
        if ((flags & Proto.VideoFirst) != 0) { _auLen = 0; _auFrame = frame; _auOk = true; }
        else if (!_auOk || frame != _auFrame) { _auOk = false; return; }
        if (_auLen + n > Proto.MaxAccessUnit) { _auOk = false; return; }
        if (_auLen + n > _au.Length) Array.Resize(ref _au, Math.Max(_auLen + n, _au.Length * 2));
        Buffer.BlockCopy(d, Proto.VideoHeader, _au, _auLen, n);
        _auLen += n;
        if ((flags & Proto.VideoLast) != 0)
        {
            _auOk = false;
            Video.Push(_au.AsSpan(0, _auLen).ToArray(), (flags & Proto.VideoKey) != 0, pts);
        }
    }

    /// <summary>Открытые сообщения до установки ключей: только hello и auth. false — закрыть соединение.</summary>
    bool HandlePlain(JsonObject o, byte[] raw)
    {
        switch (Str(o, "t"))
        {
            case "hello": OnHello(o, raw); return true;
            case "auth": return OnAuth(o);
            case "bye": return false;
        }
        return true;
    }

    /// <summary>Зашифрованные сообщения. Возвращает false, если клиент попрощался.</summary>
    bool HandleJson(JsonObject o)
    {
        string t = Str(o, "t") ?? "";
        switch (t)
        {
            case "ping":
                if (o["rtt"] is JsonValue rv && rv.TryGetValue<int>(out var rtt)) RttMs = rtt;
                if (o["bat"] is JsonValue bv && bv.TryGetValue<int>(out var bat)) Battery = bat;
                Send(new JsonObject { ["t"] = "pong", ["ts"] = o["ts"]?.DeepClone(), ["fps"] = Math.Round(Video.Fps, 1) });
                return true;
            case "bye": return false;
        }
        if (!_acceptIn) return true;
        if (t == "stream") OnStream(o);
        return true;
    }

    void OnStream(JsonObject o)
    {
        bool on = o["on"] is JsonValue v && v.TryGetValue<bool>(out var b) && b;
        int w = Int(o, "w"), h = Int(o, "h");
        bool wasStreaming = Streaming;
        bool standby = o["standby"] is JsonValue sv0 && sv0.TryGetValue<bool>(out var sb0) && sb0;
        // на паузе размер может быть ещё неизвестен (камера не запускалась) — телефон всё равно готов снимать
        Streaming = on && ((w > 0 && h > 0) || standby);
        if (Streaming && w > 0 && h > 0)
        {
            StreamWidth = w; StreamHeight = h;
            StreamFps = Math.Clamp(Int(o, "fps"), 1, 120);
            Bitrate = Int(o, "bitrate");
            Video.NominalFps = StreamFps;
            Video.SetHint(w, h);
        }
        Video.PhoneRotation = ((Int(o, "rot") % 360) + 360) % 360 / 90 * 90;
        Video.PhoneMirror = o["mirror"] is JsonValue mv && mv.TryGetValue<bool>(out var m) && m;
        Camera = Str(o, "cam") ?? Camera;
        HasFront = (o["cams"] as JsonArray)?.Any(x => x?.ToString() == "front") == true;
        HasTorch = o["hasTorch"] is JsonValue hv && hv.TryGetValue<bool>(out var ht) && ht;
        Torch = o["torch"] is JsonValue tv && tv.TryGetValue<bool>(out var tt) && tt;
        StreamError = on || Str(o, "err") is not { Length: > 0 } e ? null : e.Length > 160 ? e[..160] : e;
        Standby = o["standby"] is JsonValue sv && sv.TryGetValue<bool>(out var sb) && sb;
        if (Streaming != wasStreaming)
            _server.LogMsg(!Streaming ? $"{DeviceName}: трансляция на паузе" : w > 0 ? $"{DeviceName}: камера {(Camera == "front" ? "фронтальная" : "основная")}, {w}×{h}, {StreamFps} к/с" : $"{DeviceName}: готов, камера включится, когда её откроют на ПК");
        _server.UpdateActive();
        _server.NotifyChanged();
    }

    // ───────── команды телефону ─────────

    /// <summary>Включить или поставить на паузу камеру телефона (шлём только изменения).</summary>
    public void SetDemand(bool on)
    {
        if (!Ready || on == _demand) return;
        _demand = on;
        Send(new JsonObject { ["t"] = "demand", ["on"] = on });
    }

    // команды из окна — не в потоке интерфейса: запись в медленную сеть может ждать до 3 с
    public void SwitchCamera()
    {
        string facing = Camera == "front" ? "back" : "front";
        _ = Task.Run(() => Send(new JsonObject { ["t"] = "cam", ["facing"] = facing }));
    }
    public void SetTorch(bool on) => _ = Task.Run(() => Send(new JsonObject { ["t"] = "torch", ["on"] = on }));

    // ───────── рукопожатие ─────────

    void OnHello(JsonObject o, byte[] raw)
    {
        if (_helloSeen) return;
        _helloSeen = true;
        int proto = o["proto"] is JsonValue pv && pv.TryGetValue<int>(out var pi) ? pi : 0;
        DeviceName = CleanName(Str(o, "device")) ?? Remote.Address.ToString();
        DeviceId = Trim(Str(o, "id"), 128) ?? "";
        AppVersion = Trim(Str(o, "ver"), 32) ?? "";
        _commit = Proto.FromB64(Str(o, "commit"), 32);
        if (proto != Proto.Version || _commit == null)
        {
            SendPlain(new JsonObject { ["t"] = "error", ["code"] = "proto", ["msg"] = "Unsupported protocol version" });
            _ = CloseSoon();
            return;
        }
        if (DeviceId.Length == 0) DeviceId = "anon-" + Remote.Address;
        _helloBytes = raw;
        _ecdh = new EcdhKey();
        _ns = Handshake.Random(Handshake.NonceLen);
        var s = _server.Settings;
        _challengeBytes = Proto.Json(new JsonObject
        {
            ["t"] = "challenge", ["proto"] = Proto.Version, ["id"] = s.ServerId,
            ["ns"] = Proto.B64(_ns), ["epk"] = Proto.B64(_ecdh.Public), ["pair"] = s.IsPairWindowOpen,
        });
        SendRaw(Proto.MakeFrame(Proto.FrameJson, _challengeBytes));
    }

    /// <summary>
    /// Ответ телефона: раскрытый ключ ECDH и доказательство знания секрета (токена, ключа из QR или ничего — для нового
    /// устройства). Токен по сети не передаётся. false — проверка не пройдена, соединение закрывается.
    /// </summary>
    bool OnAuth(JsonObject o)
    {
        if (_authSeen || _helloBytes == null || _challengeBytes == null || _ecdh == null) return true;
        _authSeen = true;
        var s = _server.Settings;
        string mode = Str(o, "mode") ?? "";
        var epkC = Proto.FromB64(Str(o, "epk"), Handshake.PubLen);
        var nc = Proto.FromB64(Str(o, "nc"), Handshake.NonceLen);
        var proof = Proto.FromB64(Str(o, "proof"), Handshake.ProofLen);
        string? psk = mode switch
        {
            Handshake.ModeToken => s.TokenOf(DeviceId),
            Handshake.ModePair => s.OpenPairKey(),
            Handshake.ModeNew => "",
            _ => null,
        };
        SessionKeys? keys = null;
        if (epkC != null && nc != null && proof != null && psk != null
            && CryptographicOperations.FixedTimeEquals(Handshake.Commit(epkC, nc), _commit))
        {
            try
            {
                var dh = _ecdh.Agree(epkC);
                var th = Handshake.Transcript(_helloBytes, _challengeBytes, epkC, nc);
                keys = Handshake.Derive(dh, mode, psk.Length == 0 ? null : psk, th);
                CryptographicOperations.ZeroMemory(dh);
                if (!CryptographicOperations.FixedTimeEquals(keys.Proof, proof)) keys = null;
                // ключ из QR-кода одноразовый: сгорает при первом сопряжении (второй телефон по тому же QR не войдёт)
                else if (mode == Handshake.ModePair && !s.ConsumePairKey(psk)) keys = null;
            }
            catch (CryptographicException) { keys = null; }
        }
        _ecdh.Dispose(); _ecdh = null;
        if (keys == null)
        {
            _server.LogMsg($"{DeviceName} ({Remote.Address}): не прошёл проверку ключа ({mode})");
            SendPlain(new JsonObject { ["t"] = "error", ["code"] = "auth", ["msg"] = "Authentication failed" });
            _ = CloseSoon();
            return true; // CloseSoon сам закроет, а последний кадр успеет уйти
        }
        lock (_writeLock) _tx = new FrameCipher(keys.S2C);
        _rx = new FrameCipher(keys.C2S);

        switch (mode)
        {
            case Handshake.ModeToken: s.Touch(DeviceId, DeviceName); Accept(null, "известное устройство"); return true;
            case Handshake.ModePair: Accept(s.Trust(DeviceId, DeviceName), "сопряжение по QR-коду"); return true;
        }
        if (!s.RequireApproval) { Accept(s.Trust(DeviceId, DeviceName), "подтверждение отключено"); return true; }

        // защита от засыпания окнами «Разрешить»: одно окно на IP и пауза после отказа
        if (!_server.TryBeginPending(this))
        {
            Send(new JsonObject { ["t"] = "error", ["code"] = "denied", ["msg"] = "Too many requests, try later" });
            _ = CloseSoon();
            return true;
        }
        PairCode = keys.Sas;
        Pending = true;
        Send(new JsonObject { ["t"] = "pending" });
        _server.LogMsg($"{DeviceName} ({Remote.Address}) просит доступ, код {PairCode} — ждём подтверждения на ПК");
        _server.NotifyChanged();
        _ = Task.Run(async () =>
        {
            bool ok = false;
            try { ok = await _server.Approve(this); }
            catch (Exception ex) { _server.LogMsg($"{DeviceName}: не удалось спросить разрешение — {ex.Message}"); }
            Pending = false;
            _server.EndPending(this, ok);
            if (_closed.IsCancellationRequested) return;
            if (ok) Accept(s.Trust(DeviceId, DeviceName), "разрешено на ПК");
            else
            {
                _server.LogMsg($"{DeviceName}: доступ запрещён");
                Send(new JsonObject { ["t"] = "error", ["code"] = "denied", ["msg"] = "Access denied on the PC" });
                await CloseSoon();
            }
        });
        return true;
    }

    /// <summary>token — новый секрет устройства (только при сопряжении; уходит уже зашифрованным).</summary>
    void Accept(string? token, string how)
    {
        var s = _server.Settings;
        var w = new JsonObject
        {
            ["t"] = "welcome", ["proto"] = Proto.Version, ["name"] = s.EffectiveName, ["id"] = s.ServerId, ["session"] = Id,
        };
        if (token != null) w["token"] = token;
        _acceptIn = true;
        lock (_writeLock) // никакая команда не уйдёт между welcome и Ready
        {
            Send(w);
            Ready = true;
        }
        _server.LogMsg($"Подключено: {DeviceName} ({Remote.Address}), {how}");
        _server.NotifyChanged();
    }

    bool _helloSeen;
    public bool HelloSeen => _helloSeen;

    static string? Trim(string? s, int max) => string.IsNullOrWhiteSpace(s) ? null : s.Length > max ? s[..max] : s;

    static string? Str(JsonObject o, string key) => o[key] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
    static int Int(JsonObject o, string key) => o[key] is JsonValue v && v.TryGetValue<int>(out var i) ? i : 0;

    /// <summary>Имя для окна подтверждения: без переводов строк и управляющих символов (в т. ч. bidi).</summary>
    static string? CleanName(string? s)
    {
        if (s == null) return null;
        var sb = new StringBuilder();
        foreach (char c in s)
        {
            var cat = char.GetUnicodeCategory(c);
            if (cat is System.Globalization.UnicodeCategory.Control or System.Globalization.UnicodeCategory.Format
                or System.Globalization.UnicodeCategory.LineSeparator or System.Globalization.UnicodeCategory.ParagraphSeparator) continue;
            sb.Append(c);
        }
        return Trim(sb.ToString().Trim(), 40);
    }

    /// <summary>Сообщение телефону: после рукопожатия — зашифрованным кадром.</summary>
    public void Send(JsonObject o)
    {
        var json = Proto.Json(o);
        try
        {
            lock (_writeLock)
            {
                if (_tx != null) _stream.Write(_tx.Seal(Proto.FrameJson, json));
                else _stream.Write(Proto.MakeFrame(Proto.FrameJson, json));
            }
        }
        catch { Shutdown(); }
    }

    /// <summary>Открытый кадр — только до установки ключей (challenge, error).</summary>
    void SendPlain(JsonObject o) => SendRaw(Proto.MakeJsonFrame(o));

    void SendRaw(byte[] f)
    {
        try { lock (_writeLock) _stream.Write(f); }
        catch { Shutdown(); }
    }

    public void Shutdown()
    {
        if (Interlocked.Exchange(ref _shutdown, 1) == 1) return;
        Streaming = false;
        Video.Active = false;
        try { _closed.Cancel(); } catch { }
        try { _tcp?.Close(); } catch { }
        _link?.Close();
        try { _ecdh?.Dispose(); } catch { }
        Video.Dispose();
    }

    /// <summary>Отключить с ПК (кнопка «Отключить»).</summary>
    public void Kick()
    {
        if (_link != null) { _link.Session.Request(_link.Name, false); return; } // телефон выключит функцию сам
        Ready = false;
        _acceptIn = false;
        Streaming = false;
        Video.Active = false;
        _server.UpdateActive();
        _ = Task.Run(async () =>
        {
            Send(new JsonObject { ["t"] = "error", ["code"] = "kicked", ["msg"] = "Disconnected on the PC" });
            await CloseSoon();
        });
    }

    /// <summary>
    /// Закрыть так, чтобы последний кадр (error) дошёл: сначала закрываем запись, потом ждём.
    /// Иначе Close() при непрочитанных данных шлёт RST, и телефон видит просто обрыв.
    /// </summary>
    async Task CloseSoon()
    {
        try { _tcp?.Client.Shutdown(SocketShutdown.Send); } catch { }
        _link?.ShutdownSend();
        try { await Task.Delay(300); } catch { }
        Shutdown();
    }
}
