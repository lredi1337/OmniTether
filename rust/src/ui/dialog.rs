//! Вопросы и сообщения — стандартными окнами Windows: их умеют читать вслух экранные дикторы.

use std::{
    ptr::null_mut,
    time::{Duration, Instant},
};

use omnitether::{
    link::{Approval, Session},
    win::wide,
};
use windows_sys::{
    Win32::{
        Foundation::{HWND, LPARAM, S_OK, WPARAM},
        System::{Diagnostics::Debug::MessageBeep, LibraryLoader::GetModuleHandleW},
        UI::{
            Controls::{
                TASKDIALOG_BUTTON, TASKDIALOGCONFIG, TASKDIALOGCONFIG_0, TD_ERROR_ICON, TD_INFORMATION_ICON, TD_SHIELD_ICON, TD_WARNING_ICON,
                TDF_ALLOW_DIALOG_CANCELLATION, TDF_CALLBACK_TIMER, TDF_POSITION_RELATIVE_TO_WINDOW, TDM_CLICK_BUTTON, TDN_CREATED, TDN_TIMER,
                TaskDialogIndirect,
            },
            WindowsAndMessaging::{
                HWND_TOPMOST, IDCANCEL, IDOK, IsWindowVisible, MB_ICONASTERISK, PostMessageW, SWP_NOACTIVATE, SWP_NOMOVE, SWP_NOSIZE, SetWindowPos,
            },
        },
    },
    core::PCWSTR,
};

#[derive(Clone, Copy, PartialEq)]
pub enum Kind {
    Info,
    Warning,
    Error,
    /// Нужны права администратора или решается, кому открыть доступ.
    Shield,
}

type Callback = unsafe extern "system" fn(HWND, u32, WPARAM, LPARAM, isize) -> i32;

struct Dialog<'a> {
    parent: HWND,
    kind: Kind,
    title: &'a str,
    text: &'a str,
    /// Кнопка согласия и кнопка отказа; отказ выбран заранее.
    yes: Option<&'a str>,
    no: &'a str,
    callback: Option<(Callback, isize)>,
}

impl Dialog<'_> {
    fn show(&self) -> bool {
        let [caption, title, text, yes, no] = ["OmniTether", self.title, self.text, self.yes.unwrap_or_default(), self.no].map(wide);
        let buttons =
            [TASKDIALOG_BUTTON { nButtonID: IDOK, pszButtonText: yes.as_ptr() }, TASKDIALOG_BUTTON { nButtonID: IDCANCEL, pszButtonText: no.as_ptr() }];
        let buttons = if self.yes.is_some() { &buttons[..] } else { &buttons[1..] };
        // SAFETY: проверка окна безопасна для любого значения
        let parent = if unsafe { IsWindowVisible(self.parent) } != 0 { self.parent } else { null_mut() };
        let icon: PCWSTR = match self.kind {
            Kind::Info => TD_INFORMATION_ICON,
            Kind::Warning => TD_WARNING_ICON,
            Kind::Error => TD_ERROR_ICON,
            Kind::Shield => TD_SHIELD_ICON,
        };
        let config = TASKDIALOGCONFIG {
            cbSize: size_of::<TASKDIALOGCONFIG>() as u32,
            hwndParent: parent,
            // SAFETY: null — сама программа
            hInstance: unsafe { GetModuleHandleW(std::ptr::null()) },
            dwFlags: TDF_ALLOW_DIALOG_CANCELLATION | TDF_POSITION_RELATIVE_TO_WINDOW | if self.callback.is_some() { TDF_CALLBACK_TIMER } else { 0 },
            pszWindowTitle: caption.as_ptr(),
            Anonymous1: TASKDIALOGCONFIG_0 { pszMainIcon: icon },
            pszMainInstruction: title.as_ptr(),
            pszContent: text.as_ptr(),
            cButtons: buttons.len() as u32,
            pButtons: buttons.as_ptr(),
            nDefaultButton: IDCANCEL,
            pfCallback: self.callback.map(|c| c.0),
            lpCallbackData: self.callback.map_or(0, |c| c.1),
            ..Default::default()
        };
        let mut pressed = IDCANCEL;
        // SAFETY: строки, кнопки и данные обработчика живут до закрытия окна
        unsafe { TaskDialogIndirect(&config, &mut pressed, null_mut(), null_mut()) == S_OK && pressed == IDOK }
    }
}

pub fn tell(parent: HWND, kind: Kind, title: &str, text: &str) {
    Dialog { parent, kind, title, text, yes: None, no: "Закрыть", callback: None }.show();
}

pub fn ask(parent: HWND, kind: Kind, title: &str, text: &str, yes: &str, no: &str) -> bool {
    Dialog { parent, kind, title, text, yes: Some(yes), no, callback: None }.show()
}

const ASK_FOR: Duration = Duration::from_secs(60);

struct Waiting<'a> {
    session: &'a Session,
    since: Instant,
    expired: bool,
}

unsafe extern "system" fn on_waiting(w: HWND, event: u32, _: WPARAM, _: LPARAM, data: isize) -> i32 {
    // SAFETY: data — адрес Waiting из approve; окно зовёт обработчик в том же потоке, пока approve ждёт его закрытия
    unsafe {
        let me = &mut *(data as *mut Waiting);
        match event as i32 {
            TDN_CREATED => {
                // поверх остальных, но без захвата клавиатуры: случайный Enter не должен ничего решить
                SetWindowPos(w, HWND_TOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
                MessageBeep(MB_ICONASTERISK);
            }
            TDN_TIMER if !me.expired && (me.session.is_closed() || me.since.elapsed() > ASK_FOR) => {
                me.expired = true;
                PostMessageW(w, TDM_CLICK_BUTTON as u32, IDCANCEL as usize, 0);
            }
            _ => {}
        }
    }
    S_OK
}

/// «Пустить новый телефон?» — одно окно на весь телефон, а не на каждую функцию. Само закрывается через минуту.
pub fn approve(s: &Session) -> Approval {
    let known = s.server().settings.name_of(s.device_id()).map(|n| format!("\n\nТелефон с таким же id уже сопряжён: «{n}».")).unwrap_or_default();
    let title = format!("«{}» хочет подключиться\nКод на телефоне: {}?", s.device(), s.pair_code());
    let text = format!(
        "Адрес: {}\n\nТелефон сможет слышать звук этого компьютера, быть его микрофоном и камерой, управлять мышью и клавиатурой. \
         Разрешайте только своему телефону и только если код совпадает: дальше он будет подключаться без вопросов.{known}",
        s.remote.ip()
    );
    let mut waiting = Waiting { session: s, since: Instant::now(), expired: false };
    let callback = Some((on_waiting as Callback, (&raw mut waiting) as isize));
    let yes =
        Dialog { parent: null_mut(), kind: Kind::Shield, title: &title, text: &text, yes: Some("Разрешить"), no: "Запретить", callback }.show();
    match (waiting.expired, yes) {
        (true, _) => Approval::NoAnswer,
        (false, true) => Approval::Yes,
        (false, false) => Approval::No,
    }
}
