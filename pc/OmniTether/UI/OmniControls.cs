using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using QRCoder;
using SD = System.Drawing;
using WF = System.Windows.Forms;

namespace OmniTether.UI;

/// <summary>
/// Значок OmniTether — тот же, что у приложения для Android (ic_launcher): красная плитка, белое кольцо и точка в центре.
/// app.ico сделан из этого же рисунка: после правки запустите OmniTether.Tests с ключом --icon и путём к app.ico.
/// </summary>
public static class OmniIcon
{
    public static SD.Bitmap Render(int size, bool active = true)
    {
        var bmp = new SD.Bitmap(size, size);
        using var g = SD.Graphics.FromImage(bmp);
        g.SmoothingMode = SD.Drawing2D.SmoothingMode.AntiAlias;
        g.PixelOffsetMode = SD.Drawing2D.PixelOffsetMode.HighQuality;
        using (var path = Tile(size))
        using (var bg = new SD.SolidBrush(active ? SD.Color.FromArgb(0xE5, 0x39, 0x35) : SD.Color.FromArgb(96, 98, 106)))
            g.FillPath(bg, path);
        // размеры знака — из ic_launcher_foreground.xml, где видимая часть плитки 72 единицы; в мелких размерах он чуть крупнее, чтобы читался
        float c = size / 2f, k = size / 72f * (size <= 24 ? 1.2f : 1f);
        using (var pen = new SD.Pen(SD.Color.White, 6 * k))
            g.DrawEllipse(pen, c - 19 * k, c - 19 * k, 38 * k, 38 * k);
        g.FillEllipse(SD.Brushes.White, c - 7 * k, c - 7 * k, 14 * k, 14 * k);
        return bmp;
    }

    /// <summary>Форма плитки — маска иконок Samsung One UI (config_icon_mask).</summary>
    static SD.Drawing2D.GraphicsPath Tile(int size)
    {
        float k = size / 98f;
        SD.PointF P(float x, float y) => new((x - 1) * k, (y - 1) * k);
        var p = new SD.Drawing2D.GraphicsPath();
        p.AddBeziers(new[] { P(99, 50), P(99, 6.935f), P(77.063f, 1), P(50, 1), P(22.935f, 1), P(1, 6.935f), P(1, 50),
            P(1, 93.063f), P(22.935f, 99), P(50, 99), P(77.063f, 99), P(99, 93.063f), P(99, 50) });
        p.CloseFigure();
        return p;
    }

    /// <summary>Записать app.ico: все размеры, которые просит Windows, каждый нарисован отдельно.</summary>
    public static void SaveIco(string path)
    {
        int[] sizes = { 16, 20, 24, 32, 40, 48, 64, 128, 256 };
        var png = sizes.Select(s => { using var b = Render(s); using var m = new MemoryStream(); b.Save(m, SD.Imaging.ImageFormat.Png); return m.ToArray(); }).ToArray();
        using var w = new BinaryWriter(File.Create(path));
        w.Write((short)0); w.Write((short)1); w.Write((short)sizes.Length);
        int offset = 6 + 16 * sizes.Length;
        for (int i = 0; i < sizes.Length; i++)
        {
            w.Write((byte)(sizes[i] & 255)); w.Write((byte)(sizes[i] & 255)); w.Write((short)0); // 256 пишется как 0
            w.Write((short)1); w.Write((short)32); w.Write(png[i].Length); w.Write(offset);
            offset += png[i].Length;
        }
        foreach (var d in png) w.Write(d);
    }

    public static SD.Icon CreateIcon(int size, bool active = true)
    {
        using var bmp = Render(size, active);
        return SD.Icon.FromHandle(bmp.GetHicon());
    }

    /// <summary>Значок окна: из app.ico Windows сама берёт нужный размер для заголовка и панели задач.</summary>
    public static ImageSource WindowIcon() => BitmapFrame.Create(new Uri("pack://application:,,,/app.ico"));
}

/// <summary>Один значок в трее на все функции.</summary>
public sealed class OmniTray : IDisposable
{
    readonly WF.NotifyIcon _icon;
    readonly SD.Icon _on = OmniIcon.CreateIcon(32, true), _off = OmniIcon.CreateIcon(32, false);
    readonly WF.ToolStripMenuItem _open = new("Открыть"), _qr = new("QR-код для телефона"), _exit = new("Выход");
    readonly WF.ToolStripLabel _status = new() { Enabled = false };

    public event Action? OpenRequested, QrRequested, ExitRequested;

    public OmniTray()
    {
        var menu = new WF.ContextMenuStrip { ShowImageMargin = false, Font = new SD.Font("Segoe UI", 9.5f) };
        menu.Items.AddRange(new WF.ToolStripItem[] { _status, new WF.ToolStripSeparator(), _open, _qr, new WF.ToolStripSeparator(), _exit });
        _open.Font = new SD.Font(menu.Font, SD.FontStyle.Bold);
        _open.Click += (_, _) => OpenRequested?.Invoke();
        _qr.Click += (_, _) => QrRequested?.Invoke();
        _exit.Click += (_, _) => ExitRequested?.Invoke();
        _icon = new WF.NotifyIcon { Icon = _off, Text = "OmniTether", Visible = true, ContextMenuStrip = menu };
        _icon.MouseClick += (_, e) => { if (e.Button == WF.MouseButtons.Left) OpenRequested?.Invoke(); };
        Update(false, "");
    }

    /// <param name="busy">Хотя бы одна функция работает — значок красный.</param>
    public void Update(bool busy, string status)
    {
        var icon = busy ? _on : _off;
        if (_icon.Icon != icon) _icon.Icon = icon;
        _status.Text = status;
        string tip = "OmniTether — " + status;
        _icon.Text = tip.Length > 63 ? tip[..63] : tip;
    }

    public void Balloon(string text, bool error) => _icon.ShowBalloonTip(5000, "OmniTether", text, error ? WF.ToolTipIcon.Error : WF.ToolTipIcon.Info);

    public void Dispose()
    {
        _icon.Visible = false;
        _icon.Dispose();
    }
}

/// <summary>QR-код OmniTether: omnitether://IP:порт/?k=ключ — один код подключает все функции.</summary>
public sealed class OmniQrWindow : Window
{
    public OmniQrWindow(IReadOnlyList<string> uris)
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
        SourceInitialized += (_, _) => DarkTitle.Apply(this);

        var root = new StackPanel { Margin = new Thickness(26), Width = 320 };
        root.Children.Add(new TextBlock { Text = "Сопряжение по QR-коду", Style = (Style)FindResource("H2") });
        root.Children.Add(new TextBlock
        {
            Text = "Откройте OmniTether на телефоне и отсканируйте код: телефон подключится сразу, на ПК ничего нажимать не нужно. " +
                   "Код одноразовый и действует 10 минут. Не показывайте его посторонним.",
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
            lbl.Text = new Uri(uri).Host;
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

/// <summary>Тёмный заголовок окна (Windows 10 1809+/11) в цвет боковой панели.</summary>
static class DarkTitle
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
