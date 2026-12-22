using System.Buffers.Binary;
using System.Text;
using System.Text.Json.Nodes;

namespace CamTether.Server.Net;

/// <summary>Протокол CamTether v1 (см. protocol/PROTOCOL.md).</summary>
public static class Proto
{
    public const int Version = 1;

    public const byte FrameJson = 1;
    /// <summary>Зашифрованный кадр: внутри — kind 1 (JSON) или 4 (часть видеокадра).</summary>
    public const byte FrameSealed = 3;
    public const byte FrameVideo = 4;

    /// <summary>Заголовок части видеокадра: frameNo u32, flags u8, ptsUs u64.</summary>
    public const int VideoHeader = 13;
    public const byte VideoKey = 1, VideoFirst = 2, VideoLast = 4;
    /// <summary>Больше этого один кадр H.264 не бывает (защита от переполнения памяти).</summary>
    public const int MaxAccessUnit = 8 << 20;

    public const string DiscoverRequest = "CAMTETHER_DISCOVER 1";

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

    /// <summary>Часть видеокадра (для самопроверки и описания формата).</summary>
    public static byte[] VideoChunk(uint frameNo, byte flags, ulong ptsUs, ReadOnlySpan<byte> data)
    {
        var b = new byte[VideoHeader + data.Length];
        BinaryPrimitives.WriteUInt32BigEndian(b, frameNo);
        b[4] = flags;
        BinaryPrimitives.WriteUInt64BigEndian(b.AsSpan(5), ptsUs);
        data.CopyTo(b.AsSpan(VideoHeader));
        return b;
    }
}
