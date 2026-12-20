using System.Reflection;
using Velopack;
using Velopack.Sources;

namespace SteamVPN;

/// <summary>
/// Автообновление через Velopack из GitHub Releases.
/// В фоне проверяет и скачивает новую версию; применить можно сразу (перезапуск) или она поставится при следующем запуске.
/// </summary>
internal sealed class AppUpdater
{
    public const string RepoUrl = "https://github.com/Fitchers/SteamVPN";

    private readonly UpdateManager? _mgr;
    private VelopackAsset? _ready;
    private bool _busy;

    public AppUpdater()
    {
        try { _mgr = new UpdateManager(new GithubSource(RepoUrl, null, false)); }
        catch { _mgr = null; }
    }

    /// <summary>Программа установлена через Setup.exe (а не запущена из папки сборки).</summary>
    public bool IsInstalled => _mgr?.IsInstalled == true;

    public string Version => IsInstalled
        ? _mgr!.CurrentVersion!.ToString()
        : Assembly.GetExecutingAssembly().GetName().Version?.ToString(3) ?? "dev";

    /// <summary>Ошибка последней проверки (нет сети, GitHub недоступен), иначе null.</summary>
    public string? LastError { get; private set; }

    /// <summary>Версия, которая скачана и ждёт перезапуска.</summary>
    public string? ReadyVersion => _ready?.Version.ToString();

    public async Task<string?> CheckAndDownloadAsync()
    {
        if (!IsInstalled || _busy) return ReadyVersion;
        _busy = true;
        LastError = null;
        try
        {
            if (_ready == null && _mgr!.UpdatePendingRestart is { } pending) _ready = pending;
            var info = await _mgr!.CheckForUpdatesAsync();
            if (info == null) return ReadyVersion;
            if (_ready == null || info.TargetFullRelease.Version > _ready.Version)
            {
                await _mgr.DownloadUpdatesAsync(info);
                _ready = info.TargetFullRelease;
            }
            return ReadyVersion;
        }
        catch (Exception e) { LastError = e.Message; return ReadyVersion; }
        finally { _busy = false; }
    }

    /// <summary>Поставить скачанное обновление после выхода и перезапуститься. После вызова закройте программу.</summary>
    public bool ScheduleRestart()
    {
        if (_mgr == null || _ready == null) return false;
        _mgr.WaitExitThenApplyUpdates(_ready, silent: true, restart: true);
        return true;
    }
}

/// <summary>
/// Обновление при запуске: до главного окна проверяем GitHub Releases (не дольше 5 с).
/// Есть новая версия — окошко с прогрессом, установка и перезапуск.
/// </summary>
internal static class StartupUpdate
{
    private static readonly TimeSpan CheckTimeout = TimeSpan.FromSeconds(5);

    /// <returns>true — ставится обновление, программа перезапустится (дальше запускать не нужно).</returns>
    public static bool Run()
    {
        UpdateManager mgr;
        UpdateInfo? info;
        try
        {
            mgr = new UpdateManager(new GithubSource(AppUpdater.RepoUrl, null, false));
            if (!mgr.IsInstalled) return false;
            var check = Task.Run(mgr.CheckForUpdatesAsync);
            if (!check.Wait(CheckTimeout)) return false;
            info = check.Result;
            if (info == null) return false;
        }
        catch { return false; }

        using var form = new UpdateForm(mgr, info);
        Application.Run(form);
        return form.Restarting;
    }

    private sealed class UpdateForm : Form
    {
        private readonly UpdateManager _mgr;
        private readonly UpdateInfo _info;
        private readonly ProgressBar _progress = new() { Style = ProgressBarStyle.Continuous };
        private readonly Label _label = new();
        public bool Restarting { get; private set; }

        public UpdateForm(UpdateManager mgr, UpdateInfo info)
        {
            _mgr = mgr;
            _info = info;
            Text = "SteamVPN";
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = MinimizeBox = false;
            StartPosition = FormStartPosition.CenterScreen;
            ClientSize = new Size(380, 100);
            Font = new Font("Segoe UI", 10f);
            Icon = AppIcon.Get(32);
            _label.SetBounds(20, 18, 340, 26);
            _label.Text = $"Обновление SteamVPN до v{info.TargetFullRelease.Version}…";
            _progress.SetBounds(20, 54, 340, 18);
            Controls.AddRange([_label, _progress]);
        }

        protected override async void OnShown(EventArgs e)
        {
            base.OnShown(e);
            try
            {
                await _mgr.DownloadUpdatesAsync(_info, p =>
                {
                    if (IsHandleCreated) BeginInvoke(() => _progress.Value = Math.Clamp(p, 0, 100));
                });
                _label.Text = "Установка и перезапуск…";
                _progress.Value = 100;
                Restarting = true;
                _mgr.ApplyUpdatesAndRestart(_info.TargetFullRelease); // процесс завершится здесь
            }
            catch { Restarting = false; }
            Close();
        }
    }
}

/// <summary>Иконка программы (встроена в exe как ресурс).</summary>
internal static class AppIcon
{
    public static Icon Get(int size)
    {
        try
        {
            using var s = typeof(AppIcon).Assembly.GetManifestResourceStream("SteamVPN.icon.ico");
            if (s != null) return new Icon(s, new Size(size, size));
        }
        catch { }
        return SystemIcons.Application;
    }
}
