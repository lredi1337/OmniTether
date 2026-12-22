using SoundTether.Server.Protocol;

namespace SoundTether.Server.Audio;

public delegate void PacketSink(ReadOnlySpan<byte> packet);

/// <summary>Нарезает поток 48 кГц стерео на кадры, кодирует и отдаёт готовые пакеты.</summary>
public sealed class AudioSender
{
    readonly object _lock = new();
    readonly StreamParams _p;
    readonly uint _session;
    readonly IFrameEncoder _enc;
    readonly float[] _acc;
    readonly int _frameSamples;
    readonly byte[] _pkt;
    readonly PacketSink _send;
    int _accFrames;
    uint _seq, _ts;
    bool _closed;

    public long FramesSent;
    public long BytesSent;

    /// <summary>Кодировщик не справился (сообщается один раз на поток).</summary>
    public event Action<string>? Failed;
    bool _failed;

    public AudioSender(StreamParams p, uint session, PacketSink send)
    {
        _p = p;
        _session = session;
        _send = send;
        _frameSamples = p.FrameSamples;
        _enc = CodecFactory.CreateEncoder(p.Codec, p.Channels, p.Bitrate, music: true);
        _acc = new float[_frameSamples * p.Channels];
        _pkt = new byte[Proto.HeaderSize + _frameSamples * p.Channels * 2 + 64];
    }

    /// <summary>stereo — interleaved L/R, 48 кГц.</summary>
    public void Push(float[] stereo, int frames)
    {
        lock (_lock)
        {
            if (_closed) return;
            int ch = _p.Channels;
            int i = 0;
            while (i < frames)
            {
                int take = Math.Min(frames - i, _frameSamples - _accFrames);
                for (int k = 0; k < take; k++)
                {
                    float l = stereo[(i + k) * 2], r = stereo[(i + k) * 2 + 1];
                    if (ch == 2) { _acc[(_accFrames + k) * 2] = l; _acc[(_accFrames + k) * 2 + 1] = r; }
                    else _acc[_accFrames + k] = (l + r) * 0.5f;
                }
                _accFrames += take;
                i += take;
                if (_accFrames == _frameSamples) { EmitFrame(); _accFrames = 0; }
            }
        }
    }

    void EmitFrame()
    {
        int len;
        try { len = _enc.Encode(_acc, _frameSamples, _pkt.AsSpan(Proto.HeaderSize)); }
        catch (Exception ex)
        {
            len = 0;
            if (!_failed) { _failed = true; Failed?.Invoke(ex.Message); }
        }
        if (len <= 0) return;
        Proto.WriteHeader(_pkt, Proto.TypeAudio, _enc.CodecId, (byte)_p.Channels, _session, _seq, _ts);
        _seq++;
        _ts += (uint)_frameSamples;
        FramesSent++;
        BytesSent += len + Proto.HeaderSize;
        try { _send(_pkt.AsSpan(0, Proto.HeaderSize + len)); } catch { }
    }

    public void Close()
    {
        lock (_lock) _closed = true;
    }
}
