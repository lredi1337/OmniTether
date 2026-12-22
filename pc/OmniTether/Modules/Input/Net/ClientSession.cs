using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using MouseTether.Server.Input;
using OmniTether.Link;

namespace MouseTether.Server.Net;

/// <summary>Подключённый телефон: TCP-управление, сопряжение и разбор команд ввода.</summary>
public sealed class ClientSession
{
    readonly InputServer _server;
    readonly TcpClient? _tcp;
    /// <summary>Канал общего подключения OmniTether: телефон уже проверен, шифрует канал. null — старое приложение.</summary>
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
    public bool Pending { get; private set; }
    /// <summary>Рукопожатие v2 пройдено: кадры шифруются в обе стороны.</summary>
    /// <summary>Телефон пришёл через общее подключение OmniTether.</summary>
    public bool Linked => _link != null;
    public bool Keyed => _link != null || _rx != null;
    /// <summary>Код сверки для первого сопряжения (тот же показан на телефоне).</summary>
    public string? PairCode { get; private set; }
    public InputContext Input { get; }
    public DateTime ConnectedAt { get; } = DateTime.Now;
    public long LastRxTicks { get; private set; } = Environment.TickCount64;
    public long LastInputTicks { get; private set; }
    public long UdpPackets;
    public long TcpPackets;
    public long Events;
    uint _lastSeq;
    ulong _seqWindow; // какие из 64 предыдущих seq уже были — опоздавший пакет не теряется, повтор отбрасывается
    bool _haveSeq;
    readonly object _seqLock = new();

    // рукопожатие и шифрование (протокол v2)
    byte[]? _helloBytes, _challengeBytes, _commit, _ns;
    EcdhKey? _ecdh;
    bool _authSeen;
    FrameCipher? _rx, _tx;      // _rx — только поток чтения, _tx — под _writeLock
    PacketCipher? _udpCipher;   // под _seqLock

    public CancellationToken Closed => _closed.Token;

    /// <summary>Движение идёт по UDP (если от клиента пришёл хоть один UDP-пакет за последние секунды).</summary>
    public long LastUdpTicks { get; private set; }
    long _lastTcpMotion;
    public string Transport => Environment.TickCount64 - Math.Max(_lastTcpMotion, LastUdpTicks) >= 10000
        || (_lastTcpMotion == 0 && LastUdpTicks == 0) ? "" : LastUdpTicks > _lastTcpMotion ? "UDP" : "TCP";

    public ClientSession(InputServer server, TcpClient tcp, uint id, IInputSink sink)
    {
        _server = server;
        _tcp = tcp;
        _tcp.NoDelay = true;
        _stream = tcp.GetStream();
        _stream.WriteTimeout = 3000;
        Id = id;
        Remote = (IPEndPoint)tcp.Client.RemoteEndPoint!;
        Input = new InputContext(sink);
    }

    public ClientSession(InputServer server, LinkChannel link, uint id, IInputSink sink)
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
        Input = new InputContext(sink);
        link.Received = d => { if (HandleMotion(d)) MarkUdp(); };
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
                else if (kind == Proto.FramePacket)
                {
                    if (_link != null ? HandleMotion(data) : HandlePacket(data)) { TcpPackets++; _lastTcpMotion = Environment.TickCount64; }
                }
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

    /// <summary>Открытые сообщения до установки ключей: только hello и auth. false — закрыть соединение.</summary>
    bool HandlePlain(JsonObject o, byte[] raw)
    {
        switch (Str(o, "t"))
        {
            case "hello": OnHello(o, raw); return true;
            case "auth": return OnAuth(o);
            case "bye": return false;
        }
        return true; // пинги и ввод до рукопожатия не принимаются и не держат слот
    }

    /// <summary>Зашифрованные сообщения. Возвращает false, если клиент попрощался.</summary>
    bool HandleJson(JsonObject o)
    {
        string t = Str(o, "t") ?? "";
        switch (t)
        {
            case "ping":
                Send(new JsonObject { ["t"] = "pong", ["ts"] = o["ts"]?.DeepClone(), ["udp"] = Interlocked.Read(ref UdpPackets) });
                return true;
            case "bye": return false;
        }
        if (!Ready) return true;
        LastInputTicks = Environment.TickCount64;
        Events++;
        switch (t)
        {
            case "btn":
                var b = Str(o, "b") switch { "right" => MouseButton.Right, "middle" => MouseButton.Middle, _ => MouseButton.Left };
                Input.Button(b, Str(o, "a") ?? "click");
                break;
            case "text":
                var s = Str(o, "s");
                if (s is { Length: > 4096 })
                {
                    Send(new JsonObject { ["t"] = "error", ["code"] = "text_limit",
                        ["msg"] = "Слишком длинный фрагмент текста. Обновите приложение на телефоне." });
                    return false;
                }
                if (!string.IsNullOrEmpty(s)) Input.Text(s);
                break;
            case "key":
                var mods = (o["m"] as JsonArray)?.Select(x => x is JsonValue v && v.TryGetValue<string>(out var m) ? m : "").ToList();
                if (!Input.KeyPress(Str(o, "k") ?? "", mods)) _server.LogMsg($"{DeviceName}: неизвестная клавиша «{o["k"]}»");
                break;
            case "keydown": Input.KeyHold(Str(o, "k") ?? "", true); break;
            case "keyup": Input.KeyHold(Str(o, "k") ?? "", false); break;
            case "releaseAll": Input.ReleaseAll(); break;
        }
        return true;
    }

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
            // клиент v1 (токен открытым текстом) сюда же: его токен не проверяем вовсе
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
        lock (_seqLock) _udpCipher = new PacketCipher(keys.Udp);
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
            ["t"] = "welcome", ["proto"] = Proto.Version, ["name"] = s.EffectiveName, ["id"] = s.ServerId,
            ["session"] = Id, ["udpPort"] = s.Port,
        };
        if (token != null) w["token"] = token;
        Send(w);
        Ready = true;
        _server.LogMsg($"Подключено: {DeviceName} ({Remote.Address}), {how}");
        _server.NotifyChanged();
    }

    /// <summary>
    /// Зашифрованный пакет MOVE/SCROLL из UDP или TCP. Возвращает true, если пакет подлинный и новый.
    /// Чужие, подделанные, повторённые пакеты отбрасываются; адрес отправителя значения не имеет — проверяет ключ.
    /// </summary>
    public bool HandlePacket(ReadOnlySpan<byte> raw)
    {
        if (!Ready) return false;
        InputPacket p;
        lock (_seqLock)
        {
            if (_udpCipher == null || !_udpCipher.TryOpen(raw, out p) || p.Session != Id) return false;
            if (!_haveSeq) { _haveSeq = true; _lastSeq = p.Seq; _seqWindow = 1; }
            else
            {
                int d = (int)(p.Seq - _lastSeq);
                if (d > 0)
                {
                    _seqWindow = d >= 64 ? 1 : (_seqWindow << d) | 1;
                    _lastSeq = p.Seq;
                }
                else
                {
                    if (d <= -64) return false;               // слишком старый
                    ulong bit = 1UL << -d;
                    if ((_seqWindow & bit) != 0) return false; // повтор
                    _seqWindow |= bit;                         // опоздал, но не был — сдвиги складываются
                }
            }
        }
        Apply(p.Type, p.A, p.B);
        return true;
    }

    /// <summary>Движение из канала OmniTether: [type][f32 a][f32 b]. Подлинность и повторы уже проверил канал.</summary>
    bool HandleMotion(ReadOnlySpan<byte> d)
    {
        if (!Ready || d.Length != 9) return false;
        float a = BinaryPrimitives.ReadSingleBigEndian(d[1..]), b = BinaryPrimitives.ReadSingleBigEndian(d[5..]);
        if (!float.IsFinite(a) || !float.IsFinite(b)) return false;
        Apply(d[0], a, b);
        return true;
    }

    void Apply(byte type, float a, float b)
    {
        LastInputTicks = Environment.TickCount64;
        if (type == Proto.TypeMove) Input.Move(a, b);
        else if (type == Proto.TypeScroll) Input.Scroll(a, b);
    }

    public void MarkUdp()
    {
        Interlocked.Increment(ref UdpPackets);
        LastUdpTicks = Environment.TickCount64;
    }

    bool _helloSeen;
    public bool HelloSeen => _helloSeen;

    static string? Trim(string? s, int max) => string.IsNullOrWhiteSpace(s) ? null : s.Length > max ? s[..max] : s;

    static string? Str(JsonObject o, string key) => o[key] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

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
        try { _closed.Cancel(); } catch { }
        Input.Close();
        try { _tcp?.Close(); } catch { }
        _link?.Close();
        try { _ecdh?.Dispose(); } catch { }
    }

    /// <summary>Отключить с ПК (кнопка «Отключить»).</summary>
    public void Kick()
    {
        if (_link != null) { _link.Session.Request(_link.Name, false); return; } // телефон выключит функцию сам
        Ready = false; // ввод больше не принимаем
        Input.ReleaseAll();
        Send(new JsonObject { ["t"] = "error", ["code"] = "kicked", ["msg"] = "Disconnected on the PC" });
        _ = CloseSoon();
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
