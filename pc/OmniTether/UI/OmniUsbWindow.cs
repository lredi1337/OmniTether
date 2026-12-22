using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using OmniTether.Core;

namespace OmniTether.UI;

/// <summary>Подключение по кабелю: основной способ — USB-модем телефона, запасной — отладка по USB (adb).</summary>
public sealed class OmniUsbWindow : Window
{
    readonly TextBlock _status = new() { TextWrapping = TextWrapping.Wrap, LineHeight = 19, VerticalAlignment = VerticalAlignment.Center };
    readonly System.Windows.Shapes.Ellipse _dot = new() { Width = 9, Height = 9, Margin = new Thickness(0, 0, 12, 0), VerticalAlignment = VerticalAlignment.Center };
    readonly Button _firewall;

    /// <summary>Пользователь выбрал отладку по USB.</summary>
    public bool UseAdb { get; private set; }
    /// <summary>Пользователь попросил открыть доступ в брандмауэре.</summary>
    public bool OpenFirewall { get; private set; }

    public OmniUsbWindow()
    {
        Title = "Подключение по кабелю";
        Width = 460;
        SizeToContent = SizeToContent.Height;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false;
        Background = (Brush)FindResource("CardBrush");
        Foreground = (Brush)FindResource("TextBrush");
        FontFamily = new FontFamily("Segoe UI Variable Text, Segoe UI");
        FontSize = 13;
        SourceInitialized += (_, _) => DarkTitle.Apply(this);

        var root = new StackPanel { Margin = new Thickness(26) };
        root.Children.Add(new TextBlock { Text = "Подключение по кабелю", Style = (Style)FindResource("H2") });
        root.Children.Add(Dim("Через USB-модем телефона. Режим разработчика не нужен.", 4));
        root.Children.Add(Step("1", "Соедините телефон с компьютером кабелем."));
        root.Children.Add(Step("2", "В OmniTether на телефоне откройте список компьютеров, нажмите «Включить USB-модем» и включите его в открывшихся настройках."));
        root.Children.Add(Step("3", "Вернитесь в OmniTether на телефоне: компьютер найдётся сам. Если телефон новый, сверьте код."));

        var line = new DockPanel();
        DockPanel.SetDock(_dot, Dock.Left);
        line.Children.Add(_dot);
        line.Children.Add(_status);
        root.Children.Add(new Border
        {
            Background = (Brush)FindResource("InputBrush"), CornerRadius = new CornerRadius(10), Padding = new Thickness(14, 11, 14, 11),
            Margin = new Thickness(0, 18, 0, 0), Child = line,
        });
        _firewall = new Button { Content = "Открыть доступ в брандмауэре", Style = (Style)FindResource("BtnPrimary"), Margin = new Thickness(0, 10, 0, 0), Visibility = Visibility.Collapsed };
        _firewall.Click += (_, _) => { OpenFirewall = true; Close(); };
        root.Children.Add(_firewall);
        root.Children.Add(Dim("Пока модем включён, компьютер может выходить в интернет через телефон. Если телефон не в Wi-Fi, это мобильный трафик.", 14));

        var buttons = new DockPanel { Margin = new Thickness(0, 20, 0, 0), LastChildFill = false };
        var close = new Button { Content = "Закрыть", Style = (Style)FindResource("Btn"), MinWidth = 96, IsCancel = true };
        close.Click += (_, _) => Close();
        var adb = new Button { Content = "Через отладку по USB", Style = (Style)FindResource("BtnGhost"), ToolTip = "Для тех, у кого на телефоне включена отладка по USB. Нужен adb." };
        adb.Click += (_, _) => { UseAdb = true; Close(); };
        DockPanel.SetDock(close, Dock.Right);
        DockPanel.SetDock(adb, Dock.Left);
        buttons.Children.Add(close);
        buttons.Children.Add(adb);
        root.Children.Add(buttons);
        Content = root;

        Check();
        var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1.5) };
        timer.Tick += (_, _) => Check();
        timer.Start();
        Closed += (_, _) => timer.Stop();
        Loaded += async (_, _) =>
        {
            // netsh отвечает не сразу — не в потоке интерфейса
            if (!await Task.Run(Firewall.RuleExists)) _firewall.Visibility = Visibility.Visible;
        };
    }

    void Check()
    {
        var ip = UsbTether.Address();
        _dot.Fill = (Brush)FindResource(ip != null ? "GreenBrush" : "DimBrush");
        _status.Text = ip != null
            ? $"Найдена сеть USB-модема, адрес компьютера в ней — {ip}. Если это ваш телефон, откройте на нём OmniTether."
            : "Ждём USB-модем телефона…";
    }

    TextBlock Dim(string text, double top) =>
        new() { Text = text, Style = (Style)FindResource("Dim"), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, top, 0, 0) };

    DockPanel Step(string n, string text)
    {
        var p = new DockPanel { Margin = new Thickness(0, 14, 0, 0) };
        var num = new TextBlock { Text = n, FontWeight = FontWeights.SemiBold, Width = 22, Foreground = (Brush)FindResource("AccentHoverBrush") };
        DockPanel.SetDock(num, Dock.Left);
        p.Children.Add(num);
        p.Children.Add(new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, LineHeight = 20 });
        return p;
    }
}
