using System.Text.Json;

namespace SteamVPN;

/// <summary>Настройки: %AppData%\SteamVPN\settings.json</summary>
internal sealed class Settings
{
    public static string DataDir { get; } =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "SteamVPN");

    private static string FilePath => Path.Combine(DataDir, "settings.json");

    /// <summary>Друзья (SteamID64), которым разрешено пользоваться моим интернетом.</summary>
    public HashSet<ulong> Allowed { get; set; } = new();

    /// <summary>Избранные друзья (SteamID64): всегда вверху списков, их SteamVPN проверяется напрямую (видно и в невидимке).</summary>
    public HashSet<ulong> Favorites { get; set; } = new();

    /// <summary>Раздача включена (включится сама при следующем запуске).</summary>
    public bool Sharing { get; set; }

    /// <summary>Только через ретрансляторы Valve: провайдер и собеседник не видят IP друг друга.</summary>
    public bool RelayOnly { get; set; } = true;

    /// <summary>Скорость канала, МБ/с (байт/с = значение × 1 048 576); 0 — подбирать автоматически.</summary>
    public int SpeedMBps { get; set; } = 0;

    /// <summary>Версия настроек скорости (для одноразового перехода на «Авто»).</summary>
    public int RateVersion { get; set; } = 1;

    /// <summary>Потолок для автоподбора скорости, байт/с.</summary>
    public const int AutoCap = 128 * 1024 * 1024;

    /// <summary>Потолок скорости (байт/с) и включён ли автоподбор.</summary>
    public (int Cap, bool Auto) Rate => SpeedMBps <= 0 ? (AutoCap, true) : (SpeedMBps * 1024 * 1024, false);

    /// <summary>У кого сидели в прошлый раз.</summary>
    public ulong LastHost { get; set; }

    public static Settings Load()
    {
        try
        {
            if (File.Exists(FilePath))
            {
                var s = JsonSerializer.Deserialize<Settings>(File.ReadAllText(FilePath)) ?? new Settings();
                // 0.2.2: появился автоподбор скорости — переводим на него всех, кто выбирал вручную раньше
                if (s.RateVersion < 1) { s.SpeedMBps = 0; s.RateVersion = 1; s.Save(); }
                return s;
            }
        }
        catch { }
        return new Settings();
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(DataDir);
            File.WriteAllText(FilePath, JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch { }
    }
}

/// <summary>Журнал событий для окна программы (из любых потоков).</summary>
internal static class AppLog
{
    private static readonly System.Collections.Concurrent.ConcurrentQueue<string> Queue = new();

    private static readonly object FileLock = new();
    public static string FilePath => Path.Combine(Settings.DataDir, "log.txt");

    public static void Write(string line)
    {
        var l = $"{DateTime.Now:HH:mm:ss}  {line}";
        Queue.Enqueue(l);
        try
        {
            lock (FileLock)
            {
                Directory.CreateDirectory(Settings.DataDir);
                var fi = new FileInfo(FilePath);
                if (fi.Exists && fi.Length > 2_000_000) fi.Delete();
                File.AppendAllText(FilePath, $"{DateTime.Now:yyyy-MM-dd} {l}{Environment.NewLine}");
            }
        }
        catch (Exception e)
        {
            if (!_fileErrorShown)
            {
                _fileErrorShown = true;
                Queue.Enqueue($"{DateTime.Now:HH:mm:ss}  Не удалось записать журнал в файл {FilePath}: {e.GetType().Name}: {e.Message}");
            }
        }
    }

    private static bool _fileErrorShown;

    public static IEnumerable<string> Drain()
    {
        while (Queue.TryDequeue(out var l)) yield return l;
    }
}
