using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;

namespace SteamVPN.Tunnel;

/// <summary>
/// Сторона-выход: один подключившийся друг. Открывает от своего имени соединения с сайтами
/// (поэтому сайты видят IP раздающего) и гоняет данные через туннель.
/// В локальную сеть раздающего (роутер, NAS, localhost) и на почтовый порт 25 не пускает.
/// </summary>
internal sealed class ExitSession : IDisposable
{
    private readonly ILink _link;
    private readonly ConcurrentDictionary<uint, StreamPump> _streams = new();
    private readonly ConcurrentDictionary<uint, UdpRelay> _udp = new();
    private readonly CancellationTokenSource _cts = new();
    private readonly System.Threading.Timer _udpReaper;

    public Traffic Traffic { get; } = new();
    public int OpenStreams => _streams.Count;

    public ExitSession(ILink link)
    {
        _link = link;
        _udpReaper = new System.Threading.Timer(state =>
        {
            foreach (var (id, r) in _udp)
                if (DateTime.UtcNow - r.LastActive > TimeSpan.FromMinutes(2) && _udp.TryRemove(id, out _)) r.Dispose();
        }, null, 30_000, 30_000);
    }

    /// <summary>Сообщение от клиента (вызывается из сетевого потока — только быстрые действия).</summary>
    public void OnMessage(byte[] msg)
    {
        if (msg.Length < 5) return;
        var id = Proto.Id(msg);
        switch (msg[0])
        {
            case Proto.Open:
                if (Dest.TryRead(msg.AsSpan(5), out var dest) > 0) _ = OpenAsync(id, dest);
                else _link.SendReliable(Proto.Frame(Proto.Opened, id, [Proto.RepAddrNotSupported]));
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
                OnUdp(id, msg);
                break;
            case Proto.UdpClose:
                if (_udp.TryRemove(id, out var r)) r.Dispose();
                break;
        }
    }

    private async Task OpenAsync(uint id, Dest dest)
    {
        byte rep = Proto.RepFail;
        Socket? sock = null;
        try
        {
            if (dest.Port == 25) { rep = Proto.RepNotAllowed; return; }

            var addrs = await ResolveAsync(dest).ConfigureAwait(false);
            if (addrs.Length == 0) { rep = Proto.RepHostUnreachable; return; }
            addrs = addrs.Where(a => !Blocked(a)).ToArray();
            if (addrs.Length == 0) { rep = Proto.RepNotAllowed; return; }

            // Сначала IPv4: у раздающего может не быть IPv6
            foreach (var a in addrs.OrderBy(a => a.AddressFamily == AddressFamily.InterNetwork ? 0 : 1))
            {
                var s = new Socket(a.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
                try
                {
                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
                    timeout.CancelAfter(TimeSpan.FromSeconds(10));
                    await s.ConnectAsync(new IPEndPoint(a, dest.Port), timeout.Token).ConfigureAwait(false);
                    sock = s;
                    break;
                }
                catch (SocketException e)
                {
                    s.Dispose();
                    rep = e.SocketErrorCode switch
                    {
                        SocketError.ConnectionRefused => Proto.RepRefused,
                        SocketError.NetworkUnreachable => Proto.RepNetUnreachable,
                        SocketError.HostUnreachable => Proto.RepHostUnreachable,
                        _ => Proto.RepFail,
                    };
                }
                catch (OperationCanceledException) { s.Dispose(); rep = Proto.RepTtl; }
            }
            if (sock == null) return;

            var pump = new StreamPump(id, sock, _link, Traffic, isExit: true, p => _streams.TryRemove(p.Id, out _));
            if (!_streams.TryAdd(id, pump)) { sock.Dispose(); sock = null; return; }
            rep = Proto.RepOk;
            _link.SendReliable(Proto.Frame(Proto.Opened, id, [Proto.RepOk]));
            pump.Start();
        }
        catch { sock?.Dispose(); }
        finally
        {
            if (rep != Proto.RepOk) _link.SendReliable(Proto.Frame(Proto.Opened, id, [rep]));
        }
    }

    private static async Task<IPAddress[]> ResolveAsync(Dest dest)
    {
        if (dest.Ip != null) return [dest.Ip];
        try { return await Dns.GetHostAddressesAsync(dest.Host).ConfigureAwait(false); }
        catch { return []; }
    }

    /// <summary>Адреса, куда другу нельзя: локальная сеть и сам компьютер раздающего.</summary>
    public static bool Blocked(IPAddress a)
    {
        if (a.IsIPv4MappedToIPv6) a = a.MapToIPv4();
        if (IPAddress.IsLoopback(a)) return true;
        if (a.AddressFamily == AddressFamily.InterNetwork)
        {
            var b = a.GetAddressBytes();
            return b[0] == 0 || b[0] == 10 || b[0] == 127 || b[0] >= 224
                || (b[0] == 100 && b[1] >= 64 && b[1] < 128)   // CGNAT провайдера
                || (b[0] == 169 && b[1] == 254)
                || (b[0] == 172 && b[1] >= 16 && b[1] < 32)
                || (b[0] == 192 && b[1] == 168);
        }
        if (a.AddressFamily == AddressFamily.InterNetworkV6)
        {
            var b = a.GetAddressBytes();
            return a.IsIPv6LinkLocal || a.IsIPv6SiteLocal || a.IsIPv6Multicast
                || (b[0] & 0xFE) == 0xFC                        // fc00::/7
                || a.Equals(IPAddress.IPv6Any);
        }
        return true;
    }

    // ---------------- UDP ----------------

    private void OnUdp(uint assoc, byte[] msg)
    {
        int n = Dest.TryRead(msg.AsSpan(5), out var dest);
        if (n <= 0) return;
        var payload = msg.AsMemory(5 + n);
        Traffic.AddUp(payload.Length);
        var relay = _udp.GetOrAdd(assoc, a => new UdpRelay(a, this));
        relay.Send(dest, payload);
    }

    /// <summary>Одна UDP-«ассоциация» клиента: свой UDP-сокет на выходе (как NAT роутера).</summary>
    private sealed class UdpRelay : IDisposable
    {
        private readonly uint _assoc;
        private readonly ExitSession _owner;
        private readonly Socket _sock;
        private readonly ConcurrentDictionary<string, IPAddress[]> _dns = new();
        public DateTime LastActive { get; private set; } = DateTime.UtcNow;

        public UdpRelay(uint assoc, ExitSession owner)
        {
            _assoc = assoc;
            _owner = owner;
            _sock = new Socket(AddressFamily.InterNetworkV6, SocketType.Dgram, ProtocolType.Udp) { DualMode = true };
            _sock.Bind(new IPEndPoint(IPAddress.IPv6Any, 0));
            _ = Task.Run(ReceiveLoop);
        }

        public async void Send(Dest dest, ReadOnlyMemory<byte> payload)
        {
            try
            {
                LastActive = DateTime.UtcNow;
                if (dest.Port == 25) return;
                IPAddress? ip = dest.Ip;
                if (ip == null)
                {
                    if (!_dns.TryGetValue(dest.Host, out var list))
                    {
                        list = await ResolveAsync(dest).ConfigureAwait(false);
                        _dns[dest.Host] = list;
                    }
                    ip = list.FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork) ?? list.FirstOrDefault();
                }
                if (ip == null || Blocked(ip)) return;
                if (ip.AddressFamily == AddressFamily.InterNetwork) ip = ip.MapToIPv6();
                await _sock.SendToAsync(payload, SocketFlags.None, new IPEndPoint(ip, dest.Port)).ConfigureAwait(false);
            }
            catch { }
        }

        private async Task ReceiveLoop()
        {
            var buf = new byte[65536];
            EndPoint any = new IPEndPoint(IPAddress.IPv6Any, 0);
            while (true)
            {
                try
                {
                    var r = await _sock.ReceiveFromAsync(buf, SocketFlags.None, any).ConfigureAwait(false);
                    LastActive = DateTime.UtcNow;
                    var ep = (IPEndPoint)r.RemoteEndPoint;
                    var src = Dest.FromIp(ep.Address, ep.Port);
                    var tail = new byte[src.Size + r.ReceivedBytes];
                    int n = src.Write(tail);
                    buf.AsSpan(0, r.ReceivedBytes).CopyTo(tail.AsSpan(n));
                    _owner.Traffic.AddDown(r.ReceivedBytes);
                    _owner._link.SendUnreliable(Proto.Frame(Proto.Udp, _assoc, tail));
                }
                catch (ObjectDisposedException) { return; }
                catch (SocketException e) when (e.SocketErrorCode == SocketError.ConnectionReset) { /* ICMP unreachable — не страшно */ }
                catch { return; }
            }
        }

        public void Dispose() { try { _sock.Dispose(); } catch { } }
    }

    public void Dispose()
    {
        _cts.Cancel();
        _udpReaper.Dispose();
        foreach (var s in _streams.Values) s.Close(sendRst: false);
        foreach (var r in _udp.Values) r.Dispose();
        _udp.Clear();
    }
}
