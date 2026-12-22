using System.Diagnostics;
using Microsoft.Win32;

namespace CamTether.Server.Sys;

public static class Autostart
{
    const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    const string Name = "CamTether";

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
    const string RuleName = "CamTether";
    /// <summary>Полный путь: копия с правами администратора не должна искать netsh по PATH.</summary>
    static string Netsh => Path.Combine(Environment.SystemDirectory, "netsh.exe");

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
        var (code, output) = Run(Netsh, $"advfirewall firewall show rule name=\"{RuleName}\" verbose");
        return code == 0 && output.Contains(Autostart.ExePath, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Аргумент, с которым программа запускает сама себя от администратора, чтобы добавить правила.</summary>
    public const string ElevatedArg = "--add-firewall-rule";

    /// <summary>
    /// Входящие правила (TCP и UDP) для exe, только локальная подсеть. Запрашивает UAC: запускает этот же exe
    /// с <see cref="ElevatedArg"/> (см. <see cref="AddRuleElevated"/>) — без cmd.exe, чтобы символы пути
    /// (&amp;, %, ^) никак не толковались оболочкой.
    /// </summary>
    public static bool AddRule()
    {
        try
        {
            var psi = new ProcessStartInfo(Autostart.ExePath, ElevatedArg) { UseShellExecute = true, Verb = "runas", WindowStyle = ProcessWindowStyle.Hidden };
            using var p = Process.Start(psi);
            if (p == null || !p.WaitForExit(30000)) return false;
            return p.ExitCode == 0;
        }
        catch { return false; }
    }

    /// <summary>Выполняется в копии программы с правами администратора. Возвращает код выхода (0 — правила добавлены).</summary>
    public static int AddRuleElevated()
    {
        string exe = Autostart.ExePath;
        if (exe.Contains('"')) return 2; // в пути Windows кавычек не бывает — на всякий случай
        // все правила для этого exe, в том числе запрещающие, которые Windows создаёт, если в её окне нажать «Отмена»
        Run(Netsh, $"advfirewall firewall delete rule name=all program=\"{exe}\"");
        Run(Netsh, $"advfirewall firewall delete rule name=\"{RuleName}\"");
        int tcp = Run(Netsh, $"advfirewall firewall add rule name=\"{RuleName}\" dir=in action=allow program=\"{exe}\" protocol=TCP profile=any remoteip=localsubnet enable=yes").code;
        int udp = Run(Netsh, $"advfirewall firewall add rule name=\"{RuleName}\" dir=in action=allow program=\"{exe}\" protocol=UDP profile=any remoteip=localsubnet enable=yes").code;
        return tcp == 0 && udp == 0 ? 0 : 1;
    }

    public static string ManualInstructions(int port, int discoveryPort) =>
        "Как открыть доступ вручную:\n" +
        "1. Параметры Windows → Сеть и Интернет → сделайте сеть Wi-Fi «Частной».\n" +
        "2. Брандмауэр Защитника Windows → Разрешение взаимодействия с приложением → Разрешить другое приложение → выберите CamTether.exe, отметьте «Частная».\n" +
        $"Или откройте порты {port} (TCP) и {discoveryPort} (UDP) для входящих подключений.";
}
