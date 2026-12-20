using System.Diagnostics;
using Steamworks;
using Velopack;

namespace SteamVPN;

internal static class Program
{
    public const uint AppId = 480; // Spacewar — тестовое приложение Valve

    private const string InstanceMutex = "SteamVPN.SingleInstance.{3F7A2C90}";
    private const string ShowEventName = "SteamVPN.ShowWindow.{3F7A2C90}";

    [STAThread]
    private static int Main(string[] args)
    {
        // Velopack должен отработать первым: установка, удаление, применение скачанного обновления
        VelopackApp.Build()
            .SetAutoApplyOnStartup(true)
            .Run();

        // После перезапуска с правами администратора рабочая папка — System32; Steam ищет steam_appid.txt в рабочей
        try { Directory.SetCurrentDirectory(AppContext.BaseDirectory); } catch { }

        // --selftest <файл>: туннель через петлю без Steam (SOCKS5 → протокол → выход → интернет)
        var st = Array.IndexOf(args, "--selftest");
        if (st >= 0 && st + 1 < args.Length) return SelfTest.Run(args[st + 1]).GetAwaiter().GetResult();

        // --selftest-steam <файл>: выдать и проверить билет входа Steam
        var ss = Array.IndexOf(args, "--selftest-steam");
        if (ss >= 0 && ss + 1 < args.Length) return SelfTest.RunSteamAuth(args[ss + 1]);

        ApplicationConfiguration.Initialize();

        // --connect <SteamID>: перезапуск с правами администратора и сразу подключение
        ulong autoConnect = 0;
        var ci = Array.IndexOf(args, "--connect");
        if (ci >= 0 && ci + 1 < args.Length) ulong.TryParse(args[ci + 1], out autoConnect);

        // Одна копия: повторный запуск показывает окно уже работающей (например, из трея).
        // После перезапуска с правами администратора ждём, пока старая закроется.
        using var mutex = new Mutex(false, InstanceMutex);
        bool owned;
        try { owned = mutex.WaitOne(autoConnect != 0 ? 15000 : 0); }
        catch (AbandonedMutexException) { owned = true; }
        if (!owned)
        {
            try { EventWaitHandle.OpenExisting(ShowEventName).Set(); } catch { }
            return 0;
        }

        try
        {
            // Есть новая версия — ставим её до открытия окна (при перезапуске с правами администратора не задерживаем)
            if (autoConnect == 0 && StartupUpdate.Run()) return 0;

            try { File.WriteAllText(Path.Combine(AppContext.BaseDirectory, "steam_appid.txt"), AppId.ToString()); } catch { }
            if (!SteamStarter.Connect(AppId)) return 1;

            try
            {
                var form = new MainForm(autoConnect);
                using var showEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ShowEventName);
                var listener = new Thread(() =>
                {
                    while (showEvent.WaitOne())
                    {
                        if (form.IsDisposed) break;
                        try { form.BeginInvoke(form.ShowFromTray); } catch { break; }
                    }
                }) { IsBackground = true };
                listener.Start();
                Application.Run(form);
            }
            finally
            {
                SteamClient.Shutdown();
            }
            return 0;
        }
        finally
        {
            mutex.ReleaseMutex();
        }
    }

    /// <summary>Перезапустить программу с правами администратора (нужны для виртуального адаптера).</summary>
    public static bool RestartAsAdmin(string args)
    {
        try
        {
            Process.Start(new ProcessStartInfo(Environment.ProcessPath!, args)
            {
                UseShellExecute = true, Verb = "runas", WorkingDirectory = AppContext.BaseDirectory,
            });
            return true;
        }
        catch { return false; } // пользователь нажал «Нет» в окне UAC
    }
}
