using System.Buffers.Binary;
using System.Text;
using System.Text.Json.Nodes;

namespace SoundTether.Server.Protocol;

/// <summary>Константы и разбор пакетов протокола SoundTether v1 (см. protocol/PROTOCOL.md).</summary>
public static class Proto
{
    public const int Version = 1;
    public const byte Magic = 0xA7;
    public const int HeaderSize = 16;

    public const byte TypeAudio = 1;
    public const byte TypeUdpHello = 2;

    public const byte CodecPcm = 0;
    public const byte CodecOpus = 1;

    public const byte FrameJson = 1;
    public const byte FrameAudio = 2;

    public const int SampleRate = 48000;
    public const string DiscoverRequest = "SOUNDTETHER_DISCOVER 1";

    public static void WriteHeader(Span<byte> b, byte type, byte codec, byte channels, uint session, uint seq, uint ts)
    {
        b[0] = Magic; b[1] = type; b[2] = codec; b[3] = channels;
        BinaryPrimitives.WriteUInt32BigEndian(b[4..], session);
        BinaryPrimitives.WriteUInt32BigEndian(b[8..], seq);
        BinaryPrimitives.WriteUInt32BigEndian(b[12..], ts);
    }

    public static bool TryParseHeader(ReadOnlySpan<byte> b, out PacketHeader h)
    {
        h = default;
        if (b.Length < HeaderSize || b[0] != Magic) return false;
        h = new PacketHeader(b[1], b[2], b[3],
            BinaryPrimitives.ReadUInt32BigEndian(b[4..]),
            BinaryPrimitives.ReadUInt32BigEndian(b[8..]),
            BinaryPrimitives.ReadUInt32BigEndian(b[12..]));
        return true;
    }

    /// <summary>Кадр TCP: [kind u8][len u16][payload].</summary>
    public static byte[] MakeFrame(byte kind, ReadOnlySpan<byte> payload)
    {
        if (payload.Length > ushort.MaxValue) throw new ArgumentException("frame too large");
        var f = new byte[3 + payload.Length];
        f[0] = kind;
        BinaryPrimitives.WriteUInt16BigEndian(f.AsSpan(1), (ushort)payload.Length);
        payload.CopyTo(f.AsSpan(3));
        return f;
    }

    public static byte[] MakeJsonFrame(JsonObject o) => MakeFrame(FrameJson, Encoding.UTF8.GetBytes(o.ToJsonString()));

    public static byte CodecId(string? name) => name == "pcm" ? CodecPcm : CodecOpus;
    public static string CodecName(byte id) => id == CodecPcm ? "pcm" : "opus";
}

/// <summary>
/// Доказательство ключа доступа без его передачи (PROTOCOL.md, «Разрешение на подключение»).
/// Ключ HMAC — SHA-256 ключа доступа; сообщение привязано к id сервера, одноразовому nonce,
/// id клиента и IP-адресу, на который клиент подключился. Поддельный сервер в сети не получает ни ключа,
/// ни доказательства, годного для подключения к настоящему ПК: у того другой IP.
/// </summary>
public static class AuthProof
{
    const string Label = "SoundTether-auth-v1";

    public static string NewNonce() => Base64Url(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32));

    public static string Base64Url(byte[] b) => Convert.ToBase64String(b).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    /// <summary>Ключ HMAC из ключа доступа (на ПК хранится именно он, в виде hex).</summary>
    public static byte[] Key(string token) => System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(token));

    public static byte[] Compute(byte[] key, string serverId, string nonce, string clientId, string serverIp) =>
        System.Security.Cryptography.HMACSHA256.HashData(key, Encoding.UTF8.GetBytes($"{Label}\n{serverId}\n{nonce}\n{clientId}\n{serverIp}"));

    /// <summary>Проверка доказательства (hex) за постоянное время.</summary>
    public static bool Verify(string keyHex, string proofHex, string serverId, string nonce, string clientId, string serverIp)
    {
        try
        {
            var expected = Compute(Convert.FromHexString(keyHex), serverId, nonce, clientId, serverIp);
            var got = Convert.FromHexString(proofHex);
            return System.Security.Cryptography.CryptographicOperations.FixedTimeEquals(expected, got);
        }
        catch (FormatException) { return false; }
    }
}

public readonly record struct PacketHeader(byte Type, byte Codec, byte Channels, uint Session, uint Seq, uint Ts);

/// <summary>Параметры потока, согласованные сообщением start/started.</summary>
public sealed record StreamParams(string Mode, byte Codec, int Bitrate, int FrameMs, int Channels, string Transport)
{
    public bool IsSpeaker => Mode == "speaker";
    public bool IsTcp => Transport == "tcp";
    public int FrameSamples => Proto.SampleRate * FrameMs / 1000;

    public static StreamParams FromJson(JsonObject o)
    {
        string mode = (string?)o["mode"] == "mic" ? "mic" : "speaker";
        byte codec = Proto.CodecId((string?)o["codec"]);
        int bitrate = Math.Clamp(GetInt(o, "bitrate", 128000), 16000, 510000);
        int frameMs = GetInt(o, "frameMs", 10);
        if (frameMs != 5 && frameMs != 10 && frameMs != 20) frameMs = 10;
        int ch = GetInt(o, "channels", 2) == 1 ? 1 : 2;
        string transport = (string?)o["transport"] == "tcp" ? "tcp" : "udp";
        return new StreamParams(mode, codec, bitrate, frameMs, ch, transport);
    }

    public JsonObject ToJson(string type) => new()
    {
        ["t"] = type, ["mode"] = Mode, ["codec"] = Proto.CodecName(Codec), ["bitrate"] = Bitrate,
        ["frameMs"] = FrameMs, ["channels"] = Channels, ["sampleRate"] = Proto.SampleRate, ["transport"] = Transport,
    };

    static int GetInt(JsonObject o, string key, int def)
    {
        try { return o[key] is JsonValue v && v.TryGetValue<int>(out var i) ? i : (o[key] is JsonValue v2 && v2.TryGetValue<double>(out var d) ? (int)d : def); }
        catch { return def; }
    }
}
