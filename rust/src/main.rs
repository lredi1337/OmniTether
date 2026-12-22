//! Предварительная версия без окна: связь с телефоном, звук, мышь и клавиатура. Журнал — в консоли, выход — Ctrl+C.

use std::{
    path::PathBuf,
    process::ExitCode,
    ptr::null,
    sync::{Arc, OnceLock, mpsc},
    thread::{self, sleep},
    time::{Duration, Instant},
};

use omnitether::{
    cam::{self, CamModule, CamSettings, Decoder, SharedCamera},
    crypto,
    input::{InputModule, WinInput},
    link::{Approval, Channel, Host, Server, Session},
    settings::Settings,
    sound::{SoundModule, SoundSettings, WinAudio},
    win::{now_iso, wide},
};
use windows_sys::Win32::{
    Foundation::{ERROR_ALREADY_EXISTS, GetLastError},
    System::{Console::SetConsoleCtrlHandler, Threading::CreateMutexW},
    UI::WindowsAndMessaging::{
        FindWindowW, IDNO, IDYES, MB_DEFBUTTON2, MB_ICONQUESTION, MB_SETFOREGROUND, MB_TOPMOST, MB_YESNO, MessageBoxW, PostMessageW, WM_COMMAND,
    },
};

const ASK_FOR: Duration = Duration::from_secs(60);

struct App {
    /// None — камера на этом компьютере работать не может.
    cam: Option<Arc<CamModule>>,
    input: Arc<InputModule>,
    sound: Arc<SoundModule>,
}

fn log(text: &str) {
    println!("[{}] {text}", &now_iso()[11..]);
}

impl Host for App {
    fn approve(&self, s: &Session) -> Approval {
        // метка в заголовке нужна, чтобы закрыть именно это окно
        let title = wide(&format!("OmniTether — новый телефон [{}]", crypto::hex(&crypto::random::<3>())));
        let known = s.server().settings.name_of(s.device_id()).map(|n| format!("\nТелефон с таким же id уже сопряжён: «{n}».")).unwrap_or_default();
        let text = wide(&format!(
            "«{}» ({}) хочет подключиться к этому компьютеру: звук, камера, мышь и клавиатура.{known}\n\nКод на телефоне должен быть таким же:  {}\n\n\
             Разрешайте только своему телефону: дальше он будет подключаться без вопросов.\n\nРазрешить?",
            s.device(),
            s.remote.ip(),
            s.pair_code()
        ));
        let (tx, answer) = mpsc::channel();
        let caption = title.clone();
        thread::spawn(move || {
            let style = MB_YESNO | MB_ICONQUESTION | MB_DEFBUTTON2 | MB_TOPMOST | MB_SETFOREGROUND;
            // SAFETY: обе строки заканчиваются нулём и живут до закрытия окна
            let _ = tx.send(unsafe { MessageBoxW(std::ptr::null_mut(), text.as_ptr(), caption.as_ptr(), style) });
        });
        let asked = Instant::now();
        let mut expired = false;
        loop {
            match answer.recv_timeout(Duration::from_millis(100)) {
                Ok(IDYES) if !expired => return Approval::Yes,
                Ok(_) if !expired => return Approval::No,
                Ok(_) | Err(mpsc::RecvTimeoutError::Disconnected) => return Approval::NoAnswer,
                Err(mpsc::RecvTimeoutError::Timeout) => {}
            }
            if s.is_closed() || asked.elapsed() > ASK_FOR {
                expired = true;
                // SAFETY: строка заканчивается нулём; закрытое окно просто не найдётся
                unsafe {
                    let w = FindWindowW(null(), title.as_ptr());
                    if !w.is_null() {
                        PostMessageW(w, WM_COMMAND, IDNO as usize, 0);
                    }
                }
            }
        }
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
        log(text);
    }
}

/// Приготовить виртуальную камеру. Без неё остальное продолжает работать.
fn open_cam(settings: CamSettings) -> Option<Arc<CamModule>> {
    if !Decoder::supported() {
        log("Камера не работает: в Windows N нужен «Пакет компонентов мультимедиа» (Media Feature Pack)");
        return None;
    }
    let screen = SharedCamera::open().inspect_err(|e| log(&format!("Камера не работает: {}", e.message()))).ok()?;
    if !settings.camera_removed {
        // regsvr32 — отдельная программа, ждать её при запуске незачем
        thread::spawn(|| match cam::install() {
            Ok(true) => log("Виртуальная камера «CamTether» установлена. Уже открытые Zoom, Discord и браузеры нужно перезапустить"),
            Ok(false) => {}
            Err(e) => log(&format!("Не удалось установить виртуальную камеру: {e}")),
        });
    }
    Some(CamModule::new(screen, settings))
}

static QUIT: OnceLock<mpsc::Sender<()>> = OnceLock::new();

unsafe extern "system" fn on_quit(_: u32) -> i32 {
    if let Some(q) = QUIT.get() {
        let _ = q.send(());
    }
    sleep(Duration::from_secs(3)); // при закрытии консоли процесс живёт, пока не вернётся обработчик
    1
}

fn main() -> ExitCode {
    let mutex = wide(r"Local\OmniTether.SingleInstance");
    // SAFETY: строка заканчивается нулём; дескриптор намеренно живёт до конца процесса
    let taken = unsafe { CreateMutexW(null(), 1, mutex.as_ptr()).is_null() || GetLastError() == ERROR_ALREADY_EXISTS };
    if taken {
        eprintln!("OmniTether уже запущен. Закройте его через значок у часов и повторите.");
        return ExitCode::FAILURE;
    }
    let custom = std::env::args_os().nth(1).map(PathBuf::from);
    // настройки звука и камеры лежат рядом с общими, а при своей папке — внутри неё
    let parts = custom.clone().or_else(|| std::env::var_os("APPDATA").map(PathBuf::from));
    let (Some(dir), Some(parts)) = (custom.or_else(Settings::default_dir), parts) else {
        eprintln!("Не найдена папка настроек.");
        return ExitCode::FAILURE;
    };
    let settings = Settings::load(&dir);
    if let Some(p) = settings.problem {
        eprintln!("{p}");
    }
    let port = settings.port();
    let input = InputModule::new(WinInput);
    let sound_settings = Arc::new(SoundSettings::load(&parts.join("SoundTether")));
    let sound = SoundModule::new(WinAudio::new(sound_settings.clone(), log), sound_settings);
    let cam = open_cam(CamSettings::load(&parts.join("CamTether")));
    let server = Server::new(settings, App { cam: cam.clone(), input: input.clone(), sound: sound.clone() });
    if let Err(e) = server.start() {
        eprintln!("Не удалось открыть порт {port}: {e}");
        return ExitCode::FAILURE;
    }
    println!("Предварительная версия на Rust: работают звук, микрофон, камера, мышь и клавиатура. Выход — Ctrl+C.");

    let (tx, quit) = mpsc::channel();
    let _ = QUIT.set(tx);
    // SAFETY: обработчик — обычная функция без захваченных данных
    unsafe { SetConsoleCtrlHandler(Some(on_quit), 1) };
    let _ = quit.recv();
    server.stop();
    // в своих потоках телефоны отпускают зажатые клавиши, а звук возвращает устройства как было
    let end = Instant::now() + Duration::from_secs(2);
    while input.count() + sound.count() + cam.as_ref().map_or(0, |c| c.count()) > 0 && Instant::now() < end {
        sleep(Duration::from_millis(10));
    }
    ExitCode::SUCCESS
}
