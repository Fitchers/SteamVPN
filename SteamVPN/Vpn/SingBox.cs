using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace SteamVPN.Vpn;

/// <summary>
/// sing-box с виртуальным адаптером (Wintun): весь трафик Windows уходит в наш локальный SOCKS5, а оттуда — в туннель.
/// Сам Steam и SteamVPN идут мимо туннеля, иначе соединение с другом замкнулось бы само на себя.
/// DNS тоже идёт через туннель (TCP к 1.1.1.1 на стороне друга), чтобы не было «утечки DNS».
/// </summary>
internal sealed class SingBox : IDisposable
{
    public static string ExePath => Path.Combine(AppContext.BaseDirectory, "sing-box", "sing-box.exe");

    /// <summary>Программы Steam (и сам SteamVPN) идут в интернет напрямую, мимо туннеля.</summary>
    public static readonly string[] BypassProcesses =
    [
        "steam.exe", "steamwebhelper.exe", "steamservice.exe", "steamerrorreporter.exe", "steamerrorreporter64.exe",
        "gameoverlayui.exe", "gameoverlayui64.exe", "steamsysinfo.exe", "streaming_client.exe", "steamvr.exe",
        "SteamVPN.exe",
    ];

    /// <summary>
    /// Адреса Steam: напрямую из любых программ (браузер на steamcommunity.com, загрузки, серверы Valve),
    /// и резолвятся тоже напрямую — Steam работает, даже пока туннель переподключается.
    /// </summary>
    public static readonly string[] SteamDomains =
    [
        "steampowered.com", "steamcommunity.com", "steamcontent.com", "steamserver.net", "steamstatic.com",
        "steamusercontent.com", "steam-chat.com", "steamgames.com", "steamchina.com", "steamdeck.com",
        "steamstat.us", "steam.tv", "s.team", "valvesoftware.com", "valve.net",
        "steamcdn-a.akamaihd.net", "steamcommunity-a.akamaihd.net", "steamstore-a.akamaihd.net",
        "steamuserimages-a.akamaihd.net", "steampipe.akamaized.net", "steambroadcast.akamaized.net",
    ];

    /// <summary>Сети Valve (AS32590): серверы Steam, ретрансляторы SDR, игровые серверы Valve.</summary>
    public static readonly string[] ValveNetworks =
    [
        "155.133.224.0/19", "162.254.192.0/21", "185.25.180.0/22", "192.69.96.0/22", "205.196.6.0/24",
        "208.64.200.0/22", "208.78.164.0/22", "103.10.124.0/23", "103.28.54.0/23", "146.66.152.0/21",
        "45.121.184.0/22", "190.217.33.0/24", "190.216.121.0/24",
    ];

    private Process? _proc;
    private IntPtr _job;
    public event Action<string>? Log;
    public event Action<int>? Exited;
    public bool Running => _proc is { HasExited: false };

    public static bool IsAdmin
    {
        get
        {
            using var id = WindowsIdentity.GetCurrent();
            return new WindowsPrincipal(id).IsInRole(WindowsBuiltInRole.Administrator);
        }
    }

    public static string BuildConfig(int socksPort, string user, string pass, string logLevel = "warn")
    {
        var cfg = new JsonObject
        {
            ["log"] = new JsonObject { ["level"] = logLevel, ["timestamp"] = false },
            ["dns"] = new JsonObject
            {
                ["servers"] = new JsonArray
                {
                    new JsonObject { ["type"] = "tcp", ["tag"] = "remote", ["server"] = "1.1.1.1", ["detour"] = "proxy" },
                    new JsonObject { ["type"] = "udp", ["tag"] = "steam-dns", ["server"] = "1.1.1.1" },
                },
                ["rules"] = new JsonArray
                {
                    new JsonObject { ["domain_suffix"] = Arr(SteamDomains), ["action"] = "route", ["server"] = "steam-dns" },
                },
                ["final"] = "remote",
                // IPv6 у раздающего может не быть — всё через IPv4
                ["strategy"] = "ipv4_only",
            },
            ["inbounds"] = new JsonArray
            {
                new JsonObject
                {
                    ["type"] = "tun",
                    ["tag"] = "tun-in",
                    ["interface_name"] = "SteamVPN",
                    // IPv6-адрес нужен, чтобы IPv6-трафик тоже попадал в туннель, а не шёл мимо с настоящим адресом
                    ["address"] = new JsonArray { "172.19.0.1/30", "fdfe:dcba:9876::1/126" },
                    ["auto_route"] = true,
                    ["strict_route"] = true,
                    ["stack"] = "mixed",
                },
            },
            ["outbounds"] = new JsonArray
            {
                new JsonObject
                {
                    ["type"] = "socks", ["tag"] = "proxy", ["server"] = "127.0.0.1", ["server_port"] = socksPort,
                    ["version"] = "5", ["username"] = user, ["password"] = pass,
                },
                new JsonObject { ["type"] = "direct", ["tag"] = "direct" },
            },
            ["route"] = new JsonObject
            {
                ["auto_detect_interface"] = true,
                ["default_domain_resolver"] = "steam-dns",
                ["rules"] = new JsonArray
                {
                    new JsonObject { ["action"] = "sniff" },
                    new JsonObject { ["protocol"] = "dns", ["action"] = "hijack-dns" },
                    new JsonObject { ["process_name"] = Arr(BypassProcesses), ["outbound"] = "direct" },
                    new JsonObject { ["domain_suffix"] = Arr(SteamDomains), ["outbound"] = "direct" },
                    new JsonObject { ["ip_cidr"] = Arr(ValveNetworks), ["outbound"] = "direct" },
                    new JsonObject { ["ip_is_private"] = true, ["outbound"] = "direct" },
                    // QUIC (HTTP/3) запрещаем: браузер сразу перейдёт на обычный HTTPS по TCP, через туннель так быстрее
                    new JsonObject { ["network"] = "udp", ["port"] = 443, ["action"] = "reject" },
                },
                ["final"] = "proxy",
            },
        };
        return cfg.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
    }

    private static JsonArray Arr(IEnumerable<string> items) => new(items.Select(i => (JsonNode)JsonValue.Create(i)!).ToArray());

    /// <summary>Проверить конфиг без запуска (не требует прав администратора).</summary>
    public static (bool Ok, string Output) Check(string configPath)
    {
        var psi = new ProcessStartInfo(ExePath, $"check -c \"{configPath}\"")
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true, RedirectStandardOutput = true,
        };
        using var p = Process.Start(psi)!;
        var output = p.StandardOutput.ReadToEnd() + p.StandardError.ReadToEnd();
        p.WaitForExit(15000);
        return (p.ExitCode == 0, output.Trim());
    }

    public void Start(int socksPort, string user, string pass)
    {
        Stop();
        KillLeftovers();
        var dir = Path.Combine(Settings.DataDir, "sing-box");
        Directory.CreateDirectory(dir);
        var cfgPath = Path.Combine(dir, "config.json");
        File.WriteAllText(cfgPath, BuildConfig(socksPort, user, pass));

        var psi = new ProcessStartInfo(ExePath, $"run -c \"{cfgPath}\" -D \"{dir}\" --disable-color")
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardError = true, RedirectStandardOutput = true,
            WorkingDirectory = dir,
        };
        var p = new Process { StartInfo = psi, EnableRaisingEvents = true };
        p.OutputDataReceived += (_, e) => { if (!string.IsNullOrWhiteSpace(e.Data)) Log?.Invoke(e.Data); };
        p.ErrorDataReceived += (_, e) => { if (!string.IsNullOrWhiteSpace(e.Data)) Log?.Invoke(e.Data); };
        p.Exited += (_, _) => { try { Exited?.Invoke(p.ExitCode); } catch { } };
        p.Start();
        AttachToJob(p);
        p.BeginOutputReadLine();
        p.BeginErrorReadLine();
        _proc = p;
    }

    public void Stop()
    {
        var p = _proc;
        _proc = null;
        if (p == null) return;
        try
        {
            if (!p.HasExited) { p.Kill(); p.WaitForExit(3000); }
        }
        catch { }
        p.Dispose();
    }

    /// <summary>sing-box мог остаться после падения программы — он держал бы весь трафик.</summary>
    private static void KillLeftovers()
    {
        foreach (var p in Process.GetProcessesByName("sing-box"))
        {
            try
            {
                if (string.Equals(p.MainModule?.FileName, ExePath, StringComparison.OrdinalIgnoreCase)) { p.Kill(); p.WaitForExit(3000); }
            }
            catch { }
            finally { p.Dispose(); }
        }
    }

    /// <summary>Job Object: если SteamVPN закроется или упадёт, Windows сама завершит sing-box и вернёт обычный интернет.</summary>
    private void AttachToJob(Process p)
    {
        try
        {
            if (_job == IntPtr.Zero)
            {
                _job = CreateJobObject(IntPtr.Zero, null);
                var info = new JOBOBJECT_EXTENDED_LIMIT_INFORMATION();
                info.BasicLimitInformation.LimitFlags = 0x2000; // JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE
                int len = Marshal.SizeOf<JOBOBJECT_EXTENDED_LIMIT_INFORMATION>();
                var ptr = Marshal.AllocHGlobal(len);
                try
                {
                    Marshal.StructureToPtr(info, ptr, false);
                    SetInformationJobObject(_job, 9 /* JobObjectExtendedLimitInformation */, ptr, (uint)len);
                }
                finally { Marshal.FreeHGlobal(ptr); }
            }
            AssignProcessToJobObject(_job, p.Handle);
        }
        catch { }
    }

    public void Dispose()
    {
        Stop();
        if (_job != IntPtr.Zero) { CloseHandle(_job); _job = IntPtr.Zero; }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JOBOBJECT_BASIC_LIMIT_INFORMATION
    {
        public long PerProcessUserTimeLimit, PerJobUserTimeLimit;
        public uint LimitFlags;
        public UIntPtr MinimumWorkingSetSize, MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public UIntPtr Affinity;
        public uint PriorityClass, SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IO_COUNTERS { public ulong a, b, c, d, e, f; }

    [StructLayout(LayoutKind.Sequential)]
    private struct JOBOBJECT_EXTENDED_LIMIT_INFORMATION
    {
        public JOBOBJECT_BASIC_LIMIT_INFORMATION BasicLimitInformation;
        public IO_COUNTERS IoInfo;
        public UIntPtr ProcessMemoryLimit, JobMemoryLimit, PeakProcessMemoryUsed, PeakJobMemoryUsed;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr CreateJobObject(IntPtr a, string? name);
    [DllImport("kernel32.dll")] private static extern bool SetInformationJobObject(IntPtr job, int cls, IntPtr info, uint len);
    [DllImport("kernel32.dll")] private static extern bool AssignProcessToJobObject(IntPtr job, IntPtr proc);
    [DllImport("kernel32.dll")] private static extern bool CloseHandle(IntPtr h);
}
