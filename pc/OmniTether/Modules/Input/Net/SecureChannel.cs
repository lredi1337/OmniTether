using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace MouseTether.Server.Net;

/// <summary>
/// Криптография протокола v2 (см. protocol/PROTOCOL.md, раздел «Шифрование»):
/// ECDH P-256 + HKDF-SHA256 → ключи сессии, AES-256-GCM для TCP-кадров и UDP-пакетов.
/// Используется и сервером, и самопроверкой (в роли телефона).
/// </summary>
public static class Handshake
{
    public const int NonceLen = 32;
    public const int PubLen = 65; // несжатая точка P-256: 04 ‖ X ‖ Y
    public const int ProofLen = 32;

    public const string ModeToken = "token";
    public const string ModePair = "pair";
    public const string ModeNew = "new";

    public static byte[] Random(int n) => RandomNumberGenerator.GetBytes(n);

    /// <summary>Обязательство телефона в hello: SHA-256(epkC ‖ nc). Ключ раскрывается только после ключа сервера.</summary>
    public static byte[] Commit(ReadOnlySpan<byte> epkC, ReadOnlySpan<byte> nc)
    {
        var b = new byte[epkC.Length + nc.Length];
        epkC.CopyTo(b); nc.CopyTo(b.AsSpan(epkC.Length));
        return SHA256.HashData(b);
    }

    /// <summary>Хеш рукопожатия: точные байты hello и challenge + раскрытые ключ и nonce телефона.</summary>
    public static byte[] Transcript(ReadOnlySpan<byte> hello, ReadOnlySpan<byte> challenge, ReadOnlySpan<byte> epkC, ReadOnlySpan<byte> nc)
    {
        using var h = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        Span<byte> len = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(len, (uint)hello.Length); h.AppendData(len); h.AppendData(hello);
        BinaryPrimitives.WriteUInt32BigEndian(len, (uint)challenge.Length); h.AppendData(len); h.AppendData(challenge);
        h.AppendData(epkC);
        h.AppendData(nc);
        return h.GetHashAndReset();
    }

    /// <summary>
    /// Ключи сессии. ikm = общий секрет ECDH ‖ psk (токен устройства, ключ из QR или пусто), salt = хеш рукопожатия,
    /// info = "MouseTether v2 &lt;mode&gt; &lt;label&gt;".
    /// </summary>
    public static SessionKeys Derive(ReadOnlySpan<byte> dh, string mode, string? psk, byte[] th)
    {
        var pskBytes = psk == null ? Array.Empty<byte>() : Encoding.UTF8.GetBytes(psk);
        var ikm = new byte[dh.Length + pskBytes.Length];
        dh.CopyTo(ikm); pskBytes.CopyTo(ikm, dh.Length);
        var prk = HKDF.Extract(HashAlgorithmName.SHA256, ikm, th);
        CryptographicOperations.ZeroMemory(ikm);
        byte[] Exp(string label, int n) => HKDF.Expand(HashAlgorithmName.SHA256, prk, n, Encoding.ASCII.GetBytes($"MouseTether v2 {mode} {label}"));
        var keys = new SessionKeys(Exp("c2s", 32), Exp("s2c", 32), Exp("udp", 32),
            HMACSHA256.HashData(Exp("proof", 32), th), Sas(Exp("sas", 4)));
        CryptographicOperations.ZeroMemory(prk);
        return keys;
    }

    static string Sas(byte[] b)
    {
        uint v = BinaryPrimitives.ReadUInt32BigEndian(b) % 1_000_000;
        var s = v.ToString("D6");
        return s[..3] + " " + s[3..];
    }
}

/// <summary>Ключи одной сессии. Proof — HMAC, которым телефон доказывает знание секрета; Sas — код для сверки глазами.</summary>
public sealed record SessionKeys(byte[] C2S, byte[] S2C, byte[] Udp, byte[] Proof, string Sas);

/// <summary>Временный ключ ECDH P-256 (новый на каждое соединение — прямая секретность).</summary>
public sealed class EcdhKey : IDisposable
{
    readonly ECDiffieHellman _k = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);

    public byte[] Public
    {
        get
        {
            var q = _k.ExportParameters(false).Q;
            var b = new byte[Handshake.PubLen];
            b[0] = 4; q.X!.CopyTo(b, 1); q.Y!.CopyTo(b, 33);
            return b;
        }
    }

    /// <summary>Общий секрет (координата X). Исключение, если точка не на кривой.</summary>
    public byte[] Agree(byte[] peer)
    {
        if (peer.Length != Handshake.PubLen || peer[0] != 4) throw new CryptographicException("bad point");
        var p = new ECParameters
        {
            Curve = ECCurve.NamedCurves.nistP256,
            Q = new ECPoint { X = peer[1..33], Y = peer[33..65] },
        };
        p.Validate();
        using var other = ECDiffieHellman.Create(p); // CNG проверяет, что точка лежит на кривой
        return _k.DeriveRawSecretAgreement(other.PublicKey);
    }

    public void Dispose() => _k.Dispose();
}

/// <summary>
/// Шифрование TCP-кадров одного направления: кадр kind=3, payload = AES-GCM(inner kind ‖ данные) ‖ тег.
/// Nonce — счётчик кадров (по TCP порядок гарантирован), AAD — 3 байта заголовка. Не потокобезопасен.
/// </summary>
public sealed class FrameCipher : IDisposable
{
    public const int TagLen = 16;
    public const int MaxInner = ushort.MaxValue - TagLen - 1;
    readonly AesGcm _aes;
    ulong _counter;

    public FrameCipher(byte[] key) => _aes = new AesGcm(key, TagLen);

    static void Nonce(Span<byte> n, ulong c) { n.Clear(); BinaryPrimitives.WriteUInt64BigEndian(n[4..], c); }

    public byte[] Seal(byte innerKind, ReadOnlySpan<byte> data)
    {
        if (data.Length > MaxInner) throw new ArgumentException("frame too large");
        int len = 1 + data.Length + TagLen;
        var f = new byte[3 + len];
        f[0] = Proto.FrameSealed;
        BinaryPrimitives.WriteUInt16BigEndian(f.AsSpan(1), (ushort)len);
        var pt = new byte[1 + data.Length];
        pt[0] = innerKind; data.CopyTo(pt.AsSpan(1));
        Span<byte> nonce = stackalloc byte[12];
        Nonce(nonce, _counter++);
        _aes.Encrypt(nonce, pt, f.AsSpan(3, pt.Length), f.AsSpan(3 + pt.Length, TagLen), f.AsSpan(0, 3));
        return f;
    }

    /// <summary>Расшифровать payload кадра kind=3. false — кадр подделан или не по порядку (соединение надо рвать).</summary>
    public bool TryOpen(ReadOnlySpan<byte> header, ReadOnlySpan<byte> payload, out byte innerKind, out byte[] data)
    {
        innerKind = 0; data = Array.Empty<byte>();
        if (payload.Length < 1 + TagLen) return false;
        var pt = new byte[payload.Length - TagLen];
        Span<byte> nonce = stackalloc byte[12];
        Nonce(nonce, _counter);
        try { _aes.Decrypt(nonce, payload[..pt.Length], payload[pt.Length..], pt, header); }
        catch (CryptographicException) { return false; }
        _counter++;
        innerKind = pt[0];
        data = pt[1..];
        return true;
    }

    public void Dispose() => _aes.Dispose();
}

/// <summary>
/// Бинарный пакет ввода v2: [magic 0xB8][session u32][seq u32] ‖ AES-GCM(type u8, f32 a, f32 b) ‖ тег (34 байта).
/// Nonce = 8 нулей ‖ seq, AAD = 9 байт заголовка. Не потокобезопасен.
/// </summary>
public sealed class PacketCipher : IDisposable
{
    readonly AesGcm _aes;
    public PacketCipher(byte[] key) => _aes = new AesGcm(key, FrameCipher.TagLen);

    public byte[] Seal(byte type, uint session, uint seq, float a, float b)
    {
        var p = new byte[Proto.PacketSize];
        p[0] = Proto.Magic;
        BinaryPrimitives.WriteUInt32BigEndian(p.AsSpan(1), session);
        BinaryPrimitives.WriteUInt32BigEndian(p.AsSpan(5), seq);
        Span<byte> pt = stackalloc byte[9];
        pt[0] = type;
        BinaryPrimitives.WriteSingleBigEndian(pt[1..], a);
        BinaryPrimitives.WriteSingleBigEndian(pt[5..], b);
        Span<byte> nonce = stackalloc byte[12];
        nonce.Clear(); BinaryPrimitives.WriteUInt32BigEndian(nonce[8..], seq);
        _aes.Encrypt(nonce, pt, p.AsSpan(Proto.HeaderSize, 9), p.AsSpan(Proto.HeaderSize + 9, FrameCipher.TagLen), p.AsSpan(0, Proto.HeaderSize));
        return p;
    }

    public bool TryOpen(ReadOnlySpan<byte> p, out InputPacket packet)
    {
        packet = default;
        if (!Proto.TryHeader(p, out uint session, out uint seq)) return false;
        Span<byte> pt = stackalloc byte[9];
        Span<byte> nonce = stackalloc byte[12];
        nonce.Clear(); BinaryPrimitives.WriteUInt32BigEndian(nonce[8..], seq);
        try { _aes.Decrypt(nonce, p.Slice(Proto.HeaderSize, 9), p.Slice(Proto.HeaderSize + 9, FrameCipher.TagLen), pt, p[..Proto.HeaderSize]); }
        catch (CryptographicException) { return false; }
        packet = new InputPacket(pt[0], session, seq, BinaryPrimitives.ReadSingleBigEndian(pt[1..]), BinaryPrimitives.ReadSingleBigEndian(pt[5..]));
        return true;
    }

    public void Dispose() => _aes.Dispose();
}
