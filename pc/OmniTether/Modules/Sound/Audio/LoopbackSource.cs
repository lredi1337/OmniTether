using NAudio.CoreAudioApi;
using NAudio.Dsp;
using NAudio.Wave;

namespace SoundTether.Server.Audio;

/// <summary>
/// Захват системного звука (WASAPI Loopback) с выбранного устройства вывода,
/// приведение к 48 кГц стерео float. Следит за сменой устройства по умолчанию.
/// </summary>
public sealed class LoopbackSource : IDisposable
{
    static readonly Guid SubtypeFloat = new("00000003-0000-0010-8000-00aa00389b71");

    readonly object _lock = new();
    readonly string? _deviceId;
    readonly DeviceWatcher _watcher;

    MMDeviceEnumerator? _en;
    MMDevice? _dev;
    WasapiLoopbackCapture? _cap;
    WasapiOut? _silence;
    WdlResampler? _rs;
    WaveFormat? _fmt;
    bool _isFloat;
    float[] _stereo = new float[48000];
    float[] _out = new float[48000];
    bool _running, _disposed;
    int _restartPending;

    /// <summary>Готовый звук: interleaved стерео 48 кГц, число кадров.</summary>
    public event Action<float[], int>? Audio;
    public event Action<string>? Log;
    /// <summary>Захват начат на устройстве (в том числе после смены устройства по умолчанию).</summary>
    public event Action<string>? DeviceStarted;

    public string DeviceName { get; private set; } = "";
    public string? ActiveDeviceId { get; private set; }
    public float LevelDb { get; private set; } = -100f;
    float _peakHold;

    public LoopbackSource(string? deviceId, DeviceWatcher watcher)
    {
        _deviceId = deviceId;
        _watcher = watcher;
        _watcher.DefaultRenderChanged += OnDefaultChanged;
        _watcher.DeviceGone += OnDeviceGone;
        _watcher.DeviceActive += OnDeviceActive;
    }

    public void Start()
    {
        lock (_lock)
        {
            if (_disposed || _running) return;
            try { StartLocked(); }
            catch (Exception ex) { Log?.Invoke("Loopback: " + ex.Message); StopLocked(); ScheduleRestart(2000); }
        }
    }

    void StartLocked()
    {
        _en = new MMDeviceEnumerator();
        _dev = Devices.Open(_en, _deviceId) ?? throw new InvalidOperationException("нет устройства вывода");
        DeviceName = _dev.FriendlyName;
        ActiveDeviceId = _dev.ID;

        _cap = new WasapiLoopbackCapture(_dev);
        _fmt = _cap.WaveFormat;
        _isFloat = _fmt.Encoding == WaveFormatEncoding.IeeeFloat ||
                   (_fmt is WaveFormatExtensible ext && ext.SubFormat == SubtypeFloat);
        _rs = null;
        if (_fmt.SampleRate != 48000)
        {
            _rs = new WdlResampler();
            _rs.SetMode(true, 2, false);
            _rs.SetFilterParms();
            _rs.SetFeedMode(true);
            _rs.SetRates(_fmt.SampleRate, 48000);
        }
        _cap.DataAvailable += OnData;
        _cap.RecordingStopped += OnStopped;

        // Loopback не отдаёт данные, когда ничего не играет. Тишина на том же устройстве делает поток непрерывным.
        try
        {
            _silence = new WasapiOut(_dev, AudioClientShareMode.Shared, true, 200);
            _silence.Init(new SilenceProvider(_fmt));
            _silence.Play();
        }
        catch (Exception ex) { Log?.Invoke("Silence keeper: " + ex.Message); _silence?.Dispose(); _silence = null; }

        _cap.StartRecording();
        _running = true;
        DeviceStarted?.Invoke(_dev.ID);
        Log?.Invoke($"Захват: {DeviceName} ({_fmt.SampleRate} Гц, {_fmt.Channels} кан., {_fmt.BitsPerSample} бит)");
    }

    void OnData(object? sender, WaveInEventArgs e)
    {
        var fmt = _fmt;
        if (fmt == null || e.BytesRecorded <= 0 || !ReferenceEquals(sender, _cap)) return;
        int nch = fmt.Channels;
        int bps = fmt.BitsPerSample / 8;
        int frames = e.BytesRecorded / (nch * bps);
        if (frames <= 0) return;
        if (_stereo.Length < frames * 2) _stereo = new float[frames * 2];

        var buf = e.Buffer;
        for (int f = 0; f < frames; f++)
        {
            int baseOff = f * nch * bps;
            float l = Sample(buf, baseOff, bps);
            float r = nch > 1 ? Sample(buf, baseOff + bps, bps) : l;
            if (nch >= 6)
            {
                // 5.1/7.1: FL FR FC LFE BL BR [SL SR] → стерео
                float c = Sample(buf, baseOff + 2 * bps, bps) * 0.707f;
                float bl = Sample(buf, baseOff + 4 * bps, bps) * 0.707f;
                float br = Sample(buf, baseOff + 5 * bps, bps) * 0.707f;
                l = (l + c + bl) * 0.5f; r = (r + c + br) * 0.5f;
            }
            _stereo[f * 2] = l; _stereo[f * 2 + 1] = r;
        }

        float[] outBuf = _stereo;
        int outFrames = frames;
        if (_rs != null)
        {
            int avail = _rs.ResamplePrepare(frames, 2, out float[] inBuf, out int inOff);
            Array.Copy(_stereo, 0, inBuf, inOff, Math.Min(avail, frames) * 2);
            int maxOut = frames * 48000 / fmt.SampleRate + 64;
            if (_out.Length < maxOut * 2) _out = new float[maxOut * 2];
            outFrames = _rs.ResampleOut(_out, 0, Math.Min(avail, frames), maxOut, 2);
            outBuf = _out;
        }

        float peak = 0;
        for (int i = 0; i < outFrames * 2; i++) { float a = MathF.Abs(outBuf[i]); if (a > peak) peak = a; }
        _peakHold = MathF.Max(peak, _peakHold * 0.85f);
        LevelDb = _peakHold > 1e-5f ? 20f * MathF.Log10(_peakHold) : -100f;

        if (outFrames > 0) Audio?.Invoke(outBuf, outFrames);
    }

    float Sample(byte[] b, int off, int bps)
    {
        if (_isFloat) return bps == 4 ? BitConverter.ToSingle(b, off) : (float)BitConverter.ToDouble(b, off);
        return bps switch
        {
            2 => BitConverter.ToInt16(b, off) / 32768f,
            3 => ((b[off] << 8 | b[off + 1] << 16 | b[off + 2] << 24) >> 8) / 8388608f,
            4 => BitConverter.ToInt32(b, off) / 2147483648f,
            _ => 0f,
        };
    }

    void OnStopped(object? sender, StoppedEventArgs e)
    {
        if (!ReferenceEquals(sender, _cap)) return;
        if (e.Exception != null)
        {
            Log?.Invoke("Захват остановлен: " + e.Exception.Message);
            ScheduleRestart(500);
        }
    }

    void OnDefaultChanged()
    {
        // выбранное устройство отключено, и мы слушаем запасное — идём за выводом Windows
        if (_deviceId == null || ActiveDeviceId != _deviceId) { Log?.Invoke("Сменилось устройство вывода по умолчанию"); ScheduleRestart(300); }
    }

    // выбранное устройство вернулось — возвращаемся на него
    void OnDeviceActive(string id)
    {
        if (id == _deviceId && ActiveDeviceId != id) ScheduleRestart(700);
    }

    void OnDeviceGone(string id)
    {
        if (id == ActiveDeviceId) ScheduleRestart(300);
    }

    void ScheduleRestart(int delayMs)
    {
        if (_disposed || Interlocked.Exchange(ref _restartPending, 1) == 1) return;
        Task.Run(async () =>
        {
            await Task.Delay(delayMs);
            Interlocked.Exchange(ref _restartPending, 0);
            lock (_lock)
            {
                if (_disposed) return;
                StopLocked();
                try { StartLocked(); }
                catch (Exception ex) { Log?.Invoke("Loopback: " + ex.Message); StopLocked(); ScheduleRestart(2000); }
            }
        });
    }

    void StopLocked()
    {
        _running = false;
        var cap = _cap; _cap = null;
        if (cap != null)
        {
            cap.DataAvailable -= OnData;
            cap.RecordingStopped -= OnStopped;
            try { cap.StopRecording(); } catch { }
            try { cap.Dispose(); } catch { }
        }
        if (_silence != null) { try { _silence.Stop(); } catch { } try { _silence.Dispose(); } catch { } _silence = null; }
        _dev?.Dispose(); _dev = null;
        _en?.Dispose(); _en = null;
        LevelDb = -100f; _peakHold = 0;
    }

    public void Dispose()
    {
        _watcher.DefaultRenderChanged -= OnDefaultChanged;
        _watcher.DeviceGone -= OnDeviceGone;
        _watcher.DeviceActive -= OnDeviceActive;
        lock (_lock)
        {
            _disposed = true;
            StopLocked();
        }
    }
}
