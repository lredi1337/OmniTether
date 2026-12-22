using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace CamTether.Server.Video;

/// <summary>
/// Нативные DLL вшиты в exe. При запуске раскладываются в %LOCALAPPDATA%\CamTether\bin\&lt;хеш&gt;\ — папка зависит
/// от содержимого: новая версия не мешает старой, которую ещё держит открытой Zoom или браузер.
/// </summary>
public static class NativeFiles
{
    public static string Root => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "CamTether", "bin");

    static readonly object Lock = new();
    static string? _dir;

    /// <summary>Папка с распакованными DLL (x64\…, x86\…).</summary>
    public static string Dir
    {
        get
        {
            lock (Lock)
            {
                if (_dir != null) return _dir;
                var asm = Assembly.GetExecutingAssembly();
                var names = asm.GetManifestResourceNames().Where(n => n.StartsWith("native.")).OrderBy(n => n).ToList();
                using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                var blobs = new Dictionary<string, byte[]>();
                foreach (var n in names)
                {
                    using var s = asm.GetManifestResourceStream(n)!;
                    using var ms = new MemoryStream();
                    s.CopyTo(ms);
                    blobs[n] = ms.ToArray();
                    sha.AppendData(System.Text.Encoding.UTF8.GetBytes(n));
                    sha.AppendData(blobs[n]);
                }
                string hash = Convert.ToHexString(sha.GetHashAndReset())[..12].ToLowerInvariant();
                string dir = Path.Combine(Root, hash);
                foreach (var (n, data) in blobs)
                {
                    // native.x64.CamTetherCam.dll → x64\CamTetherCam.dll
                    var parts = n.Split('.', 3);
                    string path = Path.Combine(dir, parts[1], parts[2]);
                    // сравниваем содержимое целиком (файлы маленькие): испорченную или подменённую DLL того же размера переписываем
                    if (File.Exists(path) && new FileInfo(path).Length == data.Length && File.ReadAllBytes(path).AsSpan().SequenceEqual(data)) continue;
                    Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                    var tmp = path + ".tmp";
                    File.WriteAllBytes(tmp, data);
                    File.Move(tmp, path, true);
                }
                _dir = dir;
                return dir;
            }
        }
    }

    public static string CamDll(bool x86) => Path.Combine(Dir, x86 ? "x86" : "x64", "CamTetherCam.dll");

    /// <summary>Удалить папки прежних версий (те, что ещё заняты чужими программами, останутся до следующего раза).</summary>
    public static void CleanupOld(string? keep)
    {
        try
        {
            foreach (var d in Directory.GetDirectories(Root))
            {
                if (string.Equals(Path.GetFullPath(d).TrimEnd('\\'), Path.GetFullPath(Dir).TrimEnd('\\'), StringComparison.OrdinalIgnoreCase)) continue;
                if (keep != null && keep.StartsWith(Path.GetFullPath(d), StringComparison.OrdinalIgnoreCase)) continue;
                try { Directory.Delete(d, true); } catch { }
            }
        }
        catch { }
    }

    static bool _resolver;
    /// <summary>DllImport("CamTetherCodec") ищет DLL в распакованной папке.</summary>
    public static void InstallResolver()
    {
        if (_resolver) return;
        _resolver = true;
        NativeLibrary.SetDllImportResolver(typeof(NativeFiles).Assembly, (name, _, _) =>
            name == Codec.Lib ? NativeLibrary.Load(Path.Combine(Dir, "x64", "CamTetherCodec.dll")) : IntPtr.Zero);
    }
}

/// <summary>Функции CamTetherCodec.dll (native/codec/codec.cpp).</summary>
public static unsafe class Codec
{
    public const string Lib = "CamTetherCodec";

    [DllImport(Lib)] public static extern IntPtr ctd_create(int w, int h);
    [DllImport(Lib)] public static extern void ctd_destroy(IntPtr d);
    [DllImport(Lib)] public static extern int ctd_decode(IntPtr d, byte* data, int len, long pts100ns, byte* outBuf, int cap, out int w, out int h);
    [DllImport(Lib)] public static extern void ctd_flush(IntPtr d);

    [DllImport(Lib)] public static extern IntPtr cts_create();
    [DllImport(Lib)] public static extern int cts_write(IntPtr s, byte* nv12, int w, int h, int rot, int mirror, int fps);
    [DllImport(Lib)] public static extern void cts_idle(IntPtr s);
    [DllImport(Lib)] public static extern void cts_close(IntPtr s);
    [DllImport(Lib)] public static extern long cts_reader_age(IntPtr s);
    [DllImport(Lib)] public static extern void cts_set_state(IntPtr s, int state);

    [DllImport(Lib)] public static extern void ct_render_bgra(byte* nv12, int sw, int sh, int rot, int mirror, byte* dst, int dw, int dh, int stride);
    [DllImport(Lib)] public static extern void ct_render(byte* nv12, int sw, int sh, int rot, int mirror, byte* dst, int dw, int dh, int stride, int fmt, int bottomUp);
}
