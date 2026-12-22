using System.Diagnostics;
using Microsoft.Win32;

namespace SoundTether.Server.Sys;

public static class Autostart
{
    const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    const string Name = "SoundTether";
    const string LegacyName = "AudioRed"; // запись прежней версии

    public static string ExePath => Environment.ProcessPath ?? System.Windows.Forms.Application.ExecutablePath;

    public static void Set(bool enable)
    {
        try
        {
            using var k = Registry.CurrentUser.OpenSubKey(RunKey, true) ?? Registry.CurrentUser.CreateSubKey(RunKey);
            k.DeleteValue(LegacyName, false);
            if (enable) k.SetValue(Name, $"\"{ExePath}\" --minimized");
            else k.DeleteValue(Name, false);
        }
        catch { }
    }

    /// <summary>Есть ли запись автозапуска SoundTether (с любым путём).</summary>
    public static bool Exists()
    {
        try
        {
            using var k = Registry.CurrentUser.OpenSubKey(RunKey);
            return k?.GetValue(Name) != null;
        }
        catch { return false; }
    }

    /// <summary>При старте программы: обновить путь к exe, если автозапуск включён; удалить запись прежней версии.
    /// Выключенный автозапуск не трогаем — запись удаляется только по щелчку пользователя.</summary>
    public static void Sync(bool enabled)
    {
        if (enabled) { Set(true); return; }
        try
        {
            using var k = Registry.CurrentUser.OpenSubKey(RunKey, true);
            k?.DeleteValue(LegacyName, false);
        }
        catch { }
    }

    public static bool IsSet()
    {
        try
        {
            using var k = Registry.CurrentUser.OpenSubKey(RunKey);
            return k?.GetValue(Name) is string s && s.Contains(ExePath, StringComparison.OrdinalIgnoreCase);
        }
        catch { return false; }
    }
}

public static class Firewall
{
    const string RuleName = "SoundTether";

    static (int code, string output) Run(string file, string args, int timeoutMs = 5000)
    {
        try
        {
            var psi = new ProcessStartInfo(file, args)
            {
                UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardOutput = true, RedirectStandardError = true,
            };
            using var p = Process.Start(psi)!;
            var outTask = p.StandardOutput.ReadToEndAsync();
            var errTask = p.StandardError.ReadToEndAsync();
            if (!p.WaitForExit(timeoutMs)) { try { p.Kill(); } catch { } return (-1, "timeout"); }
            return (p.ExitCode, outTask.Result + errTask.Result);
        }
        catch (Exception ex) { return (-1, ex.Message); }
    }

    /// <summary>Есть ли правило брандмауэра для этого exe.</summary>
    public static bool RuleExists()
    {
        var (code, output) = Run("netsh", $"advfirewall firewall show rule name=\"{RuleName}\" verbose");
        return code == 0 && output.Contains(Autostart.ExePath, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Версия правила: 2 — только частные и доменные сети (раньше было profile=any, то есть и общественные).</summary>
    public const int RuleVersion = 2;

    /// <summary>Добавляет входящие правила (TCP и UDP) для exe, только для частных и доменных сетей. Запрашивает права администратора (UAC).</summary>
    public static bool AddRule()
    {
        string exe = Autostart.ExePath;
        string cmd =
            $"netsh advfirewall firewall delete rule name=\"{RuleName}\" & " +
            $"netsh advfirewall firewall add rule name=\"{RuleName}\" dir=in action=allow program=\"{exe}\" protocol=TCP profile=private,domain remoteip=localsubnet enable=yes & " +
            $"netsh advfirewall firewall add rule name=\"{RuleName}\" dir=in action=allow program=\"{exe}\" protocol=UDP profile=private,domain remoteip=localsubnet enable=yes";
        try
        {
            var psi = new ProcessStartInfo("cmd.exe", "/c " + cmd)
            {
                UseShellExecute = true, Verb = "runas", WindowStyle = ProcessWindowStyle.Hidden,
            };
            using var p = Process.Start(psi);
            p?.WaitForExit(15000);
            return p?.ExitCode == 0;
        }
        catch { return false; } // пользователь отказал в UAC
    }

    public static string ManualInstructions(int port, int discoveryPort) =>
        L.T("fw.manual").Replace("{port}", port.ToString()).Replace("{dport}", discoveryPort.ToString());
}

/// <summary>Работа с adb: поиск и проброс порта по USB (adb reverse).</summary>
public static class Adb
{
    public static string? Find()
    {
        var candidates = new List<string>();
        string exeDir = AppContext.BaseDirectory;
        candidates.Add(Path.Combine(exeDir, "adb.exe"));
        candidates.Add(Path.Combine(exeDir, "platform-tools", "adb.exe"));
        foreach (var env in new[] { "ANDROID_HOME", "ANDROID_SDK_ROOT" })
        {
            var v = Environment.GetEnvironmentVariable(env);
            if (!string.IsNullOrEmpty(v)) candidates.Add(Path.Combine(v, "platform-tools", "adb.exe"));
        }
        candidates.Add(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Android", "Sdk", "platform-tools", "adb.exe"));
        foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            try { candidates.Add(Path.Combine(dir.Trim('"'), "adb.exe")); } catch { }
        }
        return candidates.FirstOrDefault(File.Exists);
    }

    static (int code, string output) Run(string adb, string args, int timeoutMs = 8000)
    {
        try
        {
            var psi = new ProcessStartInfo(adb, args)
            {
                UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardOutput = true, RedirectStandardError = true,
            };
            using var p = Process.Start(psi)!;
            var o = p.StandardOutput.ReadToEndAsync();
            var e = p.StandardError.ReadToEndAsync();
            if (!p.WaitForExit(timeoutMs)) { try { p.Kill(); } catch { } return (-1, "timeout"); }
            return (p.ExitCode, (o.Result + e.Result).Trim());
        }
        catch (Exception ex) { return (-1, ex.Message); }
    }

    /// <summary>Список подключённых устройств в состоянии «device».</summary>
    public static List<string> Devices(string adb)
    {
        var (code, output) = Run(adb, "devices");
        var list = new List<string>();
        if (code != 0) return list;
        foreach (var line in output.Split('\n').Skip(1))
        {
            var parts = line.Trim().Split('\t');
            if (parts.Length == 2 && parts[1].Trim() == "device") list.Add(parts[0].Trim());
        }
        return list;
    }

    /// <summary>adb reverse для всех устройств. Возвращает (число успешно настроенных, текст отчёта).</summary>
    public static (int ok, string report) ReverseAll(string adb, int port, IEnumerable<string>? only = null)
    {
        var devs = only?.ToList() ?? Devices(adb);
        if (devs.Count == 0) return (0, L.T("adb.nodevices"));
        int ok = 0;
        var sb = new System.Text.StringBuilder();
        foreach (var d in devs)
        {
            var (code, output) = Run(adb, $"-s {d} reverse tcp:{port} tcp:{port}");
            if (code == 0) { ok++; sb.AppendLine($"{d}: OK"); }
            else sb.AppendLine($"{d}: {output}");
        }
        return (ok, sb.ToString().Trim());
    }
}
