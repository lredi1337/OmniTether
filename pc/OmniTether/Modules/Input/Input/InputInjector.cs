using System.Runtime.InteropServices;

namespace MouseTether.Server.Input;

public enum MouseButton { Left, Right, Middle }

/// <summary>Куда идёт ввод. Реальная реализация — <see cref="WinInput"/>; в самопроверке подставляется запись.</summary>
public interface IInputSink
{
    void Move(int dx, int dy);
    void Wheel(int vertical, int horizontal);
    void Button(MouseButton b, bool down);
    void Key(ushort vk, bool down);
    void Unicode(char c);
}

/// <summary>
/// Ввод одного клиента: копит дробные сдвиги, помнит, что удерживается, и отпускает всё при отключении.
/// Все вызовы — под общим замком, чтобы клик не обогнал движение из другого потока.
/// </summary>
public sealed class InputContext
{
    static readonly object Gate = new();
    // All sessions targeting the same desktop share physical key state under Gate.
    sealed class Owners
    {
        public readonly Dictionary<ushort, int> Keys = new();
        public readonly Dictionary<MouseButton, int> Buttons = new();
    }
    static readonly System.Runtime.CompilerServices.ConditionalWeakTable<IInputSink, Owners> Shared = new();
    readonly Owners _owners;
    readonly IInputSink _sink;
    double _fx, _fy, _fv, _fh;
    bool _closed; // под Gate: клиент отключён, запоздавшие нажатия не принимаем
    readonly HashSet<ushort> _heldKeys = new();
    readonly HashSet<MouseButton> _heldButtons = new();

    public InputContext(IInputSink sink)
    {
        _sink = sink;
        _owners = Shared.GetValue(sink, _ => new Owners());
    }

    static bool First<T>(Dictionary<T, int> counts, T key) where T : notnull
        => (counts[key] = counts.GetValueOrDefault(key) + 1) == 1;

    static bool Last<T>(Dictionary<T, int> counts, T key) where T : notnull
    {
        if (--counts[key] > 0) return false;
        counts.Remove(key);
        return true;
    }

    public void Move(float dx, float dy)
    {
        if (!float.IsFinite(dx) || !float.IsFinite(dy)) return;
        lock (Gate)
        {
            if (_closed) return;
            _fx += Math.Clamp(dx, -4000, 4000);
            _fy += Math.Clamp(dy, -4000, 4000);
            int ix = (int)Math.Truncate(_fx), iy = (int)Math.Truncate(_fy);
            if (ix == 0 && iy == 0) return;
            _fx -= ix; _fy -= iy;
            _sink.Move(ix, iy);
        }
    }

    public void Scroll(float v, float h)
    {
        if (!float.IsFinite(v) || !float.IsFinite(h)) return;
        lock (Gate)
        {
            if (_closed) return;
            _fv += Math.Clamp(v, -12000, 12000);
            _fh += Math.Clamp(h, -12000, 12000);
            int iv = (int)Math.Truncate(_fv), ih = (int)Math.Truncate(_fh);
            if (iv == 0 && ih == 0) return;
            _fv -= iv; _fh -= ih;
            _sink.Wheel(iv, ih);
        }
    }

    public void Button(MouseButton b, string action)
    {
        lock (Gate)
        {
            if (_closed) return;
            switch (action)
            {
                case "down":
                    if (_heldButtons.Add(b) && First(_owners.Buttons, b)) _sink.Button(b, true);
                    break;
                case "up":
                    if (_heldButtons.Remove(b) && Last(_owners.Buttons, b)) _sink.Button(b, false);
                    break;
                default: // click
                    if (_heldButtons.Remove(b) && Last(_owners.Buttons, b)) _sink.Button(b, false);
                    if (_owners.Buttons.ContainsKey(b)) break;
                    _sink.Button(b, true);
                    _sink.Button(b, false);
                    break;
            }
        }
    }

    public void Text(string s)
    {
        lock (Gate)
        {
            if (_closed) return;
            foreach (char c in s)
            {
                switch (c)
                {
                    case '\n': Tap(KeyMap.VK_RETURN); break;
                    case '\r': break;
                    case '\t': Tap(KeyMap.VK_TAB); break;
                    case '\b': Tap(KeyMap.VK_BACK); break;
                    default:
                        if (!char.IsControl(c)) _sink.Unicode(c);
                        break;
                }
            }
        }
    }

    void Tap(ushort vk)
    {
        _sink.Key(vk, true);
        if (!_owners.Keys.ContainsKey(vk)) _sink.Key(vk, false);
    }

    /// <summary>Нажать и отпустить клавишу с модификаторами. Возвращает false, если клавиша неизвестна.</summary>
    public bool KeyPress(string name, IEnumerable<string>? mods)
    {
        var vk = KeyMap.Resolve(name, out bool needShift);
        if (vk == null) return false;
        lock (Gate)
        {
            if (_closed) return true;
            var pressed = new List<ushort>();
            foreach (var m in mods ?? Enumerable.Empty<string>())
            {
                var mvk = KeyMap.Resolve(m, out _);
                if (mvk is KeyMap.VK_CONTROL or KeyMap.VK_MENU or KeyMap.VK_SHIFT or KeyMap.VK_LWIN && !pressed.Contains(mvk.Value)) pressed.Add(mvk.Value);
            }
            if (needShift && !pressed.Contains(KeyMap.VK_SHIFT)) pressed.Add(KeyMap.VK_SHIFT);
            var toRelease = new List<ushort>();
            foreach (var m in pressed)
                if (!_owners.Keys.ContainsKey(m)) { _sink.Key(m, true); toRelease.Add(m); }
            Tap(vk.Value);
            for (int i = toRelease.Count - 1; i >= 0; i--) _sink.Key(toRelease[i], false);
        }
        return true;
    }

    public bool KeyHold(string name, bool down)
    {
        var vk = KeyMap.Resolve(name, out _);
        if (vk == null) return false;
        lock (Gate)
        {
            if (_closed) return true;
            if (down) { if (_heldKeys.Add(vk.Value) && First(_owners.Keys, vk.Value)) _sink.Key(vk.Value, true); }
            else if (_heldKeys.Remove(vk.Value) && Last(_owners.Keys, vk.Value)) _sink.Key(vk.Value, false);
        }
        return true;
    }

    /// <summary>Клиент отключился: отпустить всё и больше ничего от него не принимать.</summary>
    public void Close()
    {
        lock (Gate) { _closed = true; ReleaseAll(); }
    }

    /// <summary>Отпустить всё, что держит этот клиент (разрыв связи, releaseAll).</summary>
    public void ReleaseAll()
    {
        lock (Gate)
        {
            foreach (var b in _heldButtons) if (Last(_owners.Buttons, b)) _sink.Button(b, false);
            _heldButtons.Clear();
            foreach (var k in _heldKeys) if (Last(_owners.Keys, k)) _sink.Key(k, false);
            _heldKeys.Clear();
            _fx = _fy = _fv = _fh = 0;
        }
    }
}

/// <summary>Ввод в Windows через SendInput.</summary>
public sealed class WinInput : IInputSink
{
    static long _failed;
    public static long FailedEvents => Interlocked.Read(ref _failed);
    public static readonly WinInput Instance = new();

    public void Move(int dx, int dy)
    {
        if (!GetCursorPos(out var p)) return;
        int vx = GetSystemMetrics(SM_XVIRTUALSCREEN), vy = GetSystemMetrics(SM_YVIRTUALSCREEN);
        int vw = GetSystemMetrics(SM_CXVIRTUALSCREEN), vh = GetSystemMetrics(SM_CYVIRTUALSCREEN);
        if (vw <= 1 || vh <= 1) return;
        int tx = Math.Clamp(p.X + dx, vx, vx + vw - 1);
        int ty = Math.Clamp(p.Y + dy, vy, vy + vh - 1);
        // Абсолютные координаты: не зависят от скорости указателя и «повышенной точности» Windows,
        // поэтому ускорение задаёт только телефон.
        var mi = new MOUSEINPUT
        {
            dx = ToAbs(tx - vx, vw), dy = ToAbs(ty - vy, vh),
            dwFlags = MOUSEEVENTF_MOVE | MOUSEEVENTF_ABSOLUTE | MOUSEEVENTF_VIRTUALDESK | MOUSEEVENTF_MOVE_NOCOALESCE,
        };
        Send(mi);
        // округление нормированных координат может дать ±1 пиксель — поправляем
        if (GetCursorPos(out var q) && (q.X != tx || q.Y != ty) && Math.Abs(q.X - tx) <= 1 && Math.Abs(q.Y - ty) <= 1)
            SetCursorPos(tx, ty);
    }

    /// <summary>Пиксель → 0..65535 так, чтобы Windows вернула ровно этот пиксель.</summary>
    // Windows считает пиксель как floor(a·size/65536), поэтому округляем вверх.
    static int ToAbs(int px, int size) => (int)Math.Min(65535, ((long)px * 65536 + size - 1) / size);

    public void Wheel(int vertical, int horizontal)
    {
        if (vertical != 0) Send(new MOUSEINPUT { mouseData = vertical, dwFlags = MOUSEEVENTF_WHEEL });
        if (horizontal != 0) Send(new MOUSEINPUT { mouseData = horizontal, dwFlags = MOUSEEVENTF_HWHEEL });
    }

    public void Button(MouseButton b, bool down)
    {
        uint f = b switch
        {
            MouseButton.Right => down ? MOUSEEVENTF_RIGHTDOWN : MOUSEEVENTF_RIGHTUP,
            MouseButton.Middle => down ? MOUSEEVENTF_MIDDLEDOWN : MOUSEEVENTF_MIDDLEUP,
            _ => down ? MOUSEEVENTF_LEFTDOWN : MOUSEEVENTF_LEFTUP,
        };
        Send(new MOUSEINPUT { dwFlags = f });
    }

    public void Key(ushort vk, bool down)
    {
        uint flags = down ? 0 : KEYEVENTF_KEYUP;
        if (KeyMap.IsExtended(vk)) flags |= KEYEVENTF_EXTENDEDKEY;
        // скан-код нужен играм и программам, которые читают его вместо VK
        ushort scan = vk switch
        {
            0x2C => 0x37, // PrintScreen = E0 37
            0x13 => 0x45, // Pause
            _ => (ushort)(MapVirtualKeyW(vk, MAPVK_VK_TO_VSC) & 0xFF),
        };
        SendKey(new KEYBDINPUT { wVk = vk, wScan = scan, dwFlags = flags });
    }

    public void Unicode(char c)
    {
        SendKey(new KEYBDINPUT { wScan = c, dwFlags = KEYEVENTF_UNICODE });
        SendKey(new KEYBDINPUT { wScan = c, dwFlags = KEYEVENTF_UNICODE | KEYEVENTF_KEYUP });
    }

    static void Send(MOUSEINPUT mi)
    {
        var inp = new INPUT { type = INPUT_MOUSE, u = new InputUnion { mi = mi } };
        if (SendInput(1, ref inp, Marshal.SizeOf<INPUT>()) != 1) Interlocked.Increment(ref _failed);
    }

    static void SendKey(KEYBDINPUT ki)
    {
        var inp = new INPUT { type = INPUT_KEYBOARD, u = new InputUnion { ki = ki } };
        if (SendInput(1, ref inp, Marshal.SizeOf<INPUT>()) != 1) Interlocked.Increment(ref _failed);
    }

    // ── Win32 ──
    const uint INPUT_MOUSE = 0, INPUT_KEYBOARD = 1;
    const uint MOUSEEVENTF_MOVE = 0x0001, MOUSEEVENTF_LEFTDOWN = 0x0002, MOUSEEVENTF_LEFTUP = 0x0004,
        MOUSEEVENTF_RIGHTDOWN = 0x0008, MOUSEEVENTF_RIGHTUP = 0x0010, MOUSEEVENTF_MIDDLEDOWN = 0x0020, MOUSEEVENTF_MIDDLEUP = 0x0040,
        MOUSEEVENTF_WHEEL = 0x0800, MOUSEEVENTF_HWHEEL = 0x1000, MOUSEEVENTF_MOVE_NOCOALESCE = 0x2000,
        MOUSEEVENTF_VIRTUALDESK = 0x4000, MOUSEEVENTF_ABSOLUTE = 0x8000;
    const uint KEYEVENTF_EXTENDEDKEY = 0x1, KEYEVENTF_KEYUP = 0x2, KEYEVENTF_UNICODE = 0x4;
    const uint MAPVK_VK_TO_VSC = 0;
    const int SM_XVIRTUALSCREEN = 76, SM_YVIRTUALSCREEN = 77, SM_CXVIRTUALSCREEN = 78, SM_CYVIRTUALSCREEN = 79;

    [StructLayout(LayoutKind.Sequential)] struct POINT { public int X, Y; }

    [StructLayout(LayoutKind.Sequential)]
    struct MOUSEINPUT { public int dx, dy; public int mouseData; public uint dwFlags, time; public IntPtr dwExtraInfo; }

    [StructLayout(LayoutKind.Sequential)]
    struct KEYBDINPUT { public ushort wVk, wScan; public uint dwFlags, time; public IntPtr dwExtraInfo; }

    [StructLayout(LayoutKind.Sequential)]
    struct HARDWAREINPUT { public uint uMsg; public ushort wParamL, wParamH; }

    [StructLayout(LayoutKind.Explicit)]
    struct InputUnion { [FieldOffset(0)] public MOUSEINPUT mi; [FieldOffset(0)] public KEYBDINPUT ki; [FieldOffset(0)] public HARDWAREINPUT hi; }

    [StructLayout(LayoutKind.Sequential)]
    struct INPUT { public uint type; public InputUnion u; }

    [DllImport("user32.dll", SetLastError = true)] static extern uint SendInput(uint n, ref INPUT input, int size);
    [DllImport("user32.dll")] static extern bool GetCursorPos(out POINT p);
    [DllImport("user32.dll")] static extern bool SetCursorPos(int x, int y);
    [DllImport("user32.dll")] static extern int GetSystemMetrics(int i);
    [DllImport("user32.dll")] static extern uint MapVirtualKeyW(uint code, uint type);

    public static (int x, int y) CursorPos() => GetCursorPos(out var p) ? (p.X, p.Y) : (0, 0);
    public static void SetCursor(int x, int y) => SetCursorPos(x, y);
}
