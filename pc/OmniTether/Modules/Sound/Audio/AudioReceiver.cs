using SoundTether.Server.Protocol;

namespace SoundTether.Server.Audio;

/// <summary>
/// Приёмная часть: джиттер-буфер → декодер → FIFO → адаптивный ресемплер (компенсация дрейфа часов).
/// Read вызывается аудиопотоком устройства вывода.
/// </summary>
public sealed class AudioReceiver
{
    readonly JitterBuffer _jb = new();
    readonly IFrameDecoder _dec;
    readonly int _ch;          // каналы потока
    readonly byte[] _pkt = new byte[JitterBuffer.MaxPayload];
    readonly float[] _decBuf;

    // FIFO декодированных сэмплов (interleaved, _ch каналов)
    readonly float[] _fifo;
    readonly int _fifoCap;     // в кадрах (сэмплах на канал)
    int _fifoRead, _fifoCount;

    int _lastFrameSamples;
    bool _playing;
    int _plcRun;
    double _frac;
    double _ratio = 1.0, _integ, _ema;
    bool _emaInit;
    long _sinceAdjust;
    float _fade = 1f;

    volatile int _targetMs;
    volatile float _gain = 1f;

    public long Underruns, Dropped;
    public float LevelDb { get; private set; } = -100f;
    float _peakHold;

    public AudioReceiver(byte codec, int channels, int frameSamples, int targetMs)
    {
        _ch = channels;
        _dec = CodecFactory.CreateDecoder(codec, channels);
        _decBuf = new float[CodecFactory.MaxFrameSamples * channels];
        _fifoCap = Proto.SampleRate * 2;
        _fifo = new float[_fifoCap * channels];
        _lastFrameSamples = frameSamples;
        _targetMs = targetMs;
    }

    public int TargetMs { get => _targetMs; set => _targetMs = Math.Clamp(value, 10, 500); }
    public float GainDb { set => _gain = MathF.Pow(10f, value / 20f); }
    public JitterBuffer Jitter => _jb;
    public double Ratio => _ratio;

    public void Put(uint seq, ReadOnlySpan<byte> payload) => _jb.Put(seq, payload);

    /// <summary>Сколько звука накоплено, в сэмплах 48 кГц.</summary>
    public int FillFrames => _jb.PendingFrames * _lastFrameSamples + _fifoCount;
    public double BufferedMs => FillFrames * 1000.0 / Proto.SampleRate;

    int TargetFrames => Math.Max(_targetMs * Proto.SampleRate / 1000, _lastFrameSamples * 2);

    /// <summary>Заполняет dst (interleaved, outCh каналов, outRate Гц) ровно outFrames кадрами.</summary>
    public void Read(Span<float> dst, int outFrames, int outRate, int outCh)
    {
        dst[..(outFrames * outCh)].Clear();
        int target = TargetFrames;

        if (!_playing)
        {
            if (FillFrames >= target)
            {
                _playing = true; _frac = 0; _fade = 0f;
                // после провала в сети пакеты приходят пачкой: начинаем с целевой задержки, а не со всего накопленного
                if (FillFrames > target + _lastFrameSamples) Shrink(target);
                ResetDrift();
            }
            else { UpdateLevel(0f); return; }
        }

        // переполнение (например, после долгого лага) — выбрасываем лишнее сразу,
        // иначе подстройка скорости (±0,5 %) съедала бы лишние сотни миллисекунд минутами
        if (FillFrames > target * 3 + _lastFrameSamples * 2) Shrink(target);

        double step = (double)Proto.SampleRate / outRate * _ratio;
        float gain = _gain;
        float peak = 0f;
        int i = 0;
        for (; i < outFrames; i++)
        {
            while (_fifoCount < 2) if (!Refill()) break;
            if (_fifoCount < 2) break;

            int a = _fifoRead * _ch;
            int b = ((_fifoRead + 1) % _fifoCap) * _ch;
            float t = (float)_frac;
            float l = _fifo[a] + (_fifo[b] - _fifo[a]) * t;
            float r = _ch == 2 ? _fifo[a + 1] + (_fifo[b + 1] - _fifo[a + 1]) * t : l;

            if (_fade < 1f) { _fade = MathF.Min(1f, _fade + 1f / 240f); l *= _fade; r *= _fade; }
            l *= gain; r *= gain;
            l = Math.Clamp(l, -1f, 1f); r = Math.Clamp(r, -1f, 1f);
            float p = MathF.Max(MathF.Abs(l), MathF.Abs(r));
            if (p > peak) peak = p;

            int o = i * outCh;
            if (outCh == 1) dst[o] = (l + r) * 0.5f;
            else { dst[o] = l; dst[o + 1] = r; }

            _frac += step;
            while (_frac >= 1.0 && _fifoCount > 0) { Pop(1); _frac -= 1.0; }
        }

        if (i < outFrames)
        {
            // буфер опустел — уходим в буферизацию; хвост уже обнулён
            _playing = false;
            Underruns++;
            ResetDrift();
        }

        UpdateLevel(peak);
        AdjustDrift(outFrames, outRate, target);
    }

    void AdjustDrift(int outFrames, int outRate, int target)
    {
        double fill = FillFrames;
        if (!_emaInit) { _ema = fill; _emaInit = true; }
        else _ema += 0.05 * (fill - _ema);

        _sinceAdjust += outFrames;
        if (_sinceAdjust < outRate / 10) return; // раз в ~100 мс
        double dt = (double)_sinceAdjust / outRate;
        _sinceAdjust = 0;

        double err = (_ema - target) / target;
        double raw = 0.003 * err + 0.0003 * _integ;
        // anti-windup: копим интеграл, только пока регулятор не упёрся в предел,
        // иначе после долгого лага он ещё долго «тянет» в одну сторону
        if (Math.Abs(raw) < MaxAdjust) _integ = Math.Clamp(_integ + err * dt, -5, 5);
        _ratio = 1.0 + Math.Clamp(raw, -MaxAdjust, MaxAdjust);
    }

    const double MaxAdjust = 0.005;

    void ResetDrift()
    {
        _emaInit = false;
        _integ = 0;
        _ratio = 1.0;
        _sinceAdjust = 0;
    }

    bool Refill()
    {
        var res = _jb.Pull(_pkt, out int len);
        int n;
        switch (res)
        {
            case JitterBuffer.PullResult.Packet:
                try { n = _dec.Decode(_pkt.AsSpan(0, len), _decBuf); }
                catch { n = _dec.Conceal(_decBuf, _lastFrameSamples); }
                if (n > 0) _lastFrameSamples = n;
                _plcRun = 0;
                break;
            case JitterBuffer.PullResult.Lost:
                n = _dec.Conceal(_decBuf, _lastFrameSamples);
                break;
            default:
                // пусто: пара кадров PLC сглаживает короткий провал, дальше — буферизация
                if (_plcRun >= 2) return false;
                _plcRun++;
                n = _dec.Conceal(_decBuf, _lastFrameSamples);
                break;
        }
        Push(_decBuf.AsSpan(0, n * _ch), n);
        return n > 0;
    }

    void Push(ReadOnlySpan<float> src, int frames)
    {
        if (_fifoCount + frames > _fifoCap) { Pop(_fifoCount + frames - _fifoCap); Dropped++; }
        int w = (_fifoRead + _fifoCount) % _fifoCap;
        for (int f = 0; f < frames; f++)
        {
            int d = w * _ch, s = f * _ch;
            _fifo[d] = src[s];
            if (_ch == 2) _fifo[d + 1] = src[s + 1];
            w = (w + 1) % _fifoCap;
        }
        _fifoCount += frames;
    }

    void Pop(int frames)
    {
        frames = Math.Min(frames, _fifoCount);
        _fifoRead = (_fifoRead + frames) % _fifoCap;
        _fifoCount -= frames;
    }

    void Shrink(int toFrames)
    {
        // сначала чистим FIFO, потом декодируем и выбрасываем старые кадры (чтобы не сбить состояние Opus)
        int excess = FillFrames - toFrames;
        int fromFifo = Math.Min(excess, Math.Max(0, _fifoCount - 2));
        Pop(fromFifo);
        excess -= fromFifo;
        while (excess > 0 && _jb.PendingFrames > 0)
        {
            var res = _jb.Pull(_pkt, out int len);
            int n = res == JitterBuffer.PullResult.Packet ? SafeDecode(len) : _lastFrameSamples;
            if (res == JitterBuffer.PullResult.Lost) { try { _dec.Conceal(_decBuf, _lastFrameSamples); } catch { } }
            excess -= n;
        }
        Dropped++;
        ResetDrift();
    }

    int SafeDecode(int len)
    {
        try { int n = _dec.Decode(_pkt.AsSpan(0, len), _decBuf); if (n > 0) _lastFrameSamples = n; return Math.Max(n, 1); }
        catch { return _lastFrameSamples; }
    }

    void UpdateLevel(float peak)
    {
        _peakHold = MathF.Max(peak, _peakHold * 0.85f);
        LevelDb = _peakHold > 1e-5f ? 20f * MathF.Log10(_peakHold) : -100f;
    }
}
