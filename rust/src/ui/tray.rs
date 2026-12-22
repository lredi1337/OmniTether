//! Значок у часов: красный, когда работает хотя бы одна функция.

use std::ptr::{null, null_mut};

use omnitether::win::wide;
use windows_sys::Win32::{
    Foundation::{HWND, POINT},
    System::LibraryLoader::GetModuleHandleW,
    UI::{
        Controls::{LIM_SMALL, LoadIconMetric},
        Shell::{
            NIF_ICON, NIF_INFO, NIF_MESSAGE, NIF_SHOWTIP, NIF_TIP, NIIF_ERROR, NIIF_INFO, NIM_ADD, NIM_DELETE, NIM_MODIFY, NIM_SETVERSION,
            NOTIFYICON_VERSION_4, NOTIFYICONDATAW, Shell_NotifyIconW,
        },
        WindowsAndMessaging::{
            AppendMenuW, CreatePopupMenu, DestroyIcon, DestroyMenu, GetCursorPos, HICON, MF_CHECKED, MF_GRAYED, MF_SEPARATOR, MF_STRING, SetForegroundWindow,
            SetMenuDefaultItem, TPM_NONOTIFY, TPM_RETURNCMD, TPM_RIGHTBUTTON, TrackPopupMenuEx, WM_APP,
        },
    },
};

/// Сообщение, которым Windows рассказывает о щелчках по значку.
pub const WM_TRAY: u32 = WM_APP + 1;
/// Номера значков в resources.rc.
pub const ICON_ON: usize = 1;
const ICON_OFF: usize = 2;

pub struct Tray {
    window: HWND,
    /// Выключено и работает.
    icons: [HICON; 2],
    busy: bool,
    tip: String,
}

fn copy(to: &mut [u16], text: &str) {
    let mut end = 0;
    for c in text.chars() {
        let next = end + c.len_utf16();
        if next >= to.len() {
            break; // последнее место — для нуля
        }
        c.encode_utf16(&mut to[end..next]);
        end = next;
    }
    to[end] = 0;
}

impl Tray {
    pub fn new(window: HWND) -> Self {
        let load = |id: usize| {
            let mut icon = null_mut();
            // SAFETY: номер вместо имени — обычный способ сослаться на ресурс exe
            unsafe { LoadIconMetric(GetModuleHandleW(null()), id as *const u16, LIM_SMALL, &mut icon) };
            icon
        };
        let me = Self { window, icons: [load(ICON_OFF), load(ICON_ON)], busy: false, tip: "OmniTether".into() };
        me.add();
        me
    }

    fn data(&self, flags: u32) -> NOTIFYICONDATAW {
        let mut d = NOTIFYICONDATAW { cbSize: size_of::<NOTIFYICONDATAW>() as u32, hWnd: self.window, uID: 1, uFlags: flags, ..Default::default() };
        d.uCallbackMessage = WM_TRAY;
        d.hIcon = self.icons[usize::from(self.busy)];
        copy(&mut d.szTip, &self.tip);
        d
    }

    /// Поставить значок; снова — после перезапуска Проводника.
    pub fn add(&self) {
        let mut d = self.data(NIF_MESSAGE | NIF_ICON | NIF_TIP | NIF_SHOWTIP);
        d.Anonymous.uVersion = NOTIFYICON_VERSION_4;
        // SAFETY: структура заполнена и живёт до конца вызовов
        unsafe {
            Shell_NotifyIconW(NIM_ADD, &d);
            Shell_NotifyIconW(NIM_SETVERSION, &d);
        }
    }

    pub fn update(&mut self, busy: bool, status: &str) {
        let tip = format!("OmniTether — {status}");
        if busy != self.busy || tip != self.tip {
            (self.busy, self.tip) = (busy, tip);
            // SAFETY: структура заполнена и живёт до конца вызова
            unsafe { Shell_NotifyIconW(NIM_MODIFY, &self.data(NIF_ICON | NIF_TIP | NIF_SHOWTIP)) };
        }
    }

    pub fn balloon(&self, text: &str, error: bool) {
        let mut d = self.data(NIF_INFO);
        copy(&mut d.szInfo, text);
        copy(&mut d.szInfoTitle, "OmniTether");
        d.dwInfoFlags = if error { NIIF_ERROR } else { NIIF_INFO };
        // SAFETY: структура заполнена и живёт до конца вызова
        unsafe { Shell_NotifyIconW(NIM_MODIFY, &d) };
    }
}

impl Drop for Tray {
    fn drop(&mut self) {
        // SAFETY: значки загружены нами и после удаления из трея не нужны
        unsafe {
            Shell_NotifyIconW(NIM_DELETE, &self.data(0));
            self.icons.iter().for_each(|&i| _ = DestroyIcon(i));
        }
    }
}

pub enum Entry<'a> {
    Choice(&'a str),
    Checked(&'a str),
    /// То же, что щелчок по значку.
    Default(&'a str),
    Label(&'a str),
    Line,
}

/// Меню у курсора или в точке экрана. Возвращает номер строки.
pub fn menu(window: HWND, entries: &[Entry], at: Option<(i32, i32)>) -> Option<usize> {
    // SAFETY: меню создано и уничтожено здесь, строки живут до конца AppendMenuW
    unsafe {
        let m = CreatePopupMenu();
        for (i, e) in entries.iter().enumerate() {
            let (text, flags) = match e {
                Entry::Choice(t) | Entry::Default(t) => (*t, MF_STRING),
                Entry::Checked(t) => (*t, MF_STRING | MF_CHECKED),
                Entry::Label(t) => (*t, MF_STRING | MF_GRAYED),
                Entry::Line => ("", MF_SEPARATOR),
            };
            AppendMenuW(m, flags, i + 1, wide(&text.replace('&', "&&")).as_ptr());
            if matches!(e, Entry::Default(_)) {
                SetMenuDefaultItem(m, i as u32 + 1, 0);
            }
        }
        let mut p = POINT { x: 0, y: 0 };
        match at {
            Some((x, y)) => (p.x, p.y) = (x, y),
            None => _ = GetCursorPos(&mut p),
        }
        SetForegroundWindow(window); // иначе меню не закроется щелчком мимо
        let chosen = TrackPopupMenuEx(m, TPM_RETURNCMD | TPM_NONOTIFY | TPM_RIGHTBUTTON, p.x, p.y, window, null());
        DestroyMenu(m);
        (chosen > 0).then(|| chosen as usize - 1)
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn long_text_is_cut() {
        let mut b = [9u16; 5];
        copy(&mut b, "абвгд");
        assert_eq!(String::from_utf16_lossy(&b), "абвг\0");
        copy(&mut b, "абв😀");
        assert_eq!(b[3], 0, "пара UTF-16 не разрывается");
    }
}
