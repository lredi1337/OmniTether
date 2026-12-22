namespace MouseTether.Server.Input;

/// <summary>Имена клавиш протокола → виртуальные коды Windows.</summary>
public static class KeyMap
{
    public const ushort VK_BACK = 0x08, VK_TAB = 0x09, VK_RETURN = 0x0D, VK_SHIFT = 0x10, VK_CONTROL = 0x11, VK_MENU = 0x12,
        VK_LWIN = 0x5B, VK_SPACE = 0x20;

    static readonly Dictionary<string, ushort> Named = new(StringComparer.OrdinalIgnoreCase)
    {
        ["enter"] = VK_RETURN, ["esc"] = 0x1B, ["escape"] = 0x1B, ["tab"] = VK_TAB, ["backspace"] = VK_BACK,
        ["delete"] = 0x2E, ["del"] = 0x2E, ["insert"] = 0x2D, ["home"] = 0x24, ["end"] = 0x23, ["pgup"] = 0x21, ["pgdn"] = 0x22,
        ["up"] = 0x26, ["down"] = 0x28, ["left"] = 0x25, ["right"] = 0x27, ["space"] = VK_SPACE,
        ["capslock"] = 0x14, ["printscreen"] = 0x2C, ["menu"] = 0x5D, ["pause"] = 0x13,
        ["ctrl"] = VK_CONTROL, ["control"] = VK_CONTROL, ["alt"] = VK_MENU, ["shift"] = VK_SHIFT, ["win"] = VK_LWIN, ["meta"] = VK_LWIN,
        ["play"] = 0xB3, ["next"] = 0xB0, ["prev"] = 0xB1, ["stop"] = 0xB2,
        ["volup"] = 0xAF, ["voldown"] = 0xAE, ["mute"] = 0xAD,
    };

    /// <summary>Клавиши, которым нужен флаг KEYEVENTF_EXTENDEDKEY.</summary>
    public static bool IsExtended(ushort vk) => vk is 0x21 or 0x22 or 0x23 or 0x24 or 0x25 or 0x26 or 0x27 or 0x28
        or 0x2D or 0x2E or 0x5B or 0x5C or 0x5D or 0x2C or (>= 0xA6 and <= 0xB7) or 0x6F or 0x90;

    // ЙЦУКЕН → QWERTY: та же физическая клавиша (для Ctrl+С = Ctrl+C и т. п.). Только буквы:
    // «.» и «,» с английской клавиатуры должны остаться собой.
    // В конце — буквы украинской и белорусской раскладок.
    const string Ru = "йцукенгшщзхъфывапролджэячсмитьбюёіїєґў";
    const string En = "qwertyuiop[]asdfghjkl;'zxcvbnm,.`s]'\\o";

    // Знаки препинания — по физическим клавишам US-раскладки, а не по раскладке потока сервера
    // (с русской раскладкой VkKeyScan не находит «[», «'», «`» и путает «/»).
    static readonly Dictionary<char, (ushort vk, bool shift)> Punct = new()
    {
        ['`'] = (0xC0, false), ['~'] = (0xC0, true), ['-'] = (0xBD, false), ['_'] = (0xBD, true),
        ['='] = (0xBB, false), ['+'] = (0xBB, true), ['['] = (0xDB, false), ['{'] = (0xDB, true),
        [']'] = (0xDD, false), ['}'] = (0xDD, true), ['\\'] = (0xDC, false), ['|'] = (0xDC, true),
        [';'] = (0xBA, false), [':'] = (0xBA, true), ['\''] = (0xDE, false), ['"'] = (0xDE, true),
        [','] = (0xBC, false), ['<'] = (0xBC, true), ['.'] = (0xBE, false), ['>'] = (0xBE, true),
        ['/'] = (0xBF, false), ['?'] = (0xBF, true),
        ['!'] = (0x31, true), ['@'] = (0x32, true), ['#'] = (0x33, true), ['$'] = (0x34, true), ['%'] = (0x35, true),
        ['^'] = (0x36, true), ['&'] = (0x37, true), ['*'] = (0x38, true), ['('] = (0x39, true), [')'] = (0x30, true),
    };

    /// <summary>VK для имени клавиши; null — неизвестная клавиша. shift — символ набирается с Shift (например «?»).</summary>
    public static ushort? Resolve(string name, out bool shift)
    {
        shift = false;
        if (string.IsNullOrEmpty(name)) return null;
        if (Named.TryGetValue(name, out var vk)) return vk;
        if (name.Length >= 2 && (name[0] == 'f' || name[0] == 'F') && int.TryParse(name.AsSpan(1), out int fn) && fn is >= 1 and <= 24)
            return (ushort)(0x70 + fn - 1);
        if (name.Length != 1) return null;

        char c = name[0];
        int ru = Ru.IndexOf(char.ToLowerInvariant(c));
        if (ru >= 0) c = En[ru];
        if (c is >= 'a' and <= 'z') return (ushort)char.ToUpperInvariant(c);
        if (c is >= 'A' and <= 'Z') return c;
        if (c is >= '0' and <= '9') return c;
        if (c == ' ') return VK_SPACE;
        if (Punct.TryGetValue(c, out var pk)) { shift = pk.shift; return pk.vk; }
        // прочие символы — по раскладке (без AltGr-сочетаний)
        short r = VkKeyScanW(c);
        if (r == -1 || (r & 0x600) != 0) return null;
        shift = (r & 0x100) != 0;
        return (ushort)(r & 0xFF);
    }

    [System.Runtime.InteropServices.DllImport("user32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    static extern short VkKeyScanW(char ch);
}
