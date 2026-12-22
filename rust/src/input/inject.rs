//! Ввод одного телефона и его передача в Windows.

use std::{
    collections::{BTreeMap, BTreeSet},
    mem::size_of,
    sync::{Arc, Mutex},
};

use windows_sys::Win32::{
    Foundation::POINT,
    UI::{
        Input::KeyboardAndMouse::*,
        WindowsAndMessaging::{GetCursorPos, GetSystemMetrics, SM_CXVIRTUALSCREEN, SM_CYVIRTUALSCREEN, SM_XVIRTUALSCREEN, SM_YVIRTUALSCREEN, SetCursorPos},
    },
};

use super::keymap::{self, VK_BACK, VK_CONTROL, VK_LWIN, VK_MENU, VK_RETURN, VK_SHIFT, VK_TAB, resolve};

#[derive(Clone, Copy, PartialEq, Eq, PartialOrd, Ord, Debug)]
pub enum Button {
    Left,
    Right,
    Middle,
}

/// Куда идёт ввод: [`WinInput`] или запись в проверке.
pub trait Sink: Send + Sync + 'static {
    fn move_by(&self, dx: i32, dy: i32);
    fn wheel(&self, vertical: i32, horizontal: i32);
    fn button(&self, b: Button, down: bool);
    fn key(&self, vk: u16, down: bool);
    fn unicode(&self, unit: u16);
}

/// Кнопки и клавиши, нажатые телефонами: несколько телефонов делят одну мышь и клавиатуру.
#[derive(Default)]
struct Shared {
    keys: BTreeMap<u16, usize>,
    buttons: BTreeMap<Button, usize>,
}

/// Первый нажал — нажимаем.
fn first<T: Ord>(counts: &mut BTreeMap<T, usize>, k: T) -> bool {
    let n = counts.entry(k).or_default();
    *n += 1;
    *n == 1
}

/// Последний отпустил — отпускаем.
fn last<T: Ord>(counts: &mut BTreeMap<T, usize>, k: T) -> bool {
    let Some(n) = counts.get_mut(&k) else { return false };
    *n -= 1;
    let done = *n == 0;
    if done {
        counts.remove(&k);
    }
    done
}

pub struct Desktop {
    sink: Box<dyn Sink>,
    /// Одна блокировка на весь ввод, чтобы клик не обогнал движение из другого потока.
    shared: Mutex<Shared>,
}

impl Desktop {
    pub fn new(sink: impl Sink) -> Arc<Self> {
        Arc::new(Self { sink: Box::new(sink), shared: Default::default() })
    }

    fn tap(&self, sh: &Shared, vk: u16) {
        self.sink.key(vk, true);
        if !sh.keys.contains_key(&vk) {
            self.sink.key(vk, false);
        }
    }
}

#[derive(Default)]
struct Held {
    /// Телефон отключён: запоздавшие нажатия не принимаем.
    closed: bool,
    /// Накопленные дробные сдвиги.
    motion: [f64; 2],
    wheel: [f64; 2],
    keys: BTreeSet<u16>,
    buttons: BTreeSet<Button>,
}

/// Целая часть накопленного сдвига; дробная остаётся на следующий раз.
fn take_whole(acc: &mut [f64; 2], add: [f32; 2], limit: f64) -> Option<(i32, i32)> {
    if !add.iter().all(|v| v.is_finite()) {
        return None;
    }
    let mut out = [0; 2];
    for i in 0..2 {
        acc[i] += f64::from(add[i]).clamp(-limit, limit);
        out[i] = acc[i].trunc() as i32;
        acc[i] -= f64::from(out[i]);
    }
    (out != [0, 0]).then_some((out[0], out[1]))
}

/// Ввод одного телефона: помнит, что он удерживает, и отпускает всё при отключении.
pub struct Input {
    desk: Arc<Desktop>,
    held: Mutex<Held>, // берётся после desk.shared
}

impl Input {
    pub fn new(desk: Arc<Desktop>) -> Self {
        Self { desk, held: Default::default() }
    }

    fn with(&self, f: impl FnOnce(&Desktop, &mut Shared, &mut Held)) {
        let mut sh = self.desk.shared.lock().unwrap();
        let mut h = self.held.lock().unwrap();
        if !h.closed {
            f(&self.desk, &mut sh, &mut h);
        }
    }

    pub fn move_by(&self, dx: f32, dy: f32) {
        self.with(|d, _, h| {
            if let Some((x, y)) = take_whole(&mut h.motion, [dx, dy], 4000.0) {
                d.sink.move_by(x, y);
            }
        });
    }

    pub fn scroll(&self, vertical: f32, horizontal: f32) {
        self.with(|d, _, h| {
            if let Some((v, w)) = take_whole(&mut h.wheel, [vertical, horizontal], 12000.0) {
                d.sink.wheel(v, w);
            }
        });
    }

    /// `action`: down, up или click.
    pub fn button(&self, b: Button, action: &str) {
        self.with(|d, sh, h| {
            if action == "down" {
                if h.buttons.insert(b) && first(&mut sh.buttons, b) {
                    d.sink.button(b, true);
                }
                return;
            }
            if h.buttons.remove(&b) && last(&mut sh.buttons, b) {
                d.sink.button(b, false);
            }
            if action != "up" && !sh.buttons.contains_key(&b) {
                d.sink.button(b, true);
                d.sink.button(b, false);
            }
        });
    }

    pub fn text(&self, s: &str) {
        self.with(|d, sh, _| {
            for c in s.chars() {
                match c {
                    '\n' => d.tap(sh, VK_RETURN),
                    '\t' => d.tap(sh, VK_TAB),
                    '\u{8}' => d.tap(sh, VK_BACK),
                    c if c.is_control() => {}
                    c => c.encode_utf16(&mut [0; 2]).iter().for_each(|&u| d.sink.unicode(u)),
                }
            }
        });
    }

    /// Нажать и отпустить клавишу с модификаторами. false — клавиша неизвестна.
    pub fn key_press(&self, name: &str, mods: &[String]) -> bool {
        let Some((vk, shift)) = resolve(name) else { return false };
        self.with(|d, sh, _| {
            let mut pressed: Vec<u16> = vec![];
            let named = mods.iter().filter_map(|m| resolve(m)).map(|(m, _)| m);
            for m in named.chain(shift.then_some(VK_SHIFT)) {
                if matches!(m, VK_CONTROL | VK_MENU | VK_SHIFT | VK_LWIN) && !pressed.contains(&m) {
                    pressed.push(m);
                }
            }
            pressed.retain(|m| !sh.keys.contains_key(m)); // уже удерживаемые не трогаем
            pressed.iter().for_each(|&m| d.sink.key(m, true));
            d.tap(sh, vk);
            pressed.iter().rev().for_each(|&m| d.sink.key(m, false));
        });
        true
    }

    pub fn key_hold(&self, name: &str, down: bool) {
        let Some((vk, _)) = resolve(name) else { return };
        self.with(|d, sh, h| {
            let changed = if down { h.keys.insert(vk) && first(&mut sh.keys, vk) } else { h.keys.remove(&vk) && last(&mut sh.keys, vk) };
            if changed {
                d.sink.key(vk, down);
            }
        });
    }

    /// Отпустить всё, что держит этот телефон.
    pub fn release_all(&self) {
        self.with(release);
    }

    /// Телефон отключился: отпустить всё и больше ничего от него не принимать.
    pub fn close(&self) {
        self.with(|d, sh, h| {
            release(d, sh, h);
            h.closed = true;
        });
    }
}

fn release(d: &Desktop, sh: &mut Shared, h: &mut Held) {
    let was = std::mem::take(h);
    was.buttons.into_iter().filter(|&b| last(&mut sh.buttons, b)).for_each(|b| d.sink.button(b, false));
    was.keys.into_iter().filter(|&k| last(&mut sh.keys, k)).for_each(|k| d.sink.key(k, false));
}

/// Ввод в Windows через SendInput.
pub struct WinInput;

fn send(i: INPUT) {
    // SAFETY: передаём одну правильно заполненную структуру и её размер
    unsafe { SendInput(1, &i, size_of::<INPUT>() as i32) };
}

fn send_mouse(dx: i32, dy: i32, data: i32, flags: MOUSE_EVENT_FLAGS) {
    let mi = MOUSEINPUT { dx, dy, mouseData: data as _, dwFlags: flags, time: 0, dwExtraInfo: 0 };
    send(INPUT { r#type: INPUT_MOUSE, Anonymous: INPUT_0 { mi } });
}

fn send_key(vk: u16, scan: u16, flags: KEYBD_EVENT_FLAGS) {
    let ki = KEYBDINPUT { wVk: vk, wScan: scan, dwFlags: flags, time: 0, dwExtraInfo: 0 };
    send(INPUT { r#type: INPUT_KEYBOARD, Anonymous: INPUT_0 { ki } });
}

fn cursor() -> Option<(i32, i32)> {
    let mut p = POINT { x: 0, y: 0 };
    // SAFETY: функция заполняет переданную структуру
    (unsafe { GetCursorPos(&mut p) } != 0).then_some((p.x, p.y))
}

/// Пиксель → 0..65535 так, чтобы Windows вернула ровно этот пиксель: она считает floor(a·size/65536), поэтому округляем вверх.
fn to_abs(px: i32, size: i32) -> i32 {
    ((i64::from(px) * 65536 + i64::from(size) - 1) / i64::from(size)).min(65535) as i32
}

impl Sink for WinInput {
    fn move_by(&self, dx: i32, dy: i32) {
        let Some((x, y)) = cursor() else { return };
        // SAFETY: функция без указателей
        let [vx, vy, vw, vh] = [SM_XVIRTUALSCREEN, SM_YVIRTUALSCREEN, SM_CXVIRTUALSCREEN, SM_CYVIRTUALSCREEN].map(|m| unsafe { GetSystemMetrics(m) });
        if vw <= 1 || vh <= 1 {
            return;
        }
        let (tx, ty) = ((x + dx).clamp(vx, vx + vw - 1), (y + dy).clamp(vy, vy + vh - 1));
        // Абсолютные координаты не зависят от скорости указателя и «повышенной точности» Windows: ускорение задаёт только телефон.
        let flags = MOUSEEVENTF_MOVE | MOUSEEVENTF_ABSOLUTE | MOUSEEVENTF_VIRTUALDESK | MOUSEEVENTF_MOVE_NOCOALESCE;
        send_mouse(to_abs(tx - vx, vw), to_abs(ty - vy, vh), 0, flags);
        // округление нормированных координат может дать ±1 пиксель — поправляем
        if let Some((qx, qy)) = cursor()
            && (qx, qy) != (tx, ty)
            && (qx - tx).abs() <= 1
            && (qy - ty).abs() <= 1
        {
            // SAFETY: функция без указателей
            unsafe { SetCursorPos(tx, ty) };
        }
    }

    fn wheel(&self, vertical: i32, horizontal: i32) {
        if vertical != 0 {
            send_mouse(0, 0, vertical, MOUSEEVENTF_WHEEL);
        }
        if horizontal != 0 {
            send_mouse(0, 0, horizontal, MOUSEEVENTF_HWHEEL);
        }
    }

    fn button(&self, b: Button, down: bool) {
        let (press, release) = match b {
            Button::Left => (MOUSEEVENTF_LEFTDOWN, MOUSEEVENTF_LEFTUP),
            Button::Right => (MOUSEEVENTF_RIGHTDOWN, MOUSEEVENTF_RIGHTUP),
            Button::Middle => (MOUSEEVENTF_MIDDLEDOWN, MOUSEEVENTF_MIDDLEUP),
        };
        send_mouse(0, 0, 0, if down { press } else { release });
    }

    fn key(&self, vk: u16, down: bool) {
        // скан-код нужен играм и программам, которые читают его вместо VK
        let scan = match vk {
            0x2C => 0x37, // PrintScreen = E0 37
            0x13 => 0x45, // Pause
            // SAFETY: функция без указателей
            _ => (unsafe { MapVirtualKeyW(vk.into(), MAPVK_VK_TO_VSC) } & 0xFF) as u16,
        };
        let up = if down { 0 } else { KEYEVENTF_KEYUP };
        let extended = if keymap::is_extended(vk) { KEYEVENTF_EXTENDEDKEY } else { 0 };
        send_key(vk, scan, up | extended);
    }

    fn unicode(&self, unit: u16) {
        send_key(0, unit, KEYEVENTF_UNICODE);
        send_key(0, unit, KEYEVENTF_UNICODE | KEYEVENTF_KEYUP);
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[derive(Clone, Default)]
    struct Record(Arc<Mutex<Vec<String>>>);
    impl Record {
        fn add(&self, s: String) {
            self.0.lock().unwrap().push(s);
        }
        fn take(&self) -> String {
            std::mem::take(&mut *self.0.lock().unwrap()).join(" ")
        }
    }
    impl Sink for Record {
        fn move_by(&self, dx: i32, dy: i32) {
            self.add(format!("{dx},{dy}"));
        }
        fn wheel(&self, v: i32, h: i32) {
            self.add(format!("w{v},{h}"));
        }
        fn button(&self, b: Button, down: bool) {
            self.add(format!("{b:?}{}", if down { '+' } else { '-' }));
        }
        fn key(&self, vk: u16, down: bool) {
            self.add(format!("{vk:x}{}", if down { '+' } else { '-' }));
        }
        fn unicode(&self, unit: u16) {
            self.add(format!("u{unit:x}"));
        }
    }

    fn setup() -> (Record, Arc<Desktop>) {
        let r = Record::default();
        (r.clone(), Desktop::new(r))
    }

    #[test]
    fn fractions_accumulate() {
        let (r, d) = setup();
        let i = Input::new(d);
        i.move_by(0.6, -0.6);
        i.move_by(0.6, -0.6);
        i.move_by(f32::NAN, 5.0);
        i.scroll(119.5, 0.0);
        i.move_by(1e9, 0.0);
        assert_eq!(r.take(), "1,-1 w119,0 4000,0");
    }

    #[test]
    fn two_phones_share_buttons() {
        let (r, d) = setup();
        let (a, b) = (Input::new(d.clone()), Input::new(d));
        a.button(Button::Left, "down");
        b.button(Button::Left, "down");
        b.button(Button::Left, "click");
        a.close();
        a.button(Button::Left, "down");
        a.text("x");
        assert_eq!(r.take(), "Left+ Left-");
        b.button(Button::Right, "click");
        assert_eq!(r.take(), "Right+ Right-");
    }

    #[test]
    fn keys_and_text() {
        let (r, d) = setup();
        let i = Input::new(d);
        assert!(i.key_press("с", &["ctrl".into(), "ctrl".into(), "enter".into()]));
        assert_eq!(r.take(), "11+ 43+ 43- 11-");
        assert!(i.key_press("?", &[]) && !i.key_press("нет", &[]));
        assert_eq!(r.take(), "10+ bf+ bf- 10-");
        i.key_hold("shift", true);
        i.key_press("?", &[]);
        i.release_all();
        assert_eq!(r.take(), "10+ bf+ bf- 10-");
        i.text("я\n\r\u{1}😀");
        assert_eq!(r.take(), "u44f d+ d- ud83d ude00");
    }

    #[test]
    fn absolute_coordinates_round_trip() {
        for size in [1080, 1920, 2560, 5760] {
            for px in 0..size {
                assert_eq!(i64::from(to_abs(px, size)) * i64::from(size) / 65536, i64::from(px));
            }
        }
    }
}
