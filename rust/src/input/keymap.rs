//! Имена клавиш протокола → виртуальные коды Windows.

use windows_sys::Win32::UI::Input::KeyboardAndMouse::VkKeyScanW;

pub const VK_BACK: u16 = 0x08;
pub const VK_TAB: u16 = 0x09;
pub const VK_RETURN: u16 = 0x0D;
pub const VK_SHIFT: u16 = 0x10;
pub const VK_CONTROL: u16 = 0x11;
pub const VK_MENU: u16 = 0x12;
pub const VK_LWIN: u16 = 0x5B;

/// Клавиши, которым нужен флаг KEYEVENTF_EXTENDEDKEY.
pub fn is_extended(vk: u16) -> bool {
    matches!(vk, 0x21..=0x28 | 0x2C..=0x2E | 0x5B..=0x5D | 0x6F | 0x90 | 0xA6..=0xB7)
}

fn named(name: &str) -> Option<u16> {
    Some(match name {
        "enter" => VK_RETURN,
        "esc" | "escape" => 0x1B,
        "tab" => VK_TAB,
        "backspace" => VK_BACK,
        "delete" | "del" => 0x2E,
        "insert" => 0x2D,
        "home" => 0x24,
        "end" => 0x23,
        "pgup" => 0x21,
        "pgdn" => 0x22,
        "up" => 0x26,
        "down" => 0x28,
        "left" => 0x25,
        "right" => 0x27,
        "space" => 0x20,
        "capslock" => 0x14,
        "printscreen" => 0x2C,
        "menu" => 0x5D,
        "pause" => 0x13,
        "ctrl" | "control" => VK_CONTROL,
        "alt" => VK_MENU,
        "shift" => VK_SHIFT,
        "win" | "meta" => VK_LWIN,
        "play" => 0xB3,
        "next" => 0xB0,
        "prev" => 0xB1,
        "stop" => 0xB2,
        "volup" => 0xAF,
        "voldown" => 0xAE,
        "mute" => 0xAD,
        _ => {
            let n: u16 = name.strip_prefix('f')?.parse().ok()?;
            return (1..=24).contains(&n).then_some(0x6F + n);
        }
    })
}

// ЙЦУКЕН → QWERTY: та же физическая клавиша (для Ctrl+С = Ctrl+C и т. п.). Только буквы: «.» и «,» с английской
// клавиатуры должны остаться собой. В конце — буквы украинской и белорусской раскладок.
const RU: &str = "йцукенгшщзхъфывапролджэячсмитьбюёіїєґў";
const EN: &str = "qwertyuiop[]asdfghjkl;'zxcvbnm,.`s]'\\o";

// Знаки препинания — по физическим клавишам US-раскладки: с русской раскладкой VkKeyScan не находит «[», «'», «`»
// и путает «/».
const PUNCT: [(u16, char, char); 11] = [
    (0xC0, '`', '~'),
    (0xBD, '-', '_'),
    (0xBB, '=', '+'),
    (0xDB, '[', '{'),
    (0xDD, ']', '}'),
    (0xDC, '\\', '|'),
    (0xBA, ';', ':'),
    (0xDE, '\'', '"'),
    (0xBC, ',', '<'),
    (0xBE, '.', '>'),
    (0xBF, '/', '?'),
];
/// Символы над цифрами 0…9.
const DIGITS: &str = ")!@#$%^&*(";

/// Код клавиши и признак «набирается с Shift» (например «?»). None — неизвестная клавиша.
pub fn resolve(name: &str) -> Option<(u16, bool)> {
    let mut chars = name.chars();
    let (Some(c), None) = (chars.next(), chars.next()) else {
        return named(&name.to_ascii_lowercase()).map(|vk| (vk, false));
    };
    let lower = c.to_lowercase().next().unwrap_or(c);
    let c = RU.chars().position(|r| r == lower).and_then(|i| EN.chars().nth(i)).unwrap_or(c);
    if c.is_ascii_alphanumeric() || c == ' ' {
        return Some((c.to_ascii_uppercase() as u16, false));
    }
    if let Some(&(vk, plain, _)) = PUNCT.iter().find(|(_, plain, shifted)| c == *plain || c == *shifted) {
        return Some((vk, c != plain));
    }
    if let Some(i) = DIGITS.find(c) {
        return Some((0x30 + i as u16, true));
    }
    // прочие символы — по раскладке (без AltGr-сочетаний)
    let unit = u16::try_from(c as u32).ok()?;
    // SAFETY: функция без указателей
    let r = unsafe { VkKeyScanW(unit) };
    (r != -1 && r & 0x600 == 0).then_some(((r & 0xFF) as u16, r & 0x100 != 0))
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn keys() {
        assert_eq!(RU.chars().count(), EN.chars().count());
        for (a, b) in [("і", "s"), ("ї", "]"), ("є", "'"), ("С", "c"), ("Ё", "`"), ("ґ", "\\")] {
            assert_eq!(resolve(a), resolve(b), "{a}");
        }
        for (name, want) in [
            ("a", Some((0x41, false))),
            ("5", Some((0x35, false))),
            ("?", Some((0xBF, true))),
            ("!", Some((0x31, true))),
            (")", Some((0x30, true))),
            ("F1", Some((0x70, false))),
            ("f24", Some((0x87, false))),
            ("f25", None),
            ("Enter", Some((VK_RETURN, false))),
            ("", None),
            ("нет", None),
        ] {
            assert_eq!(resolve(name), want, "{name}");
        }
    }
}
