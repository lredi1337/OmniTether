using System.ComponentModel;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using SoundTether.Server.Audio;
using SoundTether.Server.Net;
using SoundTether.Server.Protocol;
using SoundTether.Server.Sys;

namespace SoundTether.Server.UI;

public partial class SoundModule : UserControl, OmniTether.IModule
{
    readonly AppSettings _s;
    readonly AudioServer _server;
    readonly OmniTether.ModuleTray _tray = new();
    readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(100) };
    readonly DispatcherTimer _adbTimer = new() { Interval = TimeSpan.FromSeconds(3) };
    readonly bool _startHidden;
    readonly HashSet<string> _adbDone = new();
    readonly Dictionary<uint, DeviceCard> _cards = new();
    bool _exiting, _loadingUi, _inited, _cleaned, _adbBusy;
    int _tick;

    public SoundModule(AppSettings s, bool startHidden)
    {
        _s = s;
        _startHidden = startHidden;
        _loadingUi = true;
        InitializeComponent();
        _loadingUi = false;
        _server = new AudioServer(s);
        _server.Log += AppendLog;
        _server.Changed += () => Dispatcher.BeginInvoke(RefreshAll);
        _server.Watcher.DevicesChanged += () => Dispatcher.BeginInvoke(FillDevices);
        _server.ApprovalRequested += r => Dispatcher.BeginInvoke(() => ShowApproval(r));

        _timer.Tick += (_, _) => Tick();
        // уровни и карточки нужны только на экране: свёрнутая программа не тратит на них процессор
        IsVisibleChanged += (_, _) =>
        {
            if (!IsVisible || !_inited || _cleaned) { _timer.Stop(); return; }
            RefreshAll();
            _timer.Start();
        };
        _adbTimer.Tick += (_, _) => AutoAdbTick();
        ApplyTexts();
    }

    /// <summary>Окно OmniTether, в котором показан модуль (для диалогов).</summary>
    Window? Host => Window.GetWindow(this) ?? OmniTether.OmniHost.Window;


    // ───────────── Тексты ─────────────

    void ApplyTexts()
    {
        TxtTagline.Text = L.T("tagline");
        TxtActions.Text = L.T("actions").ToUpperInvariant();
        TxtUsb.Text = L.T("btn.usb");
        TxtQr.Text = L.T("btn.qr");
        TxtFirewall.Text = L.T("btn.firewall.short");
        TxtVersion.Text = "v" + (typeof(SoundModule).Assembly.GetName().Version?.ToString(3) ?? "1.0");
        TxtNavHome.Text = L.T("nav.home");
        TxtNavSettings.Text = L.T("nav.settings");
        TxtNavLog.Text = L.T("nav.log");

        TxtHomeTitle.Text = "Звук";
        TxtEmptyTitle.Text = L.T("empty.title");
        TxtEmptyHint.Text = L.T("empty.hint");
        TxtSpkTitle.Text = L.T("card.speaker");
        TxtSpkSub.Text = L.T("card.speaker.sub");
        TxtSource.Text = L.T("lbl.source");
        TxtSwitch.Text = L.T("chk.switchdefault");
        TxtMute.Text = L.T("chk.mutepc");
        TxtLvlSpk.Text = L.T("lbl.level");
        TxtMicTitle.Text = L.T("card.mic");
        TxtMicSub.Text = L.T("card.mic.sub");
        TxtMicOut.Text = L.T("lbl.micout");
        TxtCable.Text = L.T("vbcable.short");
        BtnCable.Content = L.T("vbcable.btn");
        TxtBuffer.Text = L.T("lbl.buffer");
        TxtGain.Text = L.T("lbl.gain");
        TxtLvlMic.Text = L.T("lbl.level");

        TxtSetTitle.Text = L.T("nav.settings");
        TxtSetGeneral.Text = L.T("set.general");
        TxtAutostart.Text = L.T("chk.autostart");
        TxtTray.Text = L.T("chk.tray");
        TxtAutoServer.Text = L.T("chk.autoserver");
        TxtLang.Text = L.T("lbl.lang");
        TxtSetNet.Text = "Старые приложения: порт (звук не шифруется)";
        TxtAutoAdb.Text = L.T("chk.autoadb");
        TxtPort.Text = L.T("lbl.port.long");
        TxtPortHint.Text = L.T("port.hint");
        BtnApplyPort.Content = L.T("btn.apply");
        TxtSetSec.Text = "Старые приложения: доступ";
        TxtAsk.Text = L.T("chk.ask");
        TxtTrustedHint.Text = L.T("trusted.hint");
        BtnForget.Content = L.T("btn.forget");
        UpdateTrusted();
        TxtLogTitle.Text = L.T("nav.log");
        BtnClearLog.Content = L.T("btn.clear");
        CbLang.ItemsSource = new[] { "Русский", "English" };
    }

    // ───────────── Жизненный цикл ─────────────

    /// <summary>Инициализация. При запуске с --minimized вызывается без показа окна.</summary>
    public void Init()
    {
        if (_inited) return;
        _inited = true;
        FillDevices();
        LoadSettingsToUi();
        StartServer(quiet: _startHidden);
        RefreshAll();
        if (IsVisible) _timer.Start();
    }

    /// <summary>Выход из программы или из Windows: вернуть звук и устройство вывода.</summary>
    public void Shutdown()
    {
        if (_cleaned) return;
        _cleaned = true;
        _timer.Stop();
        _adbTimer.Stop();
        _server.Dispose();
    }

    // ───────────── Навигация ─────────────

    void Nav_Checked(object sender, RoutedEventArgs e)
    {
        if (PageHome == null) return;
        PageHome.Visibility = NavHome.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        PageSettings.Visibility = NavSettings.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        PageLog.Visibility = NavLog.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        if (NavLog.IsChecked == true) TbLog.ScrollToEnd();
    }

    // ───────────── Устройства и настройки ─────────────

    sealed record DevItem(string? Id, string Name) { public override string ToString() => Name; }

    void FillDevices()
    {
        _loadingUi = true;
        try
        {
            var devs = Devices.RenderDevices();
            var loop = new List<DevItem> { new(null, L.T("dev.default")) };
            loop.AddRange(devs.Select(d => new DevItem(d.Id, d.Name)));
            CbLoop.ItemsSource = loop;
            CbLoop.SelectedItem = loop.FirstOrDefault(i => i.Id == _s.LoopbackDeviceId) ?? loop[0];

            var cable = Devices.FindVbCable();
            var mic = new List<DevItem> { new(null, L.T("dev.auto") + " — " + (cable?.Name ?? L.T("dev.default"))) };
            mic.AddRange(devs.Select(d => new DevItem(d.Id, d.Name)));
            CbMic.ItemsSource = mic;
            CbMic.SelectedItem = mic.FirstOrDefault(i => i.Id == _s.MicOutputDeviceId) ?? mic[0];
        }
        finally { _loadingUi = false; }
        CableBanner.Visibility = Devices.FindVbCable() == null ? Visibility.Visible : Visibility.Collapsed;
        UpdateSwitchUi();
    }

    void LoadSettingsToUi()
    {
        _loadingUi = true;
        try
        {
            ChkMute.IsChecked = _s.MutePcWhileStreaming;
            ChkSwitch.IsChecked = _s.SwitchDefaultWhileStreaming;
            SlBuffer.Value = Math.Clamp(_s.MicBufferMs / 10, 1, 30);
            SlGain.Value = Math.Clamp((int)_s.MicGainDb, -20, 30);
            ChkAutostart.IsChecked = _s.StartWithWindows;
            ChkTray.IsChecked = _s.MinimizeToTray;
            ChkAutoServer.IsChecked = _s.AutoStartServer;
            ChkAutoAdb.IsChecked = _s.AutoAdbReverse;
            ChkAsk.IsChecked = _s.AskNewDevices;
            TbPort.Text = _s.Port.ToString();
            CbLang.SelectedIndex = _s.Language == "en" ? 1 : 0;
        }
        finally { _loadingUi = false; }
        UpdateSliderLabels();
        UpdateSwitchUi();
    }

    void UpdateSliderLabels()
    {
        if (TxtBufferVal == null || TxtGainVal == null || SlBuffer == null || SlGain == null) return;
        TxtBufferVal.Text = $"{(int)SlBuffer.Value * 10} {L.T("ms")}";
        TxtGainVal.Text = $"{(int)SlGain.Value:+0;-0;0} {L.T("db")}";
    }

    /// <summary>Переключать вывод Windows можно только на конкретное устройство.</summary>
    void UpdateSwitchUi()
    {
        if (ChkSwitch == null || ChkMute == null || CbLoop == null) return;
        bool specific = (CbLoop.SelectedItem as DevItem)?.Id != null;
        ChkSwitch.IsEnabled = specific;
        ChkMute.IsEnabled = !(specific && ChkSwitch.IsChecked == true);
    }

    void CbLoop_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        UpdateSwitchUi();
        if (_loadingUi || CbLoop.SelectedItem is not DevItem d) return;
        _s.LoopbackDeviceId = d.Id; _s.Save();
        _server.ApplyAudioSettings(true, false);
    }

    void CbMic_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loadingUi || CbMic.SelectedItem is not DevItem d) return;
        _s.MicOutputDeviceId = d.Id; _s.Save();
        _server.ApplyAudioSettings(false, true);
    }

    void ChkSwitch_Click(object sender, RoutedEventArgs e)
    {
        UpdateSwitchUi();
        _s.SwitchDefaultWhileStreaming = ChkSwitch.IsChecked == true; _s.Save();
        _server.ApplyAudioSettings(true, false);
    }

    void ChkMute_Click(object sender, RoutedEventArgs e)
    {
        _s.MutePcWhileStreaming = ChkMute.IsChecked == true; _s.Save();
        _server.ApplyAudioSettings(false, false);
    }

    void SlBuffer_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        UpdateSliderLabels();
        if (_loadingUi) return;
        _s.MicBufferMs = (int)SlBuffer.Value * 10; _s.Save();
        _server.ApplyAudioSettings(false, false);
    }

    void SlGain_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        UpdateSliderLabels();
        if (_loadingUi) return;
        _s.MicGainDb = (int)SlGain.Value; _s.Save();
        _server.ApplyAudioSettings(false, false);
    }

    void ChkAutostart_Click(object sender, RoutedEventArgs e)
    {
        _s.StartWithWindows = ChkAutostart.IsChecked == true;
        Autostart.Set(_s.StartWithWindows); _s.Save();
    }

    void ChkAsk_Click(object sender, RoutedEventArgs e)
    {
        if (ChkAsk.IsChecked != true && !Dialog.Ask(Host, L.T("ask.off.confirm"))) { ChkAsk.IsChecked = true; return; }
        _s.AskNewDevices = ChkAsk.IsChecked == true; _s.Save();
    }

    void BtnForget_Click(object sender, RoutedEventArgs e)
    {
        if (_s.TrustedCount == 0 || !Dialog.Ask(Host, L.T("forget.confirm"))) return;
        _s.ForgetAllDevices();
        UpdateTrusted();
        AppendLog($"[{DateTime.Now:HH:mm:ss}] Список доверенных устройств очищен");
    }

    void UpdateTrusted()
    {
        TxtTrusted.Text = L.T("trusted.count").Replace("{n}", _s.TrustedCount.ToString());
        BtnForget.IsEnabled = _s.TrustedCount > 0;
    }

    void ShowApproval(ApprovalRequest r)
    {
        var w = new ApprovalWindow(r);
        w.Closed += (_, _) => UpdateTrusted();
        w.Show();
        w.Activate();
        if (Host?.IsVisible != true) _tray.Balloon(L.T("approve.balloon").Replace("{name}", r.DeviceName), false);
    }

    void ChkTray_Click(object sender, RoutedEventArgs e) { _s.MinimizeToTray = ChkTray.IsChecked == true; _s.Save(); }
    void ChkAutoServer_Click(object sender, RoutedEventArgs e) { _s.AutoStartServer = ChkAutoServer.IsChecked == true; _s.Save(); }

    void ChkAutoAdb_Click(object sender, RoutedEventArgs e)
    {
        _s.AutoAdbReverse = ChkAutoAdb.IsChecked == true; _s.Save();
        _adbDone.Clear();
        _adbTimer.IsEnabled = _s.AutoAdbReverse && _server.Running && OmniTether.OmniHost.LegacyPorts;
    }

    void CbLang_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loadingUi) return;
        _s.Language = CbLang.SelectedIndex == 1 ? "en" : "ru"; _s.Save();
        L.Language = _s.Language;
        ApplyTexts();
        _loadingUi = true; CbLang.SelectedIndex = _s.Language == "en" ? 1 : 0; _loadingUi = false;
        FillDevices();
        UpdateSliderLabels();
        _tray.ApplyTexts();
        RefreshAll();
    }

    void BtnApplyPort_Click(object sender, RoutedEventArgs e)
    {
        if (!int.TryParse(TbPort.Text, out int p) || p < 1024 || p > 65534)
        {
            Dialog.Show(Host, L.T("err.portrange"), DialogKind.Warning);
            TbPort.Text = _s.Port.ToString();
            return;
        }
        if (p == _s.Port) return;
        _s.Port = p;
        _s.DiscoveryPort = p + 1;
        _s.Save();
        if (_server.Running) { _server.Stop(); StartServer(false); }
        _adbDone.Clear();
        RefreshAll();
    }

    void BtnClearLog_Click(object sender, RoutedEventArgs e) => TbLog.Clear();
    void BtnCable_Click(object sender, RoutedEventArgs e) => OpenUrl("https://vb-audio.com/Cable/");

    // ───────────── Действия ─────────────

    void BtnStartStop_Click(object sender, RoutedEventArgs e) => ToggleServer();

    void ToggleServer()
    {
        if (_server.Running) { _server.Stop(); _adbTimer.Stop(); }
        else StartServer(false);
        RefreshAll();
    }

    void StartServer(bool quiet)
    {
        try
        {
            _server.Start();
            _adbTimer.IsEnabled = _s.AutoAdbReverse && OmniTether.OmniHost.LegacyPorts;
        }
        catch (Exception ex)
        {
            var msg = L.T("err.port").Replace("{port}", _s.Port.ToString()) + "\n\n" + ex.Message;
            if (quiet) _tray.Balloon(msg, true);
            else Dialog.Show(Host, msg, DialogKind.Error);
        }
    }

    void BtnUsb_Click(object sender, RoutedEventArgs e) => DoUsb(true);

    void DoUsb(bool interactive)
    {
        var adb = Adb.Find();
        if (adb == null)
        {
            if (interactive) Dialog.Show(Host, L.T("adb.notfound"), DialogKind.Warning);
            return;
        }
        int port = _s.Port;
        Cursor = System.Windows.Input.Cursors.Wait;
        Task.Run(() => Adb.ReverseAll(adb, port)).ContinueWith(t =>
        {
            Cursor = null;
            var (ok, report) = t.Result;
            AppendLog($"[{DateTime.Now:HH:mm:ss}] adb reverse tcp:{port}: {report.Replace(Environment.NewLine, "; ")}");
            if (interactive)
                Dialog.Show(Host, (ok > 0 ? L.T("adb.ok").Replace("{port}", port.ToString()) + "\n\n" : "") + report,
                    ok > 0 ? DialogKind.Info : DialogKind.Warning);
        }, TaskScheduler.FromCurrentSynchronizationContext());
    }

    void AutoAdbTick()
    {
        if (_adbBusy || !_s.AutoAdbReverse || !_server.Running) return;
        var adb = Adb.Find();
        if (adb == null) return;
        _adbBusy = true;
        int port = _s.Port;
        Task.Run(() =>
        {
            var devs = Adb.Devices(adb);
            var fresh = devs.Where(d => !_adbDone.Contains(d)).ToList();
            string? report = fresh.Count > 0 ? Adb.ReverseAll(adb, port, fresh).report : null;
            return (devs, fresh, report);
        }).ContinueWith(t =>
        {
            _adbBusy = false;
            if (t.IsFaulted) return;
            var (devs, fresh, report) = t.Result;
            _adbDone.IntersectWith(devs);
            foreach (var d in fresh) _adbDone.Add(d);
            if (report != null) AppendLog($"[{DateTime.Now:HH:mm:ss}] USB: adb reverse tcp:{port} → {report.Replace(Environment.NewLine, "; ")}");
        }, TaskScheduler.FromCurrentSynchronizationContext());
    }

    void BtnQr_Click(object sender, RoutedEventArgs e)
    {
        var uris = NetUtil.LocalAddresses().Select(a => $"soundtether://{a}:{_s.Port}").ToList();
        if (uris.Count == 0) { Dialog.Show(Host, L.T("qr.noip"), DialogKind.Warning); return; }
        new QrWindow(uris) { Owner = Host }.ShowDialog();
    }

    void BtnFirewall_Click(object sender, RoutedEventArgs e) => FirewallDialog(true);

    void FirewallDialog(bool manual)
    {
        bool asked = _s.FirewallPrompted, current = _s.FirewallRuleVersion >= Firewall.RuleVersion;
        _s.FirewallPrompted = true;
        _s.FirewallRuleVersion = Firewall.RuleVersion;
        _s.Save();
        bool exists = !manual && Firewall.RuleExists();
        // Правило уже новое — ничего не делаем. Правила нет, а пользователь раньше отказался — не спрашиваем снова.
        if (!manual && ((exists && current) || (!exists && asked))) return;
        // Правило создано прежней версией и действует и в общественных сетях — предлагаем заменить.
        if (!Dialog.Ask(Host, L.T(exists ? "fw.update" : "fw.ask")))
        {
            if (manual) Dialog.Show(Host, Firewall.ManualInstructions(_s.Port, _s.DiscoveryPort), DialogKind.Info);
            return;
        }
        bool ok = Firewall.AddRule() || Firewall.RuleExists();
        Dialog.Show(Host, ok ? L.T("fw.ok") : L.T("fw.fail") + "\n\n" + Firewall.ManualInstructions(_s.Port, _s.DiscoveryPort),
            ok ? DialogKind.Info : DialogKind.Warning);
    }

    static void OpenUrl(string url)
    {
        try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); } catch { }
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
        TxtStatus.Text = run ? L.T("st.running.short") : L.T("st.stopped.short");
        TxtStartStop.Text = run ? L.T("btn.stop") : L.T("btn.start");
        IcoStartStop.Text = run ? "" : "";
        BtnStartStop.Style = (Style)FindResource(run ? "Btn" : "BtnPrimary");
        var ips = NetUtil.LocalAddresses();
        TxtAddr.Text = run ? string.Join("\n", ips.Take(3).Select(ip => $"{ip}:{_s.Port}")) : L.T("st.offhint");
        _tray.SetRunning(run);
        UpdateDevices();
        StateChanged?.Invoke();
    }

    void Tick()
    {
        _tick++;
        var sessions = _server.Sessions;
        float spk = _server.LoopbackLevelDb;
        float mic = -100f;
        foreach (var s in sessions) if (s.Receiver != null) mic = Math.Max(mic, s.Receiver.LevelDb);
        bool spkActive = sessions.Any(s => s.Params?.IsSpeaker == true);
        bool micActive = sessions.Any(s => s.Params is { IsSpeaker: false });
        MeterSpk.Db = spkActive ? spk : -100f;
        MeterMic.Db = micActive ? mic : -100f;
        TxtLvlSpkDb.Text = spkActive && spk > -90 ? $"{spk:0} {L.T("db")}" : "—";
        TxtLvlMicDb.Text = micActive && mic > -90 ? $"{mic:0} {L.T("db")}" : "—";
        if (_tick % 5 == 0)
        {
            UpdateDevices();
            _tray.Update(_server.Running, sessions.Length, sessions.Any(s => s.Params != null));
        }
    }

    void UpdateDevices()
    {
        var sessions = _server.Sessions.Where(s => s.Ready).ToArray();
        int n = sessions.Length;
        TxtHomeSub.Text = n == 0 ? L.T("home.sub.none") : L.T("home.sub").Replace("{n}", n.ToString());
        EmptyCard.Visibility = n == 0 ? Visibility.Visible : Visibility.Collapsed;

        foreach (var id in _cards.Keys.Where(k => sessions.All(s => s.Id != k)).ToList())
        {
            DevicesPanel.Children.Remove(_cards[id].Root);
            _cards.Remove(id);
        }
        long now = Environment.TickCount64;
        foreach (var s in sessions)
        {
            if (!_cards.TryGetValue(s.Id, out var card))
            {
                card = new DeviceCard(this);
                _cards[s.Id] = card;
                DevicesPanel.Children.Add(card.Root);
            }
            card.Update(s, now);
        }
    }

    /// <summary>Карточка подключённого телефона.</summary>
    sealed class DeviceCard
    {
        public readonly Border Root;
        readonly TextBlock _name = new() { FontSize = 15, FontWeight = FontWeights.SemiBold };
        readonly TextBlock _addr;
        readonly Border _modeChip;
        readonly TextBlock _modeText = new() { FontSize = 11.5, FontWeight = FontWeights.SemiBold };
        readonly TextBlock _codec;
        readonly TextBlock _ping = Metric(), _buf = Metric(), _rate = Metric(), _lost = Metric();
        readonly TextBlock _icon;
        long _lastBytes, _lastTicks;
        double _kbps;

        static TextBlock Metric() => new() { FontSize = 15, FontWeight = FontWeights.SemiBold, FontFamily = new FontFamily("Segoe UI Variable Display, Segoe UI") };

        public DeviceCard(SoundModule w)
        {
            var dim = (Brush)w.FindResource("DimBrush");
            _addr = new TextBlock { Foreground = dim, FontSize = 12, Margin = new Thickness(0, 2, 0, 0), FontFamily = new FontFamily("Cascadia Mono, Consolas") };
            _codec = new TextBlock { Foreground = dim, FontSize = 12, VerticalAlignment = VerticalAlignment.Center };
            _icon = new TextBlock { FontFamily = (FontFamily)w.FindResource("Icons"), FontSize = 20, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
            _modeChip = new Border { Style = (Style)w.FindResource("Chip"), Child = _modeText, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 10, 0) };

            var iconBox = new Border { Width = 46, Height = 46, CornerRadius = new CornerRadius(12), Child = _icon, VerticalAlignment = VerticalAlignment.Center };
            var title = new StackPanel { Margin = new Thickness(14, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
            title.Children.Add(_name);
            title.Children.Add(_addr);
            var chips = new WrapPanel { Margin = new Thickness(0, 8, 0, 0) };
            chips.Children.Add(_modeChip);
            chips.Children.Add(_codec);
            title.Children.Add(chips);

            var metrics = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            metrics.Children.Add(MetricBox(L.T("m.ping"), _ping, dim));
            metrics.Children.Add(MetricBox(L.T("m.buffer"), _buf, dim));
            metrics.Children.Add(MetricBox(L.T("m.rate"), _rate, dim));
            metrics.Children.Add(MetricBox(L.T("m.lost"), _lost, dim));

            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            grid.Children.Add(iconBox);
            Grid.SetColumn(title, 1); grid.Children.Add(title);
            Grid.SetColumn(metrics, 2); grid.Children.Add(metrics);
            _iconBox = iconBox;

            Root = new Border { Style = (Style)w.FindResource("Card"), Padding = new Thickness(18, 16, 18, 16), Margin = new Thickness(0, 0, 0, 12), Child = grid };
            _accent = (Brush)w.FindResource("AccentHoverBrush");
            _green = (Brush)w.FindResource("GreenBrush");
            _dim = dim;
        }

        readonly Border _iconBox;
        readonly Brush _accent, _green, _dim;

        static FrameworkElement MetricBox(string label, TextBlock value, Brush dim)
        {
            var sp = new StackPanel { Margin = new Thickness(22, 0, 0, 0), MinWidth = 62 };
            sp.Children.Add(new TextBlock { Text = label, Foreground = dim, FontSize = 11 });
            sp.Children.Add(value);
            return sp;
        }

        public void Update(ClientSession s, long now)
        {
            var p = s.Params;
            _name.Text = s.DeviceName;
            _addr.Text = s.Remote.Address.ToString();

            string mode; Brush modeBrush; string glyph;
            if (p == null) { mode = L.T("mode.idle"); modeBrush = _dim; glyph = ""; }
            else if (p.IsSpeaker) { mode = L.T("mode.speaker"); modeBrush = _accent; glyph = ""; }
            else { mode = L.T("mode.mic"); modeBrush = _green; glyph = ""; }
            _modeText.Text = mode.ToUpperInvariant();
            _modeText.Foreground = modeBrush;
            _icon.Text = glyph;
            _icon.Foreground = modeBrush;
            _iconBox.Background = new SolidColorBrush(Color.FromArgb(34, ((SolidColorBrush)modeBrush).Color.R, ((SolidColorBrush)modeBrush).Color.G, ((SolidColorBrush)modeBrush).Color.B));
            _codec.Text = p == null ? "" :
                (p.Codec == Proto.CodecOpus ? $"Opus {p.Bitrate / 1000}k" : "PCM") + $" · {p.FrameMs} {L.T("ms")} · {(p.Channels == 2 ? L.T("stereo") : L.T("mono"))} · {p.Transport.ToUpperInvariant()}";

            long bytes = p == null ? 0 : p.IsSpeaker ? (s.Sender?.BytesSent ?? 0) : s.BytesIn;
            if (_lastTicks == 0 || bytes < _lastBytes) { _lastBytes = bytes; _lastTicks = now; }
            else if (now - _lastTicks >= 1000)
            {
                _kbps = (bytes - _lastBytes) * 8.0 / (now - _lastTicks);
                _lastBytes = bytes; _lastTicks = now;
            }
            int buf = p == null ? -1 : p.IsSpeaker ? s.RemoteBufferMs : (int)(s.Receiver?.BufferedMs ?? -1);
            long lost = p == null ? 0 : p.IsSpeaker ? s.RemoteLost : (s.Receiver?.Jitter.Lost ?? 0);

            _ping.Text = s.RttMs >= 0 ? $"{s.RttMs:0} {L.T("ms")}" : "—";
            _buf.Text = buf >= 0 ? $"{buf} {L.T("ms")}" : "—";
            _rate.Text = p == null ? "—" : $"{_kbps:0}";
            _lost.Text = p == null ? "—" : lost.ToString();
        }
    }
}

/// <summary>Тёмный заголовок окна (Windows 10 1809+/11) в цвет боковой панели.</summary>
static class DarkTitleBar
{
    [System.Runtime.InteropServices.DllImport("dwmapi.dll")]
    static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);

    public static void Apply(Window w)
    {
        var h = new WindowInteropHelper(w).Handle;
        int on = 1;
        if (DwmSetWindowAttribute(h, 20, ref on, 4) != 0) DwmSetWindowAttribute(h, 19, ref on, 4);
        int caption = 0x00181514; // COLORREF 0x00BBGGRR = #141518
        DwmSetWindowAttribute(h, 35, ref caption, 4);
    }
}
