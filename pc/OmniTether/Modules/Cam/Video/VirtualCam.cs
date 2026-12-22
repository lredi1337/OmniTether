using System.Diagnostics;
using Microsoft.Win32;

namespace CamTether.Server.Video;

/// <summary>
/// Виртуальная камера «CamTether»: фильтр DirectShow (CamTetherCam.dll) регистрируется для текущего пользователя —
/// права администратора не нужны. Кадры фильтр берёт из общей памяти, которую пишет <see cref="Output"/>.
/// </summary>
public static class VirtualCam
{
    public const string Clsid = "{5BF40252-FC5E-41A3-BE5F-83684746EB7C}";
    public const string DeviceName = "CamTether";

    public static readonly FrameOutput Output = new();

    static string? RegisteredPath(RegistryView view, RegistryHive hive)
    {
        try
        {
            using var b = RegistryKey.OpenBaseKey(hive, view);
            string sub = hive == RegistryHive.CurrentUser ? @"Software\Classes\CLSID\" : @"SOFTWARE\Classes\CLSID\";
            using var k = b.OpenSubKey(sub + Clsid + @"\InprocServer32");
            return k?.GetValue(null) as string;
        }
        catch { return null; }
    }

    /// <summary>Путь, по которому камера зарегистрирована для 64-битных программ (null — не установлена).</summary>
    public static string? InstalledPath64 => RegisteredPath(RegistryView.Registry64, RegistryHive.CurrentUser);
    public static string? InstalledPath32 => RegisteredPath(RegistryView.Registry32, RegistryHive.CurrentUser);

    /// <summary>Установлена ли камера (для пользователя, из этой версии программы, файлы на месте).</summary>
    public static bool IsCurrent
    {
        get
        {
            string? p64 = InstalledPath64, p32 = InstalledPath32;
            return p64 != null && p32 != null && File.Exists(p64) && File.Exists(p32)
                && string.Equals(p64, NativeFiles.CamDll(false), StringComparison.OrdinalIgnoreCase)
                && string.Equals(p32, NativeFiles.CamDll(true), StringComparison.OrdinalIgnoreCase);
        }
    }

    public static bool IsInstalled => InstalledPath64 is { } p && File.Exists(p);

    static int Regsvr32(bool x86, string args)
    {
        string win = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        // 32-битная DLL регистрируется 32-битным regsvr32 (из SysWOW64), 64-битная — из System32
        string exe = Path.Combine(win, x86 ? "SysWOW64" : "System32", "regsvr32.exe");
        if (x86 && !File.Exists(exe)) return 0; // 32-битной Windows уже не бывает, но мало ли
        var psi = new ProcessStartInfo(exe, args) { UseShellExecute = false, CreateNoWindow = true };
        using var p = Process.Start(psi)!;
        if (!p.WaitForExit(20000)) { try { p.Kill(); } catch { } return -1; }
        return p.ExitCode;
    }

    /// <summary>Установить (или обновить) камеру для текущего пользователя. Возвращает текст ошибки или null.</summary>
    public static string? Install()
    {
        try
        {
            int r64 = Regsvr32(false, $"/s /n /i:user \"{NativeFiles.CamDll(false)}\"");
            int r32 = Regsvr32(true, $"/s /n /i:user \"{NativeFiles.CamDll(true)}\"");
            if (r64 != 0) return $"regsvr32 (64-бит) завершился с кодом {r64}";
            if (r32 != 0) return $"regsvr32 (32-бит) завершился с кодом {r32}";
            if (!IsCurrent) return "регистрация не сохранилась";
            NativeFiles.CleanupOld(null); // прежние версии DLL, если их уже никто не держит
            return null;
        }
        catch (Exception ex) { return ex.Message; }
    }

    /// <summary>Удалить камеру из системы.</summary>
    public static string? Uninstall()
    {
        try
        {
            var p64 = InstalledPath64;
            var p32 = InstalledPath32;
            if (p64 != null) Regsvr32(false, $"/s /u /n /i:user \"{(File.Exists(p64) ? p64 : NativeFiles.CamDll(false))}\"");
            if (p32 != null) Regsvr32(true, $"/s /u /n /i:user \"{(File.Exists(p32) ? p32 : NativeFiles.CamDll(true))}\"");
            return InstalledPath64 == null ? null : "камера осталась в реестре";
        }
        catch (Exception ex) { return ex.Message; }
    }
}

/// <summary>Запись кадров в общую память для виртуальной камеры.</summary>
public sealed unsafe class FrameOutput : IDisposable
{
    readonly object _lock = new();
    IntPtr _shm;
    public long Written { get; private set; }

    /// <summary>Почему камера не работает; null — всё в порядке.</summary>
    public string? Problem { get; private set; }

    public bool Open()
    {
        lock (_lock)
        {
            if (_shm != IntPtr.Zero) return true;
            try { _shm = Codec.cts_create(); }
            catch (Exception ex)
            {
                // Windows N без Media Feature Pack или антивирус убрал DLL: без камеры остальное должно работать
                Problem = "не загрузился видеокодек. Если у вас Windows N, установите «Пакет компонентов мультимедиа» (Media Feature Pack), " +
                          $"иначе проверьте, не удалил ли файлы антивирус. ({ex.Message.Trim()})";
                return false;
            }
            Problem = _shm == IntPtr.Zero ? "не удалось открыть общую память виртуальной камеры" : null;
            return _shm != IntPtr.Zero;
        }
    }

    public void Write(byte[] nv12, int w, int h, int rot, bool mirror, int fps)
    {
        lock (_lock)
        {
            if (_shm == IntPtr.Zero) return;
            fixed (byte* p = nv12) Codec.cts_write(_shm, p, w, h, rot, mirror ? 1 : 0, fps);
            Written++;
        }
    }

    /// <summary>Сколько мс назад камеру читала какая-нибудь программа; -1 — не читала.</summary>
    public long ReaderAgeMs
    {
        get { lock (_lock) return _shm == IntPtr.Zero ? -1 : Codec.cts_reader_age(_shm); }
    }

    int _state = -1;
    /// <summary>Заставка без кадров: 0 — «откройте CamTether на телефоне», 1 — «включаем камеру телефона».</summary>
    public void SetState(int state)
    {
        lock (_lock)
        {
            if (_shm == IntPtr.Zero || state == _state) return;
            _state = state;
            Codec.cts_set_state(_shm, state);
        }
    }

    /// <summary>Нет активного телефона — камера показывает заставку.</summary>
    public void Idle()
    {
        lock (_lock) if (_shm != IntPtr.Zero) Codec.cts_idle(_shm);
    }

    public void Dispose()
    {
        lock (_lock)
        {
            if (_shm != IntPtr.Zero) Codec.cts_close(_shm);
            _shm = IntPtr.Zero;
            _state = -1;
        }
    }
}
