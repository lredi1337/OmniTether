using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using Microsoft.Win32;

namespace OmniTether.Core;

public static class Autostart
{
    const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    const string Name = "OmniTether";

    public static string ExePath => Environment.ProcessPath ?? System.Windows.Forms.Application.ExecutablePath;

    public static bool Exists()
    {
        try { using var k = Registry.CurrentUser.OpenSubKey(RunKey); return k?.GetValue(Name) != null; }
        catch { return false; }
    }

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

/// <summary>USB-модем телефона: Windows видит его как сетевую карту.</summary>
public static class UsbTether
{
    /// <summary>Адрес компьютера в сети модема; null — модем не подключён.</summary>
    public static IPAddress? Address()
    {
        try
        {
            foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.OperationalStatus != OperationalStatus.Up || !IsTether(ni.Description)) continue;
                var ip = ni.GetIPProperties().UnicastAddresses.Select(a => a.Address)
                    .FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork && !a.ToString().StartsWith("169.254."));
                if (ip != null) return ip;
            }
        }
        catch { }
        return null;
    }

    /// <summary>Например «Remote NDIS based Internet Sharing Device» или «UsbNcm Host Device».</summary>
    public static bool IsTether(string adapter) =>
        adapter.Contains("Remote NDIS", StringComparison.OrdinalIgnoreCase) || adapter.Contains("RNDIS", StringComparison.OrdinalIgnoreCase) ||
        adapter.Contains("UsbNcm", StringComparison.OrdinalIgnoreCase);
}

/// <summary>
/// Одно правило брандмауэра на весь OmniTether: входящие TCP и UDP для exe, только локальная подсеть. Профиль любой:
/// сеть USB-модема, а часто и домашний Wi-Fi Windows считает общественной. Новый телефон всё равно проходит сопряжение.
/// Порты модулей разные, поэтому правило — по программе, а не по портам.
/// </summary>
public static class Firewall
{
    const string RuleName = "OmniTether LAN";
    /// <summary>До версии 0.3.1 правило действовало только в частных сетях и не пускало телефон через USB-модем.</summary>
    const string OldRuleName = "OmniTether";
    /// <summary>Версия правила: если она выросла, предложение открыть доступ показывается ещё раз.</summary>
    public const int RuleVersion = 2;
    /// <summary>Полный путь: копия с правами администратора не должна искать netsh по PATH.</summary>
    static string Netsh => Path.Combine(Environment.SystemDirectory, "netsh.exe");

    /// <summary>Аргумент, с которым программа запускает сама себя от администратора, чтобы добавить правило.</summary>
    public const string ElevatedArg = "--omni-firewall-rule";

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

    /// <summary>Запрашивает UAC: запускает этот же exe с <see cref="ElevatedArg"/>, без cmd.exe.</summary>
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

    /// <summary>Выполняется в копии программы с правами администратора. Возвращает код выхода (0 — правило добавлено).</summary>
    public static int AddRuleElevated()
    {
        string exe = Autostart.ExePath;
        if (exe.Contains('"')) return 2;
        // все правила для этого exe, в том числе запрещающие, которые Windows создаёт, если в её окне нажать «Отмена»
        Run(Netsh, $"advfirewall firewall delete rule name=all program=\"{exe}\"");
        Run(Netsh, $"advfirewall firewall delete rule name=\"{RuleName}\"");
        Run(Netsh, $"advfirewall firewall delete rule name=\"{OldRuleName}\"");
        int tcp = Run(Netsh, $"advfirewall firewall add rule name=\"{RuleName}\" dir=in action=allow program=\"{exe}\" protocol=TCP profile=any remoteip=localsubnet enable=yes").code;
        int udp = Run(Netsh, $"advfirewall firewall add rule name=\"{RuleName}\" dir=in action=allow program=\"{exe}\" protocol=UDP profile=any remoteip=localsubnet enable=yes").code;
        return tcp == 0 && udp == 0 ? 0 : 1;
    }

    public static string ManualInstructions(IEnumerable<int> ports) =>
        "Как открыть доступ вручную:\n" +
        "1. Откройте «Брандмауэр Защитника Windows» → «Разрешение взаимодействия с приложением» → «Разрешить другое приложение».\n" +
        "2. Выберите OmniTether.exe и отметьте «Частная». Для USB-модема отметьте и «Публичная».\n" +
        $"Или откройте для входящих подключений порты {string.Join(", ", ports)} (TCP и UDP).";
}
