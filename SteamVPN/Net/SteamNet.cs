using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using Steamworks;
using Steamworks.Data;
using SteamVPN.Tunnel;

namespace SteamVPN.Net;

/// <summary>
/// Steam-сокеты (ISteamNetworkingSockets) с отдельным сетевым потоком. Все вызовы Steam-сети идут из него:
/// приём сообщений, отправка из очередей, колбэки Steam. Соединение адресуется по SteamID,
/// NAT пробивается сам, при невозможности — через ретрансляторы Valve (SDR).
/// </summary>
internal sealed class SteamNet : IDisposable
{
    public const int VirtualPort = 4242;

    private readonly ConcurrentQueue<Action> _commands = new();
    private readonly Thread _thread;
    private volatile bool _running = true;
    private readonly List<PeerLink> _links = new(); // только из сетевого потока

    private SocketManager? _listen;
    private ConnectionManager? _outgoing;

    public SteamNet()
    {
        timeBeginPeriod(1);
        _thread = new Thread(Loop) { IsBackground = true, Name = "SteamVPN net", Priority = ThreadPriority.AboveNormal };
        _thread.Start();
        Post(() =>
        {
            SteamNetworkingUtils.InitRelayNetworkAccess();
            // Буфер отправки побольше: в туннеле много параллельных потоков
            NetConfigs.SetGlobal(NetConfigs.SendBufferSize, 64 * 1024 * 1024);
        });
    }

    /// <summary>Выполнить действие в сетевом потоке.</summary>
    public void Post(Action a) => _commands.Enqueue(a);

    public string RelayStatus => SteamNetworkingUtils.Status.ToString();

    /// <summary>Только через ретрансляторы Valve: прямое соединение (ICE) запрещено, IP собеседника не виден.</summary>
    public void SetRelayOnly(bool relayOnly, Action<bool>? applied = null) => Post(() =>
    {
        bool ok = NetConfigs.SetGlobal(NetConfigs.P2P_Transport_ICE_Enable, relayOnly ? 0 : NetConfigs.IceEnableAll);
        applied?.Invoke(ok);
    });

    // ---------------- Раздача (сторона-выход) ----------------

    /// <param name="accept">Решение о входящем: SteamID → пускать ли.</param>
    /// <param name="connected">Соединение установлено: вернуть обработчик сообщений.</param>
    public void StartListening(Func<SteamId, bool> accept, Func<PeerLink, Action<byte[]>> connected, Action<PeerLink, string> disconnected) => Post(() =>
    {
        if (_listen != null) return;
        var sm = SteamNetworkingSockets.CreateRelaySocket<SocketManager>(VirtualPort);
        sm.Interface = new ListenHandler(this, accept, connected, disconnected);
        _listen = sm;
    });

    public void StopListening() => Post(() =>
    {
        if (_listen == null) return;
        foreach (var l in _links.Where(l => l.Incoming).ToList()) l.CloseInternal("раздача выключена");
        try { _listen.Close(); } catch { }
        _listen = null;
    });

    // ---------------- Присутствие: «запущен ли SteamVPN у друга» (работает и в невидимке) ----------------

    public const int PresencePort = 4243;
    private SocketManager? _presenceListen;
    private PresenceHandler? _presenceHandler;
    private readonly List<(ConnectionManager Cm, ProbeHandler H)> _probes = new(); // только из сетевого потока

    /// <summary>Отвечать друзьям на проверку присутствия. answer(SteamID) — ответ для этого друга.</summary>
    public void StartPresence(Func<SteamId, byte[]> answer) => Post(() =>
    {
        if (_presenceListen != null) return;
        var sm = SteamNetworkingSockets.CreateRelaySocket<SocketManager>(PresencePort);
        _presenceHandler = new PresenceHandler(answer);
        sm.Interface = _presenceHandler;
        _presenceListen = sm;
    });

    private sealed class PresenceHandler(Func<SteamId, byte[]> answer) : ISocketManager
    {
        // Steam не сообщает SteamID подключившегося (приходит 0), поэтому клиент сам пишет, кто он.
        // Ответ на ложную заявку раскрывает только «раздаёт ли» и «разрешён ли этот SteamID» — не секрет.
        private readonly Dictionary<uint, DateTime> _open = new();

        public void OnConnecting(Connection c, ConnectionInfo info) => c.Accept();
        public void OnConnected(Connection c, ConnectionInfo info) => _open[c.Id] = DateTime.UtcNow;

        public void OnDisconnected(Connection c, ConnectionInfo info)
        {
            _open.Remove(c.Id);
            c.Close();
        }

        public unsafe void OnMessage(Connection c, NetIdentity identity, IntPtr data, int size, long messageNum, long recvTime, int channel)
        {
            var m = new ReadOnlySpan<byte>((void*)data, size);
            if (m.Length >= 10 && m[0] == Proto.PresenceClaim)
            {
                var claimed = new SteamId { Value = System.Buffers.Binary.BinaryPrimitives.ReadUInt64BigEndian(m[2..]) };
                c.SendMessage(answer(claimed), SendType.Reliable | SendType.NoNagle);
            }
            _open.Remove(c.Id);
            c.Close(true, 0, "done"); // linger: Steam сначала доставит ответ
        }

        /// <summary>Закрыть соединения, которые так ничего и не спросили.</summary>
        public void Cleanup()
        {
            foreach (var (id, t) in _open.ToList())
                if (DateTime.UtcNow - t > TimeSpan.FromSeconds(15)) { _open.Remove(id); ((Connection)id).Close(); }
        }
    }

    /// <summary>Спросить у друга, запущен ли SteamVPN и раздаёт ли он. result(null) — не ответил.</summary>
    public void Probe(SteamId friend, Action<byte[]?> result) => Post(() =>
    {
        // Не больше одной проверки одного друга одновременно
        if (_probes.Any(p => p.H.Friend == friend)) return;
        var cm = SteamNetworkingSockets.ConnectRelay<ConnectionManager>(friend, PresencePort);
        var h = new ProbeHandler(friend, result) { Started = DateTime.UtcNow, Manager = cm };
        cm.Interface = h;
        _probes.Add((cm, h));
    });

    private sealed class ProbeHandler(SteamId friend, Action<byte[]?> result) : IConnectionManager
    {
        public SteamId Friend => friend;
        public DateTime Started;
        public bool Done;
        public ConnectionManager? Manager;

        public void Finish(byte[]? answer)
        {
            if (Done) return;
            Done = true;
            try { result(answer); } catch { }
        }

        public void OnConnecting(ConnectionInfo info) { }
        public void OnConnected(ConnectionInfo info)
        {
            var claim = new byte[10];
            claim[0] = Proto.PresenceClaim;
            claim[1] = Proto.Version;
            System.Buffers.Binary.BinaryPrimitives.WriteUInt64BigEndian(claim.AsSpan(2), SteamClient.SteamId.Value);
            Manager?.Connection.SendMessage(claim, SendType.Reliable | SendType.NoNagle);
        }

        public void OnDisconnected(ConnectionInfo info) => Finish(null);

        public unsafe void OnMessage(IntPtr data, int size, long messageNum, long recvTime, int channel)
        {
            var b = new byte[size];
            new ReadOnlySpan<byte>((void*)data, size).CopyTo(b);
            Finish(b);
        }
    }

    private void PumpProbes()
    {
        for (int i = _probes.Count - 1; i >= 0; i--)
        {
            var (cm, h) = _probes[i];
            try { cm.Receive(16); } catch { }
            if (!h.Done && DateTime.UtcNow - h.Started > TimeSpan.FromSeconds(20)) h.Finish(null);
            if (h.Done)
            {
                try { cm.Close(); } catch { }
                _probes.RemoveAt(i);
            }
        }
    }

    private sealed class ListenHandler(SteamNet net, Func<SteamId, bool> accept,
        Func<PeerLink, Action<byte[]>> connected, Action<PeerLink, string> disconnected) : ISocketManager
    {
        private readonly Dictionary<uint, PeerLink> _byConn = new();

        // Steam не сообщает SteamID подключившегося (приходит 0) — принимаем, а кто это и пускать ли,
        // решает вход по билету Steam в первом сообщении (HostService)
        public void OnConnecting(Connection c, ConnectionInfo info)
        {
            if (accept(default)) c.Accept();
            else c.Close(false, 0, "not sharing");
        }

        public void OnConnected(Connection c, ConnectionInfo info)
        {
            var link = new PeerLink(net, c, info.Identity.SteamId, incoming: true);
            link.Handler = connected(link);
            _byConn[c.Id] = link;
            net._links.Add(link);
        }

        public void OnDisconnected(Connection c, ConnectionInfo info)
        {
            if (_byConn.Remove(c.Id, out var link))
            {
                net._links.Remove(link);
                link.MarkClosed();
                disconnected(link, info.EndReason.ToString());
            }
            c.Close();
        }

        public void OnMessage(Connection c, NetIdentity identity, IntPtr data, int size, long messageNum, long recvTime, int channel)
        {
            if (_byConn.TryGetValue(c.Id, out var link)) link.Deliver(data, size);
        }
    }

    // ---------------- Подключение к другу (клиент) ----------------

    public void Connect(SteamId host, Action<PeerLink> connected, Action<string> failedOrClosed, Action<byte[]> onMessage) => Post(() =>
    {
        DisconnectInternal();
        var cm = SteamNetworkingSockets.ConnectRelay<ConnectionManager>(host, VirtualPort);
        var h = new ConnectHandler(this, host, connected, failedOrClosed, onMessage);
        cm.Interface = h;
        h.Manager = cm;
        _outgoing = cm;
    });

    public void Disconnect() => Post(DisconnectInternal);

    private void DisconnectInternal()
    {
        if (_outgoing == null) return;
        var cm = _outgoing;
        _outgoing = null;
        foreach (var l in _links.Where(l => !l.Incoming).ToList()) { _links.Remove(l); l.MarkClosed(); }
        try { cm.Close(); } catch { }
    }

    private sealed class ConnectHandler(SteamNet net, SteamId host, Action<PeerLink> connected, Action<string> closed, Action<byte[]> onMessage) : IConnectionManager
    {
        public ConnectionManager? Manager;
        private PeerLink? _link;

        public void OnConnecting(ConnectionInfo info) { }

        public void OnConnected(ConnectionInfo info)
        {
            if (Manager == null || !ReferenceEquals(net._outgoing, Manager)) return;
            _link = new PeerLink(net, Manager.Connection, host, incoming: false) { Handler = onMessage };
            net._links.Add(_link);
            connected(_link);
        }

        public void OnDisconnected(ConnectionInfo info)
        {
            if (_link != null) { net._links.Remove(_link); _link.MarkClosed(); }
            bool current = Manager != null && ReferenceEquals(net._outgoing, Manager);
            if (current) net._outgoing = null;
            try { Manager?.Close(); } catch { }
            if (current) closed(Describe(info));
        }

        public void OnMessage(IntPtr data, int size, long messageNum, long recvTime, int channel) => _link?.Deliver(data, size);

        private static string Describe(ConnectionInfo info) => info.State switch
        {
            ConnectionState.ClosedByPeer => info.EndReason == NetConnectionEnd.App_Generic || (int)info.EndReason == 0
                ? "друг закрыл соединение (раздача выключена или вас нет в списке разрешённых)"
                : $"друг закрыл соединение ({info.EndReason})",
            ConnectionState.ProblemDetectedLocally => $"не удалось связаться ({info.EndReason})",
            _ => $"соединение закрыто ({info.State}, {info.EndReason})",
        };
    }

    // ---------------- Сетевой поток ----------------

    private void Loop()
    {
        while (_running)
        {
            bool busy = false;
            try
            {
                while (_commands.TryDequeue(out var a)) { try { a(); } catch { } busy = true; }
                SteamClient.RunCallbacks();
                for (int i = 0; i < 8; i++)
                {
                    _listen?.Receive(256);
                    _outgoing?.Receive(256);
                }
                _presenceListen?.Receive(16);
                _presenceHandler?.Cleanup();
                PumpProbes();
                foreach (var l in _links) { busy |= l.Flush(); l.Tune(); }
            }
            catch { }
            if (!busy) Thread.Sleep(1);
        }
    }

    public void Dispose()
    {
        Post(() =>
        {
            DisconnectInternal();
            try { _listen?.Close(); } catch { }
            _listen = null;
            try { _presenceListen?.Close(); } catch { }
            _presenceListen = null;
            foreach (var (cm, _) in _probes) { try { cm.Close(); } catch { } }
            _probes.Clear();
        });
        Thread.Sleep(100);
        _running = false;
        _thread.Join(1000);
        timeEndPeriod(1);
    }

    [DllImport("winmm.dll")] private static extern uint timeBeginPeriod(uint ms);
    [DllImport("winmm.dll")] private static extern uint timeEndPeriod(uint ms);
}

/// <summary>
/// Одно Steam-соединение с другом. Отправка из любых потоков складывается в очереди,
/// сетевой поток отправляет их по порядку; если буфер Steam полон, надёжные сообщения ждут (порядок не нарушается),
/// а ненадёжные (UDP) отбрасываются — как при перегрузке обычной сети.
/// </summary>
internal sealed class PeerLink : ILink
{
    private readonly SteamNet _net;
    private readonly ConcurrentQueue<byte[]> _reliable = new();
    private readonly ConcurrentQueue<byte[]> _unreliable = new();
    private byte[]? _stalled;
    private volatile bool _closed;
    private long _queuedBytes;

    public Connection Connection { get; }
    public SteamId Peer { get; internal set; }
    public bool Incoming { get; }
    public Action<byte[]>? Handler { get; set; }
    public bool Closed => _closed;
    /// <summary>Сколько байт ждут отправки в очереди программы.</summary>
    public long QueuedBytes => Interlocked.Read(ref _queuedBytes);

    public PeerLink(SteamNet net, Connection c, SteamId peer, bool incoming)
    {
        _net = net;
        Connection = c;
        Peer = peer;
        Incoming = incoming;
    }

    public void SendReliable(byte[] msg)
    {
        if (_closed) return;
        Interlocked.Add(ref _queuedBytes, msg.Length);
        _reliable.Enqueue(msg);
    }

    public void SendUnreliable(byte[] msg)
    {
        if (_closed || _unreliable.Count > 2048) return;
        _unreliable.Enqueue(msg);
    }

    internal unsafe void Deliver(IntPtr data, int size)
    {
        if (size <= 0) return;
        var b = new byte[size];
        new ReadOnlySpan<byte>((void*)data, size).CopyTo(b);
        try { Handler?.Invoke(b); } catch { }
    }

    /// <summary>Отправить накопленное (сетевой поток). true — что-то отправили.</summary>
    internal bool Flush()
    {
        if (_closed) return false;
        bool sent = false;
        while (_unreliable.TryDequeue(out var u))
        {
            Connection.SendMessage(u, SendType.Unreliable | SendType.NoNagle);
            sent = true;
        }
        while (true)
        {
            var m = _stalled;
            if (m == null && !_reliable.TryDequeue(out m)) break;
            var r = Connection.SendMessage(m, SendType.Reliable | SendType.NoNagle);
            if (r == Result.LimitExceeded) { _stalled = m; break; }
            _stalled = null;
            Interlocked.Add(ref _queuedBytes, -m.Length);
            sent = true;
            if (r != Result.OK && r != Result.LimitExceeded) { /* соединение умирает — дождёмся OnDisconnected */ }
        }
        return sent;
    }

    /// <summary>Подробности соединения от Steam (маршрут, пинг, скорость). Вызывать через Post.</summary>
    internal string DetailedStatus() { try { return Connection.DetailedStatus() ?? ""; } catch { return ""; } }

    // ---------------- Скорость отправки ----------------
    // Steam отправляет ровно с заданной скоростью и сам под канал не подстраивается: если задать больше,
    // чем тянет интернет, лишние пакеты теряются, Steam шлёт их заново, и реальная скорость падает.
    // Поэтому подбираем скорость сами (как TCP): растём, пока нет потерь и пинг не растёт, при потерях — сбавляем.

    public const int MinRate = 256 * 1024;
    private int _rateCap = 4 * 1024 * 1024;
    private bool _autoRate = true;
    private double _rate;
    private int _basePing = int.MaxValue;
    private long _lastTune;
    private int _statsFailures;

    /// <summary>Последняя статистика Steam по соединению (для окна).</summary>
    public volatile NetStats? Stats;

    /// <summary>Скорость отправки (байт/с): auto — подбирать до cap, иначе держать cap (сетевой поток).</summary>
    internal void SetSendRate(int cap, bool auto)
    {
        _rateCap = Math.Max(MinRate, cap);
        _autoRate = auto;
        // Автоподбор начинаем с 2 МБ/с: быстро растёт сам, если канал позволяет
        _rate = auto ? Math.Min(_rateCap, 2 * 1024 * 1024) : _rateCap;
        ApplyRate();
    }

    private void ApplyRate()
    {
        int r = (int)_rate;
        NetConfigs.SetConnection(Connection, NetConfigs.SendRateMin, r);
        NetConfigs.SetConnection(Connection, NetConfigs.SendRateMax, r);
    }

    /// <summary>Раз в полсекунды (сетевой поток): статистика и подстройка скорости.</summary>
    internal void Tune()
    {
        if (_closed) return;
        long now = Environment.TickCount64;
        if (now - _lastTune < 500) return;
        _lastTune = now;

        var s = NetConfigs.QuickStatus(Connection);
        if (s == null)
        {
            // Steam не отдаёт статистику — подбирать не по чему: держим разумную фиксированную скорость
            if (++_statsFailures == 6 && _autoRate)
            {
                _rate = Math.Min(_rateCap, 8 * 1024 * 1024);
                ApplyRate();
                AppLog.Write("Steam не сообщает статистику соединения — скорость канала зафиксирована на 8 МБ/с.");
            }
            return;
        }
        _statsFailures = 0;
        if (_rate <= 0) _rate = _rateCap;
        if (s.Ping > 0 && s.Ping < _basePing) _basePing = s.Ping;

        if (_autoRate)
        {
            // Качество — доля дошедших пакетов (1 = 100%); -1 — Steam ещё не знает
            double loss = 0;
            if (s.QualityLocal >= 0) loss = Math.Max(loss, 1 - s.QualityLocal);
            if (s.QualityRemote >= 0) loss = Math.Max(loss, 1 - s.QualityRemote);
            bool pingGrew = _basePing != int.MaxValue && s.Ping > _basePing * 1.5 + 40;
            bool limited = s.OutBytesPerSec > _rate * 0.7; // упираемся в заданную скорость — есть смысл расти

            if (loss > 0.02 || pingGrew) _rate = Math.Max(MinRate, _rate * 0.8);
            else if (limited) _rate = Math.Min(_rateCap, _rate * 1.15);
            ApplyRate();
        }

        Stats = s with { RateTarget = (int)_rate, Auto = _autoRate };
    }

    public void Close(string reason) => _net.Post(() => CloseInternal(reason));

    /// <summary>Закрыть, сначала доставив всё из очереди (например, отказ с причиной).</summary>
    public void CloseAfterSend(string reason) => _net.Post(() =>
    {
        if (_closed) return;
        Flush();
        _closed = true;
        try { Connection.Close(true, 0, reason); } catch { }
    });

    internal void CloseInternal(string reason)
    {
        if (_closed) return;
        _closed = true;
        try { Connection.Close(false, 0, reason); } catch { }
    }

    internal void MarkClosed() => _closed = true;
}

/// <summary>
/// Настройки сети Steam через плоский API steam_api64 (в Facepunch 2.3.3 нет нужных значений,
/// например запрета ICE, — но сам клиент Steam их понимает).
/// </summary>
internal static class NetConfigs
{
    public const int SendBufferSize = 9;
    public const int SendRateMin = 10;
    public const int SendRateMax = 11;
    public const int P2P_Transport_ICE_Enable = 104;
    public const int IceEnableAll = 0x7fffffff;

    public static bool SetGlobal(int config, int value)
    {
        try { return SteamAPI_ISteamNetworkingUtils_SetGlobalConfigValueInt32(SteamAPI_SteamNetworkingUtils_v003(), config, value); }
        catch { return false; }
    }

    /// <summary>Быстрая статистика соединения (пинг, качество, скорость, очереди) или null.</summary>
    public static unsafe NetStats? QuickStatus(Connection c)
    {
        try
        {
            // Буфер с запасом: размер структуры в новых версиях Steam может быть больше
            byte* b = stackalloc byte[512];
            new Span<byte>(b, 512).Clear();
            if (!SteamAPI_ISteamNetworkingSockets_GetQuickConnectionStatus(SteamAPI_SteamNetworkingSockets_v008(), c.Id, (IntPtr)b)) return null;
            int ping = *(int*)(b + 4);
            float ql = *(float*)(b + 8), qr = *(float*)(b + 12);
            if (ping < 0 || ping > 100_000 || ql > 1.01f || qr > 1.01f) return null; // структура не та — не доверяем
            return new NetStats(ping, ql, qr, *(float*)(b + 20), *(float*)(b + 28), *(int*)(b + 32),
                *(int*)(b + 40), *(int*)(b + 44), *(long*)(b + 48) / 1000);
        }
        catch { return null; }
    }

    [DllImport("steam_api64", CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr SteamAPI_SteamNetworkingSockets_v008();

    [DllImport("steam_api64", CallingConvention = CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.I1)]
    private static extern bool SteamAPI_ISteamNetworkingSockets_GetQuickConnectionStatus(IntPtr self, uint conn, IntPtr stats);

    public static bool SetConnection(Connection c, int config, int value)
    {
        try { return SteamAPI_ISteamNetworkingUtils_SetConnectionConfigValueInt32(SteamAPI_SteamNetworkingUtils_v003(), c.Id, config, value); }
        catch { return false; }
    }

    [DllImport("steam_api64", CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr SteamAPI_SteamNetworkingUtils_v003();

    [DllImport("steam_api64", CallingConvention = CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.I1)]
    private static extern bool SteamAPI_ISteamNetworkingUtils_SetGlobalConfigValueInt32(IntPtr self, int config, int value);

    [DllImport("steam_api64", CallingConvention = CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.I1)]
    private static extern bool SteamAPI_ISteamNetworkingUtils_SetConnectionConfigValueInt32(IntPtr self, uint conn, int config, int value);
}

/// <summary>Статистика соединения Steam: пинг (мс), качество (доля дошедших пакетов, -1 — неизвестно), скорости (байт/с), очереди.</summary>
internal sealed record NetStats(int Ping, float QualityLocal, float QualityRemote, float OutBytesPerSec, float InBytesPerSec,
    int SendRate, int PendingReliable, int SentUnacked, long QueueMs)
{
    public int RateTarget { get; init; }
    public bool Auto { get; init; }

    /// <summary>Потери пакетов, % (худшее из двух направлений), или -1.</summary>
    public double LossPercent
    {
        get
        {
            double q = Math.Min(QualityLocal < 0 ? 1 : QualityLocal, QualityRemote < 0 ? 1 : QualityRemote);
            return QualityLocal < 0 && QualityRemote < 0 ? -1 : Math.Max(0, (1 - q) * 100);
        }
    }
}
