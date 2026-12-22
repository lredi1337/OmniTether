using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using CamTether.Server.Net;

namespace OmniTether.Link;

/// <summary>
/// Зашифрованный поток поверх TCP: модуль читает и пишет свой прежний протокол, шифрование — здесь.
/// Один читатель; пишущие потоки — под внутренней блокировкой.
/// </summary>
public sealed class LinkStream : Stream
{
    readonly NetworkStream _net;
    readonly FrameCipher _rx, _tx;
    readonly object _writeLock = new();
    readonly byte[] _head = new byte[3];
    readonly byte[] _buf = new byte[65536];
    byte[] _plain = Array.Empty<byte>();
    int _pos;

    public LinkStream(NetworkStream net, byte[] rxKey, byte[] txKey)
    {
        _net = net;
        _rx = new FrameCipher(rxKey);
        _tx = new FrameCipher(txKey);
    }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
    {
        if (buffer.Length == 0) return 0;
        while (_pos >= _plain.Length)
        {
            try { await _net.ReadExactlyAsync(_head, ct); }
            catch (EndOfStreamException) { return 0; }
            int len = BinaryPrimitives.ReadUInt16BigEndian(_head.AsSpan(1));
            await _net.ReadExactlyAsync(_buf.AsMemory(0, len), ct);
            if (_head[0] != LinkProto.FrameSealed || !_rx.TryOpen(_head, _buf.AsSpan(0, len), out byte inner, out var data) || inner != LinkProto.InnerStream)
                throw new IOException("кадр не прошёл проверку подлинности");
            _plain = data;
            _pos = 0;
        }
        int n = Math.Min(buffer.Length, _plain.Length - _pos);
        _plain.AsSpan(_pos, n).CopyTo(buffer.Span);
        _pos += n;
        return n;
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct) => ReadAsync(buffer.AsMemory(offset, count), ct).AsTask();
    public override int Read(byte[] buffer, int offset, int count) => ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();

    public override void Write(ReadOnlySpan<byte> data)
    {
        lock (_writeLock)
            while (data.Length > 0)
            {
                int n = Math.Min(data.Length, FrameCipher.MaxInner);
                _net.Write(_tx.Seal(LinkProto.InnerStream, data[..n]));
                data = data[n..];
            }
    }

    public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));

    public override ValueTask WriteAsync(ReadOnlyMemory<byte> data, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        Write(data.Span);
        return ValueTask.CompletedTask;
    }

    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken ct) => WriteAsync(buffer.AsMemory(offset, count), ct).AsTask();

    public override void Flush() { }
    public override bool CanRead => true;
    public override bool CanWrite => true;
    public override bool CanSeek => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
}

public delegate void DatagramHandler(ReadOnlySpan<byte> data);

/// <summary>Канал одной функции проверенного телефона: поток TCP и датаграммы UDP, всё зашифровано.</summary>
public sealed class LinkChannel
{
    readonly LinkServer _server;
    readonly TcpClient _tcp;
    readonly DatagramCipher _urx, _utx;
    readonly object _urxLock = new(), _utxLock = new();
    volatile IPEndPoint? _peer;
    int _closed;

    /// <summary>spk, mic, cam или input.</summary>
    public string Name { get; }
    public uint Cid { get; }
    public LinkSession Session { get; }
    public IPEndPoint Remote { get; }
    public IPAddress LocalAddress { get; }
    public LinkStream Stream { get; }

    /// <summary>Принятая подлинная датаграмма. Вызывается из потока UDP.</summary>
    public DatagramHandler? Received { get; set; }

    internal LinkChannel(LinkServer server, LinkSession session, TcpClient tcp, string name, uint cid, ChannelKeys keys)
    {
        _server = server;
        Session = session;
        _tcp = tcp;
        Name = name;
        Cid = cid;
        Remote = (IPEndPoint)tcp.Client.RemoteEndPoint!;
        LocalAddress = ((IPEndPoint)tcp.Client.LocalEndPoint!).Address;
        if (name == "cam") tcp.ReceiveBufferSize = 1 << 20;
        Stream = new LinkStream(tcp.GetStream(), keys.C2S, keys.S2C);
        _urx = new DatagramCipher(keys.UdpC2S, cid);
        _utx = new DatagramCipher(keys.UdpS2C, cid);
    }

    internal void OnDatagram(ReadOnlySpan<byte> raw, IPEndPoint from)
    {
        byte[]? data;
        lock (_urxLock)
        {
            if (_closed != 0) return;
            data = _urx.Open(raw, out bool newest);
            if (data == null) return;
            // адрес берём только из свежего подлинного пакета: повтор старого пакета с чужого адреса звук не уведёт
            if (newest && !from.Equals(_peer)) _peer = new IPEndPoint(from.Address, from.Port);
        }
        Received?.Invoke(data);
    }

    /// <summary>Отправить датаграмму телефону. false — адрес ещё неизвестен (телефон не прислал ни одной).</summary>
    public bool SendDatagram(ReadOnlySpan<byte> data)
    {
        var to = _peer;
        if (to == null || _closed != 0) return false;
        byte[]? d;
        lock (_utxLock)
        {
            if (_closed != 0) return false;
            d = _utx.Seal(data);
        }
        if (d == null) { Close(); return false; }
        _server.SendUdp(d, to);
        return true;
    }

    /// <summary>Закончить передачу, чтобы последний кадр дошёл до телефона раньше закрытия.</summary>
    public void ShutdownSend() { try { _tcp.Client.Shutdown(SocketShutdown.Send); } catch { } }

    public void Close()
    {
        if (Interlocked.Exchange(ref _closed, 1) == 1) return;
        try { _tcp.Close(); } catch { }
        lock (_urxLock) _urx.Dispose();
        lock (_utxLock) _utx.Dispose();
        _server.RemoveChannel(this);
    }
}
