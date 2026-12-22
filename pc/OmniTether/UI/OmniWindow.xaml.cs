using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using OmniTether.Core;
using OmniTether.Link;
using CamUi = CamTether.Server.UI;
using InputUi = MouseTether.Server.UI;
using SoundUi = SoundTether.Server.UI;
using Dialog = CamTether.Server.UI.Dialog;
using DialogKind = CamTether.Server.UI.DialogKind;

namespace OmniTether.UI;

public partial class OmniWindow : Window
{
    /// <summary>Модуль в окне: ключ в настройках, сам модуль, его страница, пункт меню и точка «работает».</summary>
    sealed record Mod(string Key, IModule M, UserControl View, RadioButton Nav, Ellipse Dot, FrameworkElement SettingsBlock);

    /// <summary>Функции в том порядке, в каком они на «Главной» и в полоске на телефоне.</summary>
    static readonly (string Func, string Module, string Name, string Sub, string Glyph)[] Funcs =
    {
        ("spk", "sound", "Динамик", "Звук ПК → телефон", ""),
        ("mic", "sound", "Микрофон", "Телефон → микрофон ПК", ""),
        ("cam", "cam", "Камера", "Телефон → веб-камера", ""),
        ("input", "input", "Мышь и клавиатура", "Тачпад и ввод текста", ""),
    };

    readonly OmniSettings _s;
    readonly bool _startHidden;
    readonly OmniTray _tray;
    readonly LinkServer _link;
    readonly DispatcherTimer _adbTimer = new() { Interval = TimeSpan.FromSeconds(3) };
    readonly HashSet<string> _adbDone = new();
    bool _adbBusy;
    readonly List<Mod> _mods = new();
    readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(1) };
    readonly Dictionary<string, PhoneCard> _cards = new();
    bool _exiting, _inited, _cleaned, _refreshQueued;
    WindowState _shownState = WindowState.Normal;
    OmniQrWindow? _qr;
    string _trustedShown = "";

    public OmniWindow(OmniSettings s, bool startHidden)
    {
        _s = s;
        _startHidden = startHidden;
        InitializeComponent();
        OmniHost.Window = this;

        _tray = new OmniTray();
        _tray.OpenRequested += ShowFromTray;
        _tray.QrRequested += () => { ShowFromTray(); ShowQr(); };
        _tray.ExitRequested += ExitApp;
        OmniHost.Balloon = (text, error) => Dispatcher.BeginInvoke(() => _tray.Balloon(text, error));

        OmniHost.LegacyPorts = s.LegacyApps;
        _link = new LinkServer(s);
        _link.Log += line => AppendLog("Подключение", line);
        _link.Changed += QueueRefresh;
        _link.ApprovalHandler = AskApproval;
        _link.ChannelAvailable = ch => ModuleOf(ch) is { } m && _s.IsEnabled(m.Key) && m.M.Running;
        _link.ChannelOpened = ch => ModuleOf(ch.Name)!.M.Attach(ch);
        _adbTimer.Tick += (_, _) => AutoAdbTick();

        var sound = SoundTether.Server.AppSettings.Load();
        var cam = CamTether.Server.AppSettings.Load();
        var input = MouseTether.Server.AppSettings.Load();
        sound.SaveFailed += err => ModuleSaveFailed("Звук", err);
        cam.SaveFailed += err => ModuleSaveFailed("Камера", err);
        input.SaveFailed += err => ModuleSaveFailed("Мышь и клавиатура", err);
        AddModule("sound", new SoundUi.SoundModule(sound, startHidden), NavSound, DotSound);
        AddModule("cam", new CamUi.CamModule(cam, startHidden), NavCam, DotCam);
        AddModule("input", new InputUi.InputModule(input, startHidden), NavInput, DotInput);

        _timer.Tick += (_, _) => Refresh();
        // свёрнутому в трей окну хватает редкого обновления подсказки; об изменениях сообщают сами модули
        IsVisibleChanged += (_, _) =>
        {
            _timer.Interval = TimeSpan.FromSeconds(IsVisible ? 1 : 5);
            if (IsVisible && _inited) Refresh();
        };
        s.SaveFailed += err =>
        {
            AppendLog("OmniTether", $"[{DateTime.Now:HH:mm:ss}] Настройки не сохранились: {err}");
            OmniHost.Balloon("Настройки не сохранились: после перезапуска OmniTether может не узнать телефон. " + err, true);
        };
        // в невысоком окне меню должно помещаться: прячем украшения и сжимаем пункты
        ((FrameworkElement)Content).SizeChanged += (_, e) =>
        {
            bool tight = e.NewSize.Height < 690;
            var v = tight ? Visibility.Collapsed : Visibility.Visible;
            if (SideTitle.Visibility == v) return;
            SideTitle.Visibility = SideLabel.Visibility = TxtVersion.Visibility = v;
            foreach (var nav in new[] { NavHome, NavSound, NavCam, NavInput, NavSettings, NavLog }) nav.Padding = new Thickness(12, tight ? 6 : 8, 12, tight ? 6 : 8);
        };
        TxtVersion.Text = "v" + (typeof(OmniWindow).Assembly.GetName().Version?.ToString(3) ?? "0.1");
        Icon = OmniIcon.WindowIcon();
        SourceInitialized += (_, _) =>
        {
            DarkTitle.Apply(this);
            // на ноутбуке 1366×768 при 125 % окно не помещается — подгоняем под рабочую область
            var wa = SystemParameters.WorkArea;
            // при 200 % на Full HD рабочая область меньше обычного минимума окна
            MinHeight = Math.Min(MinHeight, wa.Height);
            MinWidth = Math.Min(MinWidth, wa.Width);
            if (Height > wa.Height) Height = Math.Max(MinHeight, wa.Height);
            if (Width > wa.Width) Width = Math.Max(MinWidth, wa.Width);
            Top = wa.Top + Math.Max(0, (wa.Height - Height) / 2);
            Left = wa.Left + Math.Max(0, (wa.Width - Width) / 2);
        };
    }

    void AddModule(string key, UserControl view, RadioButton nav, Ellipse dot)
    {
        var m = (IModule)view;
        view.Visibility = Visibility.Collapsed;
        ModulesHost.Children.Add(view);

        var block = new StackPanel { Margin = new Thickness(0, 0, 0, 12) };
        block.Children.Add(new TextBlock { Text = m.Title, Style = (Style)FindResource("H1"), FontSize = 20, Margin = new Thickness(0, 4, 0, 14) });
        var content = m.TakeSettingsContent();
        content.Margin = new Thickness(0);
        content.MaxWidth = double.PositiveInfinity;
        content.HorizontalAlignment = HorizontalAlignment.Stretch;
        block.Children.Add(content);
        ModuleSettingsPanel.Children.Add(block);

        m.LogLine += line => AppendLog(m.Title, line);
        m.StateChanged += QueueRefresh;
        _mods.Add(new Mod(key, m, view, nav, dot, block));
    }

    Mod? ModuleOf(string channel)
    {
        var key = Funcs.FirstOrDefault(f => f.Func == channel).Module;
        return _mods.Find(x => x.Key == key);
    }

    IEnumerable<Mod> Enabled => _mods.Where(x => _s.IsEnabled(x.Key));

    // ───────────── Жизненный цикл ─────────────

    public void Init()
    {
        if (_inited) return;
        _inited = true;
        ChkAutostart.IsChecked = _s.StartWithWindows;
        ChkTray.IsChecked = _s.MinimizeToTray;
        ChkModSound.IsChecked = _s.IsEnabled("sound");
        ChkModCam.IsChecked = _s.IsEnabled("cam");
        ChkModInput.IsChecked = _s.IsEnabled("input");
        if (!_s.NoSave) Autostart.Set(_s.StartWithWindows); // настройки не прочитались — автозапуск не трогаем
        if (_s.LoadProblem is { } problem)
        {
            AppendLog("OmniTether", $"[{DateTime.Now:HH:mm:ss}] {problem}");
            _tray.Balloon(problem, true);
        }
        CloseOldApps();
        foreach (var x in Enabled) TryInit(x);
        StartLink(_startHidden);
        LoadLinkSettings();
        ApplyModuleVisibility();
        Refresh();
        if (!IsVisible) _timer.Interval = TimeSpan.FromSeconds(5);
        _timer.Start();
    }

    /// <summary>Сбой одной функции не мешает остальным и общему подключению.</summary>
    void TryInit(Mod x)
    {
        try { x.M.Init(); }
        catch (Exception ex)
        {
            AppendLog("OmniTether", $"[{DateTime.Now:HH:mm:ss}] {x.M.Title}: не запускается — {ex.Message}");
            _tray.Balloon($"{x.M.Title}: не запускается. {ex.Message}", true);
        }
    }

    /// <summary>
    /// Старый CamTether пишет в ту же виртуальную камеру, а при поддержке старых приложений все три программы ещё и
    /// держат те же порты. Предлагаем закрыть мешающие — OmniTether их заменяет.
    /// </summary>
    void CloseOldApps()
    {
        var old = System.Diagnostics.Process.GetProcesses()
            .Where(p => (_s.LegacyApps ? new[] { "SoundTether", "CamTether", "MouseTether" } : new[] { "CamTether" }).Any(n => p.ProcessName.StartsWith(n, StringComparison.OrdinalIgnoreCase)))
            .ToList();
        if (old.Count == 0) return;
        var names = string.Join(", ", old.Select(p => p.ProcessName).Distinct());
        string text = $"Сейчас открыты: {names}.\n\nOmniTether их заменяет, а вместе они мешают друг другу. Закрыть?";
        // при автозапуске окна нет — ничего не закрываем без спроса, только сообщаем
        if (_startHidden) { _tray.Balloon($"Открыты {names}: они мешают OmniTether. Закройте их.", true); return; }
        if (!Dialog.Ask(IsVisible ? this : null, text, "Закрыть", "Оставить")) return;
        foreach (var p in old)
        {
            try { p.Kill(); p.WaitForExit(3000); AppendLog("OmniTether", $"[{DateTime.Now:HH:mm:ss}] Закрыт {p.ProcessName}: его заменяет OmniTether"); }
            catch (Exception ex) { AppendLog("OmniTether", $"[{DateTime.Now:HH:mm:ss}] Не удалось закрыть {p.ProcessName}: {ex.Message}"); }
        }
    }

    protected override void OnContentRendered(EventArgs e)
    {
        base.OnContentRendered(e);
        Init();
        // правило привязано к пути exe: файл перенесли или переименовали — проверяем снова
        if (_s.FirewallAsked < Firewall.RuleVersion || !string.Equals(_s.FirewallPath, Autostart.ExePath, StringComparison.OrdinalIgnoreCase)) Dispatcher.BeginInvoke(() => FirewallDialog(false), DispatcherPriority.ApplicationIdle);
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (!_exiting && _s.MinimizeToTray)
        {
            e.Cancel = true;
            Hide();
            return;
        }
        base.OnClosing(e);
        ExitApp();
    }

    protected override void OnStateChanged(EventArgs e)
    {
        base.OnStateChanged(e);
        if (WindowState != WindowState.Minimized) _shownState = WindowState;
        if (WindowState == WindowState.Minimized && _s.MinimizeToTray) Hide();
    }

    public void ShowFromTray()
    {
        Init();
        Show();
        if (WindowState == WindowState.Minimized) WindowState = _shownState;
        Activate();
    }

    /// <summary>Остановить серверы и вернуть звук Windows. Также при выходе из Windows.</summary>
    public void ShutdownModules()
    {
        if (_cleaned) return;
        _cleaned = true;
        _timer.Stop();
        _adbTimer.Stop();
        try { _link.Dispose(); } catch { }
        foreach (var x in _mods)
        {
            try { x.M.Shutdown(); } catch { }
        }
    }

    void ExitApp()
    {
        _exiting = true;
        ShutdownModules();
        _tray.Dispose();
        Application.Current.Shutdown();
    }

    // ───────────── Навигация ─────────────

    void Nav_Checked(object sender, RoutedEventArgs e)
    {
        if (PageHome == null || _mods.Count == 0) return;
        PageHome.Visibility = NavHome.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        PageSettings.Visibility = NavSettings.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        PageLog.Visibility = NavLog.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        var shown = _mods.FirstOrDefault(x => x.Nav.IsChecked == true);
        ModulesHost.Visibility = shown != null ? Visibility.Visible : Visibility.Collapsed;
        foreach (var x in _mods) x.View.Visibility = x == shown ? Visibility.Visible : Visibility.Collapsed;
        if (NavLog.IsChecked == true) TbLog.ScrollToEnd();
        if (NavSettings.IsChecked == true) { foreach (var x in Enabled) x.M.OnSettingsShown(); FillTrusted(); }
    }

    void ApplyModuleVisibility()
    {
        foreach (var x in _mods)
        {
            bool on = _s.IsEnabled(x.Key);
            x.Nav.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
            x.M.ShowLegacySettings(_s.LegacyApps);
            x.SettingsBlock.Visibility = on && (x.M.HasOwnSettings || _s.LegacyApps) ? Visibility.Visible : Visibility.Collapsed;
            if (!on && x.Nav.IsChecked == true) NavHome.IsChecked = true;
        }
    }

    // ───────────── Настройки ─────────────

    void ChkModule_Click(object sender, RoutedEventArgs e)
    {
        var chk = (CheckBox)sender;
        var x = _mods.First(m => m.Key == (string)chk.Tag);
        bool on = chk.IsChecked == true;
        if (!on && _mods.Count(m => _s.IsEnabled(m.Key)) == 1)
        {
            chk.IsChecked = true;
            Dialog.Show(this, "Хотя бы одна функция должна остаться включённой.");
            return;
        }
        _s.SetEnabled(x.Key, on);
        _s.Save();
        if (on)
        {
            TryInit(x);
            if (!x.M.Running) x.M.Start(false);
            _link.AnnounceAvailable(); // телефон заново откроет канал, если функция на нём включена
        }
        else x.M.Stop();
        ApplyModuleVisibility();
        Refresh();
    }

    void StartLink(bool quiet)
    {
        try { _link.Start(); }
        catch (Exception ex)
        {
            var msg = $"Не удалось открыть порт {_s.Port}: он занят другой программой. Смените его в настройках, в разделе «Подключение».\n\n{ex.Message}";
            if (quiet) _tray.Balloon(msg, true);
            else Dialog.Show(IsVisible ? this : null, msg, DialogKind.Error);
        }
        _adbDone.Clear();
        _adbTimer.IsEnabled = _s.AutoAdb && _link.Running;
    }

    /// <summary>Одно окно «Разрешить» на весь телефон, а не на каждую функцию.</summary>
    Task<bool> AskApproval(LinkSession s) => Dispatcher.Invoke(() =>
    {
        var known = _s.TrustedSnapshot().FirstOrDefault(t => t.Id == s.DeviceId);
        var w = new CamUi.PairWindow(s.DeviceName, s.Remote.Address.ToString(), s.PairCode ?? "", s.Closed, known?.Name,
            "Хочет подключиться к этому компьютеру: слышать его звук, быть микрофоном и камерой, управлять мышью и клавиатурой. " +
            "Разрешайте только своему телефону — дальше он будет подключаться без вопросов.");
        w.Show();
        System.Media.SystemSounds.Asterisk.Play();
        return w.Result.ContinueWith(t => { s.NoAnswer = w.TimedOut; return t.Result; }, TaskContinuationOptions.ExecuteSynchronously);
    });

    void LoadLinkSettings()
    {
        ChkApproval.IsChecked = _s.RequireApproval;
        ChkLegacy.IsChecked = _s.LegacyApps;
        ChkAutoAdb.IsChecked = _s.AutoAdb;
        TbPort.Text = _s.Port.ToString();
        FillTrusted();
    }

    string TrustedKey() => string.Join("|", _s.TrustedSnapshot().Select(t => $"{t.Id}/{t.Name}/{t.LastSeen:yyMMddHHmm}"));

    void FillTrusted()
    {
        TrustedPanel.Children.Clear();
        var list = _s.TrustedSnapshot().OrderByDescending(t => t.LastSeen).ToList();
        _trustedShown = TrustedKey();
        TxtNoTrusted.Visibility = list.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        foreach (var t in list)
        {
            var row = new DockPanel { Margin = new Thickness(0, 0, 0, 8) };
            var forget = new Button { Content = "Забыть", Style = (Style)FindResource("Btn"), Padding = new Thickness(12, 6, 12, 6) };
            forget.Click += (_, _) =>
            {
                if (!Dialog.Ask(this, $"Забыть «{t.Name}»? При следующем подключении придётся снова разрешить доступ.", "Забыть", "Отмена")) return;
                _s.Forget(t.Id);
                _link.Kick(t.Id);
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

    void ChkApproval_Click(object sender, RoutedEventArgs e)
    {
        if (ChkApproval.IsChecked != true && !Dialog.Ask(this, "Без подтверждения любой телефон в вашей сети сможет слышать звук компьютера, " +
                "показывать видео в вашей веб-камере и управлять мышью и клавиатурой. Выключить?", "Выключить", "Отмена"))
        {
            ChkApproval.IsChecked = true;
            return;
        }
        _s.RequireApproval = ChkApproval.IsChecked == true;
        _s.Save();
    }

    void ChkLegacy_Click(object sender, RoutedEventArgs e)
    {
        bool on = ChkLegacy.IsChecked == true;
        if (on && !Dialog.Ask(this, "Старые приложения подключаются по своим протоколам, каждое со своим сопряжением. Звук SoundTether при этом не шифруется: " +
                "его может услышать любой в вашей сети. Включить?", "Включить", "Отмена"))
        {
            ChkLegacy.IsChecked = false;
            return;
        }
        _s.LegacyApps = OmniHost.LegacyPorts = on;
        _s.Save();
        if (on) CloseOldApps();
        // порты модули открывают при запуске
        foreach (var x in Enabled.Where(x => x.M.Running).ToList()) { x.M.Stop(); x.M.Start(false); }
        _link.AnnounceAvailable();
        ApplyModuleVisibility();
        Refresh();
    }

    void ChkAutoAdb_Click(object sender, RoutedEventArgs e)
    {
        _s.AutoAdb = ChkAutoAdb.IsChecked == true;
        _s.Save();
        _adbDone.Clear();
        _adbTimer.IsEnabled = _s.AutoAdb && _link.Running;
    }

    void AutoAdbTick()
    {
        var adb = _adbBusy ? null : SoundTether.Server.Sys.Adb.Find();
        if (adb == null) return;
        _adbBusy = true;
        int port = _s.Port;
        var done = _adbDone.ToHashSet();
        Task.Run(() =>
        {
            var devs = SoundTether.Server.Sys.Adb.Devices(adb);
            var fresh = devs.Where(d => !done.Contains(d)).ToList();
            return (devs, fresh, report: fresh.Count > 0 ? SoundTether.Server.Sys.Adb.ReverseAll(adb, port, fresh).report : null);
        }).ContinueWith(t =>
        {
            _adbBusy = false;
            if (t.IsFaulted) return;
            _adbDone.IntersectWith(t.Result.devs);
            foreach (var d in t.Result.fresh) _adbDone.Add(d);
            if (t.Result.report != null) AppendLog("USB", $"[{DateTime.Now:HH:mm:ss}] adb reverse tcp:{port}: {t.Result.report.Replace(Environment.NewLine, "; ")}");
        }, TaskScheduler.FromCurrentSynchronizationContext());
    }

    void BtnApplyPort_Click(object sender, RoutedEventArgs e)
    {
        if (!int.TryParse(TbPort.Text, out int p) || p < 1024 || p > 65535)
        {
            Dialog.Show(this, "Порт должен быть числом от 1024 до 65535.", DialogKind.Warning);
            TbPort.Text = _s.Port.ToString();
            return;
        }
        if (p == _s.Port) return;
        int old = _s.Port;
        bool was = _link.Running;
        // сервер стоял не по желанию пользователя, а из-за занятого порта — на новом порту запускаем
        bool keepOn = was || Enabled.Any(x => x.M.Running);
        _link.Stop();
        _s.Port = p;
        try { _link.Start(); }
        catch (Exception ex)
        {
            _s.Port = old;
            TbPort.Text = old.ToString();
            if (was) StartLink(false);
            Dialog.Show(this, $"Порт {p} занят другой программой, оставлен {old}.\n\n{ex.Message}", DialogKind.Warning);
            return;
        }
        if (!keepOn) _link.Stop();
        _s.Save();
        _adbDone.Clear();
        _adbTimer.IsEnabled = _s.AutoAdb && _link.Running;
        Refresh();
        Dialog.Show(this, $"Порт изменён на {p}. Телефоны ищут компьютер на порту {LinkProto.DefaultPort}, поэтому отсканируйте на телефоне новый QR-код.");
    }

    void ChkAutostart_Click(object sender, RoutedEventArgs e)
    {
        _s.StartWithWindows = ChkAutostart.IsChecked == true;
        _s.Save();
        Autostart.Set(_s.StartWithWindows);
    }

    void ChkTray_Click(object sender, RoutedEventArgs e) { _s.MinimizeToTray = ChkTray.IsChecked == true; _s.Save(); }

    void ModuleSaveFailed(string module, string err) => AppendLog(module, $"[{DateTime.Now:HH:mm:ss}] Настройки не сохранились: {err}");

    /// <summary>Только по нажатию: сама программа в интернет не обращается.</summary>
    async void BtnUpdate_Click(object sender, RoutedEventArgs e)
    {
        BtnUpdate.IsEnabled = false;
        TxtUpdate.Text = "Проверяем…";
        try
        {
            var latest = await UpdateCheck.LatestAsync();
            if (UpdateCheck.IsNewer(latest, typeof(OmniWindow).Assembly.GetName().Version))
            {
                TxtUpdate.Text = $"Вышла версия {latest}.";
                if (Dialog.Ask(this, $"Вышла версия {latest}. Открыть страницу загрузки?", "Открыть", "Позже"))
                    System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(UpdateCheck.PageUrl) { UseShellExecute = true });
            }
            else TxtUpdate.Text = "У вас последняя версия.";
        }
        catch (Exception ex)
        {
            TxtUpdate.Text = "Не удалось проверить. Посмотрите, есть ли интернет.";
            AppendLog("OmniTether", $"[{DateTime.Now:HH:mm:ss}] Проверка обновлений: {ex.Message}");
        }
        finally { BtnUpdate.IsEnabled = true; }
    }

    void BtnClearLog_Click(object sender, RoutedEventArgs e) => TbLog.Clear();

    // ───────────── Действия ─────────────

    void BtnStartStop_Click(object sender, RoutedEventArgs e)
    {
        bool stop = _link.Running;
        if (stop) _link.Stop();
        foreach (var x in Enabled)
        {
            if (stop) { if (x.M.Running) x.M.Stop(); }
            else if (!x.M.Running) x.M.Start(false);
        }
        if (!stop) StartLink(false);
        Refresh();
    }

    void BtnQr_Click(object sender, RoutedEventArgs e) => ShowQr();

    void ShowQr()
    {
        // второй QR погасил бы ключ первого
        if (_qr != null) { _qr.Activate(); return; }
        if (!_link.Running) { Dialog.Show(this, "Сервер остановлен. Нажмите «Запустить» в левой панели.", DialogKind.Warning); return; }
        var addrs = CamTether.Server.Net.NetUtil.LocalAddresses();
        if (addrs.Count == 0) { Dialog.Show(this, "Не найдено ни одного сетевого адреса. Подключите компьютер к Wi-Fi или кабелем к роутеру.", DialogKind.Warning); return; }
        // каждый показ — новый одноразовый ключ: прежние QR-коды больше не действуют
        string key = _s.Pairing.Begin(TimeSpan.FromMinutes(10));
        var uris = addrs.Select(a => $"omnitether://{a}:{_s.Port}/?k={key}").ToList();
        try { _qr = new OmniQrWindow(uris) { Owner = IsVisible ? this : null }; _qr.ShowDialog(); }
        finally { _qr = null; _s.Pairing.Shorten(TimeSpan.FromMinutes(1)); } // телефон мог не успеть подключиться
    }

    void BtnUsb_Click(object sender, RoutedEventArgs e)
    {
        var w = new OmniUsbWindow { Owner = this };
        w.ShowDialog();
        if (w.OpenFirewall) FirewallDialog(true);
        else if (w.UseAdb) ConnectAdb();
    }

    /// <summary>Запасной способ: пробросить порт через отладку по USB.</summary>
    void ConnectAdb()
    {
        var adb = SoundTether.Server.Sys.Adb.Find();
        if (adb == null)
        {
            Dialog.Show(this, "Не найден adb (Android Platform Tools) — он нужен для отладки по USB.\n\n" +
                "Проще подключиться через USB-модем: adb и режим разработчика для этого не нужны.", DialogKind.Info);
            return;
        }
        var ports = new List<int> { _s.Port };
        if (_s.LegacyApps) ports.AddRange(Enabled.Select(x => x.M.Port));
        Cursor = System.Windows.Input.Cursors.Wait;
        Task.Run(() => ports.Select(p => (p, SoundTether.Server.Sys.Adb.ReverseAll(adb, p))).ToList()).ContinueWith(t =>
        {
            Cursor = null;
            var results = t.Result;
            foreach (var (p, r) in results) AppendLog("USB", $"[{DateTime.Now:HH:mm:ss}] adb reverse tcp:{p}: {r.report.Replace(Environment.NewLine, "; ")}");
            bool ok = results.All(r => r.Item2.ok > 0);
            Dialog.Show(this, (ok ? "Готово: телефон, подключённый кабелем с отладкой по USB, видит компьютер. В приложении выберите «USB-отладка».\n\n" : "")
                + string.Join("\n", results.Select(r => $"Порт {r.p}: {r.Item2.report}")), ok ? DialogKind.Info : DialogKind.Warning);
        }, TaskScheduler.FromCurrentSynchronizationContext());
    }

    void BtnFirewall_Click(object sender, RoutedEventArgs e) => FirewallDialog(true);

    async void FirewallDialog(bool manual)
    {
        _s.FirewallAsked = Firewall.RuleVersion;
        _s.FirewallPath = Autostart.ExePath;
        _s.Save();
        var ports = new List<int> { _s.Port };
        if (_s.LegacyApps) ports.AddRange(_mods.SelectMany(x => new[] { x.M.Port, x.M.DiscoveryPort }));
        // netsh и окно UAC — не в потоке интерфейса, иначе программа «не отвечает»
        if (!manual && await Task.Run(Firewall.RuleExists)) return;
        if (!Dialog.Ask(this, "Разрешить OmniTether принимать подключения в брандмауэре Windows?\n\nОдно правило на все функции. Оно пропустит только устройства из той же локальной сети: Wi-Fi или USB-модема, в том числе в сетях, которые Windows считает общественными. Новый телефон всё равно нужно подтвердить (потребуются права администратора)."))
        {
            if (manual) Dialog.Show(this, Firewall.ManualInstructions(ports));
            return;
        }
        IsEnabled = false;
        bool ok;
        try { ok = await Task.Run(() => Firewall.AddRule() || Firewall.RuleExists()); }
        finally { IsEnabled = true; }
        Dialog.Show(this, ok ? "Правило брандмауэра добавлено." : "Не удалось добавить правило автоматически.\n\n" + Firewall.ManualInstructions(ports),
            ok ? DialogKind.Info : DialogKind.Warning);
    }

    void AppendLog(string module, string line)
    {
        Dispatcher.BeginInvoke(() =>
        {
            if (TbLog.Text.Length > 60000) TbLog.Text = TbLog.Text[^30000..];
            // строки модулей начинаются с «[чч:мм:сс] » — имя модуля ставим после времени
            string text = line.Length > 11 && line[0] == '[' && line[9] == ']' ? $"{line[..10]} {module}: {line[11..]}" : $"{module}: {line}";
            TbLog.AppendText(text + Environment.NewLine);
            if (PageLog.Visibility == Visibility.Visible) TbLog.ScrollToEnd();
        });
    }

    // ───────────── Состояние ─────────────

    void QueueRefresh()
    {
        if (_refreshQueued) return;
        _refreshQueued = true;
        Dispatcher.BeginInvoke(() => { _refreshQueued = false; Refresh(); }, DispatcherPriority.Background);
    }

    void Refresh()
    {
        if (_cleaned) return;
        if (PageSettings.Visibility == Visibility.Visible && TrustedKey() != _trustedShown) FillTrusted();
        var enabled = Enabled.ToList();
        int running = _link.Running ? enabled.Count(x => x.M.Running) : 0;
        bool all = running == enabled.Count && running > 0;
        var color = all ? (Color)FindResource("GreenColor") : running > 0 ? (Color)FindResource("YellowColor") : (Color)FindResource("AccentColor");
        Dot.Fill = new SolidColorBrush(color);
        DotGlow.Fill = new SolidColorBrush(color);
        TxtStatus.Text = all ? "Сервер работает" : running > 0 ? "Работает не всё" : "Сервер остановлен";
        TxtStartStop.Text = running > 0 ? "Остановить" : "Запустить";
        IcoStartStop.Text = running > 0 ? "" : "";
        BtnStartStop.Style = (Style)FindResource(running > 0 ? "Btn" : "BtnPrimary");
        // перебор сетевых адаптеров небыстрый, а адрес виден только в открытом окне
        if (running == 0) TxtAddr.Text = "Телефоны не смогут подключиться";
        else if (IsVisible) TxtAddr.Text = string.Join("\n", CamTether.Server.Net.NetUtil.LocalAddresses().Take(2).Select(ip => $"{ip}:{_s.Port}"));

        var links = enabled.Where(x => x.M.Running).SelectMany(x => x.M.Links()).ToList();
        foreach (var x in _mods)
        {
            var funcs = Funcs.Where(f => f.Module == x.Key).Select(f => f.Func).ToHashSet();
            x.Dot.Visibility = links.Any(l => l.On && funcs.Contains(l.Func)) ? Visibility.Visible : Visibility.Hidden;
        }

        // телефоны общего подключения — всегда, даже если ничего не включено; старые приложения — по имени
        var phones = _link.Sessions.Where(x => x.Ready).OrderBy(x => x.DeviceName)
            .Select(x => (Key: x.DeviceId, Name: x.DeviceName, Session: (LinkSession?)x, Links: links.Where(l => l.DeviceId == x.DeviceId).ToList()))
            .Concat(links.Where(l => l.DeviceId.Length == 0).GroupBy(l => l.Device).OrderBy(g => g.Key)
                .Select(g => (Key: "old:" + g.Key, Name: g.Key, Session: (LinkSession?)null, Links: g.ToList())))
            .DistinctBy(p => p.Key).ToList();
        int on = links.Count(l => l.On);
        TxtCount.Text = running > 0 ? $"Телефонов: {phones.Count} · включено: {on}" : "";
        TxtHomeSub.Text = phones.Count == 0
            ? "Телефоны пока не подключены"
            : "Функции включаются и на телефоне, и здесь — в любых сочетаниях.";
        EmptyCard.Visibility = phones.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

        foreach (var key in _cards.Keys.Where(k => phones.All(p => p.Key != k)).ToList())
        {
            PhonesPanel.Children.Remove(_cards[key].Root);
            _cards.Remove(key);
        }
        foreach (var p in phones)
        {
            if (!_cards.TryGetValue(p.Key, out var card))
            {
                card = new PhoneCard(this);
                _cards[p.Key] = card;
                PhonesPanel.Children.Add(card.Root);
            }
            card.Update(p.Name, p.Session, p.Links, f => _s.IsEnabled(Funcs.First(x => x.Func == f).Module));
        }

        var onNames = Funcs.Where(f => links.Any(l => l.On && l.Func == f.Func)).Select(f => f.Name.ToLowerInvariant()).ToList();
        _tray.Update(on > 0, running == 0 ? "сервер остановлен" : onNames.Count > 0 ? string.Join(", ", onNames) : "ждём телефон");
    }

    /// <summary>Карточка телефона на «Главной»: строка на каждую функцию, как в макете.</summary>
    sealed class PhoneCard
    {
        public readonly Border Root;
        readonly TextBlock _addr;
        readonly TextBlock _title, _note;
        readonly Dictionary<string, (FrameworkElement Row, TextBlock State, TextBlock Icon, Button Switch)> _rows = new();
        readonly Brush _green, _dim, _accent;
        readonly Style _btn, _btnPrimary;
        readonly Dictionary<string, Action?> _actions = new();
        readonly Dictionary<string, long> _waiting = new(); // с какого времени функция включена, а канала нет

        public PhoneCard(OmniWindow w)
        {
            _green = (Brush)w.FindResource("GreenBrush");
            _dim = (Brush)w.FindResource("DimBrush");
            _accent = (Brush)w.FindResource("AccentHoverBrush");
            _btn = (Style)w.FindResource("Btn");
            _btnPrimary = (Style)w.FindResource("BtnPrimary");
            var icons = (FontFamily)w.FindResource("Icons");

            var stack = new StackPanel();
            var head = new DockPanel { Margin = new Thickness(0, 0, 0, 6) };
            var iconBox = new Border { Width = 44, Height = 44, CornerRadius = new CornerRadius(12), Background = new SolidColorBrush(Color.FromRgb(0x24, 0x25, 0x2B)),
                Child = new TextBlock { Text = "", FontFamily = icons, FontSize = 20, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center } };
            head.Children.Add(iconBox);
            var title = new StackPanel { Margin = new Thickness(14, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
            _title = new TextBlock { FontSize = 15.5, FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis };
            title.Children.Add(_title);
            _addr = new TextBlock { Foreground = _dim, FontSize = 12, Margin = new Thickness(0, 2, 0, 0), FontFamily = new FontFamily("Cascadia Mono, Consolas") };
            title.Children.Add(_addr);
            head.Children.Add(title);
            stack.Children.Add(head);
            _note = new TextBlock { Foreground = _dim, FontSize = 12.5, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 4, 0, 10), Visibility = Visibility.Collapsed };
            stack.Children.Add(_note);

            foreach (var f in Funcs)
            {
                var line = new Border { BorderBrush = (Brush)w.FindResource("LineBrush"), BorderThickness = new Thickness(0, 1, 0, 0), Padding = new Thickness(0, 10, 0, 10) };
                var grid = new Grid();
                grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(34) });
                grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(190) });
                grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                var ico = new TextBlock { Text = f.Glyph, FontFamily = icons, FontSize = 17, VerticalAlignment = VerticalAlignment.Center };
                var name = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
                name.Children.Add(new TextBlock { Text = f.Name, FontWeight = FontWeights.SemiBold, FontSize = 13.5 });
                name.Children.Add(new TextBlock { Text = f.Sub, Foreground = _dim, FontSize = 11.5, Margin = new Thickness(0, 1, 0, 0) });
                var state = new TextBlock { VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 12, 0) };
                var off = new Button { MinWidth = 104, Padding = new Thickness(12, 6, 12, 6), VerticalAlignment = VerticalAlignment.Center };
                string func = f.Func;
                off.Click += (_, _) => { if (_actions.TryGetValue(func, out var a)) a?.Invoke(); };
                Grid.SetColumn(name, 1); Grid.SetColumn(state, 2); Grid.SetColumn(off, 3);
                grid.Children.Add(ico); grid.Children.Add(name); grid.Children.Add(state); grid.Children.Add(off);
                line.Child = grid;
                stack.Children.Add(line);
                _rows[f.Func] = (line, state, ico, off);
            }
            Root = new Border { Style = (Style)w.FindResource("Card"), Padding = new Thickness(20, 16, 20, 8), Margin = new Thickness(0, 0, 0, 16), Child = stack };
        }

        public void Update(string name, LinkSession? phone, List<PhoneLink> links, Func<string, bool> funcEnabled)
        {
            _title.Text = name;
            _addr.Text = phone == null ? string.Join(", ", links.Select(l => l.Address).Distinct())
                : phone.Remote.Address + (phone.RttMs >= 0 ? $"  ·  {phone.RttMs} мс" : "") + (phone.Battery >= 0 ? $"  ·  заряд {phone.Battery}%" : "");
            _note.Text = phone == null ? "Старое приложение: функции включаются только на телефоне."
                : !phone.AllowRemote ? "На телефоне запрещено включать функции с компьютера (Настройки → «Компьютер может включать функции»)."
                : !phone.Foreground ? "Чтобы включить что-то отсюда, откройте OmniTether на телефоне: в фоне Android не даёт включать камеру и микрофон." : "";
            _note.Visibility = _note.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;

            foreach (var f in Funcs)
            {
                var (row, state, icon, button) = _rows[f.Func];
                row.Visibility = funcEnabled(f.Func) ? Visibility.Visible : Visibility.Collapsed;
                var l = links.FirstOrDefault(x => x.Func == f.Func && x.On) ?? links.FirstOrDefault(x => x.Func == f.Func);
                bool on = l is { On: true } || phone?.IsOn(f.Func) == true;
                bool hidden = phone?.IsHidden(f.Func) == true;
                if (!on || l != null) _waiting.Remove(f.Func);
                else if (!_waiting.ContainsKey(f.Func)) _waiting[f.Func] = Environment.TickCount64;
                bool stuck = _waiting.TryGetValue(f.Func, out long since) && Environment.TickCount64 - since > 8000;
                state.Text = phone?.AskText(f.Func) ?? l?.State
                    ?? (stuck ? "не подключилась — посмотрите на экран телефона" : on ? "подключается…" : phone == null ? "не подключено — включите на телефоне" : hidden ? "скрыта в настройках телефона" : "выключено");
                state.Foreground = l is { On: true } ? _green : _dim;
                icon.Foreground = on ? _accent : _dim;

                string func = f.Func;
                _actions[func] = phone != null ? () => phone.Request(func, !on) : l is { On: true } ? l.TurnOff : null;
                button.Content = on ? "Выключить" : "Включить";
                button.Style = on ? _btn : _btnPrimary;
                button.IsEnabled = on || phone is { AllowRemote: true, Foreground: true };
                button.Visibility = _actions[func] != null && !(hidden && !on) ? Visibility.Visible : Visibility.Hidden;
            }
        }
    }
}
