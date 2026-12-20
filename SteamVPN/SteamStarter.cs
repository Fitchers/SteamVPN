using System.Diagnostics;
using Microsoft.Win32;
using Steamworks;

namespace SteamVPN;

/// <summary>
/// Подключение к Steam: если Steam выключен — находим его в реестре, запускаем свёрнутым
/// и ждём входа в аккаунт, пробуя подключиться каждые 2 секунды.
/// </summary>
internal static class SteamStarter
{
    public static bool Connect(uint appId)
    {
        if (TryInit(appId)) return true;

        bool running = Process.GetProcessesByName("steam").Length > 0;
        if (!running)
        {
            var exe = FindSteamExe();
            if (exe == null)
            {
                MessageBox.Show("Steam не найден. Установите Steam, войдите в аккаунт и откройте SteamVPN снова.",
                    "SteamVPN", MessageBoxButtons.OK, MessageBoxIcon.Error);
                return false;
            }
            try { Process.Start(new ProcessStartInfo(exe, "-silent") { UseShellExecute = true }); }
            catch (Exception e)
            {
                MessageBox.Show($"Не удалось запустить Steam: {e.Message}", "SteamVPN", MessageBoxButtons.OK, MessageBoxIcon.Error);
                return false;
            }
        }

        using var form = new WaitForm(appId, launched: !running);
        Application.Run(form);
        return form.Connected;
    }

    private static bool TryInit(uint appId)
    {
        try { SteamClient.Init(appId, asyncCallbacks: false); return true; }
        catch { return false; }
    }

    private static string? FindSteamExe()
    {
        string? Check(string? path) => !string.IsNullOrWhiteSpace(path) && File.Exists(path) ? Path.GetFullPath(path) : null;
        try
        {
            using var cu = Registry.CurrentUser.OpenSubKey(@"Software\Valve\Steam");
            if (Check(cu?.GetValue("SteamExe") as string) is { } a) return a;
            if (cu?.GetValue("SteamPath") is string sp && Check(Path.Combine(sp, "steam.exe")) is { } b) return b;
            foreach (var key in new[] { @"SOFTWARE\WOW6432Node\Valve\Steam", @"SOFTWARE\Valve\Steam" })
            {
                using var lm = Registry.LocalMachine.OpenSubKey(key);
                if (lm?.GetValue("InstallPath") is string ip && Check(Path.Combine(ip, "steam.exe")) is { } c) return c;
            }
        }
        catch { }
        return Check(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Steam", "steam.exe"));
    }

    private sealed class WaitForm : Form
    {
        private readonly uint _appId;
        private readonly Label _title = new() { AutoSize = false };
        private readonly System.Windows.Forms.Timer _timer = new() { Interval = 2000 };
        public bool Connected { get; private set; }

        public WaitForm(uint appId, bool launched)
        {
            _appId = appId;
            Text = "SteamVPN";
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = MinimizeBox = false;
            StartPosition = FormStartPosition.CenterScreen;
            ClientSize = new Size(400, 120);
            Font = new Font("Segoe UI", 10f);
            Icon = AppIcon.Get(32);
            _title.SetBounds(16, 16, 368, 50);
            _title.Text = (launched ? "Запускаем Steam…" : "Ждём Steam…") + "\nКак только Steam войдёт в аккаунт, SteamVPN откроется сам.";
            var bar = new ProgressBar { Style = ProgressBarStyle.Marquee };
            bar.SetBounds(16, 72, 260, 14);
            var cancel = new Button { Text = "Отмена" };
            cancel.SetBounds(290, 64, 94, 30);
            cancel.Click += (_, _) => Close();
            Controls.AddRange([_title, bar, cancel]);
            _timer.Tick += (_, _) =>
            {
                if (TryInit(_appId)) { Connected = true; _timer.Stop(); Close(); }
            };
        }

        protected override void OnShown(EventArgs e) { base.OnShown(e); _timer.Start(); }
        protected override void OnFormClosed(FormClosedEventArgs e) { _timer.Dispose(); base.OnFormClosed(e); }
    }
}
