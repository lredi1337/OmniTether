using System.Diagnostics;
using Microsoft.Win32;

namespace MouseTether.Server.Sys;

public static class Autostart
{
    const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    const string Name = "MouseTether";

    public static string ExePath => Environment.ProcessPath ?? System.Windows.Forms.Application.ExecutablePath;

    public static void Set(bool enable)
    {
        try
        {
            using var k = Registry.CurrentUser.OpenSubKey(RunKey, true) ?? Registry.CurrentUser.CreateSubKey(RunKey);
            if (enable) k.SetValue(Name, $"\"{ExePath}\" --minimized");
            else k.DeleteValue(Name, false);
        }
        catch { }
    }
}

public static class Firewall
{
    const string RuleName = "MouseTether";

    static (int code, string output) Run(string file, string args, int timeoutMs = 5000)
    {
        try
        {
            var psi = new ProcessStartInfo(file, args)
            {
                UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardOutput = true, RedirectStandardError = true,
            };
            // netsh пишет в OEM-кодировке (866): без этого путь с кириллицей не совпадёт
            try
            {
                System.Text.Encoding.RegisterProvider(System.Text.CodePagesEncodingProvider.Instance);
                var oem = System.Text.Encoding.GetEncoding(System.Globalization.CultureInfo.CurrentCulture.TextInfo.OEMCodePage);
                psi.StandardOutputEncoding = oem; psi.StandardErrorEncoding = oem;
            }
            catch { }
            using var p = Process.Start(psi)!;
            var outTask = p.StandardOutput.ReadToEndAsync();
            var errTask = p.StandardError.ReadToEndAsync();
            if (!p.WaitForExit(timeoutMs)) { try { p.Kill(); } catch { } return (-1, "timeout"); }
            return (p.ExitCode, outTask.Result + errTask.Result);
        }
        catch (Exception ex) { return (-1, ex.Message); }
    }

    public static bool RuleExists()
    {
        var (code, output) = Run("netsh", $"advfirewall firewall show rule name=\"{RuleName}\" verbose");
        return code == 0 && output.Contains(Autostart.ExePath, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Входящие правила (TCP и UDP) для exe, только локальная подсеть. Запрашивает UAC.</summary>
    public static bool AddRule()
    {
        string exe = Autostart.ExePath;
        string cmd =
            // все правила для этого exe, в том числе запрещающие, которые Windows создаёт, если в её окне нажать «Отмена»
            $"netsh advfirewall firewall delete rule name=all program=\"{exe}\" & " +
            $"netsh advfirewall firewall delete rule name=\"{RuleName}\" & " +
            $"netsh advfirewall firewall add rule name=\"{RuleName}\" dir=in action=allow program=\"{exe}\" protocol=TCP profile=any remoteip=localsubnet enable=yes & " +
            $"netsh advfirewall firewall add rule name=\"{RuleName}\" dir=in action=allow program=\"{exe}\" protocol=UDP profile=any remoteip=localsubnet enable=yes";
        try
        {
            var psi = new ProcessStartInfo("cmd.exe", "/c " + cmd) { UseShellExecute = true, Verb = "runas", WindowStyle = ProcessWindowStyle.Hidden };
            using var p = Process.Start(psi);
            p?.WaitForExit(15000);
            return p?.ExitCode == 0;
        }
        catch { return false; }
    }

    public static string ManualInstructions(int port, int discoveryPort) =>
        "Как открыть доступ вручную:\n" +
        "1. Параметры Windows → Сеть и Интернет → сделайте сеть Wi-Fi «Частной».\n" +
        "2. Брандмауэр Защитника Windows → Разрешение взаимодействия с приложением → Разрешить другое приложение → выберите MouseTether.exe, отметьте «Частная».\n" +
        $"Или откройте порты {port} (TCP и UDP) и {discoveryPort} (UDP) для входящих подключений.";
}
