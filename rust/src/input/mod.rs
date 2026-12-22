//! Мышь и клавиатура с телефона (protocol/INPUT.md) поверх канала OmniLink.

mod inject;
mod keymap;

use std::{
    io,
    sync::{
        Arc, Mutex,
        atomic::{AtomicU64, Ordering::Relaxed},
    },
    thread,
    time::{Duration, Instant},
};

use serde_json::{Value, json};

pub use inject::{Button, Desktop, Input, Sink, WinInput};

use crate::{
    crypto,
    link::{Activity, Channel, SILENCE},
    proto::{self, FRAME_JSON, FRAME_PACKET, text},
};

const VERSION: i64 = 2;
const TYPE_MOVE: u8 = 1;
const TYPE_SCROLL: u8 = 2;
const MAX_TEXT: usize = 4096;

struct Phone {
    channel: Arc<Channel>,
    input: Input,
    udp_packets: AtomicU64,
    /// Когда телефон последний раз двигал мышь или нажимал клавиши.
    used: Mutex<Option<Instant>>,
}

/// Модуль «Мышь и клавиатура»: телефоны, которые сейчас управляют компьютером.
pub struct InputModule {
    desk: Arc<Desktop>,
    phones: Mutex<Vec<Arc<Phone>>>,
}

impl InputModule {
    pub fn new(sink: impl Sink) -> Arc<Self> {
        Arc::new(Self { desk: Desktop::new(sink), phones: Default::default() })
    }

    /// Сколько телефонов подключено.
    pub fn count(&self) -> usize {
        self.phones.lock().unwrap().len()
    }

    pub fn activity(&self) -> Vec<Activity> {
        let describe = |p: &Arc<Phone>| {
            let busy = p.used.lock().unwrap().is_some_and(|t| t.elapsed() < Duration::from_secs(3));
            let state = if busy { "управляет" } else { "подключены" };
            Activity { device_id: p.channel.session.device_id().into(), func: "input", on: true, state: state.into() }
        };
        self.phones.lock().unwrap().iter().map(describe).collect()
    }

    /// Принять канал проверенного телефона.
    pub fn attach(self: &Arc<Self>, channel: Arc<Channel>) {
        let phone = Arc::new(Phone { input: Input::new(self.desk.clone()), udp_packets: 0.into(), used: None.into(), channel });
        // слабая ссылка: канал хранит обработчик, а телефон — канал
        let weak = Arc::downgrade(&phone);
        phone.channel.on_received(move |d| {
            if let Some(p) = weak.upgrade()
                && p.motion(d)
            {
                p.udp_packets.fetch_add(1, Relaxed);
            }
        });
        self.phones.lock().unwrap().push(phone.clone());
        let me = self.clone();
        let started = thread::Builder::new().name("Input phone".into()).spawn({
            let phone = phone.clone();
            move || {
                let _ = phone.run();
                me.detach(&phone);
            }
        });
        if started.is_err() {
            self.detach(&phone);
        }
    }

    fn detach(&self, phone: &Arc<Phone>) {
        phone.input.close();
        phone.channel.close();
        self.phones.lock().unwrap().retain(|p| !Arc::ptr_eq(p, phone));
    }
}

impl Phone {
    fn run(&self) -> io::Result<()> {
        let session = &self.channel.session;
        let s = &session.server().settings;
        self.channel.set_read_timeout(SILENCE)?;
        self.send(&json!({
            "t": "welcome", "proto": VERSION, "name": s.name(), "id": s.server_id(),
            "session": u32::from_ne_bytes(crypto::random()) | 1, "udpPort": s.port(),
        }))?;
        let Some(mut r) = self.channel.reader() else { return Ok(()) };
        let mut buf = vec![];
        loop {
            let head = proto::read_frame(&mut r, &mut buf)?;
            match head[0] {
                FRAME_PACKET => {
                    self.motion(&buf);
                }
                FRAME_JSON => {
                    if let Some(o) = proto::parse(&buf)
                        && !self.on_message(&o)?
                    {
                        return Ok(());
                    }
                }
                _ => {}
            }
        }
    }

    fn send(&self, o: &Value) -> io::Result<()> {
        self.channel.write(&proto::json_frame(o))
    }

    /// Движение: `[type][f32 a][f32 b]`. Подлинность и повторы уже проверил канал.
    fn motion(&self, d: &[u8]) -> bool {
        let Ok([kind, a0, a1, a2, a3, b0, b1, b2, b3]) = <[u8; 9]>::try_from(d) else { return false };
        let (a, b) = (f32::from_be_bytes([a0, a1, a2, a3]), f32::from_be_bytes([b0, b1, b2, b3]));
        if !a.is_finite() || !b.is_finite() {
            return false;
        }
        self.touch();
        match kind {
            TYPE_MOVE => self.input.move_by(a, b),
            TYPE_SCROLL => self.input.scroll(a, b),
            _ => {}
        }
        true
    }

    fn touch(&self) {
        *self.used.lock().unwrap() = Some(Instant::now());
    }

    /// Ok(false) — разговор окончен.
    fn on_message(&self, o: &Value) -> io::Result<bool> {
        if text(o, "t") != "ping" {
            self.touch();
        }
        match text(o, "t") {
            "ping" => self.send(&json!({"t": "pong", "ts": o["ts"], "udp": self.udp_packets.load(Relaxed)}))?,
            "bye" => return Ok(false),
            "btn" => {
                let b = match text(o, "b") {
                    "right" => Button::Right,
                    "middle" => Button::Middle,
                    _ => Button::Left,
                };
                self.input.button(b, text(o, "a"));
            }
            "text" => {
                let s = text(o, "s");
                if s.encode_utf16().count() > MAX_TEXT {
                    self.send(&json!({"t": "error", "code": "text_limit", "msg": "Слишком длинный фрагмент текста. Обновите приложение на телефоне."}))?;
                    self.channel.shutdown_send();
                    return Ok(false);
                }
                self.input.text(s);
            }
            "key" => {
                if !self.input.key_press(text(o, "k"), &proto::list(o, "m")) {
                    let session = &self.channel.session;
                    session.server().log(&format!("{}: неизвестная клавиша «{}»", session.device(), text(o, "k")));
                }
            }
            "keydown" => self.input.key_hold(text(o, "k"), true),
            "keyup" => self.input.key_hold(text(o, "k"), false),
            "releaseAll" => self.input.release_all(),
            _ => {}
        }
        Ok(true)
    }
}
