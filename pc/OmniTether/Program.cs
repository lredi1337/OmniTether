using System.Windows;
using OmniTether.Core;
using OmniTether.UI;

namespace OmniTether;

static class Program
{
    [STAThread]
    static int Main(string[] args)
    {
        // копия программы с правами администратора — только добавить правило брандмауэра
        if (args.Length == 1 && args[0] == Firewall.ElevatedArg) return Firewall.AddRuleElevated();

        Mutex? mutex = null;
        EventWaitHandle? showSignal = null;
        bool first;
        try
        {
            mutex = new Mutex(true, @"Local\OmniTether.SingleInstance", out first);
            // повторный запуск exe открывает уже запущенную копию (обычно она свёрнута в трей)
            showSignal = new EventWaitHandle(false, EventResetMode.AutoReset, @"Local\OmniTether.Show");
        }
        catch (UnauthorizedAccessException)
        {
            // работающая копия запущена от администратора: до неё не достучаться
            mutex?.Dispose();
            MessageBox.Show("OmniTether уже запущен от имени администратора. Откройте его значком у часов.", "OmniTether", MessageBoxButton.OK, MessageBoxImage.Information);
            return 1;
        }
        using var keepMutex = mutex;
        using var keepSignal = showSignal;
        if (!first)
        {
            showSignal.Set();
            return 1;
        }

        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        app.Resources.MergedDictionaries.Add(new ResourceDictionary
        {
            Source = new Uri("pack://application:,,,/OmniTether;component/UI/Theme.xaml"),
        });
        app.DispatcherUnhandledException += (_, e) => { LogCrash(e.Exception); e.Handled = true; };
        AppDomain.CurrentDomain.UnhandledException += (_, e) => LogCrash(e.ExceptionObject as Exception);

        try { CamTether.Server.Video.NativeFiles.InstallResolver(); }
        catch (Exception ex)
        {
            LogCrash(ex);
            MessageBox.Show("OmniTether не смог распаковать свои файлы.\n\n" + ex.Message, "OmniTether", MessageBoxButton.OK, MessageBoxImage.Error);
            return 2;
        }

        // настройки читаем только в единственном экземпляре: второй мог бы затереть файлы
        var settings = OmniSettings.Load();
        SoundTether.Server.L.Language = "ru";
        bool hidden = args.Any(a => a.Equals("--minimized", StringComparison.OrdinalIgnoreCase));
        OmniWindow window;
        try { window = new OmniWindow(settings, hidden); }
        catch (Exception ex)
        {
            LogCrash(ex);
            MessageBox.Show("OmniTether не смог запуститься.\n\n" + ex.Message + "\n\n" + Path.Combine(OmniSettings.Dir, "error.log"), "OmniTether",
                MessageBoxButton.OK, MessageBoxImage.Error);
            return 2;
        }
        app.SessionEnding += (_, _) => window.ShutdownModules();
        new Thread(() =>
        {
            try
            {
                while (showSignal.WaitOne())
                    window.Dispatcher.BeginInvoke(window.ShowFromTray);
            }
            catch (ObjectDisposedException) { } // программа завершается
        }) { IsBackground = true, Name = "OmniTether show signal" }.Start();

        if (hidden) window.Init();
        else window.Show();
        app.Run();
        return 0;
    }

    static void LogCrash(Exception? ex)
    {
        try
        {
            Directory.CreateDirectory(OmniSettings.Dir);
            File.AppendAllText(Path.Combine(OmniSettings.Dir, "error.log"), $"[{DateTime.Now:O}] {ex}\n\n");
        }
        catch { }
    }
}
