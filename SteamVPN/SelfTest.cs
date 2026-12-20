using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using SteamVPN.Tunnel;
using SteamVPN.Vpn;

namespace SteamVPN;

/// <summary>
/// Самопроверка без Steam: клиент (SOCKS5) и выход соединены «петлёй» с задержкой, как будто через сеть.
/// Проверяет TCP через туннель (curl), большую загрузку с окном потока, UDP (DNS-запрос), запрет локальной сети
/// и конфиг sing-box.
/// </summary>
internal static class SelfTest
{
    private sealed class LoopLink : ILink
    {
        private readonly BlockingCollection<(byte[] Msg, long Due)> _q = new();
        private readonly int _delayMs;
        public Action<byte[]>? Target;

        public LoopLink(int delayMs)
        {
            _delayMs = delayMs;
            new Thread(() =>
            {
                foreach (var (msg, due) in _q.GetConsumingEnumerable())
                {
                    var wait = due - Environment.TickCount64;
                    if (wait > 0) Thread.Sleep((int)wait);
                    try { Target?.Invoke(msg); } catch { }
                }
            }) { IsBackground = true }.Start();
        }

        public void SendReliable(byte[] msg) => _q.Add((msg, Environment.TickCount64 + _delayMs));
        public void SendUnreliable(byte[] msg) => _q.Add((msg, Environment.TickCount64 + _delayMs));
    }

    public static async Task<int> Run(string reportPath)
    {
        var sb = new StringBuilder();
        int failures = 0;
        void Line(string s) { sb.AppendLine(s); Console.WriteLine(s); }
        void Result(string name, bool ok, string info)
        {
            if (!ok) failures++;
            Line($"[{(ok ? "OK  " : "FAIL")}] {name}: {info}");
        }

        Line($"SteamVPN selftest {DateTime.Now:yyyy-MM-dd HH:mm:ss}");

        // Петля с задержкой 40 мс в каждую сторону (как ретранслятор)
        var toExit = new LoopLink(40);
        var toClient = new LoopLink(40);
        var exit = new ExitSession(toClient);
        var client = new ClientSession();
        toExit.Target = exit.OnMessage;
        toClient.Target = client.OnMessage;
        client.SetLink(toExit);
        var proxy = $"socks5h://{client.User}:{client.Password}@127.0.0.1:{client.Port}";
        Line($"SOCKS5 на 127.0.0.1:{client.Port}");

        // 1. IP через туннель
        try
        {
            var direct = (await Curl("https://api.ipify.org", null)).Out.Trim();
            var viaTunnel = await Curl("https://api.ipify.org", proxy);
            Result("HTTPS через туннель", viaTunnel.Code == 0 && IPAddress.TryParse(viaTunnel.Out.Trim(), out _),
                $"IP через туннель {viaTunnel.Out.Trim()} (напрямую {direct}) {viaTunnel.Err.Trim()}");
        }
        catch (Exception e) { Result("HTTPS через туннель", false, e.Message); }

        // 2. Большая загрузка (окно потока, порядок данных)
        try
        {
            const int bytes = 20_000_000;
            var sw = Stopwatch.StartNew();
            var r = await Curl($"https://speed.cloudflare.com/__down?bytes={bytes}", proxy, "-o NUL -w %{size_download}");
            sw.Stop();
            long.TryParse(r.Out.Trim(), out var got);
            Result("Загрузка 20 МБ", got == bytes, $"получено {got} байт за {sw.Elapsed.TotalSeconds:0.0} с ({got / 1048576.0 / sw.Elapsed.TotalSeconds:0.0} МБ/с) {r.Err.Trim()}");
        }
        catch (Exception e) { Result("Загрузка 20 МБ", false, e.Message); }

        // 3. Несколько параллельных запросов
        try
        {
            var tasks = Enumerable.Range(0, 8).Select(_ => Curl("https://www.google.com/generate_204", proxy, "-o NUL -w %{http_code}")).ToArray();
            var res = await Task.WhenAll(tasks);
            int ok = res.Count(x => x.Out.Trim() == "204");
            Result("8 параллельных HTTPS", ok == 8, $"успешно {ok}/8");
        }
        catch (Exception e) { Result("8 параллельных HTTPS", false, e.Message); }

        // 4. UDP: DNS-запрос к 1.1.1.1 через SOCKS5 UDP ASSOCIATE
        try
        {
            var (ok, info) = await UdpDnsTest(client);
            Result("UDP (DNS через туннель)", ok, info);
        }
        catch (Exception e) { Result("UDP (DNS через туннель)", false, e.Message); }

        // 5. Локальная сеть раздающего закрыта
        try
        {
            var r = await Curl("http://127.0.0.1:" + client.Port, proxy, "-o NUL --max-time 10");
            Result("Запрет localhost раздающего", r.Code != 0, $"curl код {r.Code} {r.Err.Trim()}");
            var r2 = await Curl("http://192.168.1.1/", proxy, "-o NUL --max-time 10");
            Result("Запрет локальной сети раздающего", r2.Code != 0, $"curl код {r2.Code} {r2.Err.Trim()}");
        }
        catch (Exception e) { Result("Запрет локальной сети", false, e.Message); }

        Line($"Потоков осталось открытыми: клиент {client.OpenStreams}, выход {exit.OpenStreams}");
        Line($"Трафик клиента ↑{client.Traffic.Up} ↓{client.Traffic.Down}; выхода ↑{exit.Traffic.Up} ↓{exit.Traffic.Down}");

        // 6. Конфиг sing-box
        try
        {
            if (!File.Exists(SingBox.ExePath)) Result("Конфиг sing-box", false, "нет " + SingBox.ExePath);
            else
            {
                var path = Path.Combine(Path.GetTempPath(), "steamvpn-selftest-singbox.json");
                File.WriteAllText(path, SingBox.BuildConfig(client.Port, client.User, client.Password));
                var (ok, output) = SingBox.Check(path);
                Result("Конфиг sing-box", ok, ok ? "sing-box check прошёл" : output);
                try { File.Delete(path); } catch { }
            }
        }
        catch (Exception e) { Result("Конфиг sing-box", false, e.Message); }

        client.Dispose();
        exit.Dispose();
        Line(failures == 0 ? "ИТОГ: всё в порядке" : $"ИТОГ: ошибок {failures}");
        File.WriteAllText(reportPath, sb.ToString());
        return failures == 0 ? 0 : 1;
    }

    /// <summary>--selftest-steam: билет входа Steam — выдать и проверить (как это делает раздающий).</summary>
    public static int RunSteamAuth(string reportPath)
    {
        var sb = new StringBuilder();
        void Line(string s) { sb.AppendLine(s); }
        int code = 1;
        try
        {
            Steamworks.SteamClient.Init(Program.AppId, asyncCallbacks: false);
            using var cts = new CancellationTokenSource();
            var pump = Task.Run(async () => { while (!cts.IsCancellationRequested) { Steamworks.SteamClient.RunCallbacks(); await Task.Delay(10); } });
            var me = Steamworks.SteamClient.SteamId;
            Line($"Steam: {Steamworks.SteamClient.Name} ({me.Value})");

            var ticket = Steamworks.SteamUser.GetAuthSessionTicketAsync(10).GetAwaiter().GetResult();
            Line($"Билет: {(ticket?.Data?.Length ?? 0)} байт");
            if (ticket?.Data is { Length: > 0 } data)
            {
                var validated = new TaskCompletionSource<Steamworks.AuthResponse>();
                Steamworks.SteamUser.OnValidateAuthTicketResponse += (id, owner, resp) => { if (id == me) validated.TrySetResult(resp); };
                var begin = Steamworks.SteamUser.BeginAuthSession(data, me);
                Line($"BeginAuthSession со своим SteamID: {begin}");
                var wrong = Steamworks.SteamUser.BeginAuthSession(data, new Steamworks.SteamId { Value = me.Value + 1 });
                Line($"BeginAuthSession с чужим SteamID (должно быть не OK): {wrong}");
                var v = validated.Task.Wait(15000) ? validated.Task.Result.ToString() : "нет ответа за 15 с";
                Line($"ValidateAuthTicketResponse: {v}");
                Steamworks.SteamUser.EndAuthSession(me);
                ticket.Cancel();
                code = begin == Steamworks.BeginAuthResult.OK && wrong != Steamworks.BeginAuthResult.OK ? 0 : 1;
            }
            cts.Cancel();
            pump.Wait(1000);
            Steamworks.SteamClient.Shutdown();
        }
        catch (Exception e) { Line("Ошибка: " + e); }
        Line(code == 0 ? "ИТОГ: вход по билету работает" : "ИТОГ: проблема");
        File.WriteAllText(reportPath, sb.ToString());
        return code;
    }

    private static async Task<(int Code, string Out, string Err)> Curl(string url, string? proxy, string extra = "")
    {
        var args = $"-sS --max-time 60 {extra} {(proxy != null ? $"--proxy {proxy}" : "")} \"{url}\"";
        var psi = new ProcessStartInfo("curl.exe", args)
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
        };
        using var p = Process.Start(psi)!;
        var o = p.StandardOutput.ReadToEndAsync();
        var e = p.StandardError.ReadToEndAsync();
        await p.WaitForExitAsync();
        return (p.ExitCode, await o, await e);
    }

    private static async Task<(bool, string)> UdpDnsTest(ClientSession client)
    {
        using var tcp = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        await tcp.ConnectAsync(IPAddress.Loopback, client.Port);
        var buf = new byte[512];
        await tcp.SendAsync(new byte[] { 5, 1, 2 });
        await tcp.ReceiveAsync(buf);
        var u = Encoding.ASCII.GetBytes(client.User);
        var pw = Encoding.ASCII.GetBytes(client.Password);
        var auth = new byte[3 + u.Length + pw.Length];
        auth[0] = 1; auth[1] = (byte)u.Length; u.CopyTo(auth, 2); auth[2 + u.Length] = (byte)pw.Length; pw.CopyTo(auth, 3 + u.Length);
        await tcp.SendAsync(auth);
        await tcp.ReceiveAsync(buf);
        if (buf[1] != 0) return (false, "авторизация не прошла");
        await tcp.SendAsync(new byte[] { 5, 3, 0, 1, 0, 0, 0, 0, 0, 0 });
        int n = await tcp.ReceiveAsync(buf);
        if (n < 10 || buf[1] != 0) return (false, "UDP ASSOCIATE отклонён");
        int relayPort = BinaryPrimitives.ReadUInt16BigEndian(buf.AsSpan(8));

        // DNS-запрос A example.com
        var q = new List<byte> { 0x12, 0x34, 1, 0, 0, 1, 0, 0, 0, 0, 0, 0 };
        foreach (var label in "example.com".Split('.')) { q.Add((byte)label.Length); q.AddRange(Encoding.ASCII.GetBytes(label)); }
        q.AddRange(new byte[] { 0, 0, 1, 0, 1 });
        var pkt = new List<byte> { 0, 0, 0, 1, 1, 1, 1, 1, 0, 53 };
        pkt.AddRange(q);

        using var udp = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        udp.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        await udp.SendToAsync(pkt.ToArray(), new IPEndPoint(IPAddress.Loopback, relayPort));
        var rb = new byte[2048];
        using var cts = new CancellationTokenSource(5000);
        var r = await udp.ReceiveFromAsync(rb, SocketFlags.None, new IPEndPoint(IPAddress.Any, 0), cts.Token);
        // [0 0][0][1][1.1.1.1][53][DNS-ответ]
        bool ok = r.ReceivedBytes > 10 + 12 && rb[3] == 1 && rb[10] == 0x12 && rb[11] == 0x34 && (rb[13] & 0x0F) == 0;
        int answers = r.ReceivedBytes > 20 ? (rb[16] << 8) | rb[17] : 0;
        return (ok && answers > 0, $"ответ {r.ReceivedBytes} байт от {rb[4]}.{rb[5]}.{rb[6]}.{rb[7]}:{(rb[8] << 8) | rb[9]}, записей: {answers}");
    }
}
