//! Управляющее соединение телефона: рукопожатие, сопряжение, состояние функций и просьбы включить или выключить их.

use std::{
    collections::{HashMap, HashSet},
    io::{self, Write},
    net::{Shutdown, SocketAddr, TcpStream},
    sync::{
        Arc, Mutex, OnceLock,
        atomic::{AtomicBool, AtomicU64, Ordering::SeqCst},
    },
    thread::sleep,
    time::{Duration, Instant},
};

use serde_json::{Value, json};

use super::{Approval, Server, spawn};
use crate::{
    crypto::{self, EcdhKey, FrameCipher, Key, LinkKeys, NONCE_LEN, PUB_LEN},
    proto::{self, CHANNELS, FRAME_JSON, FRAME_SEALED, b64, flag, from_b64, text},
    win,
};

struct Hello {
    device: String,
    id: String,
    version: String,
}

/// Что телефон сообщил о себе.
#[derive(Clone, Default)]
pub struct Phone {
    /// OmniTether на экране телефона: из фона Android не даёт включать камеру и микрофон.
    pub foreground: bool,
    /// На телефоне разрешено включать функции с компьютера.
    pub allow_remote: bool,
    /// Включённые функции: spk, mic, cam, mouse, kbd.
    pub on: HashSet<String>,
    pub hidden: HashSet<String>,
    pub battery: Option<u8>,
    pub rtt_ms: Option<i64>,
}

impl Phone {
    /// Включена ли функция компьютера (input — это мышь или клавиатура).
    pub fn is_on(&self, func: &str) -> bool {
        if func == "input" { self.on.contains("mouse") || self.on.contains("kbd") } else { self.on.contains(func) }
    }

    pub fn is_hidden(&self, func: &str) -> bool {
        if func == "input" { self.hidden.contains("mouse") && self.hidden.contains("kbd") } else { self.hidden.contains(func) }
    }
}

/// Просьба включить или выключить функцию: пояснение для «Главной» и когда его убрать.
struct Ask {
    on: bool,
    text: &'static str,
    until: Instant,
}

pub struct Session {
    pub(super) server: Arc<Server>,
    tcp: TcpStream,
    /// Больше — подключение начато позже.
    pub(super) number: u64,
    /// По нему телефон открывает каналы.
    pub(super) sid: String,
    pub remote: SocketAddr,
    pub connected: Instant,
    last_rx: Mutex<Instant>,
    hello: OnceLock<Hello>,
    /// Код сверки, одинаковый на телефоне и компьютере.
    pair_code: OnceLock<String>,
    chan_key: OnceLock<Key>,
    /// Пока None, кадры открытые.
    tx: Mutex<Option<FrameCipher>>,
    /// Уже использованные nc каналов.
    nonces: Mutex<HashSet<String>>,
    phone: Mutex<Phone>,
    asks: Mutex<HashMap<&'static str, Ask>>,
    ready: AtomicBool,
    was_ready: AtomicBool,
    pub(super) pending: AtomicBool,
    closed: AtomicBool,
}

impl Session {
    pub(super) fn new(server: Arc<Server>, tcp: TcpStream, remote: SocketAddr) -> Self {
        static COUNT: AtomicU64 = AtomicU64::new(0);
        Self {
            server,
            tcp,
            number: COUNT.fetch_add(1, SeqCst),
            sid: crypto::hex(&crypto::random::<16>()),
            remote,
            connected: Instant::now(),
            last_rx: Instant::now().into(),
            hello: OnceLock::new(),
            pair_code: OnceLock::new(),
            chan_key: OnceLock::new(),
            tx: None.into(),
            nonces: Default::default(),
            phone: Default::default(),
            asks: Default::default(),
            ready: false.into(),
            was_ready: false.into(),
            pending: false.into(),
            closed: false.into(),
        }
    }

    pub fn server(&self) -> &Arc<Server> {
        &self.server
    }

    pub fn device(&self) -> &str {
        self.hello.get().map_or("?", |h| &h.device)
    }

    pub fn device_id(&self) -> &str {
        self.hello.get().map_or("", |h| &h.id)
    }

    pub fn app_version(&self) -> &str {
        self.hello.get().map_or("", |h| &h.version)
    }

    pub fn pair_code(&self) -> &str {
        self.pair_code.get().map_or("", |c| c)
    }

    pub fn phone(&self) -> Phone {
        self.phone.lock().unwrap().clone()
    }

    /// Телефон проверен, каналы можно открывать.
    pub fn is_ready(&self) -> bool {
        self.ready.load(SeqCst)
    }

    pub fn is_closed(&self) -> bool {
        self.closed.load(SeqCst)
    }

    pub(super) fn was_ready(&self) -> bool {
        self.was_ready.load(SeqCst)
    }

    pub(super) fn is_keyed(&self) -> bool {
        self.chan_key.get().is_some()
    }

    pub(super) fn chan_key(&self) -> Option<&Key> {
        self.chan_key.get()
    }

    pub(super) fn silence(&self) -> Duration {
        self.last_rx.lock().unwrap().elapsed()
    }

    // ───────── чтение ─────────

    pub(super) fn run(self: &Arc<Self>, hello: &Value, raw: &[u8]) {
        let reason = match self.talk(hello, raw) {
            Ok(reason) => reason,
            Err(_) if self.is_closed() => "закрыто",
            Err(e) if e.kind() == io::ErrorKind::UnexpectedEof => "телефон отключился",
            Err(_) => "связь прервалась",
        };
        self.shutdown();
        self.server.remove_session(self, reason);
    }

    fn read<'a>(&self, buf: &'a mut Vec<u8>) -> io::Result<([u8; 3], &'a mut [u8])> {
        let head = proto::read_frame(&mut &self.tcp, buf)?;
        *self.last_rx.lock().unwrap() = Instant::now();
        Ok((head, buf))
    }

    fn refuse(&self, code: &str) -> io::Result<&'static str> {
        self.send(&json!({"t": "error", "code": code}));
        self.close_soon();
        Ok("отказ")
    }

    /// Весь разговор с телефоном; возвращает причину его конца.
    fn talk(self: &Arc<Self>, hello: &Value, raw: &[u8]) -> io::Result<&'static str> {
        let id = proto::trim(text(hello, "id"), 128).unwrap_or_default();
        let known = !id.is_empty();
        let _ = self.hello.set(Hello {
            device: proto::clean_name(text(hello, "device")).unwrap_or_else(|| self.remote.ip().to_string()),
            id,
            version: proto::trim(text(hello, "ver"), 32).unwrap_or_default(),
        });
        let commit = from_b64::<32>(text(hello, "commit")).filter(|_| known && hello["proto"] == proto::VERSION);
        let Some(commit) = commit else { return self.refuse("proto") };

        let s = &self.server.settings;
        let ecdh = EcdhKey::new();
        let challenge = json!({
            "t": "challenge", "proto": proto::VERSION, "id": s.server_id(),
            "ns": b64(&crypto::random::<NONCE_LEN>()), "epk": b64(&ecdh.public), "pair": s.pairing_key().is_some(),
        })
        .to_string();
        (&self.tcp).write_all(&proto::frame(FRAME_JSON, challenge.as_bytes()))?;

        let mut buf = vec![];
        let auth = loop {
            let (head, data) = self.read(&mut buf)?;
            if let Some(o) = proto::parse(data).filter(|o| head[0] == FRAME_JSON && text(o, "t") == "auth") {
                break o;
            }
        };
        let mode = text(&auth, "mode");
        let Some(keys) = self.check(&auth, mode, ecdh, &commit, raw, challenge.as_bytes()) else {
            self.server.log(&format!("{} ({}): не прошёл проверку ключа ({mode})", self.device(), self.remote.ip()));
            return self.refuse("auth");
        };
        let mut rx = FrameCipher::new(&keys.c2s);
        *self.tx.lock().unwrap() = Some(FrameCipher::new(&keys.s2c));
        let _ = self.chan_key.set(keys.chan);

        let how = match mode {
            "token" => Some("известное устройство"),
            "pair" => Some("сопряжение по QR-коду"),
            _ if !s.require_approval() => Some("подтверждение отключено"),
            _ => None,
        };
        match how {
            Some(how) => {
                if !self.enter(mode != "token", how) {
                    return self.refuse("replaced");
                }
            }
            None => {
                let _ = self.pair_code.set(keys.sas.clone());
                if !self.server.try_begin_pending(self) {
                    return self.refuse("denied");
                }
                self.send(&json!({"t": "pending"}));
                self.server.log(&format!("{} ({}) просит доступ, код {} — ждём подтверждения на ПК", self.device(), self.remote.ip(), keys.sas));
                // ждём ответа человека, а телефон тем временем продолжает слать ping
                let me = self.clone();
                spawn("OmniLink approval", move || me.ask())?;
            }
        }
        drop(keys);

        loop {
            let (head, data) = self.read(&mut buf)?;
            let opened = if head[0] == FRAME_SEALED { rx.open(&head, data) } else { None };
            let Some((kind, data)) = opened else { return Ok("кадр не прошёл проверку подлинности") };
            if let Some(o) = proto::parse(data).filter(|_| kind == FRAME_JSON)
                && !self.on_message(&o)
            {
                return Ok("до свидания");
            }
        }
    }

    /// Раскрытый ключ телефона и доказательство знания секрета. None — отказ.
    fn check(&self, o: &Value, mode: &str, ecdh: EcdhKey, commit: &Key, hello: &[u8], challenge: &[u8]) -> Option<LinkKeys> {
        let s = &self.server.settings;
        let psk = match mode {
            "token" => s.token_of(self.device_id())?,
            "pair" => s.pairing_key()?,
            "new" => String::new(),
            _ => return None,
        };
        let epk = from_b64::<PUB_LEN>(text(o, "epk"))?;
        let nc = from_b64::<NONCE_LEN>(text(o, "nc"))?;
        let proof = from_b64::<32>(text(o, "proof"))?;
        if !crypto::same(&crypto::commit(&epk, &nc), commit) {
            return None;
        }
        let keys = crypto::derive(&ecdh.agree(&epk)?, mode, &psk, &crypto::transcript(hello, challenge, &epk, &nc));
        // ключ из QR-кода сгорает при первом сопряжении
        (crypto::same(&keys.proof, &proof) && (mode != "pair" || s.consume_pairing(&psk))).then_some(keys)
    }

    /// Спросить человека за компьютером.
    fn ask(self: &Arc<Self>) {
        let mut answer = self.server.host.approve(self);
        if self.is_closed() && answer == Approval::No {
            answer = Approval::NoAnswer; // окно закрылось вместе со связью
        }
        self.server.end_pending(self, answer);
        if self.is_closed() {
            return;
        }
        let code = match answer {
            Approval::Yes if self.enter(true, "разрешено на ПК") => return,
            Approval::Yes => "replaced",
            Approval::No => {
                self.server.log(&format!("{}: доступ запрещён", self.device()));
                "denied"
            }
            Approval::NoAnswer => {
                self.server.log(&format!("{}: на запрос не ответили", self.device()));
                "denied"
            }
        };
        let _ = self.refuse(code);
    }

    /// Впустить телефон. false — он уже успел подключиться заново, а это вход с прежнего соединения.
    fn enter(&self, new_token: bool, how: &str) -> bool {
        let s = &self.server.settings;
        let _entry = self.server.entry.lock().unwrap();
        let twins = self.server.twins(self);
        if twins.iter().any(|x| x.number > self.number) {
            return false;
        }
        let mut welcome = json!({"t": "welcome", "proto": proto::VERSION, "name": s.name(), "id": s.server_id(), "sid": self.sid});
        if new_token {
            welcome["token"] = s.trust(self.device_id(), self.device()).into();
        } else {
            s.touch(self.device_id(), self.device());
        }
        // у телефона одна сессия: прежняя могла зависнуть после смены сети
        twins.iter().for_each(|x| x.kick("replaced"));
        {
            let mut tx = self.tx.lock().unwrap(); // никакая команда не уйдёт раньше welcome
            self.send_with(&mut tx, &welcome);
            if self.is_closed() {
                return true;
            }
            self.ready.store(true, SeqCst);
            self.was_ready.store(true, SeqCst);
        }
        self.server.log(&format!("Подключено: {} ({}), {how}", self.device(), self.remote.ip()));
        true
    }

    /// false — телефон попрощался.
    fn on_message(&self, o: &Value) -> bool {
        match text(o, "t") {
            "bye" => return false,
            "ping" => {
                let mut p = self.phone.lock().unwrap();
                p.rtt_ms = o["rtt"].as_i64().filter(|&x| x >= 0);
                if let Some(b) = o["bat"].as_u64().filter(|&b| b <= 100) {
                    p.battery = Some(b as u8);
                }
                drop(p);
                self.send(&json!({"t": "pong", "ts": o["ts"]}));
            }
            _ if !self.is_ready() => {}
            "state" => {
                let mut p = self.phone.lock().unwrap();
                p.foreground = flag(o, "fg");
                p.allow_remote = flag(o, "allow");
                p.on = proto::list(o, "on").into_iter().collect();
                p.hidden = proto::list(o, "hidden").into_iter().collect();
                self.asks.lock().unwrap().retain(|func, a| a.on != p.is_on(func));
            }
            "res" if !flag(o, "ok") => {
                let Some(func) = CHANNELS.into_iter().find(|c| *c == text(o, "fn")) else { return true };
                let why = match text(o, "why") {
                    "bg" => "откройте OmniTether на телефоне — в фоне Android не даёт включить",
                    "off" => "на телефоне запрещено включать функции с компьютера",
                    "hidden" => "функция скрыта в настройках телефона",
                    "perm" => "разрешите доступ на экране телефона",
                    _ => "телефон отказал",
                };
                self.set_ask(func, true, why, 12);
                self.server.log(&format!("{}: {why}", self.device()));
            }
            _ => {}
        }
        true
    }

    // ───────── просьбы телефону ─────────

    fn set_ask(&self, func: &'static str, on: bool, text: &'static str, secs: u64) {
        self.asks.lock().unwrap().insert(func, Ask { on, text, until: Instant::now() + Duration::from_secs(secs) });
    }

    /// Попросить телефон включить или выключить функцию (spk, mic, cam, input).
    pub fn request(self: &Arc<Self>, func: &str, on: bool) {
        let Some(func) = CHANNELS.into_iter().find(|c| *c == func).filter(|_| self.is_ready()) else { return };
        self.set_ask(func, on, if on { "просим телефон включить…" } else { "выключаем…" }, 6);
        self.send_later(json!({"t": "set", "fn": func, "on": on}));
    }

    /// Пояснение к последней просьбе по этой функции.
    pub fn ask_text(&self, func: &str) -> Option<&'static str> {
        self.asks.lock().unwrap().get(func).filter(|a| Instant::now() < a.until).map(|a| a.text)
    }

    /// Каждый nc годится один раз: перехваченный attach повторить нельзя.
    pub(super) fn take_nonce(&self, nc: &str) -> bool {
        let mut n = self.nonces.lock().unwrap();
        n.len() < 100_000 && n.insert(nc.into())
    }

    // ───────── отправка и закрытие ─────────

    pub(super) fn say_bye(&self) {
        self.send(&json!({"t": "bye"}));
        let _ = self.tcp.shutdown(Shutdown::Write);
    }

    pub(super) fn say_available(self: &Arc<Self>) {
        if self.is_ready() {
            self.send_later(json!({"t": "avail"}));
        }
    }

    /// Не задерживать вызывающего, если телефон перестал читать.
    fn send_later(self: &Arc<Self>, o: Value) {
        let me = self.clone();
        let _ = spawn("OmniLink send", move || me.send(&o));
    }

    fn send(&self, o: &Value) {
        self.send_with(&mut self.tx.lock().unwrap(), o);
    }

    fn send_with(&self, tx: &mut Option<FrameCipher>, o: &Value) {
        let f = match tx {
            Some(c) => c.seal(FRAME_JSON, o.to_string().as_bytes()),
            None => proto::json_frame(o),
        };
        if (&self.tcp).write_all(&f).is_err() {
            self.shutdown();
        }
    }

    /// Отключить телефон целиком: «Забыть» или новое подключение того же телефона.
    pub(super) fn kick(self: &Arc<Self>, code: &'static str) {
        self.ready.store(false, SeqCst);
        let me = self.clone();
        if spawn("OmniLink kick", move || drop(me.refuse(code))).is_err() {
            self.shutdown();
        }
    }

    /// Закрыть после отправки последнего кадра: иначе при непрочитанных данных уйдёт RST, и телефон не увидит причину.
    fn close_soon(&self) {
        let _ = self.tcp.shutdown(Shutdown::Write);
        sleep(Duration::from_millis(300));
        self.shutdown();
    }

    pub(super) fn shutdown(&self) {
        self.ready.store(false, SeqCst);
        if !self.closed.swap(true, SeqCst) {
            win::hang_up(&self.tcp);
        }
    }
}
