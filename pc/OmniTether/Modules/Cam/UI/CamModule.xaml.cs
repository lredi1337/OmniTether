using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using CamTether.Server.Net;
using CamTether.Server.Sys;
using CamTether.Server.Video;

namespace CamTether.Server.UI;

public partial class CamModule : UserControl, OmniTether.IModule
{
    readonly AppSettings _s;
    readonly CamServer _server;
    readonly OmniTether.ModuleTray _tray = new();
    readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(500) };
    readonly DispatcherTimer _previewTimer = new() { Interval = TimeSpan.FromMilliseconds(66) };
    readonly bool _startHidden;
    readonly Dictionary<uint, DeviceCard> _cards = new();
    bool _exiting, _inited, _cleaned, _camBusy;
    WriteableBitmap? _bmp;
    long _previewFrame = -1;

    public CamModule(AppSettings s, bool startHidden)
    {
        _s = s;
        _startHidden = startHidden;
        InitializeComponent();
        _server = new CamServer(s);
        _server.Log += AppendLog;
        _server.Changed += () => Dispatcher.BeginInvoke(RefreshAll);
        _server.ApprovalHandler = AskApproval;

        _timer.Tick += (_, _) =>
        {
            // окно с превью открыто — видео нужно, даже если камеру не открыла ни одна программа
            _server.PreviewWanted = IsVisible && Host?.WindowState != WindowState.Minimized && PageHome.Visibility == Visibility.Visible;
            UpdateDevices(); UpdateToolbar();
        };
        _previewTimer.Tick += (_, _) => UpdatePreview();
        TxtVersion.Text = "v" + (typeof(CamModule).Assembly.GetName().Version?.ToString(3) ?? "1.0");
        IsVisibleChanged += (_, _) =>
        {
            if (IsVisible && !_cleaned)
            {
                _previewTimer.Start();
                if (_inited) { RefreshAll(); _timer.Start(); }
                return;
            }
            // страницы не видно: предпросмотр не держит камеру телефона включённой, а его картинка — память
            _previewTimer.Stop();
            _timer.Stop();
            _server.PreviewWanted = false;
            Preview.Source = _bmp = null;
            _previewFrame = -1;
        };
    }

    /// <summary>Окно OmniTether, в котором показан модуль (для диалогов).</summary>
    Window? Host => Window.GetWindow(this) ?? OmniTether.OmniHost.Window;


    // ───────────── Жизненный цикл ─────────────

    public void Init()
    {
        if (_inited) return;
        _inited = true;
        LoadSettingsToUi();
        if (!VirtualCam.Output.Open())
        {
            AppendLog($"[{DateTime.Now:HH:mm:ss}] Камера не работает: {VirtualCam.Output.Problem}");
            OmniTether.OmniHost.Balloon?.Invoke("Камера не работает: " + VirtualCam.Output.Problem, true);
        }
        EnsureCamera();
        StartServer(quiet: _startHidden);
        RefreshAll();
        if (IsVisible) _timer.Start();
    }

    public void Shutdown()
    {
        if (_cleaned) return;
        _cleaned = true;
        _timer.Stop();
        _previewTimer.Stop();
        _server.Dispose();
        VirtualCam.Output.Dispose();
    }

    void Nav_Checked(object sender, RoutedEventArgs e)
    {
        if (PageHome == null) return;
        PageHome.Visibility = NavHome.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        PageSettings.Visibility = NavSettings.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        PageLog.Visibility = NavLog.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        if (NavLog.IsChecked == true) TbLog.ScrollToEnd();
        if (NavSettings.IsChecked == true) { FillTrusted(); UpdateCamState(); }
    }

    // ───────────── Виртуальная камера ─────────────

    /// <summary>Поставить или обновить камеру при запуске (без прав администратора). Не трогаем, если пользователь её удалил.</summary>
    async void EnsureCamera()
    {
        try { if (_s.CameraRemoved || VirtualCam.IsCurrent) { UpdateCamState(); return; } }
        catch (Exception ex) { AppendLog($"[{DateTime.Now:HH:mm:ss}] Не удалось распаковать виртуальную камеру: {ex.Message}"); UpdateCamState(); return; }
        bool update = VirtualCam.IsInstalled;
        _camBusy = true;
        UpdateCamState();
        var err = await Task.Run(VirtualCam.Install);
        _camBusy = false;
        AppendLog($"[{DateTime.Now:HH:mm:ss}] " + (err == null
            ? (update ? "Виртуальная камера обновлена" : "Виртуальная камера «CamTether» установлена")
            : "Не удалось установить виртуальную камеру: " + err));
        UpdateCamState();
    }

    async void BtnInstallCam_Click(object sender, RoutedEventArgs e)
    {
        if (_camBusy) return;
        _camBusy = true;
        UpdateCamState();
        var err = await Task.Run(VirtualCam.Install);
        _camBusy = false;
        _s.CameraRemoved = false;
        _s.Save();
        UpdateCamState();
        if (err != null) Dialog.Show(Host, "Не удалось установить виртуальную камеру.\n\n" + err, DialogKind.Error);
        else Dialog.Show(Host, "Камера «CamTether» установлена. Если Zoom, Discord или браузер уже открыты — перезапустите их, чтобы они увидели новую камеру.");
    }

    async void BtnRemoveCam_Click(object sender, RoutedEventArgs e)
    {
        if (_camBusy) return;
        if (!Dialog.Ask(Host, "Удалить виртуальную камеру «CamTether»? Программы перестанут её видеть. Вернуть её можно здесь же кнопкой «Установить».", "Удалить", "Отмена")) return;
        _camBusy = true;
        UpdateCamState();
        TxtCamState.Text = "Удаляем…";
        var err = await Task.Run(VirtualCam.Uninstall);
        _camBusy = false;
        _s.CameraRemoved = true;
        _s.Save();
        UpdateCamState();
        if (err != null) Dialog.Show(Host, "Не удалось удалить камеру полностью.\n\n" + err, DialogKind.Warning);
    }

    void UpdateCamState()
    {
        bool installed = VirtualCam.IsInstalled;
        TxtCamState.Text = _camBusy ? "Устанавливаем…" : installed ? "Установлена" : "Не установлена";
        TxtCamState.Foreground = (Brush)FindResource(installed && !_camBusy ? "GreenBrush" : "YellowBrush");
        BtnCamInstall.Content = installed ? "Переустановить" : "Установить";
        BtnCamInstall.IsEnabled = BtnCamRemove.IsEnabled = !_camBusy;
        BtnCamRemove.Visibility = installed ? Visibility.Visible : Visibility.Collapsed;
        CamWarn.Visibility = !installed && !_camBusy ? Visibility.Visible : Visibility.Collapsed;
    }

    // ───────────── Предпросмотр и кнопки камеры ─────────────

    ClientSession? ActiveSession => _server.Sessions.FirstOrDefault(x => x.Id == _server.ActiveId && x.Ready);

    unsafe void UpdatePreview()
    {
        if (PageHome.Visibility != Visibility.Visible || Host?.WindowState == WindowState.Minimized) return;
        var s = ActiveSession;
        var v = s?.Video;
        bool live = s != null && s.Streaming && v != null && v.FrameCount > 0 && Environment.TickCount64 - v.LastFrameTicks < 2000;
        if (!live || v == null)
        {
            if (Preview.Source != null) { Preview.Source = null; _previewFrame = -1; }
            PreviewEmpty.Visibility = Visibility.Visible;
            LiveBadge.Visibility = Visibility.Collapsed;
            TxtPreviewEmpty.Text = s == null ? "Здесь будет видео с телефона"
                : s.Streaming && s.Standby ? "Включаем камеру телефона…"
                : s.Streaming ? "Ждём первый кадр…"
                : s.StreamError is { } why ? $"{s.DeviceName}: {why}"
                : $"{s.DeviceName}: камера на паузе (приложение свёрнуто или экран погас)";
            TxtPreviewInfo.Text = "";
            PreviewInfo.Visibility = Visibility.Collapsed;
            return;
        }
        PreviewEmpty.Visibility = Visibility.Collapsed;
        LiveBadge.Visibility = v.Active ? Visibility.Visible : Visibility.Collapsed;
        long fn = v.FrameCount;
        if (fn == _previewFrame && _bmp != null) return;
        _previewFrame = fn;
        var (uw, uh) = v.UprightSize;
        if (uw <= 0 || uh <= 0) return;
        // предпросмотр в половине Full HD хватает и не грузит процессор
        int pw = Math.Min(uw, 960), ph = (int)Math.Round((double)pw * uh / uw);
        if (ph > 720) { ph = 720; pw = (int)Math.Round((double)ph * uw / uh); }
        pw &= ~1; ph &= ~1;
        if (_bmp == null || _bmp.PixelWidth != pw || _bmp.PixelHeight != ph)
        {
            _bmp = new WriteableBitmap(pw, ph, 96, 96, PixelFormats.Bgr32, null);
            Preview.Source = _bmp;
        }
        _bmp.Lock();
        try
        {
            if (v.RenderPreview((byte*)_bmp.BackBuffer, pw, ph, _bmp.BackBufferStride))
                _bmp.AddDirtyRect(new Int32Rect(0, 0, pw, ph));
        }
        finally { _bmp.Unlock(); }
        if (Preview.Source != _bmp) Preview.Source = _bmp;
        TxtPreviewInfo.Text = $"{v.Width}×{v.Height}  {v.Fps:0} к/с  {v.Kbps / 1000:0.0} Мбит/с";
        PreviewInfo.Visibility = Visibility.Visible;
    }

    void UpdateToolbar()
    {
        TxtRotate.Text = _s.UserRotation == 0 ? "Повернуть" : $"Повернуть ({_s.UserRotation}°)";
        TxtMirror.Text = _s.Mirror ? "Зеркало: вкл" : "Зеркало";
        var s = ActiveSession;
        BtnSwitchCam.IsEnabled = s != null && s.Streaming && s.HasFront;
        BtnTorch.IsEnabled = s != null && s.Streaming && s.HasTorch && s.Camera != "front";
        TxtTorch.Text = s?.Torch == true ? "Фонарик: вкл" : "Фонарик";
    }

    void BtnRotate_Click(object sender, RoutedEventArgs e)
    {
        _s.UserRotation = (_s.UserRotation + 90) % 360;
        _s.Save();
        _previewFrame = -1;
        UpdateToolbar();
    }

    void BtnMirror_Click(object sender, RoutedEventArgs e)
    {
        _s.Mirror = !_s.Mirror;
        _s.Save();
        _previewFrame = -1;
        UpdateToolbar();
    }

    void BtnSwitchCam_Click(object sender, RoutedEventArgs e) => ActiveSession?.SwitchCamera();
    void BtnTorch_Click(object sender, RoutedEventArgs e) { var s = ActiveSession; s?.SetTorch(!s.Torch); }

    // ───────────── Сопряжение ─────────────

    Task<bool> AskApproval(ClientSession s) => Dispatcher.Invoke(() =>
    {
        // телефон с таким id уже доверенный: id передаётся открыто, его мог подделать чужой телефон
        var known = _s.TrustedSnapshot().FirstOrDefault(t => t.Id == s.DeviceId);
        var w = new PairWindow(s.DeviceName, s.Remote.Address.ToString(), s.PairCode ?? "", s.Closed, known?.Name);
        w.Show();
        System.Media.SystemSounds.Asterisk.Play();
        return w.Result;
    });

    // ───────────── Настройки ─────────────

    void LoadSettingsToUi()
    {
        ChkAutostart.IsChecked = _s.StartWithWindows;
        ChkTray.IsChecked = _s.MinimizeToTray;
        ChkStandby.IsChecked = _s.PhoneStandby;
        ChkAutoServer.IsChecked = _s.AutoStartServer;
        ChkApproval.IsChecked = _s.RequireApproval;
        TbPort.Text = _s.Port.ToString();
        FillTrusted();
        UpdateToolbar();
    }

    void ChkAutostart_Click(object sender, RoutedEventArgs e)
    {
        _s.StartWithWindows = ChkAutostart.IsChecked == true;
        _s.Save();
        Autostart.Set(_s.StartWithWindows);
    }

    void ChkTray_Click(object sender, RoutedEventArgs e) { _s.MinimizeToTray = ChkTray.IsChecked == true; _s.Save(); }
    void ChkStandby_Click(object sender, RoutedEventArgs e) { _s.PhoneStandby = ChkStandby.IsChecked == true; _s.Save(); }
    void ChkAutoServer_Click(object sender, RoutedEventArgs e) { _s.AutoStartServer = ChkAutoServer.IsChecked == true; _s.Save(); }

    void ChkApproval_Click(object sender, RoutedEventArgs e)
    {
        if (ChkApproval.IsChecked != true &&
            !Dialog.Ask(Host, "Без подтверждения любой телефон в вашей сети сможет подключиться и показывать видео через вашу веб-камеру. Выключить?", "Выключить", "Отмена"))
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
        _s.Save();
        Dialog.Show(Host, "Ключ сменён. Показанные раньше QR-коды больше не подключают телефоны без подтверждения (каждый QR-код и так " +
            "одноразовый и действует 10 минут). Уже доверенные телефоны продолжат работать.");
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
        var uris = addrs.Select(a => $"camtether://{a}:{_s.Port}?k={key}").ToList();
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
        if (!Dialog.Ask(Host, "Разрешить CamTether принимать подключения в брандмауэре Windows?\n\nПравило пропустит только устройства из вашей локальной сети (потребуются права администратора)."))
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
        IcoStartStop.Text = run ? "" : "";
        BtnStartStop.Style = (Style)FindResource(run ? "Btn" : "BtnPrimary");
        var ips = NetUtil.LocalAddresses();
        TxtAddr.Text = run ? string.Join("\n", ips.Take(3).Select(ip => $"{ip}:{_s.Port}")) : "Телефоны не смогут подключиться";
        UpdateDevices();
        UpdateToolbar();
        if (PageSettings.Visibility == Visibility.Visible) FillTrusted();
        StateChanged?.Invoke();
    }

    void UpdateDevices()
    {
        var sessions = _server.Sessions.Where(s => s.Ready || s.Pending).ToArray();
        int n = sessions.Count(s => s.Ready);
        var active = ActiveSession;
        TxtHomeSub.Text = n == 0 ? "Телефоны пока не подключены"
            : active is { Streaming: true } ? $"Камера «CamTether» показывает {active.DeviceName}"
            : $"Подключено телефонов: {n}";
        EmptyCard.Visibility = sessions.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        _tray.Update(_server.Running, active is { Streaming: true } ? 1 : 0);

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
            card.Update(s.Id == _server.ActiveId, sessions.Count(x => x.Ready) > 1);
        }
    }

    /// <summary>Карточка подключённого телефона.</summary>
    sealed class DeviceCard
    {
        public readonly Border Root;
        readonly ClientSession _s;
        readonly TextBlock _name = new() { FontSize = 15, FontWeight = FontWeights.SemiBold };
        readonly TextBlock _addr, _state, _cam, _res, _fps, _rate, _ping;
        readonly Border _dot;
        readonly Button _use;
        readonly Brush _green, _yellow, _dim, _red;

        public DeviceCard(CamModule w, ClientSession s)
        {
            _s = s;
            _dim = (Brush)w.FindResource("DimBrush");
            _green = (Brush)w.FindResource("GreenBrush");
            _yellow = (Brush)w.FindResource("YellowBrush");
            _red = (Brush)w.FindResource("AccentHoverBrush");
            _addr = new TextBlock { Foreground = _dim, FontSize = 12, Margin = new Thickness(0, 2, 0, 0), FontFamily = new FontFamily("Cascadia Mono, Consolas"), TextTrimming = TextTrimming.CharacterEllipsis };
            _name.TextTrimming = TextTrimming.CharacterEllipsis;
            _state = new TextBlock { FontSize = 11.5, FontWeight = FontWeights.SemiBold };
            _cam = new TextBlock { FontSize = 11.5, FontWeight = FontWeights.SemiBold, Foreground = _dim, TextTrimming = TextTrimming.CharacterEllipsis };
            _res = Metric(); _fps = Metric(); _rate = Metric(); _ping = Metric();
            _dot = new Border { Width = 8, Height = 8, CornerRadius = new CornerRadius(4), Margin = new Thickness(0, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center };

            var icon = new TextBlock { Text = "\uE8EA", FontFamily = (FontFamily)w.FindResource("Icons"), FontSize = 20, Foreground = (Brush)w.FindResource("AccentHoverBrush"),
                HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
            var iconBox = new Border { Width = 46, Height = 46, CornerRadius = new CornerRadius(12), Background = new SolidColorBrush(Color.FromRgb(0x2A, 0x1A, 0x1B)), Child = icon, VerticalAlignment = VerticalAlignment.Top };
            var title = new StackPanel { Margin = new Thickness(14, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
            title.Children.Add(_name);
            title.Children.Add(_addr);
            // строка состояния — под заголовком и показателями, на всю ширину
            var chips = new DockPanel { Margin = new Thickness(14, 10, 0, 0), LastChildFill = true };
            chips.Children.Add(_dot);
            chips.Children.Add(_state);
            chips.Children.Add(new TextBlock { Text = "  ·  ", Foreground = _dim, FontSize = 11.5 });
            chips.Children.Add(_cam);

            var metrics = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            metrics.Children.Add(MetricBox("КАДР", _res, _dim));
            metrics.Children.Add(MetricBox("К/С", _fps, _dim));
            metrics.Children.Add(MetricBox("МБИТ/С", _rate, _dim));
            metrics.Children.Add(MetricBox("ПИНГ", _ping, _dim));
            var buttons = new StackPanel { Margin = new Thickness(22, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
            _use = new Button { Content = "Сделать камерой", Style = (Style)w.FindResource("BtnPrimary"), Padding = new Thickness(12, 7, 12, 7), Margin = new Thickness(0, 0, 0, 6) };
            _use.Click += (_, _) => w._server.SetActive(_s);
            var kick = new Button { Content = "Отключить", Style = (Style)w.FindResource("Btn"), Padding = new Thickness(12, 7, 12, 7) };
            kick.Click += (_, _) => _s.Kick();
            buttons.Children.Add(_use);
            buttons.Children.Add(kick);
            metrics.Children.Add(buttons);

            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            Grid.SetRowSpan(iconBox, 2); grid.Children.Add(iconBox);
            Grid.SetColumn(title, 1); grid.Children.Add(title);
            Grid.SetColumn(metrics, 2); grid.Children.Add(metrics);
            Grid.SetColumn(chips, 1); Grid.SetColumnSpan(chips, 2); Grid.SetRow(chips, 1); grid.Children.Add(chips);

            Root = new Border { Style = (Style)w.FindResource("Card"), Padding = new Thickness(18, 16, 18, 16), Margin = new Thickness(0, 0, 0, 12), Child = grid };
        }

        static TextBlock Metric() => new() { FontSize = 15, FontWeight = FontWeights.SemiBold, FontFamily = new FontFamily("Segoe UI Variable Display, Segoe UI") };

        static FrameworkElement MetricBox(string label, TextBlock value, Brush dim)
        {
            var sp = new StackPanel { Margin = new Thickness(16, 0, 0, 0), MinWidth = 52 };
            sp.Children.Add(new TextBlock { Text = label, Foreground = dim, FontSize = 11 });
            sp.Children.Add(value);
            return sp;
        }

        public void Update(bool active, bool several)
        {
            _name.Text = _s.DeviceName;
            _addr.Text = _s.Remote.Address + (string.IsNullOrEmpty(_s.AppVersion) ? "" : $"  ·  v{_s.AppVersion}");
            var v = _s.Video;
            bool live = _s.Streaming && Environment.TickCount64 - v.LastFrameTicks < 2000;
            if (_s.Pending)
            {
                _state.Text = "ЖДЁТ РАЗРЕШЕНИЯ";
                _state.Foreground = _yellow; _dot.Background = _yellow;
            }
            else if (live && active)
            {
                _state.Text = "В ЭФИРЕ";
                _state.Foreground = _red; _dot.Background = _red;
            }
            else if (live)
            {
                _state.Text = "СНИМАЕТ";
                _state.Foreground = _green; _dot.Background = _green;
            }
            else if (_s.Streaming && _s.Standby)
            {
                _state.Text = "ЖДЁТ: КАМЕРУ НИКТО НЕ ОТКРЫЛ";
                _state.Foreground = _dim; _dot.Background = _green;
            }
            else
            {
                _state.Text = _s.Streaming ? "ЖДЁМ КАДРЫ" : "ПАУЗА";
                _state.Foreground = _dim; _dot.Background = _dim;
            }
            _cam.Text = _s.Pending ? "" : (_s.Camera == "front" ? "ФРОНТАЛЬНАЯ КАМЕРА" : "ОСНОВНАЯ КАМЕРА")
                + (_s.Battery >= 0 ? $"  ·  ЗАРЯД {_s.Battery}%" : "");
            _res.Text = live && v.Width > 0 ? $"{v.Width}×{v.Height}" : "—";
            _fps.Text = live ? $"{v.Fps:0}" : "—";
            _rate.Text = live ? $"{v.Kbps / 1000:0.0}" : "—";
            _ping.Text = _s.RttMs >= 0 ? $"{_s.RttMs} мс" : "—";
            _use.Visibility = several && !active && _s.Streaming ? Visibility.Visible : Visibility.Collapsed;
        }
    }
}
