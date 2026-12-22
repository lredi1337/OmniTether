using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using QRCoder;
using SoundTether.Server.Net;
using SD = System.Drawing;
using WF = System.Windows.Forms;

namespace SoundTether.Server.UI;

/// <summary>Индикатор уровня: сегменты, dBFS от -60 до 0, с плавным спадом.</summary>
public sealed class LevelMeter : FrameworkElement
{
    public static readonly DependencyProperty DbProperty = DependencyProperty.Register(
        nameof(Db), typeof(float), typeof(LevelMeter), new FrameworkPropertyMetadata(-100f, FrameworkPropertyMetadataOptions.AffectsRender));

    public float Db { get => (float)GetValue(DbProperty); set => SetValue(DbProperty, value); }

    static readonly Brush Track = Frozen(new SolidColorBrush(Color.FromRgb(0x2A, 0x2B, 0x31)));
    static readonly Brush Fill = Frozen(new LinearGradientBrush(new GradientStopCollection
    {
        new(Color.FromRgb(0x2E, 0xCC, 0x71), 0), new(Color.FromRgb(0x2E, 0xCC, 0x71), 0.62),
        new(Color.FromRgb(0xF1, 0xC4, 0x0F), 0.84), new(Color.FromRgb(0xE5, 0x39, 0x35), 1),
    }, 0));

    static T Frozen<T>(T f) where T : Freezable { f.Freeze(); return f; }

    protected override void OnRender(DrawingContext dc)
    {
        double w = ActualWidth, h = ActualHeight;
        if (w <= 0 || h <= 0) return;
        const int segs = 40;
        const double gap = 2;
        double sw = (w - gap * (segs - 1)) / segs;
        double frac = Math.Clamp((Db + 60f) / 60f, 0f, 1f);
        int lit = (int)Math.Round(frac * segs);
        var clip = new RectangleGeometry(new Rect(0, 0, w, h), h / 2, h / 2);
        dc.PushClip(clip);
        for (int i = 0; i < segs; i++)
        {
            var r = new Rect(i * (sw + gap), 0, sw, h);
            dc.DrawRectangle(i < lit ? Fill : Track, null, r);
        }
        dc.Pop();
    }
}

public enum DialogKind { Info, Warning, Error, Question }

/// <summary>Тёмное диалоговое окно вместо системного MessageBox.</summary>
public sealed class Dialog : Window
{
    bool _result;

    Dialog(string text, DialogKind kind)
    {
        Title = "OmniTether";
        Width = 460;
        SizeToContent = SizeToContent.Height;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false;
        Background = (Brush)FindResource("CardBrush");
        Foreground = (Brush)FindResource("TextBrush");
        FontFamily = new FontFamily("Segoe UI Variable Text, Segoe UI");
        FontSize = 13;
        SourceInitialized += (_, _) => DarkTitleBar.Apply(this);

        var (glyph, color) = kind switch
        {
            DialogKind.Error => ("", "AccentHoverBrush"),
            DialogKind.Warning => ("", "YellowBrush"),
            DialogKind.Question => ("", "AccentHoverBrush"),
            _ => ("", "GreenBrush"),
        };
        var icon = new TextBlock
        {
            Text = glyph, FontSize = 26, Foreground = (Brush)FindResource(color),
            FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"), Margin = new Thickness(0, 2, 16, 0), VerticalAlignment = VerticalAlignment.Top,
        };
        var msg = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, LineHeight = 20 };
        var body = new DockPanel { Margin = new Thickness(24, 22, 24, 18) };
        DockPanel.SetDock(icon, Dock.Left);
        body.Children.Add(icon);
        body.Children.Add(msg);

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(24, 0, 24, 20) };
        if (kind == DialogKind.Question)
        {
            buttons.Children.Add(MakeButton(L.T("btn.no"), "Btn", false));
            buttons.Children.Add(MakeButton(L.T("btn.yes"), "BtnPrimary", true));
        }
        else buttons.Children.Add(MakeButton("OK", "BtnPrimary", true));

        var root = new StackPanel();
        root.Children.Add(body);
        root.Children.Add(buttons);
        Content = root;
    }

    Button MakeButton(string text, string style, bool result)
    {
        var b = new Button { Content = text, Style = (Style)FindResource(style), MinWidth = 96, Margin = new Thickness(8, 0, 0, 0), IsDefault = result, IsCancel = !result };
        b.Click += (_, _) => { _result = result; DialogResult = result; };
        return b;
    }

    public static void Show(Window? owner, string text, DialogKind kind = DialogKind.Info)
    {
        var d = new Dialog(text, kind);
        if (owner is { IsVisible: true }) d.Owner = owner; else d.WindowStartupLocation = WindowStartupLocation.CenterScreen;
        d.ShowDialog();
    }

    public static bool Ask(Window? owner, string text)
    {
        var d = new Dialog(text, DialogKind.Question);
        if (owner is { IsVisible: true }) d.Owner = owner; else d.WindowStartupLocation = WindowStartupLocation.CenterScreen;
        d.ShowDialog();
        return d._result;
    }
}

/// <summary>Вопрос «Разрешить устройству подключиться?». Немодальное, поверх остальных окон.</summary>
public sealed class ApprovalWindow : Window
{
    readonly ApprovalRequest _req;
    bool _answered;

    public ApprovalWindow(ApprovalRequest req)
    {
        _req = req;
        Title = "OmniTether — звук: " + L.T("approve.title");
        Width = 440;
        SizeToContent = SizeToContent.Height;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        Topmost = true;
        Background = (Brush)FindResource("CardBrush");
        Foreground = (Brush)FindResource("TextBrush");
        FontFamily = new FontFamily("Segoe UI Variable Text, Segoe UI");
        FontSize = 13;
        SourceInitialized += (_, _) => DarkTitleBar.Apply(this);

        var root = new StackPanel { Margin = new Thickness(24, 22, 24, 20) };
        root.Children.Add(new TextBlock { Text = L.T("approve.title"), Style = (Style)FindResource("H2") });
        root.Children.Add(new TextBlock { Text = req.DeviceName, FontSize = 17, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 12, 0, 0), TextTrimming = TextTrimming.CharacterEllipsis });
        root.Children.Add(new TextBlock { Text = req.Address.ToString(), Style = (Style)FindResource("Dim"), FontFamily = new FontFamily("Cascadia Mono, Consolas"), Margin = new Thickness(0, 2, 0, 0) });
        root.Children.Add(new TextBlock { Text = L.T("approve.text"), TextWrapping = TextWrapping.Wrap, LineHeight = 20, Margin = new Thickness(0, 12, 0, 0) });
        var remember = new CheckBox { IsChecked = true, Style = (Style)FindResource("Switch"), Margin = new Thickness(0, 14, 0, 0), Content = new TextBlock { Text = L.T("approve.remember") } };
        if (!req.CanRemember) { remember.IsChecked = false; remember.IsEnabled = false; }
        root.Children.Add(remember);

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 18, 0, 0) };
        var deny = new Button { Content = L.T("approve.deny"), Style = (Style)FindResource("Btn"), MinWidth = 110, IsCancel = true };
        var allow = new Button { Content = L.T("approve.allow"), Style = (Style)FindResource("BtnPrimary"), MinWidth = 110, Margin = new Thickness(8, 0, 0, 0) };
        // По умолчанию (Enter) ничего не разрешаем: случайное нажатие не должно пускать устройство.
        deny.Click += (_, _) => Answer(false, false);
        allow.Click += (_, _) => Answer(true, remember.IsChecked == true);
        buttons.Children.Add(deny);
        buttons.Children.Add(allow);
        root.Children.Add(buttons);
        Content = root;

        req.Finished += OnFinished;
        Closed += (_, _) =>
        {
            req.Finished -= OnFinished;
            if (!_answered) _req.Resolve(false, false); // закрыли крестиком — это отказ
        };
    }

    void Answer(bool allow, bool remember)
    {
        _answered = true;
        _req.Resolve(allow, remember);
        Close();
    }

    // Запрос закрыт без нас (таймаут, остановка сервера)
    void OnFinished() => Dispatcher.BeginInvoke(() => { _answered = true; Close(); });
}

/// <summary>Окно с QR-кодом для сопряжения: soundtether://IP:порт.</summary>
public sealed class QrWindow : Window
{
    public QrWindow(IReadOnlyList<string> uris)
    {
        Title = L.T("qr.title");
        SizeToContent = SizeToContent.WidthAndHeight;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false;
        Background = (Brush)FindResource("CardBrush");
        Foreground = (Brush)FindResource("TextBrush");
        FontFamily = new FontFamily("Segoe UI Variable Text, Segoe UI");
        FontSize = 13;
        SourceInitialized += (_, _) => DarkTitleBar.Apply(this);

        var root = new StackPanel { Margin = new Thickness(26), Width = 320 };
        root.Children.Add(new TextBlock { Text = L.T("qr.title"), Style = (Style)FindResource("H2") });
        root.Children.Add(new TextBlock { Text = L.T("qr.hint"), Style = (Style)FindResource("Dim"), Margin = new Thickness(0, 4, 0, 16) });

        var img = new Image { Width = 268, Height = 268, Stretch = Stretch.Uniform };
        var frame = new Border { Background = Brushes.White, CornerRadius = new CornerRadius(14), Padding = new Thickness(16), HorizontalAlignment = HorizontalAlignment.Center, Child = img };
        var lbl = new TextBlock { FontSize = 13, FontFamily = new FontFamily("Cascadia Mono, Consolas"), HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 14, 0, 0) };
        var combo = new ComboBox { ItemsSource = uris, Margin = new Thickness(0, 0, 0, 14) };
        combo.SelectionChanged += (_, _) =>
        {
            if (combo.SelectedItem is not string uri) return;
            using var gen = new QRCodeGenerator();
            using var data = gen.CreateQrCode(uri, QRCodeGenerator.ECCLevel.M);
            var png = new PngByteQRCode(data).GetGraphic(10, new byte[] { 0x14, 0x15, 0x18 }, new byte[] { 255, 255, 255 }, false);
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.StreamSource = new MemoryStream(png);
            bmp.EndInit();
            img.Source = bmp;
            lbl.Text = uri;
        };
        if (uris.Count > 1) root.Children.Add(combo);
        root.Children.Add(frame);
        root.Children.Add(lbl);
        var close = new Button { Content = L.T("btn.close"), Style = (Style)FindResource("Btn"), Margin = new Thickness(0, 18, 0, 0), IsCancel = true };
        close.Click += (_, _) => Close();
        root.Children.Add(close);
        Content = root;
        combo.SelectedIndex = 0;
    }
}

/// <summary>Иконка в трее (WinForms NotifyIcon) с тёмным меню.</summary>
public sealed class TrayIcon : IDisposable
{
    readonly WF.NotifyIcon _icon;
    readonly SD.Icon _on = AppIcon.CreateIcon(32, true), _off = AppIcon.CreateIcon(32, false);
    readonly WF.ToolStripMenuItem _open = new(), _startStop = new(), _usb = new(), _exit = new();
    readonly WF.ToolStripLabel _status = new() { Enabled = false };

    public event Action? OpenRequested, StartStopRequested, UsbRequested, ExitRequested;

    public TrayIcon()
    {
        var menu = new WF.ContextMenuStrip { Renderer = new DarkMenuRenderer(), ShowImageMargin = false, Font = new SD.Font("Segoe UI", 9.5f), Padding = new WF.Padding(2, 6, 2, 6) };
        menu.Items.AddRange(new WF.ToolStripItem[] { _status, new WF.ToolStripSeparator(), _open, _startStop, _usb, new WF.ToolStripSeparator(), _exit });
        foreach (WF.ToolStripItem i in menu.Items) { i.ForeColor = SD.Color.FromArgb(236, 236, 239); i.Padding = new WF.Padding(6, 4, 6, 4); }
        _status.ForeColor = SD.Color.FromArgb(142, 143, 152);
        _open.Font = new SD.Font(menu.Font, SD.FontStyle.Bold);
        _open.Click += (_, _) => OpenRequested?.Invoke();
        _startStop.Click += (_, _) => StartStopRequested?.Invoke();
        _usb.Click += (_, _) => UsbRequested?.Invoke();
        _exit.Click += (_, _) => ExitRequested?.Invoke();
        _icon = new WF.NotifyIcon { Icon = _off, Text = "SoundTether", Visible = true, ContextMenuStrip = menu };
        _icon.MouseClick += (_, e) => { if (e.Button == WF.MouseButtons.Left) OpenRequested?.Invoke(); };
        ApplyTexts();
    }

    bool _running;
    public void ApplyTexts()
    {
        _open.Text = L.T("tray.open");
        _usb.Text = L.T("btn.usb");
        _exit.Text = L.T("tray.exit");
        _startStop.Text = _running ? L.T("btn.stop") : L.T("btn.start");
    }

    public void SetRunning(bool running) { _running = running; ApplyTexts(); }

    public void Update(bool running, int devices, bool active)
    {
        var icon = running && active ? _on : _off;
        if (_icon.Icon != icon) _icon.Icon = icon;
        string st = (running ? L.T("st.running.short") : L.T("st.stopped.short")) + $" · {L.T("tray.devices")}: {devices}";
        _status.Text = st;
        string tip = "SoundTether — " + st;
        _icon.Text = tip.Length > 63 ? tip[..63] : tip;
    }

    public void Balloon(string text, bool error) => _icon.ShowBalloonTip(5000, "SoundTether", text, error ? WF.ToolTipIcon.Error : WF.ToolTipIcon.Info);

    public void Dispose()
    {
        _icon.Visible = false;
        _icon.Dispose();
        _on.Dispose();
        _off.Dispose();
    }

    sealed class DarkMenuRenderer : WF.ToolStripProfessionalRenderer
    {
        public DarkMenuRenderer() : base(new DarkColors()) { RoundedEdges = false; }

        protected override void OnRenderItemText(WF.ToolStripItemTextRenderEventArgs e)
        {
            e.TextColor = e.Item.Enabled ? SD.Color.FromArgb(236, 236, 239) : SD.Color.FromArgb(142, 143, 152);
            base.OnRenderItemText(e);
        }
    }

    sealed class DarkColors : WF.ProfessionalColorTable
    {
        static readonly SD.Color Bg = SD.Color.FromArgb(31, 32, 37), Hover = SD.Color.FromArgb(46, 47, 54), Line = SD.Color.FromArgb(52, 53, 60);
        public override SD.Color ToolStripDropDownBackground => Bg;
        public override SD.Color MenuBorder => Line;
        public override SD.Color MenuItemBorder => Hover;
        public override SD.Color MenuItemSelected => Hover;
        public override SD.Color MenuItemSelectedGradientBegin => Hover;
        public override SD.Color MenuItemSelectedGradientEnd => Hover;
        public override SD.Color SeparatorDark => Line;
        public override SD.Color SeparatorLight => Bg;
        public override SD.Color ImageMarginGradientBegin => Bg;
        public override SD.Color ImageMarginGradientMiddle => Bg;
        public override SD.Color ImageMarginGradientEnd => Bg;
    }
}

/// <summary>Иконка SoundTether для трея: красный квадрат, два узла и звуковая волна. Серая — когда трансляции нет.</summary>
public static class AppIcon
{
    public static SD.Bitmap Render(int size, bool active = true)
    {
        var bmp = new SD.Bitmap(size, size);
        using var g = SD.Graphics.FromImage(bmp);
        g.SmoothingMode = SD.Drawing2D.SmoothingMode.AntiAlias;
        g.Clear(SD.Color.Transparent);
        float s = size;
        using (var path = RoundRect(new SD.RectangleF(0.5f, 0.5f, s - 1, s - 1), s * 0.24f))
        using (var br = new SD.Drawing2D.LinearGradientBrush(new SD.RectangleF(0, 0, s, s),
                   active ? SD.Color.FromArgb(239, 83, 80) : SD.Color.FromArgb(110, 110, 116),
                   active ? SD.Color.FromArgb(183, 28, 28) : SD.Color.FromArgb(62, 62, 68), 45f))
            g.FillPath(br, path);
        // Логотип «Связь»: провод между двумя устройствами с плавной звуковой волной (сетка 100×100)
        float k = s / 100f;
        using var white = new SD.SolidBrush(SD.Color.White);
        float rd = 7.5f * k;
        g.FillEllipse(white, 20 * k - rd, 50 * k - rd, 2 * rd, 2 * rd);
        g.FillEllipse(white, 80 * k - rd, 50 * k - rd, 2 * rd, 2 * rd);
        using var pen = new SD.Pen(SD.Color.White, Math.Max(1.5f, 6.5f * k))
        { StartCap = SD.Drawing2D.LineCap.Round, EndCap = SD.Drawing2D.LineCap.Round, LineJoin = SD.Drawing2D.LineJoin.Round };
        using var wave = new SD.Drawing2D.GraphicsPath();
        wave.AddLine(20 * k, 50 * k, 31 * k, 50 * k);
        wave.AddBezier(31 * k, 50 * k, 37 * k, 50 * k, 37 * k, 36 * k, 43 * k, 36 * k);
        wave.AddBezier(43 * k, 36 * k, 50 * k, 36 * k, 50 * k, 64 * k, 57 * k, 64 * k);
        wave.AddBezier(57 * k, 64 * k, 63 * k, 64 * k, 63 * k, 50 * k, 69 * k, 50 * k);
        wave.AddLine(69 * k, 50 * k, 80 * k, 50 * k);
        g.DrawPath(pen, wave);
        return bmp;
    }

    static SD.Drawing2D.GraphicsPath RoundRect(SD.RectangleF r, float rad)
    {
        var p = new SD.Drawing2D.GraphicsPath();
        float d = rad * 2;
        p.AddArc(r.X, r.Y, d, d, 180, 90);
        p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        p.CloseFigure();
        return p;
    }

    public static SD.Icon CreateIcon(int size, bool active = true)
    {
        using var bmp = Render(size, active);
        var h = bmp.GetHicon();
        using var tmp = SD.Icon.FromHandle(h);
        var icon = (SD.Icon)tmp.Clone();
        DestroyIcon(h);
        return icon;
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    static extern bool DestroyIcon(IntPtr h);
}
