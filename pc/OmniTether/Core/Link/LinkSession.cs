using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using CamTether.Server.Net;
using static OmniTether.Link.LinkProto;

namespace OmniTether.Link;

/// <summary>
/// Управляющее соединение телефона: рукопожатие, сопряжение, состояние функций и просьбы включить или выключить их.
/// Звук, видео и ввод идут отдельными каналами (<see cref="LinkChannel"/>).
/// </summary>
public sealed class LinkSession
{
    readonly LinkServer _server;
    readonly TcpClient _tcp;
    readonly NetworkStream _stream;
    readonly object _writeLock = new();
    readonly CancellationTokenSource _closed = new();
    int _shutdown;

    byte[]? _helloBytes, _challengeBytes, _commit;
    EcdhKey? _ecdh;
    bool _authSeen;
    FrameCipher? _rx, _tx; // _rx — только поток чтения, _tx — под _writeLock

    readonly HashSet<string> _nonces = new(); // уже использованные nc каналов
    internal byte[] ChanKey { get; private set; } = Array.Empty<byte>();

    /// <summary>Идентификатор сессии: по нему телефон открывает каналы.</summary>
    public string Sid { get; } = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
    static long _count;
    /// <summary>Порядковый номер подключения: больше — начато позже.</summary>
    internal long Number { get; } = Interlocked.Increment(ref _count);
    public IPEndPoint Remote { get; }
    public string DeviceName { get; private set; } = "?";
    public string DeviceId { get; private set; } = "";
    public string AppVersion { get; private set; } = "";
    public DateTime ConnectedAt { get; } = DateTime.Now;
    public long LastRxTicks { get; private set; } = Environment.TickCount64;
    public int RttMs { get; private set; } = -1;
    public int Battery { get; private set; } = -1;

    volatile bool _ready;
    /// <summary>Телефон проверен, каналы можно открывать.</summary>
    public bool Ready => _ready;
    public bool Keyed => _rx != null;
    public bool Pending { get; private set; }
    public string? PairCode { get; private set; }
    public CancellationToken Closed => _closed.Token;
    /// <summary>Окно подтверждения закрылось по времени: человек не ответил.</summary>
    public bool NoAnswer { get; set; }

    // ── состояние телефона (сообщение state) ──

    /// <summary>OmniTether на экране телефона: из фона Android не даёт включать камеру и микрофон.</summary>
    public bool Foreground { get; private set; }
    /// <summary>На телефоне разрешено включать функции с компьютера.</summary>
    public bool AllowRemote { get; private set; }
    /// <summary>Включённые функции: spk, mic, cam, mouse, kbd.</summary>
    public IReadOnlySet<string> On { get; private set; } = new HashSet<string>();
    public IReadOnlySet<string> Hidden { get; private set; } = new HashSet<string>();

    /// <summary>Что сейчас с просьбой включить или выключить функцию: текст для «Главной» и когда его убрать.</summary>
    readonly Dictionary<string, (bool On, string Text, long Until)> _asks = new();

    internal LinkSession(LinkServer server, TcpClient tcp)
    {
        _server = server;
        _tcp = tcp;
        _stream = tcp.GetStream();
        Remote = (IPEndPoint)tcp.Client.RemoteEndPoint!;
    }

    /// <summary>Включена ли на телефоне функция ПК (input — это мышь или клавиатура).</summary>
    public bool IsOn(string fn) => fn == "input" ? On.Contains("mouse") || On.Contains("kbd") : On.Contains(fn);
    public bool IsHidden(string fn) => fn == "input" ? Hidden.Contains("mouse") && Hidden.Contains("kbd") : Hidden.Contains(fn);

    // ───────── чтение ─────────

    internal async Task Run(JsonObject hello, byte[] raw)
    {
        string reason = "соединение закрыто";
        try
        {
            if (!OnHello(hello, raw)) { await CloseSoon(); return; }
            var head = new byte[3];
            var buf = new byte[65536];
            while (!_closed.IsCancellationRequested)
            {
                await _stream.ReadExactlyAsync(head, _closed.Token);
                int len = BinaryPrimitives.ReadUInt16BigEndian(head.AsSpan(1));
                await _stream.ReadExactlyAsync(buf.AsMemory(0, len), _closed.Token);
                LastRxTicks = Environment.TickCount64;
                byte kind = head[0];
                byte[] data;
                if (_rx != null)
                {
                    if (kind != FrameSealed || !_rx.TryOpen(head, buf.AsSpan(0, len), out kind, out data)) { reason = "кадр не прошёл проверку подлинности"; break; }
                }
                else data = buf[..len];
                if (kind != FrameJson) continue;
                JsonObject? o = null;
                try { o = JsonNode.Parse(Encoding.UTF8.GetString(data)) as JsonObject; } catch { }
                if (o == null) continue;
                if (_rx == null)
                {
                    if (Str(o, "t") == "auth" && !await OnAuth(o)) { await CloseSoon(); return; }
                }
                else if (!OnMessage(o)) { reason = "до свидания"; break; }
            }
        }
        catch (EndOfStreamException) { reason = "телефон отключился"; }
        catch (OperationCanceledException) { reason = "закрыто"; }
        catch (IOException) { reason = "связь прервалась"; }
        catch (ObjectDisposedException) { }
        catch (Exception ex) { reason = ex.Message; }
        finally
        {
            Shutdown();
            _server.RemoveSession(this, reason);
        }
    }

    bool OnHello(JsonObject o, byte[] raw)
    {
        DeviceName = CleanName(Str(o, "device")) ?? Remote.Address.ToString();
        DeviceId = Trim(Str(o, "id"), 128) ?? "";
        AppVersion = Trim(Str(o, "ver"), 32) ?? "";
        _commit = Proto.FromB64(Str(o, "commit"), 32);
        if (Int(o, "proto") != LinkProto.Version || _commit == null || DeviceId.Length == 0)
        {
            SendError("proto");
            return false;
        }
        _helloBytes = raw;
        _ecdh = new EcdhKey();
        var s = _server.Settings;
        _challengeBytes = Proto.Json(new JsonObject
        {
            ["t"] = "challenge", ["proto"] = LinkProto.Version, ["id"] = s.ServerId,
            ["ns"] = Proto.B64(Handshake.Random(Handshake.NonceLen)), ["epk"] = Proto.B64(_ecdh.Public), ["pair"] = s.Pairing.IsOpen,
        });
        SendRaw(Proto.MakeFrame(FrameJson, _challengeBytes));
        return true;
    }

    /// <summary>Раскрытый ключ телефона и доказательство знания секрета. false — отказ, соединение закрывается.</summary>
    async Task<bool> OnAuth(JsonObject o)
    {
        if (_authSeen || _helloBytes == null || _challengeBytes == null || _ecdh == null || _commit == null) return false;
        _authSeen = true;
        var s = _server.Settings;
        string mode = Str(o, "mode") ?? "";
        var epkC = Proto.FromB64(Str(o, "epk"), Handshake.PubLen);
        var nc = Proto.FromB64(Str(o, "nc"), Handshake.NonceLen);
        var proof = Proto.FromB64(Str(o, "proof"), Handshake.ProofLen);
        string? psk = mode switch
        {
            Handshake.ModeToken => s.TokenOf(DeviceId),
            Handshake.ModePair => s.Pairing.OpenKey(),
            Handshake.ModeNew => "",
            _ => null,
        };
        LinkKeys? keys = null;
        if (epkC != null && nc != null && proof != null && psk != null && CryptographicOperations.FixedTimeEquals(Handshake.Commit(epkC, nc), _commit))
        {
            try
            {
                var dh = _ecdh.Agree(epkC);
                keys = LinkCrypto.Derive(dh, mode, psk, Handshake.Transcript(_helloBytes, _challengeBytes, epkC, nc));
                CryptographicOperations.ZeroMemory(dh);
                if (!CryptographicOperations.FixedTimeEquals(keys.Proof, proof)) keys = null;
                // ключ из QR-кода сгорает при первом сопряжении
                else if (mode == Handshake.ModePair && !s.Pairing.Consume(psk)) keys = null;
            }
            catch (CryptographicException) { keys = null; }
        }
        _ecdh.Dispose(); _ecdh = null;
        if (keys == null)
        {
            _server.LogMsg($"{DeviceName} ({Remote.Address}): не прошёл проверку ключа ({mode})");
            SendError("auth");
            return false;
        }
        ChanKey = keys.Chan;
        lock (_writeLock) _tx = new FrameCipher(keys.S2C);
        _rx = new FrameCipher(keys.C2S);

        // телефон уже подключился заново, а это вход с прежнего соединения
        if (_server.HasNewer(this)) { SendError("replaced"); return false; }
        if (mode == Handshake.ModeToken) { s.Touch(DeviceId, DeviceName); Accept(null, "известное устройство"); return true; }
        if (mode == Handshake.ModePair) { Accept(s.Trust(DeviceId, DeviceName), "сопряжение по QR-коду"); return true; }
        if (!s.RequireApproval) { Accept(s.Trust(DeviceId, DeviceName), "подтверждение отключено"); return true; }

        PairCode = keys.Sas;
        if (!_server.TryBeginPending(this)) { SendError("denied"); return false; }
        SendJson(new JsonObject { ["t"] = "pending" });
        _server.LogMsg($"{DeviceName} ({Remote.Address}) просит доступ, код {PairCode} — ждём подтверждения на ПК");
        _server.NotifyChanged();
        // ждём ответа пользователя, а телефон тем временем продолжает слать ping — поэтому отдельной задачей
        _ = Task.Run(async () =>
        {
            bool ok = false;
            try { ok = await _server.Approve(this); }
            catch (Exception ex) { _server.LogMsg($"{DeviceName}: не удалось спросить разрешение — {ex.Message}"); }
            _server.EndPending(this, ok, answered: !NoAnswer && !_closed.IsCancellationRequested);
            if (_closed.IsCancellationRequested) return;
            if (ok && _server.HasNewer(this)) Kick("replaced");
            else if (ok) Accept(s.Trust(DeviceId, DeviceName), "разрешено на ПК");
            else
            {
                _server.LogMsg(NoAnswer ? $"{DeviceName}: на запрос не ответили" : $"{DeviceName}: доступ запрещён");
                SendError("denied");
                await CloseSoon();
            }
        });
        await Task.CompletedTask;
        return true;
    }

    internal void SetPending(bool on) => Pending = on;

    void Accept(string? token, string how)
    {
        var s = _server.Settings;
        var w = new JsonObject { ["t"] = "welcome", ["proto"] = LinkProto.Version, ["name"] = s.EffectiveName, ["id"] = s.ServerId, ["sid"] = Sid };
        if (token != null) w["token"] = token;
        _server.ReplaceOthers(this);
        lock (_writeLock) // никакая команда не уйдёт раньше welcome
        {
            SendJson(w);
            _ready = true;
        }
        _server.LogMsg($"Подключено: {DeviceName} ({Remote.Address}), {how}");
        _server.NotifyChanged();
    }

    bool OnMessage(JsonObject o)
    {
        string t = Str(o, "t") ?? "";
        if (t == "bye") return false;
        if (t == "ping")
        {
            RttMs = Int(o, "rtt", -1);
            int bat = Int(o, "bat", -1);
            if (bat is >= 0 and <= 100) Battery = bat;
            SendJson(new JsonObject { ["t"] = "pong", ["ts"] = o["ts"]?.DeepClone() });
            return true;
        }
        if (!_ready) return true;
        if (t == "state")
        {
            Foreground = Bool(o, "fg");
            AllowRemote = Bool(o, "allow");
            Hidden = Set(o, "hidden");
            On = Set(o, "on");
            lock (_asks)
                foreach (var fn in _asks.Where(a => a.Value.On == IsOn(a.Key)).Select(a => a.Key).ToList()) _asks.Remove(fn);
            _server.NotifyChanged();
        }
        else if (t == "res" && Str(o, "fn") is string fn && Channels.Contains(fn) && !Bool(o, "ok"))
        {
            string why = Str(o, "why") switch
            {
                "bg" => "откройте OmniTether на телефоне — в фоне Android не даёт включить",
                "off" => "на телефоне запрещено включать функции с компьютера",
                "hidden" => "функция скрыта в настройках телефона",
                "perm" => "разрешите доступ на экране телефона",
                _ => "телефон отказал",
            };
            lock (_asks) _asks[fn] = (true, why, Environment.TickCount64 + 12_000);
            _server.LogMsg($"{DeviceName}: {why}");
            _server.NotifyChanged();
        }
        return true;
    }

    // ───────── просьбы телефону ─────────

    /// <summary>Попросить телефон включить или выключить функцию (spk, mic, cam, input).</summary>
    public void Request(string fn, bool on)
    {
        if (!_ready) return;
        lock (_asks) _asks[fn] = (on, on ? "просим телефон включить…" : "выключаем…", Environment.TickCount64 + 6_000);
        _ = Task.Run(() => SendJson(new JsonObject { ["t"] = "set", ["fn"] = fn, ["on"] = on }));
        _server.NotifyChanged();
    }

    /// <summary>Пояснение к последней просьбе по этой функции или null.</summary>
    public string? AskText(string fn)
    {
        lock (_asks)
        {
            if (!_asks.TryGetValue(fn, out var a)) return null;
            if (Environment.TickCount64 < a.Until) return a.Text;
            _asks.Remove(fn);
            return null;
        }
    }

    /// <summary>Каждый nc годится один раз: перехваченный attach повторить нельзя.</summary>
    internal bool TakeNonce(string nc)
    {
        lock (_nonces) return _nonces.Count < 100_000 && _nonces.Add(nc);
    }

    // ───────── отправка и закрытие ─────────

    internal void SayBye()
    {
        SendJson(new JsonObject { ["t"] = "bye" });
        try { _tcp.Client.Shutdown(SocketShutdown.Send); } catch { }
    }

    internal void SayAvailable()
    {
        if (_ready) _ = Task.Run(() => SendJson(new JsonObject { ["t"] = "avail" }));
    }

    void SendError(string code) => SendJson(new JsonObject { ["t"] = "error", ["code"] = code });

    void SendJson(JsonObject o)
    {
        var json = Proto.Json(o);
        try { lock (_writeLock) _stream.Write(_tx != null ? _tx.Seal(FrameJson, json) : Proto.MakeFrame(FrameJson, json)); }
        catch { Shutdown(); }
    }

    void SendRaw(byte[] f)
    {
        try { lock (_writeLock) _stream.Write(f); }
        catch { Shutdown(); }
    }

    /// <summary>Отключить телефон целиком: «Забыть», остановка сервера или новое подключение того же телефона.</summary>
    internal void Kick(string code)
    {
        _ready = false;
        _ = Task.Run(async () => { SendError(code); await CloseSoon(); });
    }

    /// <summary>Закрыть после отправки последнего кадра: мгновенный Close() при непрочитанных данных шлёт RST, и телефон не увидит причину.</summary>
    async Task CloseSoon()
    {
        try { _tcp.Client.Shutdown(SocketShutdown.Send); } catch { }
        try { await Task.Delay(300); } catch { }
        Shutdown();
    }

    internal void Shutdown()
    {
        if (Interlocked.Exchange(ref _shutdown, 1) == 1) return;
        _ready = false;
        try { _closed.Cancel(); } catch { }
        try { _tcp.Close(); } catch { }
        try { _ecdh?.Dispose(); } catch { }
    }

    static string? Trim(string? s, int max) => string.IsNullOrWhiteSpace(s) ? null : s.Length > max ? s[..max] : s;

    /// <summary>Имя для окна подтверждения: без переводов строк и управляющих символов (в т. ч. bidi).</summary>
    static string? CleanName(string? s)
    {
        if (s == null) return null;
        var sb = new StringBuilder();
        foreach (char c in s)
            if (char.GetUnicodeCategory(c) is not (System.Globalization.UnicodeCategory.Control or System.Globalization.UnicodeCategory.Format
                or System.Globalization.UnicodeCategory.LineSeparator or System.Globalization.UnicodeCategory.ParagraphSeparator)) sb.Append(c);
        return Trim(sb.ToString().Trim(), 40);
    }
}
