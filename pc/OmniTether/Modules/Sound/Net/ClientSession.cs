using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using OmniTether.Link;
using SoundTether.Server.Audio;
using SoundTether.Server.Protocol;

namespace SoundTether.Server.Net;

/// <summary>Одно подключённое устройство: управляющее TCP-соединение и его поток звука.</summary>
public sealed class ClientSession
{
    readonly AudioServer _server;
    readonly TcpClient? _tcp;
    /// <summary>Канал общего подключения OmniTether: телефон уже проверен, шифрует канал. null — старое приложение.</summary>
    readonly LinkChannel? _link;
    readonly Stream _ns;
    readonly CancellationTokenSource _cts = new();
    readonly Channel<byte[]> _out = Channel.CreateBounded<byte[]>(new BoundedChannelOptions(256)
    {
        FullMode = BoundedChannelFullMode.DropOldest, SingleReader = true,
    });
    int _closed;
    Task? _writeTask;
    long _lastRx = Environment.TickCount64;

    public uint Id { get; }
    public IPEndPoint Remote { get; }
    /// <summary>Адрес ПК, на который подключился клиент: входит в доказательство ключа.</summary>
    public IPAddress LocalAddress { get; }
    /// <summary>Одноразовое значение для доказательства ключа (выдаётся в сообщении auth).</summary>
    internal string? Nonce { get; private set; }
    public string DeviceName { get; private set; } = "?";
    public string ClientId { get; private set; } = "";
    volatile bool _ready, _pending;
    bool _helloDone, _awaitAuth;
    /// <summary>Подключение разрешено, обмен звуком возможен.</summary>
    public bool Ready => _ready;
    /// <summary>Ждёт ответа пользователя на ПК.</summary>
    public bool Pending => _pending;
    /// <summary>Приложение старой версии: не знает про ключи доступа и запрос разрешения.</summary>
    public bool Legacy { get; private set; } = true;
    public DateTime ConnectedAt { get; } = DateTime.Now;

    // Поток звука (управляется AudioServer под его блокировкой)
    public StreamParams? Params { get; internal set; }
    public AudioSender? Sender { get; internal set; }
    public AudioReceiver? Receiver { get; internal set; }
    public MicSink? Sink { get; internal set; }
    public volatile IPEndPoint? UdpEndpoint;

    public double RttMs { get; private set; } = -1;
    public int RemoteBufferMs { get; private set; } = -1;
    public long RemoteLost { get; private set; }
    public float RemoteLevelDb { get; private set; } = -100f;

    // Скорость передачи для статуса
    long _bytesIn;
    public long BytesIn => Interlocked.Read(ref _bytesIn);
    public void CountIn(int n) => Interlocked.Add(ref _bytesIn, n);

    public ClientSession(AudioServer server, TcpClient tcp, uint id)
    {
        _server = server;
        _tcp = tcp;
        _tcp.NoDelay = true;
        _ns = tcp.GetStream();
        Id = id;
        Remote = (IPEndPoint)tcp.Client.RemoteEndPoint!;
        LocalAddress = ((IPEndPoint)tcp.Client.LocalEndPoint!).Address.MapToIPv4();
    }

    public ClientSession(AudioServer server, LinkChannel link, uint id)
    {
        _server = server;
        _link = link;
        _ns = link.Stream;
        Id = id;
        Remote = link.Remote;
        LocalAddress = link.LocalAddress.MapToIPv4();
        DeviceName = link.Session.DeviceName;
        ClientId = link.Session.DeviceId;
        Legacy = false;
        _helloDone = true;
        link.Received = d => _server.HandleAudio(this, d, null);
    }

    /// <summary>Канал общего подключения (null — старое приложение).</summary>
    public LinkChannel? Link => _link;

    public void Run()
    {
        if (_link != null) Accept(null);
        _ = Task.Run(ReadLoop);
        _writeTask = Task.Run(WriteLoop);
        _ = Task.Run(KeepAliveLoop);
    }

    async Task ReadLoop()
    {
        var hdr = new byte[3];
        var buf = new byte[65536];
        try
        {
            var ct = _cts.Token;
            while (!ct.IsCancellationRequested)
            {
                await _ns.ReadExactlyAsync(hdr, ct);
                int len = BinaryPrimitives.ReadUInt16BigEndian(hdr.AsSpan(1));
                await _ns.ReadExactlyAsync(buf.AsMemory(0, len), ct);
                _lastRx = Environment.TickCount64;
                if (hdr[0] == Proto.FrameJson) HandleJson(Encoding.UTF8.GetString(buf, 0, len));
                else if (hdr[0] == Proto.FrameAudio)
                    _server.HandleAudio(this, buf.AsSpan(0, len), null);
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException) { }
        Close("disconnected");
    }

    async Task WriteLoop()
    {
        try
        {
            var ct = _cts.Token;
            while (await _out.Reader.WaitToReadAsync(ct))
                while (_out.Reader.TryRead(out var f))
                    await _ns.WriteAsync(f, ct);
        }
        catch { }
        Close("closed");
    }

    async Task KeepAliveLoop()
    {
        try
        {
            var ct = _cts.Token;
            while (!ct.IsCancellationRequested)
            {
                await Task.Delay(1000, ct);
                if (Environment.TickCount64 - _lastRx > 5000) { Close("timeout"); return; }
                // Подключение без hello (или зависшее на рукопожатии) не должно занимать место вечно.
                long age = (long)(DateTime.Now - ConnectedAt).TotalMilliseconds;
                if (!_ready && ((!_pending && age > 10_000) || age > 75_000)) { Close("handshake timeout"); return; }
                SendJson(new JsonObject { ["t"] = "ping", ["ts"] = Environment.TickCount64 });
            }
        }
        catch { }
    }

    void HandleJson(string text)
    {
        JsonObject? o;
        try { o = JsonNode.Parse(text) as JsonObject; } catch { return; }
        if (o == null) return;
        string? t = (string?)o["t"];

        if (!_ready && t != "hello" && t != "auth") return;
        switch (t)
        {
            case "hello":
                int proto = (int?)o["proto"] ?? 0;
                if (proto != Proto.Version)
                {
                    SendJson(new JsonObject { ["t"] = "error", ["code"] = "proto", ["msg"] = $"Unsupported protocol version {proto}, server speaks {Proto.Version}" });
                    _ = Task.Delay(300).ContinueWith(_ => Close("protocol mismatch"));
                    return;
                }
                if (_helloDone) return;
                _helloDone = true;
                DeviceName = Trim((string?)o["device"], 64) ?? Remote.Address.ToString();
                ClientId = Trim((string?)o["id"], 64) ?? "";
                Legacy = !(o["auth"] is JsonValue av && av.TryGetValue<int>(out int a) && a >= 1);
                if (Legacy) _server.Authorize(this, null);
                else
                {
                    // Сообщаем id сервера (приложение ищет ключ, выданный именно этим компьютером) и nonce:
                    // в ответ приходит не сам ключ, а HMAC от него (см. AuthProof).
                    _awaitAuth = true;
                    Nonce = AuthProof.NewNonce();
                    SendJson(new JsonObject { ["t"] = "auth", ["server"] = _server.Settings.ServerId, ["nonce"] = Nonce });
                }
                break;

            case "auth":
                if (!_awaitAuth) return;
                _awaitAuth = false;
                _server.Authorize(this, o["proof"] is JsonValue pv && pv.TryGetValue<string>(out var proof) ? Trim(proof, 128) : null);
                break;

            case "start":
                var p = StreamParams.FromJson(o);
                string? err = _server.StartStream(this, p);
                if (err == null) SendJson(p.ToJson("started"));
                else SendJson(new JsonObject { ["t"] = "error", ["code"] = "start", ["msg"] = err });
                break;

            case "stop":
                _server.StopStream(this);
                SendJson(new JsonObject { ["t"] = "stopped", ["reason"] = "user" });
                break;

            case "ping":
                SendJson(new JsonObject { ["t"] = "pong", ["ts"] = o["ts"]?.DeepClone() });
                break;

            case "pong":
                try { RttMs = Environment.TickCount64 - (long)o["ts"]!; } catch { }
                break;

            case "stats":
                RemoteBufferMs = (int?)o["bufferMs"] ?? -1;
                RemoteLost = (long?)o["lost"] ?? 0;
                break;

            case "level":
                RemoteLevelDb = (float?)o["db"] ?? -100f;
                break;

            case "bye":
                Close("bye");
                break;
        }
    }

    /// <summary>Подключение разрешено: отправить welcome (с новым ключом доступа, если он выдан).</summary>
    internal void Accept(string? token)
    {
        if (_closed != 0 || _ready) return;
        _pending = false;
        _ready = true;
        var w = new JsonObject
        {
            ["t"] = "welcome", ["proto"] = Proto.Version, ["name"] = _server.Settings.EffectiveName,
            ["session"] = Id, ["udpPort"] = _server.Settings.Port, ["server"] = _server.Settings.ServerId,
        };
        if (token != null) w["token"] = token;
        SendJson(w);
        _server.NotifyChanged();
        _server.LogMsg($"Подключено: {DeviceName} ({Remote.Address})");
    }

    internal void SendPending()
    {
        _pending = true;
        SendJson(new JsonObject { ["t"] = "pending" });
    }

    internal void Deny(string code, string msg)
    {
        _pending = false;
        SendJson(new JsonObject { ["t"] = "error", ["code"] = code, ["msg"] = msg });
        _ = Task.Delay(300).ContinueWith(_ => Close(code));
    }

    static string? Trim(string? s, int max) => string.IsNullOrWhiteSpace(s) ? null : (s.Length > max ? s[..max] : s);

    public void SendJson(JsonObject o)
    {
        if (_closed == 0) _out.Writer.TryWrite(Proto.MakeJsonFrame(o));
    }

    /// <summary>Отправка аудиопакета по выбранному транспорту.</summary>
    public void SendAudio(ReadOnlySpan<byte> packet)
    {
        if (_closed != 0) return;
        if (Params?.IsTcp == true) _out.Writer.TryWrite(Proto.MakeFrame(Proto.FrameAudio, packet));
        else
        {
            if (_link != null) { _link.SendDatagram(packet); return; }
            var ep = UdpEndpoint;
            if (ep != null) _server.SendUdp(packet, ep);
        }
    }

    public void Close(string reason)
    {
        if (Interlocked.Exchange(ref _closed, 1) != 0) return;
        try { _cts.Cancel(); } catch { }
        _out.Writer.TryComplete();
        try { _tcp?.Close(); } catch { }
        _link?.Close();
        _server.RemoveSession(this, reason);
    }

    /// <summary>Вежливое закрытие со стороны сервера (Стоп сервера / выход).</summary>
    public void Shutdown()
    {
        SendJson(new JsonObject { ["t"] = "bye" });
        _out.Writer.TryComplete();
        try { _writeTask?.Wait(300); } catch { }
        Close("server stopped");
    }
}
