using System.Net.Sockets;
using System.Threading.Channels;

namespace SteamVPN.Tunnel;

/// <summary>
/// Один TCP-поток туннеля: перекачивает байты между локальным сокетом и Steam-соединением.
/// Одинаков на обеих сторонах (у клиента сокет — от sing-box, у выхода — к сайту).
/// Отправка ограничена окном: не больше <see cref="Proto.Window"/> байт без подтверждения,
/// поэтому быстрый сайт не забьёт память и очередь Steam, пока канал медленный.
/// </summary>
internal sealed class StreamPump
{
    private readonly Socket _sock;
    private readonly ILink _link;
    private readonly Traffic _traffic;
    private readonly bool _isExit;
    private readonly Action<StreamPump> _onClosed;
    private readonly Channel<byte[]> _incoming = Channel.CreateUnbounded<byte[]>(new UnboundedChannelOptions { SingleReader = true });
    private readonly SemaphoreSlim _creditSignal = new(0);
    private readonly CancellationTokenSource _cts = new();
    private long _credit = Proto.Window;
    private int _closed;
    private bool _finSent, _finReceivedAndWritten;
    private readonly object _lock = new();

    public uint Id { get; }

    public StreamPump(uint id, Socket sock, ILink link, Traffic traffic, bool isExit, Action<StreamPump> onClosed)
    {
        Id = id;
        _sock = sock;
        _link = link;
        _traffic = traffic;
        _isExit = isExit;
        _onClosed = onClosed;
        _sock.NoDelay = true;
    }

    public void Start()
    {
        _ = Task.Run(ReadLoop);
        _ = Task.Run(WriteLoop);
    }

    /// <summary>Пришли данные с той стороны туннеля.</summary>
    public void OnData(byte[] msg)
    {
        if (msg.Length <= 5) return;
        _incoming.Writer.TryWrite(msg);
    }

    /// <summary>Та сторона подтвердила приём — можно отправлять дальше.</summary>
    public void OnAck(uint bytes)
    {
        Interlocked.Add(ref _credit, bytes);
        if (_creditSignal.CurrentCount == 0) _creditSignal.Release();
    }

    /// <summary>Та сторона закончила писать: допишем то, что уже пришло, и закроем запись в сокет.</summary>
    public void OnFin() => _incoming.Writer.TryComplete();

    /// <summary>Та сторона оборвала поток.</summary>
    public void OnRst() => Close(sendRst: false, abort: true);

    private async Task ReadLoop()
    {
        var buf = new byte[Proto.Chunk];
        try
        {
            while (!_cts.IsCancellationRequested)
            {
                while (Interlocked.Read(ref _credit) <= 0)
                    await _creditSignal.WaitAsync(_cts.Token).ConfigureAwait(false);

                int want = (int)Math.Min(buf.Length, Interlocked.Read(ref _credit));
                int n = await _sock.ReceiveAsync(buf.AsMemory(0, want), SocketFlags.None, _cts.Token).ConfigureAwait(false);
                if (n == 0)
                {
                    _link.SendReliable(Proto.Frame(Proto.Fin, Id));
                    lock (_lock) _finSent = true;
                    TryFinish();
                    return;
                }
                Interlocked.Add(ref _credit, -n);
                if (_isExit) _traffic.AddDown(n); else _traffic.AddUp(n);
                _link.SendReliable(Proto.Frame(Proto.Data, Id, buf.AsSpan(0, n)));
            }
        }
        catch (OperationCanceledException) { }
        catch { Close(sendRst: true, abort: true); }
    }

    private async Task WriteLoop()
    {
        int unacked = 0;
        try
        {
            var reader = _incoming.Reader;
            while (await reader.WaitToReadAsync(_cts.Token).ConfigureAwait(false))
            {
                while (reader.TryRead(out var msg))
                {
                    int n = msg.Length - 5;
                    await _sock.SendAsync(msg.AsMemory(5), SocketFlags.None, _cts.Token).ConfigureAwait(false);
                    if (_isExit) _traffic.AddUp(n); else _traffic.AddDown(n);
                    unacked += n;
                    if (unacked >= Proto.AckEvery)
                    {
                        _link.SendReliable(Proto.Frame(Proto.Ack, Id, (uint)unacked));
                        unacked = 0;
                    }
                }
                // Очередь опустела — вернём остаток окна, чтобы отправитель не застрял на хвосте
                if (unacked > 0)
                {
                    _link.SendReliable(Proto.Frame(Proto.Ack, Id, (uint)unacked));
                    unacked = 0;
                }
            }
            // Пришёл FIN и всё дописано
            try { _sock.Shutdown(SocketShutdown.Send); } catch { }
            lock (_lock) _finReceivedAndWritten = true;
            TryFinish();
        }
        catch (OperationCanceledException) { }
        catch { Close(sendRst: true, abort: true); }
    }

    private void TryFinish()
    {
        bool done;
        lock (_lock) done = _finSent && _finReceivedAndWritten;
        if (done) Close(sendRst: false, abort: false);
    }

    public void Close(bool sendRst, bool abort = true)
    {
        if (Interlocked.Exchange(ref _closed, 1) != 0) return;
        if (sendRst) { try { _link.SendReliable(Proto.Frame(Proto.Rst, Id)); } catch { } }
        _cts.Cancel();
        _incoming.Writer.TryComplete();
        try { if (abort) _sock.Close(0); else _sock.Close(); } catch { }
        _onClosed(this);
    }
}
