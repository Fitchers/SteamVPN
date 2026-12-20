using System.Buffers.Binary;
using System.Collections.Concurrent;
using Steamworks;
using SteamVPN.Net;
using SteamVPN.Tunnel;
using SteamVPN.Vpn;

namespace SteamVPN;

/// <summary>Раздача: друзья из списка разрешённых подключаются и выходят в интернет через этот компьютер.</summary>
internal sealed class HostService
{
    public sealed class Peer
    {
        public required PeerLink Link;
        public required ExitSession Session;
        public DateTime Since = DateTime.Now;
        public bool Greeted;
        public string Route = "…";
        public string Details = "";
    }

    private readonly SteamNet _net;
    private readonly Settings _settings;
    private volatile HashSet<ulong> _allowed;
    public ConcurrentDictionary<ulong, Peer> Peers { get; } = new();
    public bool Enabled { get; private set; }

    public HostService(SteamNet net, Settings settings)
    {
        _net = net;
        _settings = settings;
        _allowed = new HashSet<ulong>(settings.Allowed);
        // Steam окончательно проверил билет: если нет — отключаем
        SteamUser.OnValidateAuthTicketResponse += (id, owner, resp) =>
        {
            // «Билет отменён» и т.п. приходят и при обычном переподключении — отключаем только за поддельный билет
            if (resp is not (AuthResponse.AuthTicketInvalid or AuthResponse.AuthTicketInvalidAlreadyUsed)) return;
            if (Peers.TryGetValue(id.Value, out var p))
            {
                AppLog.Write($"Steam не подтвердил вход {Name(id)} ({resp}) — отключаем.");
                p.Link.Close("auth failed");
            }
        };
    }

    public bool IsAllowed(ulong id) => _allowed.Contains(id);

    public void UpdateAllowed()
    {
        _allowed = new HashSet<ulong>(_settings.Allowed);
        // Кого убрали из списка — отключаем
        foreach (var (id, p) in Peers)
            if (!_allowed.Contains(id)) p.Link.Close("removed");
    }

    public void Start()
    {
        if (Enabled) return;
        Enabled = true;
        _net.StartListening(Accept, Connected, Disconnected);
        SteamFriends.SetRichPresence("steamvpn", "host");
        AppLog.Write("Раздача включена: разрешённые друзья могут подключиться.");
    }

    public void Stop()
    {
        if (!Enabled) return;
        Enabled = false;
        _net.StopListening();
        SteamFriends.SetRichPresence("steamvpn", null);
        AppLog.Write("Раздача выключена.");
    }

    private bool Accept(SteamId _) => Enabled;

    private Action<byte[]> Connected(PeerLink link)
    {
        // Кто подключился, узнаём из первого сообщения: SteamID + билет Steam, который проверяет сам Steam
        Peer? peer = null;
        var deadline = new System.Threading.Timer(_ => { if (peer == null) link.Close("no hello"); }, null, 20000, Timeout.Infinite);
        return msg =>
        {
            if (peer != null) { peer.Session.OnMessage(msg); return; }
            deadline.Dispose();
            peer = Authenticate(link, msg);
        };
    }

    private void Deny(PeerLink link, byte code)
    {
        link.SendReliable([Proto.Denied, code]);
        link.CloseAfterSend("denied");
    }

    private Peer? Authenticate(PeerLink link, byte[] msg)
    {
        if (msg.Length < 2 || msg[0] != Proto.Hello) { link.Close("bad hello"); return null; }
        if (msg[1] < Proto.Version || msg.Length < 16)
        {
            AppLog.Write("Отклонено подключение: у друга старая версия SteamVPN.");
            Deny(link, Proto.DenyOldVersion);
            return null;
        }
        var claimed = new SteamId { Value = BinaryPrimitives.ReadUInt64BigEndian(msg.AsSpan(6)) };
        int tlen = BinaryPrimitives.ReadUInt16BigEndian(msg.AsSpan(14));
        if (msg.Length < 16 + tlen || tlen == 0) { Deny(link, Proto.DenyAuthFailed); return null; }
        var ticket = msg.AsSpan(16, tlen).ToArray();

        // Старую сессию этого же друга (переподключение) закрываем до проверки билета
        if (Peers.TryRemove(claimed.Value, out var old))
        {
            old.Session.Dispose();
            old.Link.Close("replaced");
            try { SteamUser.EndAuthSession(claimed); } catch { }
        }

        BeginAuthResult auth;
        try { auth = SteamUser.BeginAuthSession(ticket, claimed); }
        catch { auth = BeginAuthResult.InvalidTicket; }
        if (auth != BeginAuthResult.OK)
        {
            AppLog.Write($"Отклонено подключение: Steam не подтвердил, что это {Name(claimed)} ({auth}).");
            Deny(link, Proto.DenyAuthFailed);
            return null;
        }
        if (!Enabled)
        {
            SteamUser.EndAuthSession(claimed);
            Deny(link, Proto.DenyNotSharing);
            return null;
        }
        if (!_allowed.Contains(claimed.Value))
        {
            SteamUser.EndAuthSession(claimed);
            AppLog.Write($"Отклонено подключение: {Name(claimed)} нет в списке разрешённых. Отметьте его на вкладке «Раздавать интернет».");
            Deny(link, Proto.DenyNotAllowed);
            return null;
        }

        link.Peer = claimed;
        var peer = new Peer { Link = link, Session = new ExitSession(link), Greeted = true };
        Peers[claimed.Value] = peer;

        int want = (int)Math.Max(256 * 1024u, BinaryPrimitives.ReadUInt32BigEndian(msg.AsSpan(2)));
        // Потолок — меньшее из желаемого другом и нашего; если хоть кто-то выбрал фиксированную скорость, держим её
        var (myCap, myAuto) = _settings.Rate;
        int rate = Math.Min(want, myCap);
        bool auto = myAuto && msg[1] >= Proto.Version && (msg.Length < 16 + tlen + 1 || msg[16 + tlen] == 1);
        link.SetSendRate(rate, auto);
        var w = new byte[6];
        w[0] = Proto.Welcome; w[1] = Proto.Version;
        BinaryPrimitives.WriteUInt32BigEndian(w.AsSpan(2), (uint)rate);
        link.SendReliable(w);
        AppLog.Write($"Подключился {Name(claimed)}.");
        return peer;
    }

    private void Disconnected(PeerLink link, string reason)
    {
        if (link.Peer.Value == 0) return; // так и не вошёл
        if (Peers.TryGetValue(link.Peer.Value, out var p) && ReferenceEquals(p.Link, link))
        {
            Peers.TryRemove(link.Peer.Value, out _);
            p.Session.Dispose();
            try { SteamUser.EndAuthSession(link.Peer); } catch { }
            AppLog.Write($"Отключился {Name(link.Peer)}.");
        }
    }

    /// <summary>Обновить сведения о маршруте (раз в несколько секунд).</summary>
    public void RefreshRoutes()
    {
        foreach (var p in Peers.Values)
            _net.Post(() => { p.Details = p.Link.DetailedStatus(); p.Route = RouteInfo.Describe(p.Details); });
    }

    public static string Name(SteamId id)
    {
        try { var n = new Friend(id).Name; return string.IsNullOrEmpty(n) ? id.Value.ToString() : n; }
        catch { return id.Value.ToString(); }
    }
}

/// <summary>Подключение к другу: Steam-соединение + локальный SOCKS5 + sing-box (виртуальный адаптер).</summary>
internal sealed class ClientService : IDisposable
{
    public enum State { Idle, Connecting, Connected, Reconnecting }

    private readonly SteamNet _net;
    private readonly Settings _settings;
    private readonly SingBox _singBox = new();
    private ClientSession? _session;
    private PeerLink? _link;
    private SteamId _host;
    private DateTime _lostAt;
    private DateTime _nextRetry;
    private int _attempt;
    private System.Threading.Timer? _welcomeTimer;
    private AuthTicket? _ticket;

    public State Current { get; private set; } = State.Idle;
    public SteamId Host => _host;
    public string Route { get; private set; } = "";
    public string Details { get; private set; } = "";
    public NetStats? Stats => _link?.Stats;
    public Traffic? Traffic => _session?.Traffic;
    public int OpenStreams => _session?.OpenStreams ?? 0;
    public bool VpnRunning => _singBox.Running;
    public string LastError { get; private set; } = "";

    /// <summary>Сколько ждём восстановления связи, прежде чем вернуть обычный интернет.</summary>
    private static readonly TimeSpan ReconnectWindow = TimeSpan.FromSeconds(60);

    public ClientService(SteamNet net, Settings settings)
    {
        _net = net;
        _settings = settings;
        _singBox.Log += l => AppLog.Write("sing-box: " + l);
        _singBox.Exited += code =>
        {
            if (Current != State.Idle) { LastError = $"sing-box завершился (код {code})"; AppLog.Write(LastError); }
        };
    }

    public void Connect(SteamId host)
    {
        Disconnect(quiet: true);
        _host = host;
        _session = new ClientSession();
        Current = State.Connecting;
        LastError = "";
        _attempt = 0;
        AppLog.Write($"Подключаемся к {HostService.Name(host)}…");
        _ = Dial();
    }

    /// <summary>Свежий билет Steam для входа (каждый билет годится на одно подключение).</summary>
    private async Task<byte[]?> NewTicketAsync()
    {
        try { _ticket?.Cancel(); } catch { }
        _ticket = null;
        try
        {
            _ticket = await SteamUser.GetAuthSessionTicketAsync(10);
            return _ticket?.Data;
        }
        catch { return null; }
    }

    private async Task Dial()
    {
        _attempt++;
        var session = _session!;
        var ticket = await NewTicketAsync();
        if (Current == State.Idle || !ReferenceEquals(session, _session)) return;
        if (ticket == null || ticket.Length == 0)
        {
            LastError = "Steam не выдал билет входа. Проверьте, что Steam в сети, и попробуйте ещё раз.";
            AppLog.Write(LastError);
            Disconnect(quiet: true);
            return;
        }
        _net.Connect(_host,
            connected: link =>
            {
                _link = link;
                var (rate, auto) = _settings.Rate;
                link.SetSendRate(rate, auto);
                var h = new byte[16 + ticket.Length + 1];
                h[^1] = auto ? (byte)1 : (byte)0; // хочет ли друг автоподбор (в конце, после билета)
                h[0] = Proto.Hello; h[1] = Proto.Version;
                BinaryPrimitives.WriteUInt32BigEndian(h.AsSpan(2), (uint)rate);
                BinaryPrimitives.WriteUInt64BigEndian(h.AsSpan(6), SteamClient.SteamId.Value);
                BinaryPrimitives.WriteUInt16BigEndian(h.AsSpan(14), (ushort)ticket.Length);
                ticket.CopyTo(h, 16);
                link.SendReliable(h);
                _welcomeTimer?.Dispose();
                _welcomeTimer = new System.Threading.Timer(_ =>
                {
                    if (ReferenceEquals(_link, link) && Current is State.Connecting or State.Reconnecting && !_greeted)
                    {
                        AppLog.Write("Друг не ответил — возможно, у него старая версия SteamVPN.");
                        link.Close("no welcome");
                    }
                }, null, 15000, Timeout.Infinite);
                _greeted = false;
            },
            failedOrClosed: reason => OnLost(reason),
            onMessage: msg =>
            {
                if (!_greeted)
                {
                    if (msg[0] == Proto.Welcome) { _greeted = true; OnWelcome(); }
                    else if (msg[0] == Proto.Denied && msg.Length >= 2) OnDenied(msg[1]);
                    return;
                }
                session.OnMessage(msg);
            });
    }

    private volatile bool _greeted;

    private void OnDenied(byte code)
    {
        var name = HostService.Name(_host);
        LastError = code switch
        {
            Proto.DenyNotSharing => $"{name} не включил раздачу. Попросите включить «Раздавать мой интернет…».",
            Proto.DenyNotAllowed => $"{name} ещё не разрешил вам подключаться: попросите отметить вас на вкладке «Раздавать интернет».",
            Proto.DenyAuthFailed => "Steam не подтвердил ваш вход. Перезапустите Steam и SteamVPN и попробуйте снова.",
            Proto.DenyOldVersion => $"У {name} другая версия SteamVPN. Обновитесь оба: кнопка «Проверить обновления».",
            _ => $"{name} отказал в подключении (код {code}).",
        };
        AppLog.Write(LastError);
        Disconnect(quiet: true);
    }

    private void OnWelcome()
    {
        var link = _link;
        if (link == null || _session == null) return;
        _session.SetLink(link);
        bool first = Current == State.Connecting;
        Current = State.Connected;
        LastError = "";
        if (first || !_singBox.Running)
        {
            try
            {
                _singBox.Start(_session.Port, _session.User, _session.Password);
                AppLog.Write("Виртуальный адаптер включён: весь интернет идёт через друга.");
            }
            catch (Exception e)
            {
                LastError = "Не удалось запустить sing-box: " + e.Message;
                AppLog.Write(LastError);
            }
        }
        else AppLog.Write("Связь восстановлена.");
        RefreshRoute();
    }

    private void OnLost(string reason)
    {
        _link = null;
        _session?.SetLink(null);
        if (Current == State.Idle) return;

        if (Current == State.Connecting && _attempt >= 2)
        {
            LastError = "Не удалось подключиться: " + reason;
            AppLog.Write(LastError);
            Disconnect(quiet: true);
            return;
        }
        if (Current != State.Reconnecting)
        {
            _lostAt = DateTime.Now;
            if (Current == State.Connected)
                AppLog.Write($"Связь потеряна ({reason}). Переподключаемся… Пока связи нет, интернет заблокирован, чтобы не светить ваш IP.");
            Current = Current == State.Connecting ? State.Connecting : State.Reconnecting;
        }
        _nextRetry = DateTime.Now.AddSeconds(3);
    }

    /// <summary>Вызывать из таймера интерфейса: повторы подключения.</summary>
    public void Tick()
    {
        if (Current is State.Reconnecting or State.Connecting && _link == null && _nextRetry != default && DateTime.Now >= _nextRetry)
        {
            if (Current == State.Reconnecting && DateTime.Now - _lostAt > ReconnectWindow)
            {
                LastError = "Связь с другом не восстановилась — обычный интернет возвращён.";
                AppLog.Write(LastError);
                Disconnect(quiet: true);
                return;
            }
            _nextRetry = default;
            _ = Dial();
        }
    }

    public void RefreshRoute()
    {
        var link = _link;
        if (link == null) return;
        _net.Post(() => { Details = link.DetailedStatus(); Route = RouteInfo.Describe(Details); });
    }

    public void Disconnect(bool quiet = false)
    {
        bool was = Current != State.Idle;
        Current = State.Idle;
        _welcomeTimer?.Dispose();
        _welcomeTimer = null;
        _singBox.Stop();
        _net.Disconnect();
        try { _ticket?.Cancel(); } catch { }
        _ticket = null;
        _link = null;
        _session?.Dispose();
        _session = null;
        _nextRetry = default;
        Route = "";
        if (was && !quiet) AppLog.Write("Отключено. Интернет снова идёт напрямую.");
    }

    public void Dispose()
    {
        Disconnect(quiet: true);
        _singBox.Dispose();
    }
}

/// <summary>Определить маршрут по подробному статусу соединения Steam.</summary>
internal static class RouteInfo
{
    public static string Describe(string details)
    {
        if (string.IsNullOrWhiteSpace(details)) return "…";
        var d = details.ToLowerInvariant();
        if (d.Contains("relay") || d.Contains("sdr")) return "через ретранслятор Valve";
        if (d.Contains("ice") || d.Contains("direct") || d.Contains("udp")) return "напрямую";
        return "?";
    }
}

/// <summary>
/// «Запущен ли SteamVPN у друга и раздаёт ли он» — спрашиваем напрямую через Steam-соединение.
/// Работает и когда друг в невидимке: Steam показывает «не в сети», а SteamVPN отвечает.
/// Проверяем только избранных (и того, у кого сидели в прошлый раз), раз в 15 секунд.
/// </summary>
internal sealed class PresenceService
{
    public sealed record Status(DateTime Seen, bool Hosting, bool AllowedForMe);

    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan OnlineWindow = TimeSpan.FromSeconds(50);

    private readonly SteamNet _net;
    private readonly ConcurrentDictionary<ulong, Status> _status = new();
    private DateTime _lastProbe = DateTime.MinValue;

    public PresenceService(SteamNet net, HostService host, Settings settings)
    {
        _net = net;
        // Наш ответ другу: [версия][раздаём ли][разрешено ли ему]
        net.StartPresence(id => [Proto.Version, host.Enabled ? (byte)1 : (byte)0, host.IsAllowed(id.Value) ? (byte)1 : (byte)0]);
    }

    /// <summary>Ответил ли друг недавно (то есть SteamVPN у него запущен).</summary>
    public Status? Get(ulong id) =>
        _status.TryGetValue(id, out var s) && DateTime.Now - s.Seen < OnlineWindow ? s : null;

    /// <summary>Проверить при следующем Tick, не дожидаясь интервала.</summary>
    public void ProbeNow() => _lastProbe = DateTime.MinValue;

    /// <summary>Вызывать из таймера интерфейса.</summary>
    public void Tick(IEnumerable<ulong> watch)
    {
        if (DateTime.Now - _lastProbe < Interval) return;
        _lastProbe = DateTime.Now;
        foreach (var id in watch.Distinct())
        {
            var sid = new SteamId { Value = id };
            _net.Probe(sid, answer =>
            {
                if (answer is { Length: >= 3 })
                    _status[id] = new Status(DateTime.Now, answer[1] == 1, answer[2] == 1);
            });
        }
    }
}
