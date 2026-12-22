using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace OmniTether.Link;

/// <summary>Константы и мелочи протокола OmniLink (protocol/PROTOCOL.md).</summary>
public static class LinkProto
{
    public const int Version = 1;
    public const int DefaultPort = 59140;
    public const string DiscoverRequest = "OMNITETHER_DISCOVER";

    public const byte FrameJson = 1;
    public const byte FrameSealed = 3;
    /// <summary>Внутри зашифрованного кадра: байты потока канала.</summary>
    public const byte InnerStream = 5;

    public const byte DatagramMagic = 0xD7;
    public const int DatagramHeader = 9, TagLen = 16;

    public static readonly string[] Channels = { "spk", "mic", "cam", "input" };

    public static string? Str(JsonObject o, string key) => o[key] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
    public static int Int(JsonObject o, string key, int def = 0) => o[key] is JsonValue v && v.TryGetValue<int>(out var i) ? i : def;
    public static bool Bool(JsonObject o, string key) => o[key] is JsonValue v && v.TryGetValue<bool>(out var b) && b;
    public static HashSet<string> Set(JsonObject o, string key) =>
        (o[key] as JsonArray)?.Select(x => x is JsonValue v && v.TryGetValue<string>(out var s) ? s : "").Where(s => s.Length is > 0 and < 16).Take(16).ToHashSet() ?? new();
}

/// <summary>Ключи управляющего соединения. Chan — секрет сессии, из которого выводятся ключи каналов.</summary>
public sealed record LinkKeys(byte[] C2S, byte[] S2C, byte[] Chan, byte[] Proof, string Sas);

/// <summary>Ключи одного канала: поток TCP и датаграммы UDP, в каждую сторону свой.</summary>
public sealed record ChannelKeys(byte[] C2S, byte[] S2C, byte[] UdpC2S, byte[] UdpS2C);

/// <summary>Вывод ключей OmniLink. Обмен ECDH и хеш рукопожатия — общие с модулем камеры.</summary>
public static class LinkCrypto
{
    public const int ChannelNonceLen = 16;

    public static LinkKeys Derive(ReadOnlySpan<byte> dh, string mode, string? psk, byte[] th)
    {
        var pskBytes = psk == null ? Array.Empty<byte>() : Encoding.UTF8.GetBytes(psk);
        var ikm = new byte[dh.Length + pskBytes.Length];
        dh.CopyTo(ikm); pskBytes.CopyTo(ikm, dh.Length);
        var prk = HKDF.Extract(HashAlgorithmName.SHA256, ikm, th);
        CryptographicOperations.ZeroMemory(ikm);
        byte[] Exp(string label, int n) => HKDF.Expand(HashAlgorithmName.SHA256, prk, n, Encoding.ASCII.GetBytes($"OmniTether v1 {mode} {label}"));
        uint sas = BinaryPrimitives.ReadUInt32BigEndian(Exp("sas", 4)) % 1_000_000;
        var code = sas.ToString("D6");
        var keys = new LinkKeys(Exp("c2s", 32), Exp("s2c", 32), Exp("chan", 32), HMACSHA256.HashData(Exp("proof", 32), th), code[..3] + " " + code[3..]);
        CryptographicOperations.ZeroMemory(prk);
        return keys;
    }

    /// <summary>Подпись открытия канала: доказывает знание секрета сессии.</summary>
    public static byte[] Mac(byte[] chan, params string[] parts) => HMACSHA256.HashData(chan, Encoding.UTF8.GetBytes(string.Join('\n', parts)));

    public static ChannelKeys DeriveChannel(byte[] chan, string channel, byte[] nc, byte[] ns)
    {
        var salt = new byte[nc.Length + ns.Length];
        nc.CopyTo(salt, 0); ns.CopyTo(salt, nc.Length);
        var prk = HKDF.Extract(HashAlgorithmName.SHA256, chan, salt);
        byte[] Exp(string label) => HKDF.Expand(HashAlgorithmName.SHA256, prk, 32, Encoding.ASCII.GetBytes($"OmniTether v1 ch {channel} {label}"));
        var keys = new ChannelKeys(Exp("c2s"), Exp("s2c"), Exp("uc2s"), Exp("us2c"));
        CryptographicOperations.ZeroMemory(prk);
        return keys;
    }
}

/// <summary>
/// Датаграммы одного направления: [0xD7][cid u32][seq u32][AES-GCM(данные)][тег].
/// Приёмник отбрасывает подделки и повторы (окно на 64 номера). Не потокобезопасен — вызывающий держит блокировку.
/// </summary>
public sealed class DatagramCipher : IDisposable
{
    readonly AesGcm _aes;
    readonly uint _cid;
    uint _seq, _last;
    ulong _window;

    public DatagramCipher(byte[] key, uint cid) { _aes = new AesGcm(key, LinkProto.TagLen); _cid = cid; }

    public static bool TryHeader(ReadOnlySpan<byte> d, out uint cid)
    {
        cid = 0;
        if (d.Length < LinkProto.DatagramHeader + LinkProto.TagLen || d[0] != LinkProto.DatagramMagic) return false;
        cid = BinaryPrimitives.ReadUInt32BigEndian(d[1..]);
        return true;
    }

    /// <summary>null — номера кончились: канал нужно открыть заново (nonce не повторяем).</summary>
    public byte[]? Seal(ReadOnlySpan<byte> data)
    {
        if (_seq == uint.MaxValue) return null;
        uint seq = ++_seq;
        var d = new byte[LinkProto.DatagramHeader + data.Length + LinkProto.TagLen];
        d[0] = LinkProto.DatagramMagic;
        BinaryPrimitives.WriteUInt32BigEndian(d.AsSpan(1), _cid);
        BinaryPrimitives.WriteUInt32BigEndian(d.AsSpan(5), seq);
        Span<byte> nonce = stackalloc byte[12];
        nonce.Clear();
        BinaryPrimitives.WriteUInt32BigEndian(nonce[8..], seq);
        _aes.Encrypt(nonce, data, d.AsSpan(LinkProto.DatagramHeader, data.Length), d.AsSpan(LinkProto.DatagramHeader + data.Length), d.AsSpan(0, LinkProto.DatagramHeader));
        return d;
    }

    /// <param name="newest">Номер больше всех прежних: по такому пакету можно запомнить адрес отправителя.</param>
    public byte[]? Open(ReadOnlySpan<byte> d, out bool newest)
    {
        newest = false;
        if (!TryHeader(d, out uint cid) || cid != _cid) return null;
        uint seq = BinaryPrimitives.ReadUInt32BigEndian(d[5..]);
        if (seq == 0) return null;
        // старые и повторные отбрасываем до расшифровки, окно двигаем — только после проверки подлинности
        if (seq <= _last && (_last - seq >= 64 || (_window & (1UL << (int)(_last - seq))) != 0)) return null;
        int n = d.Length - LinkProto.DatagramHeader - LinkProto.TagLen;
        var pt = new byte[n];
        Span<byte> nonce = stackalloc byte[12];
        nonce.Clear();
        BinaryPrimitives.WriteUInt32BigEndian(nonce[8..], seq);
        try { _aes.Decrypt(nonce, d.Slice(LinkProto.DatagramHeader, n), d[^LinkProto.TagLen..], pt, d[..LinkProto.DatagramHeader]); }
        catch (CryptographicException) { return null; }
        if (seq > _last)
        {
            uint shift = seq - _last;
            _window = shift >= 64 ? 1 : (_window << (int)shift) | 1;
            _last = seq;
            newest = true;
        }
        else _window |= 1UL << (int)(_last - seq);
        return pt;
    }

    public void Dispose() => _aes.Dispose();
}
