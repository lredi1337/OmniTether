//! OmniTether для Windows: телефон как звук, камера, мышь и клавиатура компьютера.
#![windows_subsystem = "windows"]

mod ui;

use std::{
    ffi::OsStr,
    fs::{self, OpenOptions},
    io::Write,
    path::{Path, PathBuf},
    process::ExitCode,
    ptr::{null, null_mut},
    sync::Arc,
    thread,
};

use omnitether::{
    cam::{self, CamModule, CamSettings, Decoder, SharedCamera},
    input::{InputModule, WinInput},
    link::{Approval, Channel, Host, Server, Session},
    settings::Settings,
    sound::{SoundModule, SoundSettings, WinAudio},
    system::{MINIMIZED, firewall},
    win::{now_iso, wide},
};
use windows_sys::Win32::{
    Foundation::{ERROR_ACCESS_DENIED, ERROR_ALREADY_EXISTS, GetLastError, HANDLE, WAIT_OBJECT_0},
    System::Threading::{CreateEventW, CreateMutexW, INFINITE, SetEvent, WaitForSingleObject},
    UI::WindowsAndMessaging::{ASFW_ANY, AllowSetForegroundWindow},
};

struct App {
    cam: Option<Arc<CamModule>>,
    input: Arc<InputModule>,
    sound: Arc<SoundModule>,
}

impl Host for App {
    fn approve(&self, s: &Session) -> Approval {
        ui::approve(s)
    }

    fn available(&self, channel: &str) -> bool {
        channel != "cam" || self.cam.is_some()
    }

    fn opened(&self, ch: Arc<Channel>) {
        match (ch.name, &self.cam) {
            ("input", _) => self.input.attach(ch),
            ("cam", Some(cam)) => cam.attach(ch),
            ("cam", None) => ch.close(),
            _ => self.sound.attach(ch),
        }
    }

    fn log(&self, text: &str) {
        ui::log("Подключение", text);
    }
}

/// Приготовить виртуальную камеру; Err — почему она не будет работать. Остальное работает и без неё.
fn open_cam(settings: CamSettings) -> Result<Arc<CamModule>, String> {
    if !Decoder::supported() {
        return Err("В Windows N нужен «Пакет компонентов мультимедиа» (Media Feature Pack).".into());
    }
    let screen = SharedCamera::open().map_err(|e| e.message())?;
    if !settings.get().camera_removed {
        // regsvr32 — отдельная программа, ждать её при запуске незачем
        thread::spawn(|| {
            match cam::install() {
                Ok(true) => ui::log("Камера", "Виртуальная камера «CamTether» установлена. Уже открытые Zoom, Discord и браузеры нужно перезапустить"),
                Ok(false) => return,
                Err(e) => ui::log("Камера", &format!("Не удалось установить виртуальную камеру: {e}")),
            }
            ui::cam_changed();
        });
    }
    Ok(CamModule::new(screen, settings))
}

/// Первая ли это копия программы. Err — остальным делать нечего.
fn only_one() -> Result<(), ExitCode> {
    let (mutex, signal) = (wide(r"Local\OmniTether.SingleInstance"), wide(r"Local\OmniTether.Show"));
    // SAFETY: строки заканчиваются нулём; дескрипторы намеренно живут до конца процесса
    unsafe {
        let taken = CreateMutexW(null(), 1, mutex.as_ptr());
        let error = GetLastError();
        let show = CreateEventW(null(), 0, 0, signal.as_ptr());
        if show.is_null() || (taken.is_null() && error == ERROR_ACCESS_DENIED) {
            // работающая копия запущена от администратора: до неё не достучаться
            ui::tell(null_mut(), ui::Kind::Info, "OmniTether уже запущен от имени администратора", "Откройте его значком у часов.");
            return Err(ExitCode::FAILURE);
        }
        if taken.is_null() || error == ERROR_ALREADY_EXISTS {
            AllowSetForegroundWindow(ASFW_ANY); // иначе окно другой копии только мигнёт на панели задач
            SetEvent(show);
            return Err(ExitCode::SUCCESS);
        }
        let show = show as usize;
        thread::spawn(move || {
            while WaitForSingleObject(show as HANDLE, INFINITE) == WAIT_OBJECT_0 {
                ui::show();
            }
        });
    }
    Ok(())
}

/// Записать сбой в error.log: консоли у программы нет.
fn record_crashes(dir: &Path) {
    let file = dir.join("error.log");
    let _ = fs::create_dir_all(dir);
    std::panic::set_hook(Box::new(move |info| {
        if let Ok(mut f) = OpenOptions::new().create(true).append(true).open(&file) {
            let name = thread::current().name().unwrap_or("?").to_owned();
            let _ = writeln!(f, "[{}] {name}: {info}\n{}\n", now_iso(), std::backtrace::Backtrace::force_capture());
        }
        ui::log("OmniTether", &format!("Внутренняя ошибка: {info}"));
    }));
}

fn main() -> ExitCode {
    let args: Vec<_> = std::env::args_os().skip(1).collect();
    if args == [firewall::ELEVATED] {
        // копия с правами администратора — только добавить правило брандмауэра
        return if firewall::add_rule() { ExitCode::SUCCESS } else { ExitCode::FAILURE };
    }
    if let Err(code) = only_one() {
        return code;
    }
    let hidden = args.iter().any(|a| a == MINIMIZED);
    // другая папка настроек, для проверок: --settings <папка>
    let custom = args.iter().position(|a| a == OsStr::new("--settings")).and_then(|i| args.get(i + 1)).map(PathBuf::from);
    // настройки звука и камеры лежат рядом с общими, а при своей папке — внутри неё
    let parts = custom.clone().or_else(|| std::env::var_os("APPDATA").map(PathBuf::from));
    let (Some(dir), Some(parts)) = (custom.clone().or_else(Settings::default_dir), parts) else {
        ui::tell(null_mut(), ui::Kind::Error, "OmniTether не смог запуститься", "Не найдена папка настроек.");
        return ExitCode::FAILURE;
    };
    record_crashes(&dir);

    let settings = Settings::load(&dir);
    let input = InputModule::new(WinInput);
    let sound_settings = Arc::new(SoundSettings::load(&parts.join("SoundTether")));
    let sound = SoundModule::new(WinAudio::new(sound_settings.clone(), |s| ui::log("Звук", s)), sound_settings.clone());
    let (cam, cam_problem) = match open_cam(CamSettings::load(&parts.join("CamTether"))) {
        Ok(cam) => (Some(cam), String::new()),
        Err(e) => {
            ui::log("Камера", &format!("Камера не работает: {e}"));
            ui::balloon(format!("Камера не работает: {e}"));
            (None, e)
        }
    };
    let server = Server::new(settings, App { cam: cam.clone(), input: input.clone(), sound: sound.clone() });
    ui::run(ui::Parts { server, cam, cam_problem, input, sound, sound_settings, is_default_dir: custom.is_none() }, hidden);
    ExitCode::SUCCESS
}
