namespace SoundTether.Server.Audio;

/// <summary>
/// Джиттер-буфер закодированных кадров, упорядоченных по seq.
/// Put вызывается из сетевого потока, Pull — из аудиопотока.
/// </summary>
public sealed class JitterBuffer
{
    public enum PullResult { Packet, Lost, Empty }

    const int Slots = 512;
    const int Mask = Slots - 1;

    readonly object _lock = new();
    readonly byte[][] _data = new byte[Slots][];
    readonly int[] _len = new int[Slots];
    readonly uint[] _seq = new uint[Slots];
    readonly bool[] _full = new bool[Slots];

    bool _started;
    uint _next;   // следующий seq для воспроизведения
    uint _max;    // наибольший принятый seq
    int _count;

    public long Received, Lost, Late, Resets;

    public JitterBuffer()
    {
        for (int i = 0; i < Slots; i++) _data[i] = new byte[1500];
    }

    /// <summary>Больше этого кадров не бывает (PCM 20 мс стерео = 3840 байт); крупнее — мусор или атака.</summary>
    public const int MaxPayload = 4096;

    public void Put(uint seq, ReadOnlySpan<byte> payload)
    {
        if (payload.Length > MaxPayload) return;
        lock (_lock)
        {
            Received++;
            if (!_started) { _started = true; _next = seq; _max = seq; }
            int d = (int)(seq - _next);
            if (d < 0)
            {
                // сильно «из прошлого» — значит отправитель перезапустился
                if (d < -1000) { ResetLocked(seq); }
                else { Late++; return; }
            }
            else if (d >= Slots) { ResetLocked(seq); }

            int s = (int)(seq & Mask);
            if (_full[s] && _seq[s] == seq) return; // дубликат
            if (_data[s].Length < payload.Length) _data[s] = new byte[payload.Length];
            payload.CopyTo(_data[s]);
            _len[s] = payload.Length;
            _seq[s] = seq;
            if (!_full[s]) _count++;
            _full[s] = true;
            if (_count == 1 || (int)(seq - _max) > 0) _max = seq;
        }
    }

    void ResetLocked(uint seq)
    {
        Array.Clear(_full);
        _count = 0;
        _next = seq;
        _max = seq;
        Resets++;
    }

    public void Clear()
    {
        lock (_lock) { Array.Clear(_full); _count = 0; _started = false; }
    }

    /// <summary>Сколько кадров стоит в очереди (считая пропуски между next и max).</summary>
    public int PendingFrames
    {
        get { lock (_lock) return _count == 0 ? 0 : (int)(_max - _next) + 1; }
    }

    public PullResult Pull(byte[] buf, out int len)
    {
        len = 0;
        lock (_lock)
        {
            if (!_started || _count == 0) return PullResult.Empty;
            int s = (int)(_next & Mask);
            if (_full[s] && _seq[s] == _next)
            {
                len = _len[s];
                Buffer.BlockCopy(_data[s], 0, buf, 0, len);
                _full[s] = false;
                _count--;
                _next++;
                return PullResult.Packet;
            }
            // кадра нет, но более поздние уже пришли — считаем потерянным
            _next++;
            Lost++;
            return PullResult.Lost;
        }
    }
}
