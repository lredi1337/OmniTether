//! Окно и значок у часов на чистом Win32. Всё здесь живёт в главном потоке; другие потоки обращаются через `post`.
//! Пока окно свёрнуто в трей, картинка, шрифты и поля ввода освобождены.

mod dialog;
mod draw;
mod pages;
mod tray;

use std::{
    cell::{Cell, OnceCell, RefCell},
    collections::{HashMap, HashSet, VecDeque},
    net::Ipv4Addr,
    ptr::{null, null_mut},
    rc::Rc,
    sync::{
        Arc, Mutex,
        atomic::{AtomicPtr, Ordering::SeqCst},
    },
    thread::{self, sleep},
    time::{Duration, Instant},
};

use omnitether::{
    cam::{self, CamModule},
    input::InputModule,
    link::{Activity, Server, Session},
    settings::take_save_error,
    sound::{Device, SoundModule, SoundSettings, devices},
    system::{self, adb, firewall},
    update,
    win::{now_iso, wide},
};
use qrcodegen::{QrCode, QrCodeEcc};
use windows_sys::Win32::{
    Foundation::{HWND, LPARAM, LRESULT, POINT, RECT, WPARAM},
    Graphics::{
        Dwm::{DWMWA_CAPTION_COLOR, DWMWA_USE_IMMERSIVE_DARK_MODE, DwmSetWindowAttribute},
        Gdi::{
            BeginPaint, ClientToScreen, CreateSolidBrush, EndPaint, GetMonitorInfoW, HBRUSH, HDC, InvalidateRect, MONITOR_DEFAULTTONEAREST, MONITORINFO,
            MonitorFromWindow, PAINTSTRUCT, SetBkColor, SetTextColor,
        },
    },
    System::LibraryLoader::{GetModuleHandleW, GetProcAddress, LOAD_LIBRARY_SEARCH_SYSTEM32, LoadLibraryExW},
    UI::{
        Controls::{EM_REPLACESEL, EM_SETLIMITTEXT, EM_SETSEL, SetWindowTheme, WM_MOUSELEAVE},
        HiDpi::GetDpiForWindow,
        Input::KeyboardAndMouse::{
            GetKeyState, ReleaseCapture, SetCapture, SetFocus, TME_LEAVE, TRACKMOUSEEVENT, TrackMouseEvent, VK_DOWN, VK_END, VK_ESCAPE, VK_HOME, VK_LEFT,
            VK_NEXT, VK_PRIOR, VK_RETURN, VK_RIGHT, VK_SHIFT, VK_SPACE, VK_TAB, VK_UP,
        },
        Shell::{NIN_SELECT, ShellExecuteW},
        WindowsAndMessaging::*,
    },
};

pub use dialog::{Kind, approve, tell};
use draw::{Canvas, Fonts, Item, Rect, Style, color};
use pages::{Edit, FUNCS, Net, Scene};
use tray::{Entry, Tray, WM_TRAY, menu};

/// В очереди `post` появилась работа.
const WM_QUEUE: u32 = WM_APP;
/// Программу запустили ещё раз: показать окно этой копии.
const WM_SHOW: u32 = WM_APP + 2;
const NIN_KEYSELECT: u32 = NIN_SELECT | 1;

const TICK: usize = 1;
/// Частое обновление громкости и предпросмотра.
const FAST: usize = 2;

const CHECKING: &str = "Проверяем…";

#[derive(Clone, Copy, PartialEq, Debug)]
enum Page {
    Home,
    Sound,
    Cam,
    Input,
    Settings,
    Log,
    Qr,
    Usb,
}

#[derive(Clone, Copy, PartialEq, Debug)]
enum Switch {
    Autostart,
    Tray,
    Approval,
    AutoAdb,
    Standby,
    Mute,
    Default,
}

#[derive(Clone, Copy, PartialEq, Debug)]
enum Slider {
    /// Запас звука микрофона, в десятках миллисекунд.
    Buffer,
    /// Усиление микрофона в децибелах.
    Gain,
}

impl Slider {
    fn range(self) -> (i32, i32) {
        match self {
            Self::Buffer => (1, 30),
            Self::Gain => (-20, 30),
        }
    }
    fn name(self) -> &'static str {
        match self {
            Self::Buffer => "Буфер",
            Self::Gain => "Усиление",
        }
    }
    fn show(self, v: i32) -> String {
        match self {
            Self::Buffer => format!("{} мс", v * 10),
            Self::Gain => format!("{v:+} дБ"),
        }
    }
}

/// Что произойдёт по нажатию.
#[derive(Clone, PartialEq, Debug)]
enum Act {
    Go(Page),
    StartStop,
    Firewall,
    Func {
        id: String,
        func: &'static str,
    },
    Module(&'static str),
    Switch(Switch),
    Slide(Slider),
    Thumb,
    PickSource,
    PickMic,
    Cable,
    Rotate,
    Mirror,
    OtherCamera,
    Torch,
    UseCam(String),
    InstallCam,
    RemoveCam,
    Update,
    Port,
    /// Id и имя телефона.
    Forget(String, String),
    ClearLog,
    QrAddress,
    NewQr,
    Adb,
}

struct Qr {
    addresses: Vec<Ipv4Addr>,
    chosen: usize,
    key: String,
    code: Arc<QrCode>,
}

impl Qr {
    fn new(addresses: Vec<Ipv4Addr>, chosen: usize, port: u16, key: String) -> Option<Self> {
        let uri = format!("omnitether://{}:{port}/?k={key}", addresses.get(chosen)?);
        let code = Arc::new(QrCode::encode_text(&uri, QrCodeEcc::Medium).ok()?);
        Some(Self { addresses, chosen, key, code })
    }
}

/// То, чем управляет окно.
pub struct Parts {
    pub server: Arc<Server>,
    /// None — камера на этом компьютере работать не может, причина — в `cam_problem`.
    pub cam: Option<Arc<CamModule>>,
    pub cam_problem: String,
    pub input: Arc<InputModule>,
    pub sound: Arc<SoundModule>,
    pub sound_settings: Arc<SoundSettings>,
    /// Настройки из обычной папки: только тогда программа трогает автозапуск.
    pub is_default_dir: bool,
}

struct Ui {
    window: HWND,
    server: Arc<Server>,
    cam: Option<Arc<CamModule>>,
    cam_problem: String,
    input: Arc<InputModule>,
    sound: Arc<SoundModule>,
    sound_settings: Arc<SoundSettings>,
    tray: RefCell<Option<Tray>>,
    taskbar_created: u32,

    page: Cell<Page>,
    scroll: Cell<i32>,
    hover: RefCell<Option<Act>>,
    pressed: RefCell<Option<Act>>,
    focus: RefCell<Option<Act>>,
    /// Ползунок, который сейчас тянут, и его значение.
    drag: Cell<Option<(Slider, i32)>>,
    /// Где схватили полосу прокрутки и какой была прокрутка.
    grabbed: Cell<(i32, i32)>,

    scene: RefCell<Scene>,
    fonts: RefCell<Option<Fonts>>,
    canvas: RefCell<Option<Canvas>>,
    edit: Cell<Option<(Edit, HWND)>>,
    brushes: [HBRUSH; 2],

    log: RefCell<String>,
    net: RefCell<Net>,
    devices: RefCell<Vec<Device>>,
    peaks: Cell<[f32; 2]>,
    waiting: RefCell<HashMap<(String, &'static str), Instant>>,
    qr: RefCell<Option<Qr>>,
    update: RefCell<String>,
    cam_installed: Cell<bool>,
    cam_busy: Cell<bool>,
    firewall_closed: Cell<bool>,
    adb_busy: Cell<bool>,
    /// Телефоны, которым порт уже проброшен.
    adb_done: RefCell<HashSet<String>>,
    ticks: Cell<u32>,
    finished: Cell<bool>,
}

thread_local! {
    static UI: OnceCell<Rc<Ui>> = const { OnceCell::new() };
}

type Job = Box<dyn FnOnce(&Rc<Ui>) + Send>;
static QUEUE: Mutex<VecDeque<Job>> = Mutex::new(VecDeque::new());
static WINDOW: AtomicPtr<core::ffi::c_void> = AtomicPtr::new(null_mut());

/// Выполнить в потоке окна.
fn post(job: impl FnOnce(&Rc<Ui>) + Send + 'static) {
    QUEUE.lock().unwrap().push_back(Box::new(job));
    let w = WINDOW.load(SeqCst);
    if !w.is_null() {
        // SAFETY: окна уже может не быть — тогда сообщение просто не дойдёт
        unsafe { PostMessageW(w, WM_QUEUE, 0, 0) };
    }
}

/// Сделать долгое дело в своём потоке и вернуться в окно с результатом.
fn background<T: Send + 'static>(work: impl FnOnce() -> T + Send + 'static, done: impl FnOnce(&Rc<Ui>, T) + Send + 'static) {
    thread::spawn(move || {
        let result = work();
        post(move |ui| done(ui, result));
    });
}

/// Строка журнала из любого потока.
pub fn log(source: &'static str, text: &str) {
    let line = format!("[{}] {source}: {text}\r\n", &now_iso()[11..]);
    post(move |ui| ui.add_log(&line));
}

/// Сообщить у часов: окно может быть закрыто.
pub fn balloon(text: String) {
    post(move |ui| ui.balloon(&text));
}

/// Виртуальную камеру поставили, обновили или не смогли.
pub fn cam_changed() {
    post(|ui| {
        ui.cam_installed.set(cam::is_installed());
        ui.refresh();
    });
}

/// Показать окно работающей копии; вызывается из потока, который ждёт сигнала.
pub fn show() {
    // SAFETY: см. post
    unsafe { PostMessageW(WINDOW.load(SeqCst), WM_SHOW, 0, 0) };
}

fn instance() -> *mut core::ffi::c_void {
    // SAFETY: null — сама программа
    unsafe { GetModuleHandleW(null()) }
}

/// Тёмные меню, как у самого Windows. Открытого вызова для этого нет; не нашёлся — меню останется светлым.
fn darken_menus() {
    const SET_PREFERRED_APP_MODE: usize = 135;
    const FORCE_DARK: i32 = 2;
    // SAFETY: системная библиотека; функция с этим номером во всех Windows 10 1903+ и 11 принимает и возвращает число
    unsafe {
        let lib = LoadLibraryExW(wide("uxtheme.dll").as_ptr(), null_mut(), LOAD_LIBRARY_SEARCH_SYSTEM32);
        if let Some(f) = GetProcAddress(lib, SET_PREFERRED_APP_MODE as *const u8) {
            let f: unsafe extern "system" fn(i32) -> i32 = std::mem::transmute(f);
            f(FORCE_DARK);
        }
    }
}

/// Создать окно и работать до выхода из программы.
pub fn run(parts: Parts, hidden: bool) {
    let class = wide("OmniTether");
    // SAFETY: строки живут до конца вызовов; класс и окно создаются в этом же потоке
    let window = unsafe {
        darken_menus();
        let wc = WNDCLASSW {
            lpfnWndProc: Some(on_message),
            hInstance: instance(),
            hIcon: LoadIconW(instance(), tray::ICON_ON as *const u16),
            hCursor: LoadCursorW(null_mut(), IDC_ARROW),
            lpszClassName: class.as_ptr(),
            ..Default::default()
        };
        RegisterClassW(&wc);
        let style = WS_OVERLAPPEDWINDOW | WS_CLIPCHILDREN;
        CreateWindowExW(0, class.as_ptr(), class.as_ptr(), style, CW_USEDEFAULT, 0, 100, 100, null_mut(), null_mut(), instance(), null())
    };
    assert!(!window.is_null(), "окно не создано: {}", std::io::Error::last_os_error());
    let Parts { server, cam, cam_problem, input, sound, sound_settings, is_default_dir } = parts;
    let ui = Rc::new(Ui {
        window,
        server,
        cam,
        cam_problem,
        input,
        sound,
        sound_settings,
        tray: Some(Tray::new(window)).into(),
        // SAFETY: строка заканчивается нулём
        taskbar_created: unsafe { RegisterWindowMessageW(wide("TaskbarCreated").as_ptr()) },
        page: Page::Home.into(),
        scroll: 0.into(),
        hover: None.into(),
        pressed: None.into(),
        focus: None.into(),
        drag: None.into(),
        grabbed: (0, 0).into(),
        scene: Default::default(),
        fonts: None.into(),
        canvas: None.into(),
        edit: None.into(),
        // SAFETY: кисти живут до конца программы
        brushes: [color::INPUT, color::CARD].map(|c| unsafe { CreateSolidBrush(draw::colorref(c)) }),
        log: Default::default(),
        net: Default::default(),
        devices: Default::default(),
        peaks: Default::default(),
        waiting: Default::default(),
        qr: None.into(),
        update: RefCell::new("Проверка на GitHub, только по нажатию".into()),
        cam_installed: cam::is_installed().into(),
        cam_busy: false.into(),
        firewall_closed: false.into(),
        adb_busy: false.into(),
        adb_done: Default::default(),
        ticks: 0.into(),
        finished: false.into(),
    });
    UI.with(|u| drop(u.set(ui.clone())));
    WINDOW.store(window, SeqCst);
    ui.place();

    let options = ui.server.settings.options();
    if options.start_with_windows && is_default_dir {
        ui.set_autostart(true); // программу могли перенести в другую папку
    }
    if let Some(p) = ui.server.settings.problem {
        log("OmniTether", p);
        ui.balloon(p);
    }
    if !hidden {
        ui.show();
    }
    ui.start_link(hidden);
    ui.run_queue();
    ui.close_old_apps(hidden);
    ui.tick();
    ui.set_timers();
    // правило привязано к пути exe: файл перенесли или переименовали — проверяем снова
    let same = options.firewall_path.is_some_and(|p| p.to_lowercase() == system::exe_path().to_lowercase());
    if !hidden && (options.firewall_asked < firewall::VERSION || !same) {
        ui.firewall(false);
    }

    // SAFETY: обычный цикл сообщений; msg заполняет GetMessageW
    unsafe {
        let mut msg = MSG::default();
        while GetMessageW(&mut msg, null_mut(), 0, 0) > 0 {
            if !ui.edit_key(&msg) {
                TranslateMessage(&msg);
                DispatchMessageW(&msg);
            }
        }
    }
    ui.finish();
}

unsafe extern "system" fn on_message(w: HWND, message: u32, wp: WPARAM, lp: LPARAM) -> LRESULT {
    let ui = UI.try_with(|u| u.get().cloned()).ok().flatten();
    // SAFETY: параметры пришли от Windows
    ui.and_then(|ui| ui.handle(message, wp, lp)).unwrap_or_else(|| unsafe { DefWindowProcW(w, message, wp, lp) })
}

/// Координаты со знаком из lParam.
fn point(lp: LPARAM) -> (i32, i32) {
    (i32::from(lp as i16), i32::from((lp >> 16) as i16))
}

impl Ui {
    // ───────── сообщения Windows ─────────

    /// None — пусть Windows обработает сама.
    fn handle(self: &Rc<Self>, message: u32, wp: WPARAM, lp: LPARAM) -> Option<LRESULT> {
        match message {
            WM_QUEUE => self.run_queue(),
            WM_SHOW => self.show(),
            WM_TRAY => match lp as u32 & 0xFFFF {
                NIN_SELECT | NIN_KEYSELECT => self.show(),
                WM_CONTEXTMENU => self.tray_menu(),
                _ => {}
            },
            WM_TIMER if wp == TICK => self.tick(),
            WM_TIMER if wp == FAST => self.fast_tick(),
            WM_PAINT => self.paint(),
            WM_ERASEBKGND => return Some(1),
            WM_SIZE if wp as u32 == SIZE_MINIMIZED => {
                if self.server.settings.options().minimize_to_tray {
                    self.hide();
                }
            }
            WM_SIZE => self.refresh(),
            WM_GETMINMAXINFO => {
                let area = self.work_area();
                // SAFETY: для этого сообщения lp — адрес MINMAXINFO
                let info = unsafe { &mut *(lp as *mut MINMAXINFO) };
                // при 200 % на Full HD экран меньше обычного наименьшего окна
                info.ptMinTrackSize = POINT { x: self.d(900.0).min(area.w()), y: self.d(560.0).min(area.h()) };
            }
            WM_DPICHANGED => {
                self.drop_drawing();
                // SAFETY: для этого сообщения lp — адрес RECT с новым местом окна
                let r = Rect::from(unsafe { *(lp as *const RECT) });
                // SAFETY: окно наше
                unsafe { SetWindowPos(self.window, null_mut(), r.l, r.t, r.w(), r.h(), SWP_NOZORDER | SWP_NOACTIVATE) };
                self.refresh();
            }
            WM_MOUSEMOVE => self.on_move(point(lp)),
            WM_MOUSELEAVE => self.set_hover(None),
            WM_LBUTTONDOWN => self.on_down(point(lp)),
            WM_LBUTTONUP => self.on_up(point(lp)),
            WM_CAPTURECHANGED => {
                self.drag.set(None);
                self.pressed.replace(None);
                self.refresh();
            }
            WM_MOUSEWHEEL => self.scroll_by(-i32::from((wp >> 16) as i16) * self.d(100.0) / 120),
            WM_SETCURSOR if lp as u32 & 0xFFFF == HTCLIENT && wp as HWND == self.window => {
                let hand = self.hover.borrow().as_ref().is_some_and(|a| *a != Act::Thumb);
                // SAFETY: системный курсор
                unsafe { SetCursor(LoadCursorW(null_mut(), if hand { IDC_HAND } else { IDC_ARROW })) };
                return Some(1);
            }
            WM_KEYDOWN => return self.on_key(wp as u16).then_some(0),
            WM_CTLCOLOREDIT | WM_CTLCOLORSTATIC => {
                let log = matches!(self.edit.get(), Some((Edit::Log, _)));
                // SAFETY: для этих сообщений wp — контекст поля ввода
                unsafe {
                    SetTextColor(wp as HDC, draw::colorref(color::TEXT));
                    SetBkColor(wp as HDC, draw::colorref(if log { color::CARD } else { color::INPUT }));
                }
                return Some(self.brushes[usize::from(log)] as LRESULT);
            }
            WM_CLOSE => {
                if self.server.settings.options().minimize_to_tray {
                    self.hide();
                } else {
                    self.exit();
                }
            }
            WM_ENDSESSION if wp != 0 => self.finish(),
            // SAFETY: вызов без условий
            WM_DESTROY => unsafe { PostQuitMessage(0) },
            m if m == self.taskbar_created => {
                // Проводник может прислать это прямо во время вызова, который меняет значок
                if let Ok(Some(t)) = self.tray.try_borrow().as_deref() {
                    t.add();
                }
            }
            _ => return None,
        }
        Some(0)
    }

    fn run_queue(self: &Rc<Self>) {
        // по одной: пока открыт вопрос из одной работы, остальные выполнит его цикл сообщений
        loop {
            let job = QUEUE.lock().unwrap().pop_front();
            let Some(job) = job else { break };
            job(self);
        }
    }

    /// Клавиши, которые поле ввода не должно забирать себе.
    fn edit_key(self: &Rc<Self>, msg: &MSG) -> bool {
        let Some((kind, _)) = self.edit.get().filter(|e| msg.message == WM_KEYDOWN && msg.hwnd == e.1) else { return false };
        let key = msg.wParam as u16;
        match key {
            VK_RETURN if kind == Edit::Port => self.act(Act::Port),
            VK_TAB | VK_ESCAPE => {
                // SAFETY: оба окна наши
                unsafe { SetFocus(self.window) };
                if key == VK_TAB {
                    self.on_key(key);
                }
            }
            _ => return false,
        }
        true
    }

    // ───────── окно ─────────

    fn scale(&self) -> f32 {
        // SAFETY: окно наше
        unsafe { GetDpiForWindow(self.window) as f32 / 96.0 }
    }

    fn d(&self, n: f32) -> i32 {
        (n * self.scale()).round() as i32
    }

    fn is_visible(&self) -> bool {
        // SAFETY: окно наше
        unsafe { IsWindowVisible(self.window) != 0 && IsIconic(self.window) == 0 }
    }

    fn size(&self) -> (i32, i32) {
        let mut r = RECT::default();
        // SAFETY: r живёт до конца вызова
        unsafe { GetClientRect(self.window, &mut r) };
        (r.right, r.bottom)
    }

    fn work_area(&self) -> Rect {
        let mut info = MONITORINFO { cbSize: size_of::<MONITORINFO>() as u32, ..Default::default() };
        // SAFETY: размер структуры указан
        unsafe { GetMonitorInfoW(MonitorFromWindow(self.window, MONITOR_DEFAULTTONEAREST), &mut info) };
        info.rcWork.into()
    }

    /// Размер и место при запуске, тёмный заголовок.
    fn place(&self) {
        let area = self.work_area();
        let (w, h) = (self.d(1100.0).min(area.w()), self.d(760.0).min(area.h()));
        // SAFETY: окно наше; размеры значений указаны верно
        unsafe {
            let (dark, caption) = (1i32, draw::colorref(color::SIDEBAR));
            DwmSetWindowAttribute(self.window, DWMWA_USE_IMMERSIVE_DARK_MODE as u32, (&raw const dark).cast(), 4);
            DwmSetWindowAttribute(self.window, DWMWA_CAPTION_COLOR as u32, (&raw const caption).cast(), 4);
            SetWindowPos(self.window, null_mut(), area.l + (area.w() - w) / 2, area.t + (area.h() - h) / 2, w, h, SWP_NOZORDER | SWP_NOACTIVATE);
        }
    }

    fn show(self: &Rc<Self>) {
        // SAFETY: окно наше
        unsafe {
            ShowWindow(self.window, if IsIconic(self.window) != 0 { SW_RESTORE } else { SW_SHOW });
            SetForegroundWindow(self.window);
        }
        self.set_timers();
        self.tick();
    }

    fn hide(self: &Rc<Self>) {
        if self.page.get() == Page::Qr {
            self.go(Page::Home); // код не должен остаться на экране, когда окно откроют снова
        }
        // SAFETY: окно наше
        unsafe { ShowWindow(self.window, SW_HIDE) };
        self.drop_drawing();
        self.watch_cam(None);
        self.set_timers();
    }

    fn drop_drawing(&self) {
        self.set_edit(None);
        self.canvas.replace(None);
        self.fonts.replace(None);
        self.scene.replace(Scene::default());
    }

    fn set_timers(&self) {
        let visible = self.is_visible();
        let fast = match self.page.get() {
            Page::Sound if visible => 80,
            Page::Cam if visible => 66,
            _ => 0,
        };
        // SAFETY: окно наше, обработчик — само окно
        unsafe {
            SetTimer(self.window, TICK, if visible { 1000 } else { 5000 }, None);
            if fast > 0 {
                SetTimer(self.window, FAST, fast, None);
            } else {
                KillTimer(self.window, FAST);
            }
        }
    }

    fn exit(&self) {
        self.finish();
        // SAFETY: окно наше
        unsafe { DestroyWindow(self.window) };
    }

    /// Остановить сервер и дождаться, пока функции отпустят клавиши и вернут звук.
    fn finish(&self) {
        if self.finished.replace(true) {
            return;
        }
        if let Ok(mut t) = self.tray.try_borrow_mut() {
            *t = None;
        }
        // SAFETY: окно наше
        unsafe { ShowWindow(self.window, SW_HIDE) };
        self.server.stop();
        let end = Instant::now() + Duration::from_secs(2);
        while self.input.count() + self.sound.count() + self.cam.as_ref().map_or(0, |c| c.count()) > 0 && Instant::now() < end {
            sleep(Duration::from_millis(10));
        }
    }

    // ───────── рисование ─────────

    /// Построить страницу заново и перерисовать то, что изменилось.
    fn refresh(self: &Rc<Self>) {
        if !self.is_visible() || self.finished.get() {
            return;
        }
        let (size, scale) = (self.size(), self.scale());
        let build = || {
            let mut fonts = self.fonts.borrow_mut();
            pages::build(self, fonts.get_or_insert_with(|| Fonts::new(scale)), size, scale)
        };
        let mut new = build();
        let most = (new.height - new.content.h()).max(0);
        if self.scroll.get() > most {
            self.scroll.set(most);
            new = build();
        }
        let dirty = {
            let old = self.scene.borrow();
            if old.items.len() == new.items.len() && old.content == new.content {
                old.items.iter().zip(&new.items).filter(|(a, b)| a != b).fold(Rect::default(), |r, (a, b)| r.with(&a.0.rect()).with(&b.0.rect()))
            } else {
                Rect::new(0, 0, size.0, size.1)
            }
        };
        let (edit, preview) = (new.edit, new.preview);
        self.scene.replace(new);
        if !dirty.is_empty() {
            // SAFETY: окно наше
            unsafe { InvalidateRect(self.window, &dirty.into(), 0) };
        }
        self.set_edit(edit);
        self.watch_cam(preview.map(|r| (r.w() as usize, r.h() as usize)));
    }

    fn watch_cam(&self, room: Option<(usize, usize)>) {
        if let Some(cam) = &self.cam {
            cam.set_preview(room);
        }
    }

    fn paint(&self) {
        let mut ps = PAINTSTRUCT::default();
        // SAFETY: парные вызовы для нашего окна
        let dc = unsafe { BeginPaint(self.window, &mut ps) };
        let (w, h) = self.size();
        if let (Some(fonts), Ok(mut slot)) = (&*self.fonts.borrow(), self.canvas.try_borrow_mut()) {
            if slot.as_ref().is_none_or(|c| (c.w, c.h) != (w.max(1), h.max(1))) {
                *slot = None; // сначала освобождаем прежнюю картинку
                *slot = Canvas::new(w, h);
            }
            if let Some(canvas) = slot.as_mut() {
                let dirty = Rect::from(ps.rcPaint);
                let scene = self.scene.borrow();
                canvas.draw(&Item::Box { r: Rect::new(0, 0, w, h), radius: 0, fill: color::BG, border: None }, dirty, fonts);
                for (item, scrolls) in &scene.items {
                    canvas.draw(item, if *scrolls { dirty.and(&scene.content) } else { dirty }, fonts);
                }
                canvas.show(dc, dirty);
            }
        }
        // SAFETY: см. выше
        unsafe { EndPaint(self.window, &ps) };
    }

    // ───────── поля ввода ─────────

    fn set_edit(&self, wanted: Option<(Edit, Rect)>) {
        let current = self.edit.get();
        if let Some((_, w)) = current.filter(|c| Some(c.0) != wanted.map(|w| w.0)) {
            self.edit.set(None);
            // SAFETY: поле создано нами
            unsafe { DestroyWindow(w) };
        }
        let Some((kind, r)) = wanted else { return };
        let w = self.edit.get().map_or_else(|| self.new_edit(kind), |e| e.1);
        self.edit.set(Some((kind, w)));
        // SAFETY: поле создано нами
        unsafe { MoveWindow(w, r.l, r.t, r.w().max(0), r.h().max(0), 1) };
    }

    fn new_edit(&self, kind: Edit) -> HWND {
        let (style, font, text) = match kind {
            Edit::Port => (ES_NUMBER | ES_AUTOHSCROLL, Style::Body, self.server.settings.port().to_string()),
            Edit::Log => (ES_MULTILINE | ES_READONLY | ES_AUTOVSCROLL, Style::Mono, self.log.borrow().clone()),
        };
        let scroll = if kind == Edit::Log { WS_VSCROLL } else { 0 };
        let font = self.fonts.borrow().as_ref().map_or(null_mut(), |f| f.get(font));
        // SAFETY: строки живут до конца вызовов; шрифт удаляется позже поля (см. drop_drawing)
        unsafe {
            let class = wide("EDIT");
            let w = CreateWindowExW(
                0,
                class.as_ptr(),
                null(),
                WS_CHILD | WS_VISIBLE | scroll | style as u32,
                0,
                0,
                0,
                0,
                self.window,
                null_mut(),
                instance(),
                null(),
            );
            SetWindowTheme(w, wide("DarkMode_Explorer").as_ptr(), null());
            SendMessageW(w, WM_SETFONT, font as WPARAM, 0);
            SendMessageW(w, EM_SETLIMITTEXT, if kind == Edit::Port { 5 } else { 0 }, 0);
            SetWindowTextW(w, wide(&text).as_ptr());
            if kind == Edit::Log {
                PostMessageW(w, WM_VSCROLL, SB_BOTTOM as WPARAM, 0);
            }
            w
        }
    }

    fn add_log(&self, line: &str) {
        const MOST: usize = 60_000;
        let mut log = self.log.borrow_mut();
        log.push_str(line);
        let cut = log.len() > MOST;
        if cut {
            let from = log[log.floor_char_boundary(MOST / 2)..].find('\n').map_or(0, |i| log.floor_char_boundary(MOST / 2) + i + 1);
            log.drain(..from);
        }
        let Some((Edit::Log, w)) = self.edit.get() else { return };
        // SAFETY: поле создано нами, строки живут до конца вызовов
        unsafe {
            if cut {
                SetWindowTextW(w, wide(&log).as_ptr());
            } else {
                let end = GetWindowTextLengthW(w);
                SendMessageW(w, EM_SETSEL, end as WPARAM, end as LPARAM);
                SendMessageW(w, EM_REPLACESEL, 0, wide(line).as_ptr() as LPARAM);
            }
            PostMessageW(w, WM_VSCROLL, SB_BOTTOM as WPARAM, 0);
        }
    }

    // ───────── мышь и клавиатура ─────────

    fn find(&self, (x, y): (i32, i32)) -> Option<Act> {
        self.scene.borrow().zones.iter().rev().find(|z| z.r.has(x, y)).map(|z| z.act.clone())
    }

    fn set_hover(self: &Rc<Self>, act: Option<Act>) {
        if *self.hover.borrow() != act {
            self.hover.replace(act);
            self.refresh();
        }
    }

    fn on_move(self: &Rc<Self>, (x, y): (i32, i32)) {
        let pressed = self.pressed.borrow().clone();
        match pressed {
            Some(Act::Slide(s)) => self.drag_slider(s, x),
            Some(Act::Thumb) => {
                let (view, all) = {
                    let s = self.scene.borrow();
                    (s.content.h(), s.height)
                };
                let room = (view - self.thumb(view, all, self.scale())).max(1);
                let (from, scroll) = self.grabbed.get();
                self.scroll_to(scroll + (y - from) * (all - view) / room);
            }
            _ => {
                let mut t = TRACKMOUSEEVENT { cbSize: size_of::<TRACKMOUSEEVENT>() as u32, dwFlags: TME_LEAVE, hwndTrack: self.window, dwHoverTime: 0 };
                // SAFETY: структура заполнена
                unsafe { TrackMouseEvent(&mut t) };
                self.set_hover(self.find((x, y)));
            }
        }
    }

    fn on_down(self: &Rc<Self>, at: (i32, i32)) {
        // SAFETY: окно наше
        unsafe { SetFocus(self.window) };
        self.focus.replace(None);
        let act = self.find(at);
        self.hover.replace(act.clone());
        self.pressed.replace(act.clone());
        if act.is_some() {
            // SAFETY: окно наше
            unsafe { SetCapture(self.window) };
        }
        self.grabbed.set((at.1, self.scroll.get()));
        if let Some(Act::Slide(s)) = act {
            self.drag_slider(s, at.0);
        }
        self.refresh();
    }

    fn on_up(self: &Rc<Self>, at: (i32, i32)) {
        let (pressed, drag) = (self.pressed.take(), self.drag.take());
        // SAFETY: вызов без условий
        unsafe { ReleaseCapture() };
        self.set_hover(self.find(at));
        if let Some((s, v)) = drag {
            self.set_slider(s, v);
        } else if let Some(act) = pressed.filter(|p| self.find(at).as_ref() == Some(p)) {
            self.act(act);
        }
        self.refresh();
    }

    fn drag_slider(self: &Rc<Self>, s: Slider, x: i32) {
        let Some(r) = self.scene.borrow().zones.iter().find(|z| z.act == Act::Slide(s)).map(|z| z.r) else { return };
        let ((min, max), knob) = (s.range(), self.d(16.0));
        let part = (x - r.l - knob / 2) as f32 / (r.w() - knob).max(1) as f32;
        self.drag.set(Some((s, min + (part.clamp(0.0, 1.0) * (max - min) as f32).round() as i32)));
        self.refresh();
    }

    fn slider_value(&self, which: Slider) -> i32 {
        if let Some((_, v)) = self.drag.get().filter(|d| d.0 == which) {
            return v;
        }
        let s = self.sound_settings.get();
        let v = match which {
            Slider::Buffer => (s.mic_buffer_ms / 10) as i32,
            Slider::Gain => s.mic_gain_db.round() as i32,
        };
        v.clamp(which.range().0, which.range().1)
    }

    fn set_slider(&self, which: Slider, v: i32) {
        self.sound_settings.update(|s| match which {
            Slider::Buffer => s.mic_buffer_ms = i64::from(v) * 10,
            Slider::Gain => s.mic_gain_db = v as f32,
        });
    }

    fn scroll_by(self: &Rc<Self>, dy: i32) {
        self.scroll_to(self.scroll.get() + dy);
    }

    fn scroll_to(self: &Rc<Self>, y: i32) {
        let most = {
            let s = self.scene.borrow();
            (s.height - s.content.h()).max(0)
        };
        let y = y.clamp(0, most);
        if self.scroll.replace(y) != y {
            self.refresh();
        }
    }

    fn on_key(self: &Rc<Self>, key: u16) -> bool {
        let focus = self.focus.borrow().clone();
        let page = self.scene.borrow().content.h() * 9 / 10;
        match (key, focus) {
            (VK_TAB, f) => self.next_focus(f, shift()),
            (VK_RETURN | VK_SPACE, Some(act)) if !matches!(act, Act::Slide(_)) => {
                self.act(act);
                self.refresh();
            }
            (VK_LEFT | VK_RIGHT, Some(Act::Slide(s))) => {
                let v = self.slider_value(s) + if key == VK_LEFT { -1 } else { 1 };
                self.set_slider(s, v.clamp(s.range().0, s.range().1));
                self.refresh();
            }
            (VK_UP, _) => self.scroll_by(-self.d(60.0)),
            (VK_DOWN, _) => self.scroll_by(self.d(60.0)),
            (VK_PRIOR, _) => self.scroll_by(-page),
            (VK_NEXT, _) => self.scroll_by(page),
            (VK_HOME, _) => self.scroll_to(0),
            (VK_END, _) => self.scroll_to(i32::MAX),
            _ => return false,
        }
        true
    }

    fn next_focus(self: &Rc<Self>, from: Option<Act>, back: bool) {
        let (next, shift) = {
            let s = self.scene.borrow();
            let all: Vec<_> = s.zones.iter().filter(|z| z.act != Act::Thumb).collect();
            if all.is_empty() {
                return;
            }
            let now = from.and_then(|f| all.iter().position(|z| z.act == f));
            let i = match (now, back) {
                (None, false) => 0,
                (None, true) => all.len() - 1,
                (Some(i), false) => (i + 1) % all.len(),
                (Some(i), true) => (i + all.len() - 1) % all.len(),
            };
            let (z, margin) = (all[i], self.d(20.0));
            // сделать видимым то, что выбрали
            let shift = match (z.scrolls, z.r.t - margin - s.content.t, z.r.b + margin - s.content.b) {
                (true, above, _) if above < 0 => above,
                (true, _, below) if below > 0 => below,
                _ => 0,
            };
            (z.act.clone(), shift)
        };
        self.focus.replace(Some(next));
        self.scroll_by(shift);
        self.refresh();
    }

    // ───────── состояние ─────────

    fn phones(&self) -> Vec<Arc<Session>> {
        let mut all: Vec<_> = self.server.sessions().into_iter().filter(|s| s.is_ready()).collect();
        all.sort_by(|a, b| a.device().cmp(b.device()));
        all
    }

    fn activity(&self) -> Vec<Activity> {
        let mut all = self.sound.activity();
        all.extend(self.cam.iter().flat_map(|c| c.activity()));
        all.extend(self.input.activity());
        all
    }

    fn tick(self: &Rc<Self>) {
        if self.finished.get() {
            return;
        }
        let n = self.ticks.get().wrapping_add(1);
        self.ticks.set(n);
        if let Some(e) = take_save_error() {
            log("OmniTether", &format!("Настройки не сохранились: {e}"));
            self.balloon(&format!("Настройки не сохранились: после перезапуска OmniTether может не узнать телефон. {e}"));
        }
        let busy = self.activity();
        let on: Vec<_> = FUNCS.iter().filter(|f| busy.iter().any(|a| a.on && a.func == f.0)).map(|f| f.2.to_lowercase()).collect();
        let status = if !self.server.is_running() {
            "сервер остановлен".into()
        } else if on.is_empty() {
            "ждём телефон".into()
        } else {
            on.join(", ")
        };
        if let Some(t) = &mut *self.tray.borrow_mut() {
            t.update(!on.is_empty(), &status);
        }
        let visible = self.is_visible();
        if !visible || n.is_multiple_of(3) {
            self.auto_adb();
        }
        if visible {
            self.net.replace(Net::read());
            if self.page.get() == Page::Sound && n.is_multiple_of(5) {
                self.read_devices();
            }
            self.refresh();
        }
    }

    fn fast_tick(self: &Rc<Self>) {
        if self.page.get() == Page::Sound {
            let (now, old) = (self.sound.take_peaks(), self.peaks.get());
            // вверх сразу, вниз плавно
            let next = [0, 1].map(|i| if now[i] >= old[i] * 0.8 { now[i] } else { old[i] * 0.8 });
            self.peaks.set(next.map(|v| if v < 1e-3 { 0.0 } else { v }));
        }
        self.refresh();
    }

    fn read_devices(&self) {
        background(devices, |ui, d| {
            ui.devices.replace(d);
            ui.refresh();
        });
    }

    fn balloon(&self, text: &str) {
        if let Some(t) = &*self.tray.borrow() {
            t.balloon(text, true);
        }
    }

    fn go(self: &Rc<Self>, page: Page) {
        if self.page.get() == Page::Qr {
            self.qr.replace(None);
            self.server.settings.shorten_pairing(Duration::from_secs(60)); // телефон мог не успеть подключиться
        }
        self.page.set(page);
        self.scroll.set(0);
        match page {
            Page::Sound => self.read_devices(),
            Page::Qr => self.new_qr(0),
            Page::Usb => background(firewall::is_open, |ui, open| {
                ui.firewall_closed.set(!open);
                ui.refresh();
            }),
            Page::Cam | Page::Settings => self.cam_installed.set(cam::is_installed()),
            _ => {}
        }
        self.set_timers();
        self.refresh();
    }

    /// Новый одноразовый ключ; прежние QR-коды больше не действуют.
    fn new_qr(&self, chosen: usize) {
        self.net.replace(Net::read());
        let addresses = self.net.borrow().addresses.clone();
        let s = &self.server.settings;
        let qr = if self.server.is_running() && !addresses.is_empty() {
            Qr::new(addresses, chosen, s.port(), s.begin_pairing(Duration::from_secs(600)))
        } else {
            None
        };
        self.qr.replace(qr);
    }

    // ───────── действия ─────────

    fn tell(&self, kind: Kind, title: &str, text: &str) {
        dialog::tell(self.window, kind, title, text);
    }

    fn ask(&self, kind: Kind, title: &str, text: &str, yes: &str, no: &str) -> bool {
        dialog::ask(self.window, kind, title, text, yes, no)
    }

    fn act(self: &Rc<Self>, act: Act) {
        let s = &self.server.settings;
        match act {
            Act::Go(page) => self.go(page),
            Act::StartStop => {
                if self.server.is_running() {
                    self.server.stop();
                } else {
                    self.start_link(false);
                }
                self.tick();
            }
            Act::Firewall => self.firewall(true),
            Act::Func { id, func } => {
                if let Some(p) = self.phones().iter().find(|p| p.device_id() == id) {
                    let on = p.phone().is_on(func) || self.activity().iter().any(|a| a.on && a.device_id == id && a.func == func);
                    p.request(func, !on);
                }
            }
            Act::Module(module) => self.switch_module(module),
            Act::Switch(which) => self.switch(which),
            Act::Slide(_) | Act::Thumb => {}
            Act::PickSource => self.pick_device(true),
            Act::PickMic => self.pick_device(false),
            Act::Cable => self.browse("https://vb-audio.com/Cable/"),
            Act::Rotate => self.change_cam(|o| o.rotation = (o.rotation + 90) % 360),
            Act::Mirror => self.change_cam(|o| o.mirror ^= true),
            Act::OtherCamera => self.with_cam(|c| c.switch_camera()),
            Act::Torch => self.with_cam(|c| c.switch_torch()),
            Act::UseCam(id) => self.with_cam(|c| c.make_active(&id)),
            Act::InstallCam => self.install_cam(),
            Act::RemoveCam => self.remove_cam(),
            Act::Update => self.check_update(),
            Act::Port => self.change_port(),
            Act::Forget(id, name) => {
                let title = format!("Забыть «{name}»?");
                if self.ask(Kind::Warning, &title, "При следующем подключении придётся снова разрешить доступ.", "Забыть", "Отмена")
                {
                    s.forget(&id);
                    self.server.kick(&id);
                }
            }
            Act::ClearLog => {
                self.log.borrow_mut().clear();
                if let Some((Edit::Log, w)) = self.edit.get() {
                    // SAFETY: поле создано нами
                    unsafe { SetWindowTextW(w, wide("").as_ptr()) };
                }
            }
            Act::QrAddress => {
                let names: Vec<_> = self.qr.borrow().iter().flat_map(|q| &q.addresses).map(|a| a.to_string()).collect();
                let now = self.qr.borrow().as_ref().map_or(0, |q| q.chosen);
                if let Some(i) = self.list(&Act::QrAddress, &names, now) {
                    self.new_qr(i);
                }
            }
            Act::NewQr => self.new_qr(0),
            Act::Adb => self.connect_adb(),
        }
        self.refresh();
    }

    /// Список под полем выбора.
    fn list(&self, under: &Act, names: &[String], now: usize) -> Option<usize> {
        let r = self.scene.borrow().zones.iter().find(|z| z.act == *under).map(|z| z.r)?;
        let mut p = POINT { x: r.l, y: r.b };
        // SAFETY: p живёт до конца вызова
        unsafe { ClientToScreen(self.window, &mut p) };
        let entries: Vec<_> = names.iter().enumerate().map(|(i, n)| if i == now { Entry::Checked(n) } else { Entry::Choice(n) }).collect();
        menu(self.window, &entries, Some((p.x, p.y)))
    }

    fn tray_menu(self: &Rc<Self>) {
        let tip = if self.server.is_running() { format!("Телефонов: {}", self.phones().len()) } else { "Сервер остановлен".into() };
        let entries = [Entry::Label(&tip), Entry::Line, Entry::Default("Открыть"), Entry::Choice("QR-код для телефона"), Entry::Line, Entry::Choice("Выход")];
        match menu(self.window, &entries, None) {
            Some(2) => self.show(),
            Some(3) => {
                self.show();
                self.go(Page::Qr);
            }
            Some(5) => self.exit(),
            _ => {}
        }
    }

    /// Открыть страницу в браузере.
    fn browse(&self, url: &str) {
        // SAFETY: строки живут до конца вызова
        unsafe { ShellExecuteW(self.window, wide("open").as_ptr(), wide(url).as_ptr(), null(), null(), SW_SHOWNORMAL) };
    }

    fn start_link(self: &Rc<Self>, quiet: bool) {
        self.adb_done.borrow_mut().clear();
        let Err(e) = self.server.start() else { return };
        let title = format!("Не удалось открыть порт {}", self.server.settings.port());
        let text = format!("Он занят другой программой. Смените его в настройках, в разделе «Подключение».\n\n{e}");
        log("Подключение", &format!("{title}: {e}"));
        if quiet {
            self.balloon(&format!("{title}. {text}"));
        } else {
            self.tell(Kind::Error, &title, &text);
        }
    }

    fn switch_module(&self, module: &'static str) {
        let s = &self.server.settings;
        let on = !s.is_enabled(module);
        if !on && ["sound", "cam", "input"].iter().filter(|m| s.is_enabled(m)).count() == 1 {
            return self.tell(Kind::Info, "Хотя бы одна функция должна остаться включённой.", "");
        }
        s.set_enabled(module, on);
        if on {
            self.server.announce_available(); // телефон заново откроет канал, если функция на нём включена
        } else {
            let channels: Vec<_> = FUNCS.iter().filter(|f| f.1 == module).map(|f| f.0).collect();
            self.server.close_channels(&channels);
        }
    }

    fn set_autostart(&self, on: bool) {
        if let Err(e) = system::set_autostart(on) {
            log("OmniTether", &format!("Автозапуск не изменён: {e}"));
        }
    }

    fn switch(self: &Rc<Self>, which: Switch) {
        let s = &self.server.settings;
        let o = s.options();
        match which {
            Switch::Autostart => {
                s.change(|o| o.start_with_windows ^= true);
                self.set_autostart(!o.start_with_windows);
            }
            Switch::Tray => s.change(|o| o.minimize_to_tray ^= true),
            Switch::Approval => {
                let text = "Без подтверждения любой телефон в вашей сети сможет слышать звук компьютера, показывать видео в вашей веб-камере \
                            и управлять мышью и клавиатурой.";
                if !o.require_approval || self.ask(Kind::Warning, "Не спрашивать разрешение?", text, "Выключить", "Отмена")
                {
                    s.change(|x| x.require_approval = !o.require_approval);
                }
            }
            Switch::AutoAdb => {
                s.change(|o| o.auto_adb ^= true);
                self.adb_done.borrow_mut().clear();
                self.auto_adb();
            }
            Switch::Standby => self.change_cam(|o| o.phone_standby ^= true),
            Switch::Mute => self.change_sound(true, |o| o.mute_pc_while_streaming ^= true),
            Switch::Default => self.change_sound(true, |o| o.switch_default_while_streaming ^= true),
        }
    }

    // ── звук ──

    /// `capture` — поменялось то, что слушаем.
    fn change_sound(&self, capture: bool, f: impl FnOnce(&mut omnitether::sound::SoundOptions)) {
        self.sound_settings.update(f);
        let sound = self.sound.clone();
        thread::spawn(move || sound.settings_changed(capture)); // ждёт, пока закроется прежнее устройство
    }

    fn pick_device(&self, source: bool) {
        let all = devices();
        let s = self.sound_settings.get();
        let now = if source { s.loopback_device_id } else { s.mic_output_device_id };
        let first = if source {
            "Устройство по умолчанию"
        } else {
            "Автоматически: VB-Cable или устройство по умолчанию"
        };
        let names: Vec<_> = std::iter::once(first.to_owned()).chain(all.iter().map(|d| d.name.clone())).collect();
        let checked = now.and_then(|id| all.iter().position(|d| d.id == id)).map_or(0, |i| i + 1);
        let Some(i) = self.list(if source { &Act::PickSource } else { &Act::PickMic }, &names, checked).filter(|&i| i != checked) else { return };
        let id = i.checked_sub(1).map(|i| all[i].id.clone());
        self.devices.replace(all);
        self.change_sound(source, |s| if source { s.loopback_device_id = id } else { s.mic_output_device_id = id });
    }

    // ── камера ──

    fn with_cam(&self, f: impl FnOnce(&CamModule)) {
        if let Some(c) = &self.cam {
            f(c);
        }
    }

    fn change_cam(&self, f: impl FnOnce(&mut cam::CamOptions)) {
        self.with_cam(|c| c.settings.update(f));
    }

    fn install_cam(self: &Rc<Self>) {
        self.cam_busy.set(true);
        background(cam::install, |ui, result| {
            ui.cam_busy.set(false);
            ui.cam_installed.set(cam::is_installed());
            ui.refresh();
            match result {
                Ok(_) => {
                    ui.change_cam(|o| o.camera_removed = false);
                    ui.tell(
                        Kind::Info,
                        "Камера «CamTether» установлена",
                        "Если Zoom, Discord или браузер уже открыты — перезапустите их, чтобы они увидели камеру.",
                    );
                }
                Err(e) => ui.tell(Kind::Error, "Не удалось установить виртуальную камеру", &e.to_string()),
            }
        });
    }

    fn remove_cam(self: &Rc<Self>) {
        let text = "Программы перестанут её видеть. Вернуть её можно здесь же.";
        if !self.ask(Kind::Warning, "Удалить виртуальную камеру «CamTether»?", text, "Удалить", "Отмена") {
            return;
        }
        self.cam_busy.set(true);
        self.change_cam(|o| o.camera_removed = true);
        background(cam::uninstall, |ui, result| {
            ui.cam_busy.set(false);
            ui.cam_installed.set(cam::is_installed());
            ui.refresh();
            if let Err(e) = result {
                ui.tell(Kind::Warning, "Не удалось удалить камеру полностью", &e.to_string());
            }
        });
    }

    // ── подключение ──

    fn change_port(self: &Rc<Self>) {
        let Some((Edit::Port, w)) = self.edit.get() else { return };
        let mut buf = [0u16; 8];
        // SAFETY: размер буфера передан
        let n = unsafe { GetWindowTextW(w, buf.as_mut_ptr(), 8) }.max(0) as usize;
        let s = &self.server.settings;
        let old = s.port();
        let restore = || {
            if let Some((Edit::Port, w)) = self.edit.get() {
                // SAFETY: поле создано нами
                unsafe { SetWindowTextW(w, wide(&old.to_string()).as_ptr()) };
            }
        };
        let Some(port) = String::from_utf16_lossy(&buf[..n]).parse().ok().filter(|p| *p >= 1024u16) else {
            restore();
            return self.tell(Kind::Warning, "Порт должен быть числом от 1024 до 65535.", "");
        };
        if port == old {
            return;
        }
        self.server.stop();
        s.set_port(port);
        if let Err(e) = self.server.start() {
            s.set_port(old);
            restore();
            self.start_link(false);
            return self.tell(Kind::Warning, &format!("Порт {port} занят, оставлен {old}"), &e.to_string());
        }
        self.adb_done.borrow_mut().clear();
        self.refresh();
        let text = format!(
            "Телефоны ищут компьютер на порту {}, поэтому отсканируйте на телефоне новый QR-код или введите адрес вместе с портом.",
            omnitether::proto::DEFAULT_PORT
        );
        self.tell(Kind::Info, &format!("Порт изменён на {port}"), &text);
    }

    /// `manual` — человек нажал сам: спрашиваем, даже если правило уже есть.
    fn firewall(self: &Rc<Self>, manual: bool) {
        let s = &self.server.settings;
        s.change(|o| {
            o.firewall_asked = firewall::VERSION;
            o.firewall_path = Some(system::exe_path());
        });
        if manual {
            self.ask_firewall(true);
        } else {
            background(firewall::is_open, |ui, open| {
                if !open {
                    ui.ask_firewall(false);
                }
            });
        }
    }

    fn ask_firewall(self: &Rc<Self>, manual: bool) {
        let text = "Одно правило на все функции. Оно пропустит только устройства из той же локальной сети: Wi-Fi или USB-модема, в том числе \
                    в сетях, которые Windows считает общественными. Новый телефон всё равно нужно подтвердить.\n\nПотребуются права администратора.";
        let instructions = firewall::instructions(self.server.settings.port());
        if !self.ask(Kind::Shield, "Разрешить OmniTether принимать подключения в брандмауэре Windows?", text, "Разрешить", "Не сейчас")
        {
            if manual {
                self.tell(Kind::Info, "Доступ не открыт", &instructions);
            }
            return;
        }
        background(
            || firewall::open() || firewall::is_open(),
            move |ui, ok| {
                ui.firewall_closed.set(!ok);
                ui.refresh();
                if ok {
                    ui.tell(Kind::Info, "Правило брандмауэра добавлено", "Телефоны из вашей сети могут подключаться.");
                } else {
                    ui.tell(Kind::Warning, "Не удалось добавить правило", &instructions);
                }
            },
        );
    }

    /// Пробрасывает порт каждому новому телефону с отладкой по USB, если это включено в настройках.
    fn auto_adb(&self) {
        let s = &self.server.settings;
        if !s.options().auto_adb || !self.server.is_running() || self.adb_busy.get() {
            return;
        }
        self.adb_busy.set(true);
        let (port, done) = (s.port(), self.adb_done.borrow().clone());
        let work = move || {
            let found = adb::find()?;
            let all = adb::devices(&found);
            let fresh: Vec<_> = all.iter().filter(|d| !done.contains(*d)).map(|d| (d.clone(), adb::reverse(&found, d, port))).collect();
            Some((all, fresh))
        };
        background(work, move |ui, result| {
            ui.adb_busy.set(false);
            let Some((all, fresh)) = result else { return };
            for (device, r) in &fresh {
                log("USB", &report(device, port, r));
            }
            ui.adb_done.replace(all.into_iter().collect());
        });
    }

    /// Запасной способ: пробросить порт через отладку по USB.
    fn connect_adb(self: &Rc<Self>) {
        let port = self.server.settings.port();
        self.adb_busy.set(true);
        let work = move || {
            let found = adb::find()?;
            Some(adb::devices(&found).into_iter().map(|d| (adb::reverse(&found, &d, port), d)).collect::<Vec<_>>())
        };
        background(work, move |ui, result| {
            ui.adb_busy.set(false);
            ui.refresh();
            let Some(all) = result else {
                let text = "Нужны Android Platform Tools: положите папку platform-tools рядом с OmniTether.exe.\n\n\
                            Проще подключиться через USB-модем: ни adb, ни режим разработчика для этого не нужны.";
                return ui.tell(Kind::Info, "Не найден adb", text);
            };
            if all.is_empty() {
                let text = "Подключите телефон кабелем, включите «Отладку по USB» и разрешите отладку на экране телефона.";
                return ui.tell(Kind::Warning, "Нет телефонов с отладкой по USB", text);
            }
            let lines: Vec<_> = all.iter().map(|(r, d)| report(d, port, r)).collect();
            lines.iter().for_each(|l| log("USB", l));
            if all.iter().any(|(r, _)| r.is_ok()) {
                let text = format!("Телефон, подключённый кабелем, видит компьютер. В приложении выберите «USB-отладка».\n\n{}", lines.join("\n"));
                ui.tell(Kind::Info, "Готово", &text);
            } else {
                ui.tell(Kind::Warning, "Телефон не подключён", &lines.join("\n"));
            }
        });
    }

    // ── прочее ──

    fn check_update(&self) {
        self.update.replace(CHECKING.into());
        background(update::latest, |ui, result| {
            let (text, newer) = match result {
                Ok(v) if v > update::current() => (format!("Вышла версия {}.", update::show(v)), true),
                Ok(_) => ("У вас последняя версия.".into(), false),
                Err(e) => {
                    log("OmniTether", &format!("Проверка обновлений: {e}"));
                    ("Не удалось проверить. Посмотрите, есть ли интернет.".into(), false)
                }
            };
            ui.update.replace(text.clone());
            ui.refresh();
            if newer && ui.ask(Kind::Info, &text, "Открыть страницу загрузки?", "Открыть", "Позже") {
                ui.browse(update::PAGE);
            }
        });
    }

    /// Прежний CamTether пишет в ту же виртуальную камеру, вместе они мешают друг другу.
    fn close_old_apps(&self, hidden: bool) {
        let old = system::processes("CamTether");
        if old.is_empty() {
            return;
        }
        if hidden {
            return self.balloon("Открыт CamTether: он мешает камере OmniTether. Закройте его."); // без спроса ничего не закрываем
        }
        let text = "OmniTether его заменяет, а вместе они мешают друг другу.";
        if self.ask(Kind::Warning, "Сейчас открыт CamTether. Закрыть его?", text, "Закрыть", "Оставить") {
            for pid in old {
                let done = system::end_process(pid);
                log("OmniTether", if done { "Закрыт CamTether: его заменяет OmniTether" } else { "Не удалось закрыть CamTether" });
            }
        }
    }
}

fn report(device: &str, port: u16, r: &Result<(), String>) -> String {
    match r {
        Ok(()) => format!("{device}: порт {port} проброшен"),
        Err(e) => format!("{device}: {e}"),
    }
}

fn shift() -> bool {
    // SAFETY: вызов без условий
    unsafe { GetKeyState(VK_SHIFT.into()) < 0 }
}
