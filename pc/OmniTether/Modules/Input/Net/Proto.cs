using System.Buffers.Binary;
using System.Text;
using System.Text.Json.Nodes;

namespace MouseTether.Server.Net;

/// <summary>Протокол MouseTether v2 (см. protocol/PROTOCOL.md).</summary>
public static class Proto
{
    public const int Version = 2;
    public const byte Magic = 0xB8;
    public const int HeaderSize = 9;
    public const int PacketSize = HeaderSize + 9 + FrameCipher.TagLen; // 34

    public const byte TypeMove = 1;
    public const byte TypeScroll = 2;

    public const byte FrameJson = 1;
    public const byte FramePacket = 2;
    /// <summary>Зашифрованный кадр: внутри — kind 1 или 2.</summary>
    public const byte FrameSealed = 3;

    public const string DiscoverRequest = "MOUSETETHER_DISCOVER 1";

    /// <summary>Открытый заголовок пакета ввода: magic, session, seq.</summary>
    public static bool TryHeader(ReadOnlySpan<byte> b, out uint session, out uint seq)
    {
        session = seq = 0;
        if (b.Length != PacketSize || b[0] != Magic) return false;
        session = BinaryPrimitives.ReadUInt32BigEndian(b[1..]);
        seq = BinaryPrimitives.ReadUInt32BigEndian(b[5..]);
        return true;
    }

    public static byte[] MakeFrame(byte kind, ReadOnlySpan<byte> payload)
    {
        if (payload.Length > ushort.MaxValue) throw new ArgumentException("frame too large");
        var f = new byte[3 + payload.Length];
        f[0] = kind;
        BinaryPrimitives.WriteUInt16BigEndian(f.AsSpan(1), (ushort)payload.Length);
        payload.CopyTo(f.AsSpan(3));
        return f;
    }

    public static byte[] Json(JsonObject o) => Encoding.UTF8.GetBytes(o.ToJsonString());
    public static byte[] MakeJsonFrame(JsonObject o) => MakeFrame(FrameJson, Json(o));

    public static string B64(byte[] b) => Convert.ToBase64String(b);
    public static byte[]? FromB64(string? s, int len)
    {
        if (s == null) return null;
        try { var b = Convert.FromBase64String(s); return b.Length == len ? b : null; }
        catch (FormatException) { return null; }
    }
}

/// <summary>Пакет MOVE (A=dx, B=dy) или SCROLL (A=вертикаль, B=горизонталь).</summary>
public readonly record struct InputPacket(byte Type, uint Session, uint Seq, float A, float B);
