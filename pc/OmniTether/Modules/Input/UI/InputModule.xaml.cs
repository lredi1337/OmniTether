using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using MouseTether.Server.Net;
using MouseTether.Server.Sys;

namespace MouseTether.Server.UI;

public partial class InputModule : UserControl, OmniTether.IModule
{
    readonly AppSettings _s;
    readonly InputServer _server;
    readonly OmniTether.ModuleTray _tray = new();
    readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(500) };
    readonly bool _startHidden;
    readonly Dictionary<uint, DeviceCard> _cards = new();
    bool _exiting, _inited, _cleaned;

    public InputModule(AppSettings s, bool startHidden)
    {
        _s = s;
        _startHidden = startHidden;
        InitializeComponent();
        _server = new InputServer(s);
        _server.Log += AppendLog;
        _server.Changed += () => Dispatcher.BeginInvoke(RefreshAll);
        _server.ApprovalHandler = AskApproval;

        long reported = 0, nextReport = 0;
        _timer.Tick += (_, _) =>
        {
            if (IsVisible) UpdateDevices();
            long errors = Input.WinInput.FailedEvents;
            if (errors == reported || Environment.TickCount64 < nextReport) return;
            AppendLog($"Windows не приняла события ввода ({errors - reported}). Проверьте активное окно и рабочий стол.");
            reported = errors;
            nextReport = Environment.TickCount64 + 10000;
        };
        TxtVersion.Text = "v" + (typeof(InputModule).Assembly.GetName().Version?.ToString(3) ?? "1.0");
    }

    /// <summary>Окно OmniTether, в котором показан модуль (для диалогов).</summary>
    Window? Host => Window.GetWindow(this) ?? OmniTether.OmniHost.Window;


    // ───────────── Жизненный цикл ─────────────

    public void Init()
    {
        if (_inited) return;
        _inited = true;
        LoadSettingsToUi();
        StartServer(quiet: _startHidden);
        RefreshAll();
        _timer.Start();
    }

    public void Shutdown()
    {
        if (_cleaned) return;
        _cleaned = true;
        _timer.Stop();
        _server.Dispose();
    }

    void Nav_Checked(object sender, RoutedEventArgs e)
    {
        if (PageHome == null) return;
        PageHome.Visibility = NavHome.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        PageSettings.Visibility = NavSettings.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        PageLog.Visibility = NavLog.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        if (NavLog.IsChecked == true) TbLog.ScrollToEnd();
        if (NavSettings.IsChecked == true) FillTrusted();
    }

    // ───────────── Сопряжение ─────────────

    Task<bool> AskApproval(ClientSession s) => Dispatcher.Invoke(() =>
    {
        var w = new PairWindow(s.DeviceName, s.Remote.Address.ToString(), s.PairCode ?? "", s.Closed);
        w.Show();
        System.Media.SystemSounds.Asterisk.Play();
        return w.Result;
    });

    // ───────────── Настройки ─────────────

    void LoadSettingsToUi()
    {
        ChkAutostart.IsChecked = _s.StartWithWindows;
        ChkTray.IsChecked = _s.MinimizeToTray;
        ChkAutoServer.IsChecked = _s.AutoStartServer;
        ChkApproval.IsChecked = _s.RequireApproval;
        TbPort.Text = _s.Port.ToString();
        FillTrusted();
    }

    void ChkAutostart_Click(object sender, RoutedEventArgs e)
    {
        _s.StartWithWindows = ChkAutostart.IsChecked == true;
        _s.Save();
        Autostart.Set(_s.StartWithWindows);
    }

    void ChkTray_Click(object sender, RoutedEventArgs e) { _s.MinimizeToTray = ChkTray.IsChecked == true; _s.Save(); }
    void ChkAutoServer_Click(object sender, RoutedEventArgs e) { _s.AutoStartServer = ChkAutoServer.IsChecked == true; _s.Save(); }

    void ChkApproval_Click(object sender, RoutedEventArgs e)
    {
        if (ChkApproval.IsChecked != true &&
            !Dialog.Ask(Host, "Без подтверждения любой телефон в вашей сети сможет управлять мышью и клавиатурой этого компьютера. Выключить?", "Выключить", "Отмена"))
        {
            ChkApproval.IsChecked = true;
            return;
        }
        _s.RequireApproval = ChkApproval.IsChecked == true;
        _s.Save();
    }

    void BtnNewKey_Click(object sender, RoutedEventArgs e)
    {
        _s.RevokePairKey();
        Dialog.Show(Host, "Ключ сменён. Старые QR-коды больше не подключают телефоны без подтверждения. Уже доверенные телефоны продолжат работать.");
    }

    void FillTrusted()
    {
        TrustedPanel.Children.Clear();
        var list = _s.TrustedSnapshot().OrderByDescending(t => t.LastSeen).ToList();
        TxtNoTrusted.Visibility = list.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        foreach (var t in list)
        {
            var row = new DockPanel { Margin = new Thickness(0, 0, 0, 8) };
            var forget = new Button { Content = "Забыть", Style = (Style)FindResource("Btn"), Padding = new Thickness(12, 6, 12, 6) };
            forget.Click += (_, _) =>
            {
                if (!Dialog.Ask(Host, $"Забыть «{t.Name}»? При следующем подключении придётся снова разрешить доступ.", "Забыть", "Отмена")) return;
                _s.Forget(t.Id);
                _server.Kick(t.Id);
                FillTrusted();
            };
            DockPanel.SetDock(forget, Dock.Right);
            row.Children.Add(forget);
            var info = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            info.Children.Add(new TextBlock { Text = t.Name, FontWeight = FontWeights.SemiBold });
            info.Children.Add(new TextBlock { Text = "последнее подключение: " + t.LastSeen.ToString("d MMMM, HH:mm", new System.Globalization.CultureInfo("ru-RU")), Style = (Style)FindResource("Dim") });
            row.Children.Add(info);
            TrustedPanel.Children.Add(row);
        }
    }

    void BtnApplyPort_Click(object sender, RoutedEventArgs e)
    {
        if (!int.TryParse(TbPort.Text, out int p) || p < 1024 || p > 65534)
        {
            Dialog.Show(Host, "Порт должен быть числом от 1024 до 65534.", DialogKind.Warning);
            TbPort.Text = _s.Port.ToString();
            return;
        }
        if (p == _s.Port) return;
        int oldPort = _s.Port;
        bool wasRunning = _server.Running;
        _s.Port = p;
        _s.DiscoveryPort = p + 1;
        if (wasRunning)
        {
            _server.Stop();
            try { _server.Start(); }
            catch (Exception ex)
            {
                // новый порт занят — возвращаем старый, чтобы программа не перестала запускаться
                _s.Port = oldPort; _s.DiscoveryPort = oldPort + 1;
                TbPort.Text = oldPort.ToString();
                StartServer(false);
                RefreshAll();
                Dialog.Show(Host, $"Порт {p} занят другой программой, оставлен {oldPort}.\n\n{ex.Message}", DialogKind.Warning);
                return;
            }
        }
        _s.Save();
        RefreshAll();
        Dialog.Show(Host, $"Порт изменён на {p}. В приложении на телефоне укажите тот же порт в настройках (или отсканируйте новый QR-код).");
    }

    void BtnClearLog_Click(object sender, RoutedEventArgs e) => TbLog.Clear();

    // ───────────── Действия ─────────────

    void BtnStartStop_Click(object sender, RoutedEventArgs e) => ToggleServer();

    void ToggleServer()
    {
        if (_server.Running) _server.Stop();
        else StartServer(false);
        RefreshAll();
    }

    void StartServer(bool quiet)
    {
        try { _server.Start(); }
        catch (Exception ex)
        {
            var msg = $"Не удалось запустить сервер на порту {_s.Port}. Возможно, порт занят другой программой — смените его в настройках.\n\n{ex.Message}";
            if (quiet) _tray.Balloon(msg, true);
            else Dialog.Show(Host, msg, DialogKind.Error);
        }
    }

    void BtnQr_Click(object sender, RoutedEventArgs e) => ShowQr();

    void ShowQr()
    {
        var addrs = NetUtil.LocalAddresses();
        if (addrs.Count == 0) { Dialog.Show(Host, "Не найдено ни одного сетевого адреса. Подключите компьютер к Wi-Fi или кабелем к роутеру.", DialogKind.Warning); return; }
        // каждый показ — новый одноразовый ключ: прежние (в том числе сфотографированные) QR-коды больше не действуют
        string key = _s.BeginPairing(TimeSpan.FromMinutes(10));
        var uris = addrs.Select(a => $"mousetether://{a}:{_s.Port}?k={key}").ToList();
        try { new QrWindow(uris) { Owner = Host }.ShowDialog(); }
        finally { _s.ShortenPairing(TimeSpan.FromMinutes(1)); } // окно закрыто — минута, чтобы телефон успел подключиться
    }

    void BtnFirewall_Click(object sender, RoutedEventArgs e) => FirewallDialog(true);

    async void FirewallDialog(bool manual)
    {
        _s.FirewallPrompted = true;
        _s.Save();
        // netsh и окно UAC — не в потоке интерфейса, иначе программа «не отвечает»
        if (!manual && await Task.Run(Firewall.RuleExists)) return;
        if (!Dialog.Ask(Host, "Разрешить MouseTether принимать подключения в брандмауэре Windows?\n\nПравило пропустит только устройства из вашей локальной сети (потребуются права администратора)."))
        {
            if (manual) Dialog.Show(Host, Firewall.ManualInstructions(_s.Port, _s.DiscoveryPort));
            return;
        }
        IsEnabled = false;
        bool ok;
        try { ok = await Task.Run(() => Firewall.AddRule() || Firewall.RuleExists()); }
        finally { IsEnabled = true; }
        Dialog.Show(Host, ok ? "Правило брандмауэра добавлено." : "Не удалось добавить правило автоматически.\n\n" + Firewall.ManualInstructions(_s.Port, _s.DiscoveryPort),
            ok ? DialogKind.Info : DialogKind.Warning);
    }

    void AppendLog(string line)
    {
        LogLine?.Invoke(line);
        Dispatcher.BeginInvoke(() =>
        {
            if (TbLog.Text.Length > 40000) TbLog.Text = TbLog.Text[^20000..];
            TbLog.AppendText(line + Environment.NewLine);
            if (PageLog.Visibility == Visibility.Visible) TbLog.ScrollToEnd();
        });
    }

    // ───────────── Статус ─────────────

    void RefreshAll()
    {
        bool run = _server.Running;
        var color = run ? (Color)FindResource("GreenColor") : (Color)FindResource("AccentColor");
        Dot.Fill = new SolidColorBrush(color);
        DotGlow.Fill = new SolidColorBrush(color);
        TxtStatus.Text = run ? "Сервер работает" : "Сервер остановлен";
        TxtStartStop.Text = run ? "Остановить" : "Запустить";
        IcoStartStop.Text = run ? "" : "";
        BtnStartStop.Style = (Style)FindResource(run ? "Btn" : "BtnPrimary");
        var ips = NetUtil.LocalAddresses();
        TxtAddr.Text = run ? string.Join("\n", ips.Take(3).Select(ip => $"{ip}:{_s.Port}")) : "Телефоны не смогут подключиться";
        UpdateDevices();
        if (PageSettings.Visibility == Visibility.Visible) FillTrusted();
        StateChanged?.Invoke();
    }

    void UpdateDevices()
    {
        var sessions = _server.Sessions.Where(s => s.Ready || s.Pending).ToArray();
        int n = sessions.Count(s => s.Ready);
        TxtHomeSub.Text = n == 0 ? "Телефоны пока не подключены" : $"Подключено телефонов: {n}";
        EmptyCard.Visibility = sessions.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        _tray.Update(_server.Running, n);

        foreach (var id in _cards.Keys.Where(k => sessions.All(s => s.Id != k)).ToList())
        {
            DevicesPanel.Children.Remove(_cards[id].Root);
            _cards.Remove(id);
        }
        foreach (var s in sessions)
        {
            if (!_cards.TryGetValue(s.Id, out var card))
            {
                card = new DeviceCard(this, s);
                _cards[s.Id] = card;
                DevicesPanel.Children.Add(card.Root);
            }
            card.Update();
        }
    }

    /// <summary>Карточка подключённого телефона.</summary>
    sealed class DeviceCard
    {
        public readonly Border Root;
        readonly ClientSession _s;
        readonly TextBlock _name = new() { FontSize = 15, FontWeight = FontWeights.SemiBold };
        readonly TextBlock _addr, _state, _transport, _since, _activity;
        readonly Border _dot;
        readonly Brush _green, _yellow, _dim;
        long _lastEvents, _lastTicks;

        public DeviceCard(InputModule w, ClientSession s)
        {
            _s = s;
            _dim = (Brush)w.FindResource("DimBrush");
            _green = (Brush)w.FindResource("GreenBrush");
            _yellow = (Brush)w.FindResource("YellowBrush");
            _addr = new TextBlock { Foreground = _dim, FontSize = 12, Margin = new Thickness(0, 2, 0, 0), FontFamily = new FontFamily("Cascadia Mono, Consolas") };
            _state = new TextBlock { FontSize = 11.5, FontWeight = FontWeights.SemiBold };
            _transport = new TextBlock { FontSize = 11.5, FontWeight = FontWeights.SemiBold, Foreground = _dim };
            _since = Metric(); _activity = Metric();
            _dot = new Border { Width = 8, Height = 8, CornerRadius = new CornerRadius(4), Margin = new Thickness(0, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center };

            var icon = new TextBlock { Text = "", FontFamily = (FontFamily)w.FindResource("Icons"), FontSize = 20, Foreground = (Brush)w.FindResource("AccentHoverBrush"),
                HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
            var iconBox = new Border { Width = 46, Height = 46, CornerRadius = new CornerRadius(12), Background = new SolidColorBrush(Color.FromRgb(0x2A, 0x1A, 0x1B)), Child = icon, VerticalAlignment = VerticalAlignment.Center };
            var title = new StackPanel { Margin = new Thickness(14, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
            title.Children.Add(_name);
            title.Children.Add(_addr);
            var chips = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 8, 0, 0) };
            chips.Children.Add(_dot);
            chips.Children.Add(_state);
            chips.Children.Add(new TextBlock { Text = "  ·  ", Foreground = _dim, FontSize = 11.5 });
            chips.Children.Add(_transport);
            title.Children.Add(chips);

            var metrics = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            metrics.Children.Add(MetricBox("ПОДКЛЮЧЁН", _since, _dim));
            metrics.Children.Add(MetricBox("СОБЫТИЙ/С", _activity, _dim));
            var kick = new Button { Content = "Отключить", Style = (Style)w.FindResource("Btn"), Margin = new Thickness(22, 0, 0, 0), Padding = new Thickness(12, 7, 12, 7), VerticalAlignment = VerticalAlignment.Center };
            kick.Click += (_, _) => _s.Kick();
            metrics.Children.Add(kick);

            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            grid.Children.Add(iconBox);
            Grid.SetColumn(title, 1); grid.Children.Add(title);
            Grid.SetColumn(metrics, 2); grid.Children.Add(metrics);

            Root = new Border { Style = (Style)w.FindResource("Card"), Padding = new Thickness(18, 16, 18, 16), Margin = new Thickness(0, 0, 0, 12), Child = grid };
        }

        static TextBlock Metric() => new() { FontSize = 15, FontWeight = FontWeights.SemiBold, FontFamily = new FontFamily("Segoe UI Variable Display, Segoe UI") };

        static FrameworkElement MetricBox(string label, TextBlock value, Brush dim)
        {
            var sp = new StackPanel { Margin = new Thickness(22, 0, 0, 0), MinWidth = 70 };
            sp.Children.Add(new TextBlock { Text = label, Foreground = dim, FontSize = 11 });
            sp.Children.Add(value);
            return sp;
        }

        public void Update()
        {
            _name.Text = _s.DeviceName;
            _addr.Text = _s.Remote.Address.ToString() + (string.IsNullOrEmpty(_s.AppVersion) ? "" : $"  ·  v{_s.AppVersion}");
            if (_s.Pending)
            {
                _state.Text = "ЖДЁТ РАЗРЕШЕНИЯ";
                _state.Foreground = _yellow; _dot.Background = _yellow;
            }
            else
            {
                bool active = _s.LastInputTicks != 0 && Environment.TickCount64 - _s.LastInputTicks < 3000;
                _state.Text = active ? "УПРАВЛЯЕТ" : "ПОДКЛЮЧЁН";
                _state.Foreground = active ? _green : _dim;
                _dot.Background = active ? _green : _dim;
            }
            _transport.Text = _s.Pending ? "" : _s.Transport == "" ? "НЕТ ДВИЖЕНИЯ" : "ДВИЖЕНИЕ ПО " + _s.Transport;
            var span = DateTime.Now - _s.ConnectedAt;
            _since.Text = span.TotalHours >= 1 ? $"{(int)span.TotalHours} ч {span.Minutes} мин" : span.TotalMinutes >= 1 ? $"{(int)span.TotalMinutes} мин" : $"{span.Seconds} с";
            long ev = _s.Events + _s.UdpPackets + _s.TcpPackets, now = Environment.TickCount64;
            if (_lastTicks == 0) { _lastTicks = now; _lastEvents = ev; _activity.Text = "0"; }
            else if (now - _lastTicks >= 400)
            {
                _activity.Text = ((ev - _lastEvents) * 1000 / (now - _lastTicks)).ToString();
                _lastEvents = ev; _lastTicks = now;
            }
        }
    }
}
