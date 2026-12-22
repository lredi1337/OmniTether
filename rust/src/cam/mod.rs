//! Камера телефона как веб-камера компьютера (protocol/CAM.md) поверх каналов OmniLink.

mod decoder;
mod install;
mod output;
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
pub use install::install;
pub use output::SharedCamera;
pub use settings::CamSettings;

use crate::{
    crypto,
    link::{Channel, SILENCE},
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

pub struct CamModule {
    screen: Box<dyn Screen>,
    settings: CamSettings,
    state: Mutex<State>,
}

impl CamModule {
    pub fn new(screen: impl Screen, settings: CamSettings) -> Arc<Self> {
        Arc::new(Self { screen: Box::new(screen), settings, state: Default::default() })
    }

    /// Сколько каналов открыто.
    pub fn count(&self) -> usize {
        self.state.lock().unwrap().phones.len()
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
            s.view.rotation = (int("rot").rem_euclid(360) / 90 + self.settings.rotation.rem_euclid(360) / 90) % 4 * 90;
            s.view.mirror = flag(o, "mirror") ^ self.settings.mirror;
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
            if self.screen.last_read().is_some_and(|d| d < Duration::from_millis(1500)) {
                wanted = Instant::now();
            }
            let demand = !self.settings.phone_standby || wanted.elapsed() < KEEP_ON;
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
                let view = phone.stream.lock().unwrap().view;
                self.screen.show(f, view);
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
