using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;

namespace SteamVPN.Tunnel;

/// <summary>
/// Сторона клиента: локальный SOCKS5-сервер на 127.0.0.1, в который sing-box отправляет весь трафик
/// компьютера. Каждое TCP-соединение становится потоком туннеля, UDP — ненадёжными сообщениями.
/// Вход по случайному логину/паролю, чтобы прокси не могли использовать другие программы.
/// </summary>
internal sealed class ClientSession : IDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly ConcurrentDictionary<uint, StreamPump> _streams = new();
    private readonly ConcurrentDictionary<uint, TaskCompletionSource<byte>> _pendingOpen = new();
    private readonly ConcurrentDictionary<uint, UdpAssoc> _udp = new();
    private readonly CancellationTokenSource _cts = new();
    private volatile ILink? _link;
    private int _nextId;

    public Traffic Traffic { get; } = new();
    public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;
    public string User { get; } = "u" + Convert.ToHexString(RandomNumberGenerator.GetBytes(6));
    public string Password { get; } = Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
    public int OpenStreams => _streams.Count;

    public ClientSession()
    {
        _listener.Start(512);
        _ = Task.Run(AcceptLoop);
    }

    /// <summary>Подключились/переподключились к выходу (null — связь пропала).</summary>
    public void SetLink(ILink? link)
    {
        if (ReferenceEquals(_link, link)) return;
        _link = link;
        // Старые потоки жили на прежнем соединении — обрываем, программы переподключатся сами
        foreach (var s in _streams.Values) s.Close(sendRst: false);
        foreach (var t in _pendingOpen.Values) t.TrySetResult(Proto.RepNetUnreachable);
    }

    /// <summary>Сообщение от выхода (из сетевого потока).</summary>
    public void OnMessage(byte[] msg)
    {
        if (msg.Length < 5) return;
        var id = Proto.Id(msg);
        switch (msg[0])
        {
            case Proto.Opened:
                if (msg.Length >= 6 && _pendingOpen.TryRemove(id, out var tcs)) tcs.TrySetResult(msg[5]);
                break;
            case Proto.Data:
                if (_streams.TryGetValue(id, out var s)) s.OnData(msg);
                break;
            case Proto.Ack:
                if (msg.Length >= 9 && _streams.TryGetValue(id, out s)) s.OnAck(Proto.U32(msg, 5));
                break;
            case Proto.Fin:
                if (_streams.TryGetValue(id, out s)) s.OnFin();
                break;
            case Proto.Rst:
                if (_streams.TryGetValue(id, out s)) s.OnRst();
                break;
            case Proto.Udp:
                if (_udp.TryGetValue(id, out var u)) u.FromTunnel(msg);
                break;
        }
    }

    private async Task AcceptLoop()
    {
        while (!_cts.IsCancellationRequested)
        {
            Socket c;
            try { c = await _listener.AcceptSocketAsync(_cts.Token).ConfigureAwait(false); }
            catch { return; }
            _ = Task.Run(() => HandleAsync(c));
        }
    }

    private async Task HandleAsync(Socket c)
    {
        bool handedOver = false;
        try
        {
            c.NoDelay = true;
            using var hs = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
            hs.CancelAfter(TimeSpan.FromSeconds(30));
            var ct = hs.Token;
            var buf = new byte[600];

            // Приветствие: [5][n][методы]
            await ReadExact(c, buf, 2, ct);
            if (buf[0] != 5) return;
            int nm = buf[1];
            await ReadExact(c, buf, nm, ct);
            if (!buf.AsSpan(0, nm).Contains((byte)2)) { await c.SendAsync(new byte[] { 5, 0xFF }, ct); return; }
            await c.SendAsync(new byte[] { 5, 2 }, ct);

            // Логин/пароль (RFC 1929): [1][ulen][user][plen][pass]
            await ReadExact(c, buf, 2, ct);
            int ulen = buf[1];
            await ReadExact(c, buf, ulen + 1, ct);
            var user = Encoding.ASCII.GetString(buf, 0, ulen);
            int plen = buf[ulen];
            await ReadExact(c, buf, plen, ct);
            var pass = Encoding.ASCII.GetString(buf, 0, plen);
            bool ok = user == User && pass == Password;
            await c.SendAsync(new byte[] { 1, ok ? (byte)0 : (byte)1 }, ct);
            if (!ok) return;

            // Запрос: [5][cmd][0][atyp][addr][port]
            await ReadExact(c, buf, 4, ct);
            byte cmd = buf[1];
            int addrLen = buf[3] switch { 1 => 4 + 2, 4 => 16 + 2, 3 => -1, _ => 0 };
            if (addrLen == 0) { await Reply(c, Proto.RepAddrNotSupported, ct); return; }
            int at = 3; // buf[3] — atyp, адрес пишем следом за ним
            if (addrLen < 0) { await ReadExact(c, buf.AsMemory(4), 1, ct); addrLen = buf[4] + 2; at = 3; await ReadExact(c, buf.AsMemory(5), addrLen, ct); addrLen += 1; }
            else await ReadExact(c, buf.AsMemory(4), addrLen, ct);
            if (Dest.TryRead(buf.AsSpan(at, 1 + addrLen), out var dest) <= 0) { await Reply(c, Proto.RepAddrNotSupported, ct); return; }

            switch (cmd)
            {
                case 1: handedOver = await ConnectAsync(c, dest, ct); break;
                case 3: handedOver = await UdpAssociateAsync(c, ct); break;
                default: await Reply(c, Proto.RepCmdNotSupported, ct); break;
            }
        }
        catch { }
        finally
        {
            if (!handedOver) { try { c.Close(0); } catch { } }
        }
    }

    private async Task<bool> ConnectAsync(Socket c, Dest dest, CancellationToken ct)
    {
        var link = _link;
        if (link == null) { await Reply(c, Proto.RepNetUnreachable, ct); return false; }

        var id = (uint)Interlocked.Increment(ref _nextId);
        var tcs = new TaskCompletionSource<byte>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pendingOpen[id] = tcs;
        // Поток регистрируем заранее: данные с выхода могут прийти сразу за Opened
        var pump = new StreamPump(id, c, link, Traffic, isExit: false, p => _streams.TryRemove(p.Id, out _));
        _streams[id] = pump;
        link.SendReliable(Proto.Frame(Proto.Open, id, dest.ToBytes()));

        byte rep;
        try { rep = await tcs.Task.WaitAsync(TimeSpan.FromSeconds(20), ct); }
        catch { rep = Proto.RepTtl; _pendingOpen.TryRemove(id, out _); }

        if (rep != Proto.RepOk)
        {
            _streams.TryRemove(id, out _);
            try { await Reply(c, rep, ct); } catch { }
            return false;
        }
        await Reply(c, Proto.RepOk, ct);
        pump.Start();
        return true;
    }

    private static Task Reply(Socket c, byte rep, CancellationToken ct) =>
        c.SendAsync(new byte[] { 5, rep, 0, 1, 0, 0, 0, 0, 0, 0 }, ct).AsTask();

    private async Task<bool> UdpAssociateAsync(Socket control, CancellationToken ct)
    {
        if (_link == null) { await Reply(control, Proto.RepNetUnreachable, ct); return false; }
        var id = (uint)Interlocked.Increment(ref _nextId);
        var assoc = new UdpAssoc(id, this);
        _udp[id] = assoc;
        var r = new byte[10];
        r[0] = 5; r[3] = 1;
        IPAddress.Loopback.TryWriteBytes(r.AsSpan(4), out _);
        BinaryPrimitives.WriteUInt16BigEndian(r.AsSpan(8), (ushort)assoc.Port);
        await control.SendAsync(r, ct);

        // Ассоциация живёт, пока открыто управляющее TCP-соединение
        _ = Task.Run(async () =>
        {
            var b = new byte[64];
            try { while (await control.ReceiveAsync(b, SocketFlags.None, _cts.Token) > 0) { } } catch { }
            try { control.Close(0); } catch { }
            if (_udp.TryRemove(id, out var a)) a.Dispose();
            _link?.SendReliable(Proto.Frame(Proto.UdpClose, id));
        });
        return true;
    }

    /// <summary>UDP ASSOCIATE: локальный UDP-сокет, куда sing-box шлёт датаграммы с заголовком SOCKS5.</summary>
    private sealed class UdpAssoc : IDisposable
    {
        private readonly uint _id;
        private readonly ClientSession _owner;
        private readonly Socket _sock = new(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        private EndPoint? _client;
        public int Port => ((IPEndPoint)_sock.LocalEndPoint!).Port;

        public UdpAssoc(uint id, ClientSession owner)
        {
            _id = id;
            _owner = owner;
            _sock.Bind(new IPEndPoint(IPAddress.Loopback, 0));
            _ = Task.Run(Loop);
        }

        private async Task Loop()
        {
            var buf = new byte[65536];
            EndPoint any = new IPEndPoint(IPAddress.Any, 0);
            while (true)
            {
                try
                {
                    var r = await _sock.ReceiveFromAsync(buf, SocketFlags.None, any).ConfigureAwait(false);
                    _client = r.RemoteEndPoint;
                    // [RSV 2][FRAG 1][atyp][addr][port][данные]; фрагментацию не поддерживаем
                    if (r.ReceivedBytes < 4 || buf[2] != 0) continue;
                    var span = buf.AsSpan(3, r.ReceivedBytes - 3);
                    int n = Dest.TryRead(span, out _);
                    if (n <= 0) continue;
                    _owner.Traffic.AddUp(span.Length - n);
                    _owner._link?.SendUnreliable(Proto.Frame(Proto.Udp, _id, span));
                }
                catch (SocketException e) when (e.SocketErrorCode == SocketError.ConnectionReset) { }
                catch { return; }
            }
        }

        /// <summary>Датаграмма с выхода → программе (через sing-box).</summary>
        public void FromTunnel(byte[] msg)
        {
            var client = _client;
            if (client == null) return;
            var tail = msg.AsSpan(5);
            int n = Dest.TryRead(tail, out _);
            if (n <= 0) return;
            var pkt = new byte[3 + tail.Length];
            tail.CopyTo(pkt.AsSpan(3));
            _owner.Traffic.AddDown(tail.Length - n);
            try { _sock.SendTo(pkt, client); } catch { }
        }

        public void Dispose() { try { _sock.Dispose(); } catch { } }
    }

    private static async Task ReadExact(Socket s, byte[] buf, int count, CancellationToken ct) =>
        await ReadExact(s, buf.AsMemory(), count, ct);

    private static async Task ReadExact(Socket s, Memory<byte> buf, int count, CancellationToken ct)
    {
        int got = 0;
        while (got < count)
        {
            int n = await s.ReceiveAsync(buf.Slice(got, count - got), SocketFlags.None, ct).ConfigureAwait(false);
            if (n == 0) throw new IOException("closed");
            got += n;
        }
    }

    public void Dispose()
    {
        _cts.Cancel();
        try { _listener.Stop(); } catch { }
        SetLink(null);
        foreach (var u in _udp.Values) u.Dispose();
        _udp.Clear();
    }
}
