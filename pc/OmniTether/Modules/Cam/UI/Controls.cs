using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using QRCoder;
using SD = System.Drawing;
using WF = System.Windows.Forms;

namespace CamTether.Server.UI;

public enum DialogKind { Info, Warning, Error, Question }

/// <summary>Тёмное диалоговое окно вместо системного MessageBox.</summary>
public sealed class Dialog : Window
{
    bool _result;

    Dialog(string text, DialogKind kind, string yes = "Да", string no = "Нет")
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
            _ => ("", "GreenBrush"),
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
            buttons.Children.Add(MakeButton(no, "Btn", false));
            buttons.Children.Add(MakeButton(yes, "BtnPrimary", true));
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

    public static bool Ask(Window? owner, string text, string yes = "Да", string no = "Нет")
    {
        var d = new Dialog(text, DialogKind.Question, yes, no);
        if (owner is { IsVisible: true }) d.Owner = owner; else d.WindowStartupLocation = WindowStartupLocation.CenterScreen;
        d.ShowDialog();
        return d._result;
    }
}

/// <summary>
/// Запрос «Разрешить телефону передавать видео на ПК?»: поверх всех окон, в правом нижнем углу, не крадёт фокус.
/// Закрывается сам, если телефон отключился или за минуту никто не ответил.
/// </summary>
public sealed class PairWindow : Window
{
    readonly TaskCompletionSource<bool> _tcs = new();
    readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(1) };
    int _left = 60;
    readonly TextBlock _deny;
    static int _open; // сколько окон уже на экране — новые ставим выше, а не поверх

    public Task<bool> Result => _tcs.Task;

    /// <param name="knownAs">Имя доверенного телефона с тем же идентификатором (null — устройство новое).</param>
    public PairWindow(string device, string address, string code, CancellationToken closed, string? knownAs = null, string? message = null)
    {
        Title = message == null ? "OmniTether — камера: новое устройство" : "OmniTether — новый телефон";
        Width = 400;
        SizeToContent = SizeToContent.Height;
        ResizeMode = ResizeMode.NoResize;
        WindowStyle = WindowStyle.ToolWindow;
        Topmost = true;
        ShowActivated = false;
        ShowInTaskbar = true;
        Background = (Brush)FindResource("CardBrush");
        Foreground = (Brush)FindResource("TextBrush");
        FontFamily = new FontFamily("Segoe UI Variable Text, Segoe UI");
        FontSize = 13;
        SourceInitialized += (_, _) => DarkTitleBar.Apply(this);

        var root = new StackPanel { Margin = new Thickness(22, 18, 22, 18) };
        var head = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 10) };
        head.Children.Add(new Border
        {
            Width = 40, Height = 40, CornerRadius = new CornerRadius(11), Background = new SolidColorBrush(Color.FromRgb(0x2A, 0x1A, 0x1B)),
            Child = new TextBlock { Text = "", FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"), FontSize = 18,
                Foreground = (Brush)FindResource("AccentHoverBrush"), HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center },
        });
        var titles = new StackPanel { Margin = new Thickness(12, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
        titles.Children.Add(new TextBlock { Text = device, Style = (Style)FindResource("H2") });
        titles.Children.Add(new TextBlock { Text = address, Style = (Style)FindResource("Dim"), FontFamily = new FontFamily("Cascadia Mono, Consolas") });
        head.Children.Add(titles);
        root.Children.Add(head);
        root.Children.Add(new TextBlock
        {
            Text = message ?? "Хочет передавать видео со своей камеры на этот компьютер. Разрешайте только своему телефону — дальше он будет подключаться без вопросов.",
            TextWrapping = TextWrapping.Wrap, LineHeight = 20, Margin = new Thickness(0, 0, 0, 12),
        });
        if (knownAs != null)
        {
            // разрешение выдаст этому id новый ключ, и прежний телефон с этим id перестанет подключаться
            root.Children.Add(new TextBlock
            {
                Text = $"Внимание: телефон с таким же идентификатором уже есть среди доверенных («{knownAs}»). Разрешайте, только если " +
                       "это он и есть (например, его данные сбросились). Иначе нажмите «Запретить»: после разрешения прежний телефон перестанет подключаться.",
                TextWrapping = TextWrapping.Wrap, LineHeight = 20, Margin = new Thickness(0, 0, 0, 12), Foreground = (Brush)FindResource("YellowBrush"),
            });
        }
        if (code.Length > 0)
        {
            // код сверки: совпадает на телефоне и здесь, только если соединение никто не подменил
            root.Children.Add(new TextBlock { Text = "Код на телефоне должен быть таким же:", Style = (Style)FindResource("Dim") });
            root.Children.Add(new TextBlock
            {
                Text = code, FontSize = 30, FontWeight = FontWeights.SemiBold, FontFamily = new FontFamily("Cascadia Mono, Consolas"),
                Margin = new Thickness(0, 2, 0, 4),
            });
            root.Children.Add(new TextBlock
            {
                Text = "Если код другой — нажмите «Запретить».", Style = (Style)FindResource("Dim"), Margin = new Thickness(0, 0, 0, 16),
            });
        }
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        _deny = new TextBlock();
        // «Разрешить» слева, «Запретить» — у края (там, куда случайно попадает курсор у часов)
        var allow = new Button { Content = "Разрешить", Style = (Style)FindResource("BtnPrimary"), MinWidth = 120, IsEnabled = false };
        var deny = new Button { Content = _deny, Style = (Style)FindResource("Btn"), MinWidth = 120, IsCancel = true, Margin = new Thickness(8, 0, 0, 0) };
        deny.Click += (_, _) => Finish(false);
        allow.Click += (_, _) => Finish(true);
        buttons.Children.Add(allow);
        buttons.Children.Add(deny);
        // кнопка оживает через секунду: случайный клик в момент появления окна не пускает чужой телефон
        var arm = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1.2) };
        arm.Tick += (_, _) => { arm.Stop(); allow.IsEnabled = true; };
        arm.Start();
        root.Children.Add(buttons);
        Content = root;

        UpdateDeny();
        _timer.Tick += (_, _) => { if (--_left <= 0) { TimedOut = true; Finish(false); } else UpdateDeny(); };
        _timer.Start();
        closed.Register(() => Dispatcher.BeginInvoke(() => Finish(false)));
        int slot = _open++;
        Left = -10000; // до расчёта размера — за экраном, чтобы окно не мигнуло в углу
        Loaded += (_, _) =>
        {
            var wa = SystemParameters.WorkArea;
            Left = wa.Right - ActualWidth - 16;
            Top = Math.Max(wa.Top, wa.Bottom - (ActualHeight + 12) * (slot + 1) - 4);
        };
        Closed += (_, _) => { _open--; Finish(false); };
    }

    /// <summary>Окно закрылось по времени: никто не ответил.</summary>
    public bool TimedOut { get; private set; }

    void UpdateDeny() => _deny.Text = $"Запретить ({_left})";

    void Finish(bool ok)
    {
        if (!_tcs.TrySetResult(ok)) return;
        _timer.Stop();
        if (IsVisible) Close();
    }
}

/// <summary>Окно с QR-кодом: camtether://IP:порт?k=ключ — телефон сразу становится доверенным.</summary>
public sealed class QrWindow : Window
{
    public QrWindow(IReadOnlyList<string> uris)
    {
        Title = "QR-код для телефона";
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
        root.Children.Add(new TextBlock { Text = "Сопряжение по QR-коду", Style = (Style)FindResource("H2") });
        root.Children.Add(new TextBlock
        {
            Text = "Наведите камеру телефона и подтвердите подключение в приложении CamTether — на ПК ничего нажимать не нужно. " +
                   "Код одноразовый и действует 10 минут: для второго телефона откройте QR-код заново. Не показывайте его посторонним.",
            Style = (Style)FindResource("Dim"), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 4, 0, 16),
        });

        var img = new Image { Width = 268, Height = 268, Stretch = Stretch.Uniform };
        var frame = new Border { Background = Brushes.White, CornerRadius = new CornerRadius(14), Padding = new Thickness(16), HorizontalAlignment = HorizontalAlignment.Center, Child = img };
        var lbl = new TextBlock { FontSize = 12, FontFamily = new FontFamily("Cascadia Mono, Consolas"), HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 14, 0, 0), Foreground = (Brush)FindResource("DimBrush") };
        var combo = new ComboBox { ItemsSource = uris.Select(u => new Uri(u).Host).ToList(), Margin = new Thickness(0, 0, 0, 14) };
        combo.SelectionChanged += (_, _) =>
        {
            if (combo.SelectedIndex < 0) return;
            string uri = uris[combo.SelectedIndex];
            using var gen = new QRCodeGenerator();
            using var data = gen.CreateQrCode(uri, QRCodeGenerator.ECCLevel.M);
            var png = new PngByteQRCode(data).GetGraphic(10, new byte[] { 0x14, 0x15, 0x18 }, new byte[] { 255, 255, 255 }, false);
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.StreamSource = new MemoryStream(png);
            bmp.EndInit();
            img.Source = bmp;
            var u = new Uri(uri);
            lbl.Text = $"{u.Host}:{u.Port}";
        };
        if (uris.Count > 1) root.Children.Add(combo);
        root.Children.Add(frame);
        root.Children.Add(lbl);
        var close = new Button { Content = "Закрыть", Style = (Style)FindResource("Btn"), Margin = new Thickness(0, 18, 0, 0), IsCancel = true };
        close.Click += (_, _) => Close();
        root.Children.Add(close);
        Content = root;
        combo.SelectedIndex = 0;
    }
}

/// <summary>Иконка в трее с тёмным меню.</summary>
public sealed class TrayIcon : IDisposable
{
    readonly WF.NotifyIcon _icon;
    readonly SD.Icon _on = AppIcon.CreateIcon(32, true), _off = AppIcon.CreateIcon(32, false);
    readonly WF.ToolStripMenuItem _open = new("Открыть"), _startStop = new(), _qr = new("QR-код"), _exit = new("Выход");
    readonly WF.ToolStripLabel _status = new() { Enabled = false };

    public event Action? OpenRequested, StartStopRequested, QrRequested, ExitRequested;

    public TrayIcon()
    {
        var menu = new WF.ContextMenuStrip { Renderer = new DarkMenuRenderer(), ShowImageMargin = false, Font = new SD.Font("Segoe UI", 9.5f), Padding = new WF.Padding(2, 6, 2, 6) };
        menu.Items.AddRange(new WF.ToolStripItem[] { _status, new WF.ToolStripSeparator(), _open, _qr, _startStop, new WF.ToolStripSeparator(), _exit });
        foreach (WF.ToolStripItem i in menu.Items) { i.ForeColor = SD.Color.FromArgb(236, 236, 239); i.Padding = new WF.Padding(6, 4, 6, 4); }
        _status.ForeColor = SD.Color.FromArgb(142, 143, 152);
        _open.Font = new SD.Font(menu.Font, SD.FontStyle.Bold);
        _open.Click += (_, _) => OpenRequested?.Invoke();
        _startStop.Click += (_, _) => StartStopRequested?.Invoke();
        _qr.Click += (_, _) => QrRequested?.Invoke();
        _exit.Click += (_, _) => ExitRequested?.Invoke();
        _icon = new WF.NotifyIcon { Icon = _off, Text = "CamTether", Visible = true, ContextMenuStrip = menu };
        _icon.MouseClick += (_, e) => { if (e.Button == WF.MouseButtons.Left) OpenRequested?.Invoke(); };
        Update(false, 0);
    }

    public void Update(bool running, int devices)
    {
        var icon = running && devices > 0 ? _on : _off;
        if (_icon.Icon != icon) _icon.Icon = icon;
        _startStop.Text = running ? "Остановить сервер" : "Запустить сервер";
        string st = (running ? "Сервер работает" : "Сервер остановлен") + (devices > 0 ? " · камера телефона включена" : " · телефон не снимает");
        _status.Text = st;
        string tip = "CamTether — " + st;
        _icon.Text = tip.Length > 63 ? tip[..63] : tip;
    }

    public void Balloon(string text, bool error) => _icon.ShowBalloonTip(5000, "CamTether", text, error ? WF.ToolTipIcon.Error : WF.ToolTipIcon.Info);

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

/// <summary>Иконка CamTether: красный квадрат и контур камеры. Серая — когда камера телефона не передаёт видео.</summary>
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
        DrawCamera(g, s / 100f);
        return bmp;
    }

    /// <summary>Камера на сетке 100×100: корпус, выступ сверху, объектив.</summary>
    public static void DrawCamera(SD.Graphics g, float k)
    {
        using var pen = new SD.Pen(SD.Color.White, Math.Max(1.4f, 7f * k)) { LineJoin = SD.Drawing2D.LineJoin.Round, StartCap = SD.Drawing2D.LineCap.Round, EndCap = SD.Drawing2D.LineCap.Round };
        using (var body = new SD.Drawing2D.GraphicsPath())
        {
            // корпус со ступенькой видоискателя: один замкнутый контур
            body.AddLines(new[]
            {
                new SD.PointF(26 * k, 34 * k), new SD.PointF(37 * k, 34 * k), new SD.PointF(42 * k, 25 * k),
                new SD.PointF(58 * k, 25 * k), new SD.PointF(63 * k, 34 * k), new SD.PointF(74 * k, 34 * k),
            });
            body.AddArc(68 * k, 34 * k, 12 * k, 12 * k, 270, 90);
            body.AddArc(68 * k, 64 * k, 12 * k, 12 * k, 0, 90);
            body.AddArc(20 * k, 64 * k, 12 * k, 12 * k, 90, 90);
            body.AddArc(20 * k, 34 * k, 12 * k, 12 * k, 180, 90);
            body.CloseFigure();
            g.DrawPath(pen, body);
        }
        g.DrawEllipse(pen, 38 * k, 42 * k, 24 * k, 24 * k);
    }

    static SD.Drawing2D.GraphicsPath RoundRect(SD.RectangleF r, float rad)
    {
        var p = new SD.Drawing2D.GraphicsPath();
        float d = Math.Min(rad * 2, Math.Min(r.Width, r.Height));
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

/// <summary>Тёмный заголовок окна (Windows 10 1809+/11).</summary>
static class DarkTitleBar
{
    [System.Runtime.InteropServices.DllImport("dwmapi.dll")]
    static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);

    public static void Apply(Window w)
    {
        var h = new WindowInteropHelper(w).Handle;
        int on = 1;
        if (DwmSetWindowAttribute(h, 20, ref on, 4) != 0) DwmSetWindowAttribute(h, 19, ref on, 4);
        int caption = 0x00181514;
        DwmSetWindowAttribute(h, 35, ref caption, 4);
    }
}
