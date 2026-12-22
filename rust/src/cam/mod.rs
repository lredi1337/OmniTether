//! Камера телефона как веб-камера компьютера (protocol/CAM.md) поверх каналов OmniLink.

mod decoder;
mod install;
mod output;
mod preview;
mod settings;
mod video;

use std::{
    io,
    sync::{
        Arc, Mutex,
        atomic::{AtomicBool, Ordering::SeqCst},
    },
    thread::{self, sleep},
    time::{Duration, Instant},
};

use serde_json::{Value, json};

pub use decoder::{Decoder, Frame};
pub use install::{install, is_installed, uninstall};
pub use output::SharedCamera;
pub use preview::Picture;
pub use settings::{CamOptions, CamSettings};

use crate::{
    crypto,
    link::{Activity, Channel, SILENCE},
    proto::{self, FRAME_JSON, flag, text},
};
use video::{Assembler, Video};

const VERSION: i64 = 1;
const FRAME_VIDEO: u8 = 4;
/// Камера телефона выключается через столько после последнего чтения кадра на компьютере.
const KEEP_ON: Duration = Duration::from_secs(5);

/// Как показывать кадр.
#[derive(Clone, Copy, Default, Debug, PartialEq)]
pub struct View {
    /// По часовой: 0, 90, 180 или 270.
    pub rotation: i32,
    pub mirror: bool,
    pub fps: u32,
}

/// Виртуальная камера.
pub trait Screen: Send + Sync + 'static {
    fn show(&self, f: &Frame, view: View);
    /// Кадров нет — показывать заставку.
    fn idle(&self);
    /// Что писать на заставке: включаем камеру телефона или телефона нет.
    fn set_starting(&self, on: bool);
    /// Как давно камеру читала какая-либо программа.
    fn last_read(&self) -> Option<Duration>;
}

/// Что снимает телефон, из сообщения stream.
#[derive(Default)]
struct Stream {
    on: bool,
    size: (u32, u32),
    view: View,
    standby: bool,
    front: bool,
    has_front: bool,
    has_torch: bool,
    torch: bool,
    /// Почему телефон не снимает.
    error: Option<String>,
}

/// Состояние камеры телефона для окна.
#[derive(Clone, Debug, PartialEq)]
pub struct Shot {
    pub device_id: String,
    pub device: String,
    /// Этот телефон сейчас и есть камера.
    pub active: bool,
    pub on: bool,
    /// Кадры действительно идут.
    pub live: bool,
    pub standby: bool,
    pub size: (u32, u32),
    pub fps: f64,
    pub mbit: f64,
    pub front: bool,
    pub has_front: bool,
    pub has_torch: bool,
    pub torch: bool,
    pub error: Option<String>,
}

struct Phone {
    channel: Arc<Channel>,
    video: Video,
    stream: Mutex<Stream>,
    /// Этот телефон сейчас и есть камера.
    active: AtomicBool,
    /// Что телефону велели последним; после подключения он снимает сам.
    demand: AtomicBool,
}

#[derive(Default)]
struct State {
    phones: Vec<Arc<Phone>>,
    /// Работает ли поток, который следит, нужна ли камера.
    watching: bool,
}

/// Предпросмотр в окне программы.
#[derive(Default)]
struct Preview {
    /// Наибольший размер картинки; None — окно её не показывает.
    room: Option<(usize, usize)>,
    picture: Option<Arc<Picture>>,
    drawn: Option<Instant>,
}

pub struct CamModule {
    screen: Box<dyn Screen>,
    pub settings: CamSettings,
    state: Mutex<State>,
    preview: Mutex<Preview>,
}

impl CamModule {
    pub fn new(screen: impl Screen, settings: CamSettings) -> Arc<Self> {
        Arc::new(Self { screen: Box::new(screen), settings, state: Default::default(), preview: Default::default() })
    }

    /// Сколько каналов открыто.
    pub fn count(&self) -> usize {
        self.state.lock().unwrap().phones.len()
    }

    pub fn shots(&self) -> Vec<Shot> {
        let describe = |p: &Arc<Phone>| {
            let s = p.stream.lock().unwrap();
            let (live, fps, mbit) = p.video.stats();
            let session = &p.channel.session;
            Shot {
                device_id: session.device_id().into(),
                device: session.device().into(),
                active: p.active.load(SeqCst),
                on: s.on,
                live: s.on && live,
                standby: s.standby,
                size: s.size,
                fps,
                mbit,
                front: s.front,
                has_front: s.has_front,
                has_torch: s.has_torch,
                torch: s.torch,
                error: s.error.clone(),
            }
        };
        self.state.lock().unwrap().phones.iter().map(describe).collect()
    }

    pub fn activity(&self) -> Vec<Activity> {
        let describe = |s: Shot| {
            let mut state: String = match &s {
                Shot { live: true, active: true, .. } => "в эфире".into(),
                Shot { live: true, .. } => "снимает".into(),
                Shot { on: true, standby: true, .. } => "ждёт: камеру не открыла ни одна программа".into(),
                Shot { on: true, .. } => "включается…".into(),
                _ => s.error.unwrap_or_else(|| "на паузе".into()),
            };
            if s.live {
                state += &format!(" · {}×{}, {:.0} к/с", s.size.0, s.size.1, s.fps);
            }
            Activity { device_id: s.device_id, func: "cam", on: s.on, state }
        };
        self.shots().into_iter().map(describe).collect()
    }

    fn with_active(&self, f: impl FnOnce(&Phone) + Send + 'static) {
        let active = self.state.lock().unwrap().phones.iter().find(|p| p.active.load(SeqCst)).cloned();
        if let Some(p) = active {
            // телефон, который перестал читать, не должен задерживать окно
            let _ = thread::Builder::new().name("Cam request".into()).spawn(move || f(&p));
        }
    }

    /// Основная или фронтальная камера.
    pub fn switch_camera(&self) {
        self.with_active(|p| {
            let facing = if p.stream.lock().unwrap().front { "back" } else { "front" };
            p.send(&json!({"t": "cam", "facing": facing}));
        });
    }

    pub fn switch_torch(&self) {
        self.with_active(|p| {
            let on = !p.stream.lock().unwrap().torch;
            p.send(&json!({"t": "torch", "on": on}));
        });
    }

    /// Показывать в виртуальной камере этот телефон.
    pub fn make_active(&self, device_id: &str) {
        let st = self.state.lock().unwrap();
        for p in &st.phones {
            p.active.store(p.channel.session.device_id() == device_id, SeqCst);
        }
        self.choose(&st.phones);
    }

    /// Окно показывает предпросмотр не больше такого размера; None — не показывает. Пока показывает, телефон снимает.
    pub fn set_preview(&self, room: Option<(usize, usize)>) {
        let mut p = self.preview.lock().unwrap();
        if p.room != room {
            *p = Preview { room, ..Preview::default() };
        }
    }

    pub fn preview(&self) -> Option<Arc<Picture>> {
        self.preview.lock().unwrap().picture.clone()
    }

    fn draw_preview(&self, f: &Frame, view: View) {
        let room = {
            let mut p = self.preview.lock().unwrap();
            let Some(room) = p.room.filter(|_| p.drawn.is_none_or(|t| t.elapsed() > Duration::from_millis(60))) else { return };
            p.drawn = Some(Instant::now());
            room
        };
        let picture = Arc::new(Picture::draw(f, view, room));
        let mut p = self.preview.lock().unwrap();
        if p.room == Some(room) {
            p.picture = Some(picture);
        }
    }

    /// Принять канал cam проверенного телефона.
    pub fn attach(self: &Arc<Self>, channel: Arc<Channel>) {
        let phone = Arc::new(Phone { channel, video: Video::default(), stream: Default::default(), active: false.into(), demand: true.into() });
        let watch = {
            let mut st = self.state.lock().unwrap();
            st.phones.push(phone.clone());
            !std::mem::replace(&mut st.watching, true)
        };
        if watch {
            let me = self.clone();
            if thread::Builder::new().name("Cam demand".into()).spawn(move || me.watch()).is_err() {
                self.state.lock().unwrap().watching = false;
            }
        }
        let (me, reader, decoder) = (self.clone(), phone.clone(), phone.clone());
        let screen = self.clone();
        let started = thread::Builder::new().name("Cam decoder".into()).spawn(move || screen.decode(&decoder)).and_then(|_| {
            thread::Builder::new().name("Cam phone".into()).spawn(move || {
                let _ = me.run(&reader);
                me.remove(&reader);
            })
        });
        if started.is_err() {
            self.remove(&phone);
        }
    }

    fn remove(&self, phone: &Arc<Phone>) {
        phone.channel.close();
        phone.video.stop();
        let mut st = self.state.lock().unwrap();
        st.phones.retain(|p| !Arc::ptr_eq(p, phone));
        phone.active.store(false, SeqCst);
        self.choose(&st.phones);
    }

    fn run(&self, phone: &Phone) -> io::Result<()> {
        let s = &phone.channel.session.server().settings;
        phone.channel.set_read_timeout(SILENCE)?;
        let session = u32::from_ne_bytes(crypto::random()) | 1;
        phone.send(&json!({"t": "welcome", "proto": VERSION, "name": s.name(), "id": s.server_id(), "session": session}));
        let Some(mut r) = phone.channel.reader() else { return Ok(()) };
        let (mut buf, mut parts) = (vec![], Assembler::default());
        loop {
            match proto::read_frame(&mut r, &mut buf)?[0] {
                FRAME_VIDEO => {
                    if let Some(unit) = parts.add(&buf)
                        && phone.video.push(unit)
                    {
                        phone.ask_keyframe();
                    }
                }
                FRAME_JSON => {
                    let Some(o) = proto::parse(&buf) else { continue };
                    match text(&o, "t") {
                        "ping" => phone.send(&json!({"t": "pong", "ts": o["ts"], "fps": phone.video.take_fps()})),
                        "stream" => self.on_stream(phone, &o),
                        "bye" => return Ok(()),
                        _ => {}
                    }
                }
                _ => {}
            }
        }
    }

    fn on_stream(&self, phone: &Phone, o: &Value) {
        let int = |key: &str| o[key].as_i64().and_then(|v| i32::try_from(v).ok()).unwrap_or(0);
        let size = (int("w").max(0) as u32, int("h").max(0) as u32);
        let known = size.0 > 0 && size.1 > 0;
        // на паузе размер может быть ещё неизвестен, но телефон уже готов снимать
        let on = flag(o, "on") && (known || flag(o, "standby"));
        let was = {
            let mut s = phone.stream.lock().unwrap();
            if on && known {
                s.size = size;
                s.view.fps = int("fps").clamp(1, 120) as u32;
            }
            s.view.rotation = int("rot").rem_euclid(360) / 90 * 90;
            s.view.mirror = flag(o, "mirror");
            s.standby = flag(o, "standby");
            s.front = text(o, "cam") == "front";
            s.has_front = proto::list(o, "cams").iter().any(|c| c == "front");
            (s.has_torch, s.torch) = (flag(o, "hasTorch"), flag(o, "torch"));
            s.error = proto::trim(text(o, "err"), 160).filter(|_| !on);
            std::mem::replace(&mut s.on, on)
        };
        if on != was {
            phone.log(&match (on, known) {
                (false, _) => "трансляция на паузе".into(),
                (true, false) => "готов, камера включится, когда её откроют на компьютере".into(),
                (true, true) => {
                    let name = if text(o, "cam") == "front" { "фронтальная" } else { "основная" };
                    format!("камера {name}, {}×{}, {} к/с", size.0, size.1, int("fps"))
                }
            });
        }
        if let Some(why) = proto::trim(text(o, "err"), 160).filter(|_| !on) {
            phone.log(&format!("не снимает — {why}"));
        }
        self.choose(&self.state.lock().unwrap().phones);
    }

    /// Камерой остаётся прежний телефон, пока он снимает; иначе — первый, кто снимает.
    fn choose(&self, phones: &[Arc<Phone>]) {
        let on = |p: &&Arc<Phone>| p.stream.lock().unwrap().on;
        let current = phones.iter().filter(|p| p.active.load(SeqCst)).find(on).or_else(|| phones.iter().find(on));
        for p in phones {
            p.active.store(current.is_some_and(|c| Arc::ptr_eq(c, p)), SeqCst);
        }
        self.screen.set_starting(current.is_some());
        if current.is_none() {
            self.preview.lock().unwrap().picture = None;
            self.screen.idle();
        }
    }

    /// Телефон снимает, пока его камеру смотрят, и ещё немного после; без зрителей он не греется и не тратит батарею.
    fn watch(&self) {
        let mut wanted = Instant::now();
        loop {
            sleep(Duration::from_millis(250));
            let phones = {
                let mut st = self.state.lock().unwrap();
                if st.phones.is_empty() {
                    st.watching = false;
                    return;
                }
                st.phones.clone()
            };
            if self.preview.lock().unwrap().room.is_some() || self.screen.last_read().is_some_and(|d| d < Duration::from_millis(1500)) {
                wanted = Instant::now();
            }
            let demand = !self.settings.get().phone_standby || wanted.elapsed() < KEEP_ON;
            // никто ещё не сообщил о камере — не гасим её, иначе она включится, погаснет и включится снова
            let nobody = !phones.iter().any(|p| p.active.load(SeqCst));
            for p in phones {
                let on = demand && (nobody || p.active.load(SeqCst));
                if p.demand.swap(on, SeqCst) != on {
                    p.send(&json!({"t": "demand", "on": on}));
                }
            }
        }
    }

    fn decode(&self, phone: &Phone) {
        let size = || phone.stream.lock().unwrap().size;
        let show = |f: &Frame| {
            if phone.active.load(SeqCst) {
                let mut view = phone.stream.lock().unwrap().view;
                let mine = self.settings.get();
                view.rotation = (view.rotation + mine.rotation) % 360;
                view.mirror ^= mine.mirror;
                self.screen.show(f, view);
                self.draw_preview(f, view);
            }
        };
        phone.video.run(size, show, || phone.ask_keyframe(), |e| phone.log(e));
    }
}

impl Phone {
    fn log(&self, s: &str) {
        let session = &self.channel.session;
        session.server().log(&format!("{}: {s}", session.device()));
    }

    fn send(&self, o: &Value) {
        let _ = self.channel.write(&proto::json_frame(o)); // при ошибке канал закрывается сам
    }

    fn ask_keyframe(&self) {
        self.send(&json!({"t": "keyframe"}));
    }
}
