using System.Buffers.Binary;
using SoundTether.Server.Protocol;
using Concentus;
using Concentus.Enums;

namespace SoundTether.Server.Audio;

public interface IFrameEncoder
{
    byte CodecId { get; }
    /// <summary>Кодирует ровно frameSamples сэмплов (на канал), interleaved float. Возвращает длину данных.</summary>
    int Encode(ReadOnlySpan<float> pcm, int frameSamples, Span<byte> output);
}

public interface IFrameDecoder
{
    /// <summary>Декодирует кадр в interleaved float. Возвращает число сэмплов на канал.</summary>
    int Decode(ReadOnlySpan<byte> data, Span<float> output);
    /// <summary>Маскировка потерянного кадра (PLC). Возвращает число сэмплов на канал.</summary>
    int Conceal(Span<float> output, int frameSamples);
}

public static class CodecFactory
{
    public const int MaxFrameSamples = 5760; // 120 мс при 48 кГц

    public static IFrameEncoder CreateEncoder(byte codec, int channels, int bitrate, bool music) =>
        codec == Proto.CodecPcm ? new PcmCodec(channels) : new OpusFrameEncoder(channels, bitrate, music);

    public static IFrameDecoder CreateDecoder(byte codec, int channels) =>
        codec == Proto.CodecPcm ? new PcmCodec(channels) : new OpusFrameDecoder(channels);
}

/// <summary>PCM 16 бит little-endian без сжатия.</summary>
public sealed class PcmCodec : IFrameEncoder, IFrameDecoder
{
    readonly int _ch;
    public PcmCodec(int channels) => _ch = channels;
    public byte CodecId => Proto.CodecPcm;

    public int Encode(ReadOnlySpan<float> pcm, int frameSamples, Span<byte> output)
    {
        int n = frameSamples * _ch;
        for (int i = 0; i < n; i++)
        {
            float v = pcm[i] * 32767f;
            short s = v >= 32767f ? short.MaxValue : v <= -32768f ? short.MinValue : (short)MathF.Round(v);
            BinaryPrimitives.WriteInt16LittleEndian(output.Slice(i * 2), s);
        }
        return n * 2;
    }

    public int Decode(ReadOnlySpan<byte> data, Span<float> output)
    {
        int n = Math.Min(data.Length / 2, output.Length);
        n -= n % _ch;
        for (int i = 0; i < n; i++)
            output[i] = BinaryPrimitives.ReadInt16LittleEndian(data.Slice(i * 2)) / 32768f;
        if (_last.Length != n) _last = new float[n];
        output[..n].CopyTo(_last);
        // после пропуска звук входит плавно, иначе слышен щелчок
        int frames = n / _ch, ramp = Math.Min(FadeFrames, frames);
        if (_lost > 0)
            for (int f = 0; f < ramp; f++)
                for (int c = 0; c < _ch; c++) output[f * _ch + c] *= (f + 1f) / (ramp + 1);
        _lost = 0;
        return frames;
    }

    const int FadeFrames = 96; // 2 мс
    float[] _last = Array.Empty<float>();
    int _lost;

    /// <summary>Потерянный кадр: последний кадр задом наперёд с затуханием до тишины — без скачка на стыке.</summary>
    public int Conceal(Span<float> output, int frameSamples)
    {
        output[..(frameSamples * _ch)].Clear();
        int frames = Math.Min(_last.Length / _ch, frameSamples);
        if (_lost++ == 0)
            for (int f = 0; f < frames; f++)
            {
                float g = 1f - (f + 1f) / frames;
                for (int c = 0; c < _ch; c++) output[f * _ch + c] = _last[(frames - 1 - f) * _ch + c] * g;
            }
        return frameSamples;
    }
}

public sealed class OpusFrameEncoder : IFrameEncoder
{
    readonly IOpusEncoder _enc;
    public byte CodecId => Proto.CodecOpus;

    public OpusFrameEncoder(int channels, int bitrate, bool music)
    {
        _enc = OpusCodecFactory.CreateEncoder(Proto.SampleRate, channels, OpusApplication.OPUS_APPLICATION_RESTRICTED_LOWDELAY);
        _enc.Bitrate = bitrate;
        _enc.Complexity = 8;
        _enc.SignalType = music ? OpusSignal.OPUS_SIGNAL_MUSIC : OpusSignal.OPUS_SIGNAL_VOICE;
        _enc.UseVBR = true;
        _enc.UseConstrainedVBR = true;
    }

    public int Encode(ReadOnlySpan<float> pcm, int frameSamples, Span<byte> output) =>
        _enc.Encode(pcm, frameSamples, output, output.Length);
}

public sealed class OpusFrameDecoder : IFrameDecoder
{
    readonly IOpusDecoder _dec;
    readonly int _ch;

    public OpusFrameDecoder(int channels)
    {
        _ch = channels;
        _dec = OpusCodecFactory.CreateDecoder(Proto.SampleRate, channels);
    }

    public int Decode(ReadOnlySpan<byte> data, Span<float> output) =>
        _dec.Decode(data, output, output.Length / _ch, false);

    public int Conceal(Span<float> output, int frameSamples) =>
        _dec.Decode(ReadOnlySpan<byte>.Empty, output, frameSamples, false);
}
