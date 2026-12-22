using System.Diagnostics;

namespace CamTether.Server.Video;

/// <summary>
/// Видео одного телефона: очередь кадров H.264 → декодер (свой поток) → последний кадр NV12.
/// Активный телефон ещё и отдаёт кадры в виртуальную камеру.
/// </summary>
public sealed unsafe class VideoPipeline : IDisposable
{
    readonly object _qLock = new();
    readonly Queue<(byte[] au, bool key, ulong pts)> _queue = new();
    long _queuedBytes;
    /// <summary>Больше этого в очереди не держим (защита памяти: кадр бывает до 8 МБ).</summary>
    const long MaxQueuedBytes = 24L << 20;
    readonly AutoResetEvent _wake = new(false);
    Thread? _thread;            // запускается с первым кадром: до сопряжения соединение не стоит ни потока, ни буфера
    volatile bool _stop;
    /// <summary>Очередь сброшена в Push — поток декодера должен ждать ключевой кадр. Только под _qLock.</summary>
    bool _needKey;

    // последний кадр (для предпросмотра)
    readonly object _frameLock = new();
    byte[] _frame = Array.Empty<byte>();
    int _fw, _fh;
    long _frameNo;

    // параметры потока из сообщения stream
    volatile int _hintW, _hintH;
    volatile bool _recreate;

    /// <summary>Отдавать кадры в виртуальную камеру.</summary>
    public volatile bool Active;
    /// <summary>Поворот и отражение от телефона (по датчику ориентации).</summary>
    public volatile int PhoneRotation;
    public volatile bool PhoneMirror;
    /// <summary>Поворот и отражение, выбранные на ПК.</summary>
    public Func<(int rot, bool mirror)> UserTransform = () => (0, false);
    public int NominalFps = 30;

    /// <summary>Попросить у телефона ключевой кадр (после потерь или ошибки декодера).</summary>
    public event Action? KeyframeNeeded;
    public event Action<string>? Log;

    // статистика
    long _bytesIn, _framesOut, _dropped;
    long _statTicks = Environment.TickCount64, _statBytes, _statFrames;
    public double Fps { get; private set; }
    public double Kbps { get; private set; }
    public long Dropped => Interlocked.Read(ref _dropped);
    public int Width => _fw;
    public int Height => _fh;
    public long FrameCount => Interlocked.Read(ref _frameNo);
    public long LastFrameTicks { get; private set; }


    public (int rot, bool mirror) Transform
    {
        get
        {
            var (ur, um) = UserTransform();
            return (((PhoneRotation + ur) % 360 + 360) % 360, PhoneMirror ^ um);
        }
    }

    public void SetHint(int w, int h)
    {
        if (w == _hintW && h == _hintH) return;
        _hintW = w; _hintH = h;
        _recreate = true;
    }

    /// <summary>Кадр H.264 (Annex-B) из сети.</summary>
    public void Push(byte[] au, bool key, ulong ptsUs)
    {
        if (_stop) return;
        Interlocked.Add(ref _bytesIn, au.Length);
        bool askKey = false;
        lock (_qLock)
        {
            if (_stop) return;
            if (_thread == null)
            {
                _thread = new Thread(Loop) { IsBackground = true, Name = "CamTether decoder", Priority = ThreadPriority.AboveNormal };
                _thread.Start();
            }
            // декодер отстал на секунду — выбрасываем всё до следующего ключевого кадра.
            // Пачку после заминки Wi-Fi декодер догоняет сам (кадр декодируется за единицы мс): её не трогаем.
            if (!key && (_queue.Count >= 30 || _queuedBytes + au.Length > MaxQueuedBytes))
            {
                Interlocked.Add(ref _dropped, _queue.Count + 1);
                _queue.Clear();
                _queuedBytes = 0;
                _needKey = true;
                askKey = true;
            }
            else
            {
                // ключевой кадр делает всё, что было до него, ненужным
                if (key && _queue.Count > 0)
                {
                    Interlocked.Add(ref _dropped, _queue.Count);
                    _queue.Clear();
                    _queuedBytes = 0;
                }
                _queue.Enqueue((au, key, ptsUs));
                _queuedBytes += au.Length;
            }
        }
        if (askKey) KeyframeNeeded?.Invoke();
        _wake.Set();
    }

    void Loop()
    {
        IntPtr dec = IntPtr.Zero;
        var outBuf = new byte[Native.MaxFrame];
        var sw = Stopwatch.StartNew();
        long lastKeyAsk = -10_000;
        bool waitKey = true; // только в этом потоке; сброс очереди в Push передаётся через _needKey
        try
        {
            while (!_stop)
            {
                (byte[] au, bool key, ulong pts) item;
                lock (_qLock)
                {
                    if (_needKey) { _needKey = false; waitKey = true; }
                    if (_queue.Count == 0) item = default;
                    else { item = _queue.Dequeue(); _queuedBytes -= item.au.Length; }
                }
                if (item.au == null) { _wake.WaitOne(200); UpdateStats(); continue; }

                if (waitKey && !item.key)
                {
                    Interlocked.Increment(ref _dropped);
                    if (sw.ElapsedMilliseconds - lastKeyAsk > 1000) { lastKeyAsk = sw.ElapsedMilliseconds; KeyframeNeeded?.Invoke(); }
                    continue;
                }
                if (item.key && (_recreate || dec == IntPtr.Zero))
                {
                    if (dec != IntPtr.Zero) Codec.ctd_destroy(dec);
                    dec = Codec.ctd_create(_hintW, _hintH);
                    _recreate = false;
                    if (dec == IntPtr.Zero) { Log?.Invoke("Не удалось создать декодер H.264 (Media Foundation)"); Thread.Sleep(1000); continue; }
                }
                if (dec == IntPtr.Zero) continue;
                waitKey = false;

                int r, w, h;
                fixed (byte* p = item.au)
                fixed (byte* o = outBuf)
                    r = Codec.ctd_decode(dec, p, item.au.Length, (long)item.pts * 10, o, outBuf.Length, out w, out h);
                if (r < 0)
                {
                    // повреждённый поток: сбрасываем декодер и ждём ключевой кадр
                    Codec.ctd_flush(dec);
                    waitKey = true;
                    lastKeyAsk = sw.ElapsedMilliseconds;
                    KeyframeNeeded?.Invoke();
                    continue;
                }
                if (r == 0 || w <= 0 || h <= 0) continue;
                OnFrame(outBuf, w, h);
                UpdateStats();
            }
        }
        catch (Exception ex) { Log?.Invoke("Ошибка декодера: " + ex.Message); }
        finally
        {
            if (dec != IntPtr.Zero) Codec.ctd_destroy(dec);
        }
    }

    void OnFrame(byte[] nv12, int w, int h)
    {
        int n = w * h * 3 / 2;
        lock (_frameLock)
        {
            if (_frame.Length != n) _frame = new byte[n];
            Buffer.BlockCopy(nv12, 0, _frame, 0, n);
            _fw = w; _fh = h;
        }
        Interlocked.Increment(ref _frameNo);
        Interlocked.Increment(ref _framesOut);
        LastFrameTicks = Environment.TickCount64;
        if (Active)
        {
            var (rot, mirror) = Transform;
            VirtualCam.Output.Write(nv12, w, h, rot, mirror, NominalFps);
        }
    }

    void UpdateStats()
    {
        long now = Environment.TickCount64;
        long dt = now - _statTicks;
        if (dt < 1000) return;
        long b = Interlocked.Read(ref _bytesIn), f = Interlocked.Read(ref _framesOut);
        Kbps = (b - _statBytes) * 8.0 / dt;
        Fps = (f - _statFrames) * 1000.0 / dt;
        _statBytes = b; _statFrames = f; _statTicks = now;
    }

    /// <summary>Нарисовать последний кадр в BGRA (для окна). false — кадров ещё не было.</summary>
    public bool RenderPreview(byte* dst, int dw, int dh, int stride)
    {
        lock (_frameLock)
        {
            if (_fw == 0) return false;
            var (rot, mirror) = Transform;
            fixed (byte* p = _frame) Codec.ct_render_bgra(p, _fw, _fh, rot, mirror ? 1 : 0, dst, dw, dh, stride);
            return true;
        }
    }

    /// <summary>Размер кадра после поворота (для пропорций предпросмотра).</summary>
    public (int w, int h) UprightSize
    {
        get
        {
            int w = _fw, h = _fh;
            return Transform.rot % 180 == 0 ? (w, h) : (h, w);
        }
    }

    public void Dispose()
    {
        Thread? t;
        lock (_qLock)
        {
            if (_stop) return;
            _stop = true;
            t = _thread;
        }
        try { _wake.Set(); } catch (ObjectDisposedException) { }
        // Dispose может прийти из самого потока декодера (ошибка отправки при запросе ключевого кадра)
        if (t != null && Thread.CurrentThread != t) t.Join(1000);
    }
}

static class Native
{
    public const int MaxFrame = 3840 * 2160 * 3 / 2;
}
