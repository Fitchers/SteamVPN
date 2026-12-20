using System.Diagnostics;
using Steamworks;
using SteamVPN.Net;
using SteamVPN.Vpn;

namespace SteamVPN;

internal sealed class MainForm : Form
{
    private static readonly int[] Speeds = [1, 2, 4, 8, 16];

    private readonly Settings _settings = Settings.Load();
    private readonly SteamNet _net;
    private readonly HostService _host;
    private readonly ClientService _client;
    private readonly ulong _autoConnect;

    private readonly Label _top = new() { AutoSize = false };
    private readonly TabControl _tabs = new();

    // Подключиться
    private readonly ListView _friends = new() { View = View.Details, FullRowSelect = true, MultiSelect = false, HideSelection = false };
    private readonly Button _connectBtn = new() { Text = "Подключиться" };
    private readonly Button _ipBtn = new() { Text = "Проверить IP" };
    private readonly Button _detailsBtn = new() { Text = "Подробности" };
    private readonly Label _clientStatus = new() { AutoSize = false };

    // Раздавать
    private readonly CheckBox _shareChk = new() { Text = "Раздавать мой интернет друзьям, отмеченным ниже", AutoSize = true };
    private readonly ListView _allowed = new() { View = View.Details, CheckBoxes = true, FullRowSelect = true };
    private readonly ListView _peers = new() { View = View.Details, FullRowSelect = true };

    // Общее
    private readonly CheckBox _relayChk = new() { Text = "Только через ретрансляторы Valve (провайдер и собеседник не видят ваш IP)", AutoSize = true };
    private readonly ComboBox _speed = new() { DropDownStyle = ComboBoxStyle.DropDownList };
    private readonly TextBox _log = new() { Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Vertical };

    private readonly System.Windows.Forms.Timer _timer = new() { Interval = 1000 };
    private int _tick;
    private long _lastUp, _lastDown;
    private bool _fillingAllowed;

    // Трей и обновления
    private readonly NotifyIcon _tray = new();
    private readonly ContextMenuStrip _trayMenu = new();
    private readonly ToolStripMenuItem _trayStatus = new() { Enabled = false };
    private readonly ToolStripMenuItem _trayDisconnect = new("Отключиться");
    private readonly ToolStripMenuItem _trayShare = new("Раздавать интернет") { CheckOnClick = true };
    private readonly ToolStripMenuItem _trayUpdate = new() { Visible = false };
    private readonly AppUpdater _updater = new();
    private bool _exiting, _trayHintShown;
    private string? _announcedUpdate;

    public MainForm(ulong autoConnect)
    {
        _autoConnect = autoConnect;
        _net = new SteamNet();
        _host = new HostService(_net, _settings);
        _client = new ClientService(_net, _settings);

        Text = "SteamVPN" + (SingBox.IsAdmin ? " (администратор)" : "");
        Font = new Font("Segoe UI", 9.5f);
        ClientSize = new Size(780, 640);
        MinimumSize = new Size(700, 560);
        StartPosition = FormStartPosition.CenterScreen;

        Icon = AppIcon.Get(32);
        BuildLayout();
        BuildTray();
        Text += $"  v{_updater.Version}";

        _relayChk.Checked = _settings.RelayOnly;
        _net.SetRelayOnly(_settings.RelayOnly, ok => AppLog.Write(ok
            ? (_settings.RelayOnly ? "Режим: только через ретрансляторы Valve." : "Режим: можно напрямую.")
            : "Steam не принял настройку маршрута (запрет прямого соединения)."));
        _relayChk.CheckedChanged += (_, _) =>
        {
            _settings.RelayOnly = _relayChk.Checked;
            _settings.Save();
            _net.SetRelayOnly(_settings.RelayOnly, ok => AppLog.Write(ok
                ? (_settings.RelayOnly ? "Режим: только через ретрансляторы Valve." : "Режим: можно напрямую.") + " Применится к новым подключениям."
                : "Steam не принял настройку маршрута."));
        };

        foreach (var s in Speeds) _speed.Items.Add($"{s} МБ/с (~{s * 8} Мбит/с)");
        var speedIdx = Array.IndexOf(Speeds, _settings.SpeedMBps);
        _speed.SelectedIndex = speedIdx >= 0 ? speedIdx : 2;
        _speed.SelectedIndexChanged += (_, _) =>
        {
            _settings.SpeedMBps = Speeds[_speed.SelectedIndex];
            _settings.Save();
            AppLog.Write($"Скорость канала: {_settings.SpeedMBps} МБ/с. Применится при следующем подключении.");
        };

        _shareChk.Checked = _settings.Sharing;
        _shareChk.CheckedChanged += (_, _) =>
        {
            _settings.Sharing = _shareChk.Checked;
            _settings.Save();
            if (_shareChk.Checked) _host.Start(); else _host.Stop();
        };
        if (_settings.Sharing) _host.Start();

        _allowed.ItemChecked += (_, e) =>
        {
            if (_fillingAllowed || e.Item.Tag is not ulong id) return;
            if (e.Item.Checked) _settings.Allowed.Add(id); else _settings.Allowed.Remove(id);
            _settings.Save();
            _host.UpdateAllowed();
        };

        _connectBtn.Click += (_, _) => ToggleConnect();
        _friends.DoubleClick += (_, _) => { if (_client.Current == ClientService.State.Idle) ToggleConnect(); };
        _ipBtn.Click += (_, _) => OpenUrl("https://2ip.ru");
        _detailsBtn.Click += (_, _) => ShowDetails();

        _timer.Tick += (_, _) => OnTimer();
        AppLog.Write($"Вы вошли в Steam как {SteamClient.Name}.");
        if (!File.Exists(SingBox.ExePath)) AppLog.Write("Внимание: не найден sing-box\\sing-box.exe — подключаться к другу не получится.");
    }

    private void BuildLayout()
    {
        _top.Dock = DockStyle.Top;
        _top.Height = 30;
        _top.Padding = new Padding(10, 7, 10, 0);

        // --- Вкладка «Подключиться» ---
        var tabConnect = new TabPage("Подключиться к другу") { Padding = new Padding(8) };
        _friends.Columns.Add("Друг", 300);
        _friends.Columns.Add("Статус", 300);
        _friends.Dock = DockStyle.Fill;
        var connectBar = new FlowLayoutPanel { Dock = DockStyle.Bottom, Height = 42, Padding = new Padding(0, 6, 0, 0) };
        foreach (var b in new[] { _connectBtn, _ipBtn, _detailsBtn }) { b.AutoSize = true; b.Height = 30; b.Padding = new Padding(8, 0, 8, 0); }
        connectBar.Controls.AddRange([_connectBtn, _ipBtn, _detailsBtn]);
        _clientStatus.Dock = DockStyle.Bottom;
        _clientStatus.Height = 52;
        _clientStatus.Padding = new Padding(0, 6, 0, 0);
        var hint = new Label
        {
            Dock = DockStyle.Top, Height = 40, AutoSize = false,
            Text = "Выберите друга, у которого включена раздача (статус «раздаёт интернет»), и нажмите «Подключиться».\n" +
                   "Весь интернет этого компьютера пойдёт через друга: сайты будут видеть его IP.",
        };
        tabConnect.Controls.Add(_friends);
        tabConnect.Controls.Add(hint);
        tabConnect.Controls.Add(_clientStatus);
        tabConnect.Controls.Add(connectBar);

        // --- Вкладка «Раздавать» ---
        var tabShare = new TabPage("Раздавать интернет") { Padding = new Padding(8) };
        _allowed.Columns.Add("Кому разрешено пользоваться моим интернетом", 520);
        _peers.Columns.Add("Подключены сейчас", 200);
        _peers.Columns.Add("Маршрут", 170);
        _peers.Columns.Add("Скачал", 90);
        _peers.Columns.Add("Отправил", 90);
        _peers.Columns.Add("Соединений", 90);
        var split = new SplitContainer { Dock = DockStyle.Fill, Orientation = Orientation.Horizontal, SplitterDistance = 220 };
        _allowed.Dock = DockStyle.Fill;
        _peers.Dock = DockStyle.Fill;
        split.Panel1.Controls.Add(_allowed);
        split.Panel2.Controls.Add(_peers);
        var shareTop = new Panel { Dock = DockStyle.Top, Height = 58 };
        _shareChk.Location = new Point(0, 2);
        var shareHint = new Label
        {
            AutoSize = false, Location = new Point(0, 26), Size = new Size(740, 30),
            Text = "Друзья будут выходить в интернет с вашего IP. В вашу локальную сеть (роутер, другие компьютеры) их не пустит.",
        };
        shareTop.Controls.AddRange([_shareChk, shareHint]);
        tabShare.Controls.Add(split);
        tabShare.Controls.Add(shareTop);

        _tabs.TabPages.AddRange([tabConnect, tabShare]);
        _tabs.Dock = DockStyle.Fill;

        // --- Низ ---
        var bottom = new Panel { Dock = DockStyle.Bottom, Height = 200, Padding = new Padding(10, 6, 10, 10) };
        var opts = new Panel { Dock = DockStyle.Top, Height = 62 };
        _relayChk.Location = new Point(0, 4);
        var speedLbl = new Label { Text = "Скорость канала:", AutoSize = true, Location = new Point(0, 36) };
        _speed.Location = new Point(130, 32);
        _speed.Width = 200;
        var speedHint = new Label { Text = "если сайты тормозят или рвутся — уменьшите", AutoSize = true, Location = new Point(340, 36), ForeColor = SystemColors.GrayText };
        opts.Controls.AddRange([_relayChk, speedLbl, _speed, speedHint]);
        _log.Dock = DockStyle.Fill;
        _log.Font = new Font("Consolas", 9f);
        bottom.Controls.Add(_log);
        bottom.Controls.Add(opts);

        Controls.Add(_tabs);
        Controls.Add(bottom);
        Controls.Add(_top);
    }

    protected override void OnShown(EventArgs e)
    {
        base.OnShown(e);
        RefreshFriends();
        OnTimer();
        _timer.Start();
        _ = CheckUpdatesAsync();
        if (_autoConnect != 0)
        {
            _tabs.SelectedIndex = 0;
            _client.Connect(_autoConnect);
        }
    }

    private void ToggleConnect()
    {
        if (_client.Current != ClientService.State.Idle)
        {
            _client.Disconnect();
            UpdateClientStatus();
            return;
        }
        if (_friends.SelectedItems.Count == 0 || _friends.SelectedItems[0].Tag is not ulong id)
        {
            MessageBox.Show(this, "Выберите друга в списке.", "SteamVPN");
            return;
        }
        if (!File.Exists(SingBox.ExePath))
        {
            MessageBox.Show(this, "Не найден sing-box\\sing-box.exe рядом с программой.", "SteamVPN", MessageBoxButtons.OK, MessageBoxIcon.Error);
            return;
        }
        if (!SingBox.IsAdmin)
        {
            var r = MessageBox.Show(this,
                "Чтобы весь интернет компьютера шёл через друга, Windows нужно создать виртуальный сетевой адаптер — " +
                "для этого нужны права администратора.\n\nПерезапустить SteamVPN с правами администратора и подключиться?",
                "SteamVPN", MessageBoxButtons.YesNo, MessageBoxIcon.Question);
            if (r != DialogResult.Yes) return;
            _settings.LastHost = id;
            _settings.Save();
            if (Program.RestartAsAdmin($"--connect {id}")) ExitApp();
            return;
        }
        _settings.LastHost = id;
        _settings.Save();
        _client.Connect(id);
        UpdateClientStatus();
    }

    private void OnTimer()
    {
        _tick++;
        foreach (var line in AppLog.Drain())
        {
            if (_log.TextLength > 200_000) _log.Clear();
            _log.AppendText(line + Environment.NewLine);
        }

        _client.Tick();
        if (_tick % 7200 == 0) _ = CheckUpdatesAsync(); // раз в 2 часа
        if (_tick % 5 == 0)
        {
            RefreshFriends();
            _client.RefreshRoute();
            _host.RefreshRoutes();
        }

        var relay = _net.RelayStatus;
        _top.Text = $"Вы: {SteamClient.Name}    ·    Сеть ретрансляторов Steam: {(relay == "Current" ? "готова" : relay)}" +
                    (_host.Enabled ? $"    ·    Раздача: включена ({_host.Peers.Count} подключ.)" : "");
        UpdateClientStatus();
        UpdatePeers();
        var tip = "SteamVPN — " + TrayStatus();
        _tray.Text = tip.Length > 63 ? tip[..63] : tip;
    }

    private void UpdateClientStatus()
    {
        var name = _client.Current == ClientService.State.Idle ? "" : HostService.Name(_client.Host);
        string rates = "";
        if (_client.Traffic is { } t)
        {
            long up = t.Up, down = t.Down;
            rates = $"↓ {Fmt(down - _lastDown)}/с  ↑ {Fmt(up - _lastUp)}/с   (всего ↓ {Fmt(down)}  ↑ {Fmt(up)}, соединений: {_client.OpenStreams})";
            _lastUp = up;
            _lastDown = down;
        }
        else { _lastUp = _lastDown = 0; }

        _clientStatus.Text = _client.Current switch
        {
            ClientService.State.Connecting => $"Подключаемся к {name}…",
            ClientService.State.Connected => $"● Интернет идёт через {name}" + (_client.Route is { Length: > 0 } r && r != "…" ? $" · {r}" : "") +
                                              (_client.VpnRunning ? "" : " · адаптер не запущен") + "\n" + rates,
            ClientService.State.Reconnecting => $"Связь с {name} потеряна, переподключаемся… (интернет заблокирован, чтобы не светить ваш IP)",
            _ => string.IsNullOrEmpty(_client.LastError) ? "Не подключено — интернет идёт напрямую." : _client.LastError,
        };
        _connectBtn.Text = _client.Current == ClientService.State.Idle ? "Подключиться" : "Отключиться";
    }

    private void RefreshFriends()
    {
        List<Friend> friends;
        try { friends = SteamFriends.GetFriends().ToList(); }
        catch { return; }

        var rows = friends
            .Select(f =>
            {
                bool hosting = false;
                try { hosting = f.GetRichPresence("steamvpn") == "host"; } catch { }
                return (f, hosting);
            })
            .OrderByDescending(x => x.hosting).ThenByDescending(x => x.f.IsOnline).ThenBy(x => x.f.Name, StringComparer.CurrentCultureIgnoreCase)
            .ToList();

        // Подключиться
        ulong? sel = _friends.SelectedItems.Count > 0 ? _friends.SelectedItems[0].Tag as ulong? : null;
        sel ??= _settings.LastHost != 0 ? _settings.LastHost : null;
        _friends.BeginUpdate();
        _friends.Items.Clear();
        foreach (var (f, hosting) in rows)
        {
            var status = hosting ? "раздаёт интернет" : f.IsOnline ? "в сети" : "не в сети";
            var it = new ListViewItem([f.Name, status]) { Tag = f.Id.Value };
            if (hosting) it.Font = new Font(_friends.Font, FontStyle.Bold);
            else if (!f.IsOnline) it.ForeColor = SystemColors.GrayText;
            _friends.Items.Add(it);
            if (sel == f.Id.Value) it.Selected = true;
        }
        _friends.EndUpdate();

        // Раздавать: список разрешённых (только при изменении состава друзей)
        var ids = rows.Select(r => r.f.Id.Value).OrderBy(x => x).ToList();
        var have = _allowed.Items.Cast<ListViewItem>().Select(i => (ulong)i.Tag!).OrderBy(x => x).ToList();
        if (!ids.SequenceEqual(have))
        {
            _fillingAllowed = true;
            _allowed.BeginUpdate();
            _allowed.Items.Clear();
            foreach (var (f, _) in rows.OrderBy(r => r.f.Name, StringComparer.CurrentCultureIgnoreCase))
                _allowed.Items.Add(new ListViewItem(f.Name) { Tag = f.Id.Value, Checked = _settings.Allowed.Contains(f.Id.Value) });
            _allowed.EndUpdate();
            _fillingAllowed = false;
        }
    }

    private void UpdatePeers()
    {
        var peers = _host.Peers.ToList();
        if (_peers.Items.Count != peers.Count) { _peers.Items.Clear(); foreach (var _ in peers) _peers.Items.Add(new ListViewItem(["", "", "", "", ""])); }
        for (int i = 0; i < peers.Count; i++)
        {
            var (id, p) = peers[i];
            var it = _peers.Items[i];
            it.SubItems[0].Text = HostService.Name(new SteamId { Value = id });
            it.SubItems[1].Text = p.Route;
            it.SubItems[2].Text = Fmt(p.Session.Traffic.Down);
            it.SubItems[3].Text = Fmt(p.Session.Traffic.Up);
            it.SubItems[4].Text = p.Session.OpenStreams.ToString();
        }
    }

    private void ShowDetails()
    {
        var text = _client.Current != ClientService.State.Idle ? _client.Details
            : string.Join("\n\n", _host.Peers.Values.Select(p => HostService.Name(p.Link.Peer) + ":\n" + p.Details));
        MessageBox.Show(this, string.IsNullOrWhiteSpace(text) ? "Нет активных соединений." : text, "Подробности соединения Steam");
    }

    private static string Fmt(long b) => b switch
    {
        < 1024 => $"{b} Б",
        < 1024 * 1024 => $"{b / 1024.0:0.#} КБ",
        < 1024L * 1024 * 1024 => $"{b / 1048576.0:0.#} МБ",
        _ => $"{b / 1073741824.0:0.##} ГБ",
    };

    private static void OpenUrl(string url)
    {
        try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); } catch { }
    }

    private void BuildTray()
    {
        _tray.Icon = AppIcon.Get(16);
        _tray.Text = "SteamVPN";
        _tray.Visible = true;
        _tray.DoubleClick += (_, _) => ShowFromTray();
        _tray.BalloonTipClicked += (_, _) => ShowFromTray();

        var open = new ToolStripMenuItem("Открыть SteamVPN") { Font = new Font(_trayMenu.Font, FontStyle.Bold) };
        open.Click += (_, _) => ShowFromTray();
        _trayDisconnect.Click += (_, _) => { _client.Disconnect(); UpdateClientStatus(); };
        _trayShare.Checked = _settings.Sharing;
        _trayShare.CheckedChanged += (_, _) => { if (_shareChk.Checked != _trayShare.Checked) _shareChk.Checked = _trayShare.Checked; };
        _shareChk.CheckedChanged += (_, _) => { if (_trayShare.Checked != _shareChk.Checked) _trayShare.Checked = _shareChk.Checked; };
        _trayUpdate.Click += (_, _) => { if (_updater.ScheduleRestart()) ExitApp(); };
        var exit = new ToolStripMenuItem("Выход");
        exit.Click += (_, _) => ExitApp();
        _trayMenu.Items.AddRange([open, _trayStatus, new ToolStripSeparator(), _trayDisconnect, _trayShare,
            new ToolStripSeparator(), _trayUpdate, exit]);
        _trayMenu.Opening += (_, _) =>
        {
            _trayStatus.Text = TrayStatus();
            _trayDisconnect.Visible = _client.Current != ClientService.State.Idle;
        };
        _tray.ContextMenuStrip = _trayMenu;
    }

    private string TrayStatus() => _client.Current switch
    {
        ClientService.State.Connected => $"Интернет через {HostService.Name(_client.Host)}",
        ClientService.State.Connecting => $"Подключаемся к {HostService.Name(_client.Host)}…",
        ClientService.State.Reconnecting => "Связь потеряна, переподключаемся…",
        _ => _host.Enabled ? $"Раздаю интернет ({_host.Peers.Count} подключ.)" : "Не подключено",
    };

    /// <summary>Показать окно (из трея или при повторном запуске программы).</summary>
    public void ShowFromTray()
    {
        Show();
        if (WindowState == FormWindowState.Minimized) WindowState = FormWindowState.Normal;
        Activate();
        BringToFront();
    }

    /// <summary>Настоящий выход (а не сворачивание в трей).</summary>
    private void ExitApp()
    {
        _exiting = true;
        Close();
    }

    private async Task CheckUpdatesAsync()
    {
        var v = await _updater.CheckAndDownloadAsync();
        if (v == null || v == _announcedUpdate || IsDisposed) return;
        _announcedUpdate = v;
        _trayUpdate.Text = $"Обновить до v{v} и перезапустить";
        _trayUpdate.Visible = true;
        AppLog.Write($"Скачана новая версия v{v}. Она поставится при следующем запуске, или выберите «Обновить» в меню значка в трее.");
        _tray.ShowBalloonTip(8000, "SteamVPN", $"Готово обновление до v{v}. Оно установится при следующем запуске, или выберите «Обновить» в меню значка.", ToolTipIcon.Info);
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        // Крестик сворачивает в трей: раздача и подключение продолжают работать
        if (!_exiting && e.CloseReason == CloseReason.UserClosing)
        {
            e.Cancel = true;
            Hide();
            if (!_trayHintShown)
            {
                _trayHintShown = true;
                _tray.ShowBalloonTip(4000, "SteamVPN работает в трее", "Раздача и подключение продолжают работать. Выход — правый клик по значку.", ToolTipIcon.Info);
            }
            return;
        }
        _tray.Visible = false;
        _tray.Dispose();
        _timer.Stop();
        _client.Dispose();
        _host.Stop();
        _net.Dispose();
        base.OnFormClosing(e);
    }
}
