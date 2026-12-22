//! Динамик и микрофон (protocol/SOUND.md) поверх каналов OmniLink.

mod codec;
mod receiver;
mod settings;
mod wasapi;

use std::{
    collections::VecDeque,
    io,
    sync::{
        Arc, Condvar, Mutex,
        atomic::{AtomicBool, AtomicU32, Ordering::SeqCst},
    },
    thread,
    time::{Duration, Instant},
};

use serde_json::{Value, json};

pub use settings::{SoundOptions, SoundSettings};
pub use wasapi::{Device, WinAudio, devices};

use crate::{
    crypto,
    link::{Activity, Channel, SILENCE},
    proto::{self, FRAME_JSON, FRAME_PACKET, text},
};
use codec::Encoder;
use receiver::{Jitter, Receiver};

const VERSION: i64 = 1;
pub const RATE: usize = 48_000;
const CODEC_PCM: u8 = 0;
const CODEC_OPUS: u8 = 1;

const MAGIC: u8 = 0xA7;
const HEADER: usize = 16;
const TYPE_AUDIO: u8 = 1;
/// Кадров в очереди на отправку: больше — телефон не успевает, выбрасываем старое.
const MAX_QUEUE: usize = 256;

/// Звук работает, пока это значение живо.
pub type Guard = Box<dyn Send>;
/// Получает звук компьютера.
pub type Sink = Box<dyn FnMut(&[f32]) + Send>;
/// Заполняет буфер вывода.
pub type Source = Box<dyn FnMut(&mut [f32]) + Send>;

/// Звуковые устройства компьютера. Весь звук — 48 кГц, стерео, каналы чередуются.
pub trait Audio: Send + Sync + 'static {
    /// Слушать то, что играет компьютер. Сам переживает смену и отключение устройств.
    fn listen(&self, sink: Sink) -> Guard;
    /// Играть микрофон телефона. Возвращает имя устройства; `failed` — вывод пропал и не восстановился.
    fn play(&self, source: Source, failed: Box<dyn FnOnce(&str) + Send>) -> Result<(String, Guard), String>;
    /// В настройках выбрали другие устройства.
    fn refresh(&self) {}
}

/// Параметры потока из сообщения start.
#[derive(Clone)]
struct Params {
    speaker: bool,
    codec: u8,
    bitrate: i32,
    frame_ms: usize,
    channels: usize,
    tcp: bool,
}

impl Params {
    fn parse(o: &Value) -> Self {
        let int = |key: &str, default: i64| o[key].as_f64().map_or(default, |v| v as i64);
        Self {
            speaker: text(o, "mode") != "mic",
            codec: if text(o, "codec") == "pcm" { CODEC_PCM } else { CODEC_OPUS },
            bitrate: int("bitrate", 128_000).clamp(16_000, 510_000) as i32,
            frame_ms: match int("frameMs", 10) {
                n @ (5 | 20) => n as usize,
                _ => 10,
            },
            channels: if int("channels", 2) == 1 { 1 } else { 2 },
            tcp: text(o, "transport") == "tcp",
        }
    }

    fn frame_samples(&self) -> usize {
        RATE * self.frame_ms / 1000
    }

    fn started(&self) -> Value {
        json!({
            "t": "started", "mode": if self.speaker { "speaker" } else { "mic" }, "codec": if self.codec == CODEC_PCM { "pcm" } else { "opus" },
            "bitrate": self.bitrate, "frameMs": self.frame_ms, "channels": self.channels, "sampleRate": RATE,
            "transport": if self.tcp { "tcp" } else { "udp" },
        })
    }

    fn describe(&self) -> String {
        let codec = if self.codec == CODEC_PCM { "PCM".into() } else { format!("Opus {} кбит/с", self.bitrate / 1000) };
        let (layout, transport) = (if self.channels == 2 { "стерео" } else { "моно" }, if self.tcp { "TCP" } else { "UDP" });
        format!("{codec}, {} мс, {layout}, {transport}", self.frame_ms)
    }
}

/// Режет звук компьютера на кадры и кодирует их для одного телефона.
struct Sender {
    enc: Encoder,
    params: Params,
    session: u32,
    acc: Vec<f32>,
    packet: Vec<u8>,
    seq: u32,
    ts: u32,
    failed: bool,
}

impl Sender {
    fn new(params: Params, session: u32) -> opus::Result<Self> {
        Ok(Self { enc: Encoder::new(&params)?, params, session, acc: vec![], packet: vec![], seq: 0, ts: 0, failed: false })
    }

    /// `send` получает готовые пакеты. Ошибка кодека возвращается один раз за поток.
    fn push(&mut self, stereo: &[f32], mut send: impl FnMut(&[u8])) -> opus::Result<()> {
        let (ch, samples) = (self.params.channels, self.params.frame_samples());
        let mut result = Ok(());
        for frame in stereo.as_chunks::<2>().0 {
            if ch == 2 {
                self.acc.extend(frame);
            } else {
                self.acc.push((frame[0] + frame[1]) * 0.5);
            }
            if self.acc.len() < samples * ch {
                continue;
            }
            self.packet.clear();
            self.packet.extend([MAGIC, TYPE_AUDIO, self.params.codec, ch as u8]);
            for v in [self.session, self.seq, self.ts] {
                self.packet.extend(v.to_be_bytes());
            }
            let encoded = self.enc.encode(&self.acc, &mut self.packet);
            self.acc.clear();
            if let Err(e) = encoded {
                if !std::mem::replace(&mut self.failed, true) {
                    result = Err(e);
                }
                continue;
            }
            self.seq = self.seq.wrapping_add(1);
            self.ts = self.ts.wrapping_add(samples as u32);
            send(&self.packet);
        }
        result
    }
}

/// Канал «динамик» или «микрофон» одного телефона.
struct Phone {
    channel: Arc<Channel>,
    session: u32,
    out: Mutex<VecDeque<Vec<u8>>>,
    wake: Condvar,
    /// Поток запущен.
    on: AtomicBool,
    /// Куда класть звук микрофона.
    jitter: Mutex<Option<Arc<Mutex<Jitter>>>>,
}

struct Speaker {
    phone: Arc<Phone>,
    sender: Sender,
}

/// Работающий поток телефона.
enum Stream {
    Speaker,
    Mic { _playing: Guard },
}

/// Самый громкий сэмпл с прошлого вопроса.
#[derive(Clone, Default)]
struct Peak(Arc<AtomicU32>);
impl Peak {
    fn add(&self, pcm: &[f32]) {
        // у неотрицательных чисел порядок битов тот же, что у самих чисел
        self.0.fetch_max(pcm.iter().fold(0f32, |m, v| m.max(v.abs())).to_bits(), SeqCst);
    }
    fn take(&self) -> f32 {
        f32::from_bits(self.0.swap(0, SeqCst))
    }
}

/// Модуль «Звук».
pub struct SoundModule {
    audio: Box<dyn Audio>,
    settings: Arc<SoundSettings>,
    speakers: Arc<Mutex<Vec<Speaker>>>,
    /// Общий захват для всех динамиков. Блокируется раньше `speakers`.
    capture: Mutex<Option<Guard>>,
    phones: Mutex<Vec<Arc<Phone>>>,
    /// Громкость динамика и микрофона.
    peaks: [Peak; 2],
}

impl SoundModule {
    pub fn new(audio: impl Audio, settings: Arc<SoundSettings>) -> Arc<Self> {
        Arc::new(Self {
            audio: Box::new(audio),
            settings,
            speakers: Default::default(),
            capture: Default::default(),
            phones: Default::default(),
            peaks: Default::default(),
        })
    }

    /// Сколько каналов открыто.
    pub fn count(&self) -> usize {
        self.phones.lock().unwrap().len()
    }

    pub fn activity(&self) -> Vec<Activity> {
        let describe = |p: &Arc<Phone>| {
            let (session, func, on) = (&p.channel.session, p.channel.name, p.on.load(SeqCst));
            let ping = session.phone().rtt_ms.map(|ms| format!(" · {ms} мс")).unwrap_or_default();
            let state = match (on, func) {
                (false, _) => "включается…".into(),
                (true, "spk") => format!("звук ПК играет на телефоне{ping}"),
                (true, _) => format!("микрофон телефона передаёт на ПК{ping}"),
            };
            Activity { device_id: session.device_id().into(), func, on, state }
        };
        self.phones.lock().unwrap().iter().map(describe).collect()
    }

    /// Громкость динамика и микрофона с прошлого вопроса, от 0 до 1.
    pub fn take_peaks(&self) -> [f32; 2] {
        self.peaks.each_ref().map(Peak::take)
    }

    /// Применить новые настройки. `capture` — поменялось то, что слушаем: начать захват заново.
    pub fn settings_changed(&self, capture: bool) {
        self.audio.refresh();
        let mut running = self.capture.lock().unwrap();
        if capture && running.take().is_some() {
            *running = Some(self.listen());
        }
    }

    fn listen(&self) -> Guard {
        let (speakers, peak) = (self.speakers.clone(), self.peaks[0].clone());
        self.audio.listen(Box::new(move |pcm| {
            peak.add(pcm);
            speakers.lock().unwrap().iter_mut().for_each(|s| s.push(pcm));
        }))
    }

    /// Принять канал spk или mic проверенного телефона.
    pub fn attach(self: &Arc<Self>, channel: Arc<Channel>) {
        let session = u32::from_ne_bytes(crypto::random()) | 1;
        let phone = Arc::new(Phone { channel, session, out: Default::default(), wake: Condvar::new(), on: false.into(), jitter: Default::default() });
        // слабая ссылка: канал хранит обработчик, а телефон — канал
        let weak = Arc::downgrade(&phone);
        phone.channel.on_received(move |d| {
            if let Some(p) = weak.upgrade() {
                p.on_audio(d);
            }
        });
        self.phones.lock().unwrap().push(phone.clone());
        let (me, reader, writer) = (self.clone(), phone.clone(), phone.clone());
        let started = thread::Builder::new().name("Sound writer".into()).spawn(move || writer.write_loop()).and_then(|_| {
            thread::Builder::new().name("Sound phone".into()).spawn(move || {
                let mut stream = None;
                let _ = me.run(&reader, &mut stream);
                me.stop(&reader, stream);
                me.remove(&reader);
            })
        });
        if started.is_err() {
            self.remove(&phone);
        }
    }

    fn remove(&self, phone: &Arc<Phone>) {
        phone.close();
        self.phones.lock().unwrap().retain(|p| !Arc::ptr_eq(p, phone));
    }

    fn run(&self, phone: &Arc<Phone>, stream: &mut Option<Stream>) -> io::Result<()> {
        let s = &phone.channel.session.server().settings;
        phone.channel.set_read_timeout(SILENCE)?;
        phone.send(&json!({
            "t": "welcome", "proto": VERSION, "name": s.name(), "session": phone.session, "udpPort": s.port(), "server": s.server_id(),
        }));
        let Some(mut r) = phone.channel.reader() else { return Ok(()) };
        let mut buf = vec![];
        loop {
            match proto::read_frame(&mut r, &mut buf)?[0] {
                FRAME_PACKET => phone.on_audio(&buf),
                FRAME_JSON => {
                    let Some(o) = proto::parse(&buf) else { continue };
                    match text(&o, "t") {
                        "start" => {
                            self.stop(phone, stream.take());
                            let p = Params::parse(&o);
                            match self.start(phone, &p) {
                                Ok(s) => {
                                    *stream = Some(s);
                                    phone.on.store(true, SeqCst);
                                    phone.send(&p.started());
                                }
                                Err(e) => {
                                    phone.log(&format!("звук не запущен — {e}"));
                                    phone.send(&json!({"t": "error", "code": "start", "msg": e}));
                                }
                            }
                        }
                        "stop" => {
                            self.stop(phone, stream.take());
                            phone.send(&json!({"t": "stopped", "reason": "user"}));
                        }
                        "ping" => phone.send(&json!({"t": "pong", "ts": o["ts"]})),
                        "bye" => return Ok(()),
                        _ => {}
                    }
                }
                _ => {}
            }
        }
    }

    fn start(&self, phone: &Arc<Phone>, p: &Params) -> Result<Stream, String> {
        if p.speaker {
            let sender = Sender::new(p.clone(), phone.session).map_err(|e| e.to_string())?;
            phone.log(&format!("динамик, {}", p.describe()));
            let mut capture = self.capture.lock().unwrap();
            self.speakers.lock().unwrap().push(Speaker { phone: phone.clone(), sender });
            if capture.is_none() {
                *capture = Some(self.listen());
            }
            return Ok(Stream::Speaker);
        }
        let jitter = Arc::new(Mutex::new(Jitter::default()));
        let mut rx = Receiver::new(p, jitter.clone()).map_err(|e| e.to_string())?;
        let (settings, peak) = (self.settings.clone(), self.peaks[1].clone());
        let source = move |out: &mut [f32]| {
            let s = settings.get();
            rx.tune(s.mic_buffer_ms as usize, s.mic_gain_db);
            rx.read(out);
            peak.add(out);
        };
        let weak = Arc::downgrade(phone);
        let failed = move |e: &str| {
            if let Some(phone) = weak.upgrade() {
                phone.log(&format!("вывод микрофона пропал — {e}"));
                phone.send(&json!({"t": "error", "code": "start", "msg": e}));
            }
        };
        let (device, playing) = self.audio.play(Box::new(source), Box::new(failed))?;
        *phone.jitter.lock().unwrap() = Some(jitter);
        phone.log(&format!("микрофон → {device}, {}", p.describe()));
        Ok(Stream::Mic { _playing: playing })
    }

    fn stop(&self, phone: &Arc<Phone>, stream: Option<Stream>) {
        phone.on.store(false, SeqCst);
        match stream {
            Some(Stream::Speaker) => {
                let mut capture = self.capture.lock().unwrap();
                let left = {
                    let mut all = self.speakers.lock().unwrap();
                    all.retain(|s| !Arc::ptr_eq(&s.phone, phone));
                    all.len()
                };
                if left == 0 {
                    *capture = None; // дожидается потока захвата, поэтому speakers уже отпущен
                }
            }
            Some(Stream::Mic { .. }) => *phone.jitter.lock().unwrap() = None,
            None => {}
        }
    }
}

impl Speaker {
    fn push(&mut self, pcm: &[f32]) {
        let (phone, tcp) = (&self.phone, self.sender.params.tcp);
        let result = self.sender.push(pcm, |packet| {
            if tcp {
                phone.enqueue(proto::frame(FRAME_PACKET, packet));
            } else {
                phone.channel.send_datagram(packet);
            }
        });
        if let Err(e) = result {
            phone.log(&format!("звук не кодируется — {e}"));
        }
    }
}

impl Phone {
    fn log(&self, s: &str) {
        let session = &self.channel.session;
        session.server().log(&format!("{}: {s}", session.device()));
    }

    fn enqueue(&self, frame: Vec<u8>) {
        let mut q = self.out.lock().unwrap();
        if q.len() >= MAX_QUEUE {
            q.pop_front();
        }
        q.push_back(frame);
        self.wake.notify_one();
    }

    fn send(&self, o: &Value) {
        self.enqueue(proto::json_frame(o));
    }

    fn close(&self) {
        self.channel.close();
        self.wake.notify_one();
    }

    /// Пакет от телефона. Подлинность и повторы уже проверил канал.
    fn on_audio(&self, d: &[u8]) {
        let Some((head, payload)) = d.split_first_chunk::<HEADER>() else { return };
        let word = |i: usize| u32::from_be_bytes([head[i], head[i + 1], head[i + 2], head[i + 3]]);
        if head[0] == MAGIC && head[1] == TYPE_AUDIO && word(4) == self.session {
            let jitter = self.jitter.lock().unwrap().clone();
            if let Some(j) = jitter {
                j.lock().unwrap().put(word(8), payload);
            }
        }
    }

    /// Отправляет очередь и раз в секунду ping: по нему телефон видит, что связь жива.
    fn write_loop(&self) {
        let start = Instant::now();
        let mut ping = start + Duration::from_secs(1);
        while !self.channel.is_closed() {
            let next = {
                let left = ping.saturating_duration_since(Instant::now());
                let idle = |q: &mut VecDeque<_>| q.is_empty() && !self.channel.is_closed();
                self.wake.wait_timeout_while(self.out.lock().unwrap(), left, idle).unwrap().0.pop_front()
            };
            if let Some(f) = next
                && self.channel.write(&f).is_err()
            {
                return;
            }
            if Instant::now() >= ping {
                ping = Instant::now() + Duration::from_secs(1);
                self.send(&json!({"t": "ping", "ts": start.elapsed().as_millis() as u64}));
            }
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    fn params(codec: &str, channels: usize) -> Params {
        Params::parse(&json!({"mode": "mic", "codec": codec, "channels": channels, "frameMs": 10, "bitrate": 96000}))
    }

    fn tone(n: usize, from: usize) -> Vec<f32> {
        (from..from + n).flat_map(|i| [(i as f32 * 440.0 * std::f32::consts::TAU / RATE as f32).sin() * 0.5; 2]).collect()
    }

    /// Частота по переходам через ноль и пик левого канала.
    fn measure(pcm: &[f32]) -> (f32, f32) {
        let left: Vec<f32> = pcm.iter().step_by(2).copied().collect();
        let ups = left.windows(2).filter(|w| w[0] < 0.0 && w[1] >= 0.0).count();
        (ups as f32 * RATE as f32 / left.len() as f32, left.iter().fold(0.0, |m, v| v.abs().max(m)))
    }

    /// Прогнать тон через отправку и приём; `lose` — какие пакеты потерять.
    fn round_trip(codec: &str, channels: usize, lose: impl Fn(u32) -> bool) -> Vec<f32> {
        let p = params(codec, channels);
        let mut tx = Sender::new(p.clone(), 7).unwrap();
        let jitter = Arc::new(Mutex::new(Jitter::default()));
        let mut rx = Receiver::new(&p, jitter.clone()).unwrap();
        rx.tune(40, 0.0);
        let mut heard = vec![];
        for i in 0..300 {
            tx.push(&tone(480, i * 480), |d| {
                let seq = u32::from_be_bytes(d[8..12].try_into().unwrap());
                if !lose(seq) {
                    jitter.lock().unwrap().put(seq, &d[HEADER..]);
                }
            })
            .unwrap();
            let mut out = [1.0; 960];
            rx.read(&mut out);
            heard.extend(out);
        }
        heard
    }

    #[test]
    fn tone_survives() {
        for codec in ["opus", "pcm"] {
            for channels in [1, 2] {
                let heard = round_trip(codec, channels, |_| false);
                assert!(heard[..960].iter().all(|v| *v == 0.0), "сначала копится буфер");
                let (freq, peak) = measure(&heard[96_000..]);
                assert!((freq - 440.0).abs() < 5.0 && (0.45..0.55).contains(&peak), "{codec} {channels}: {freq} Гц, пик {peak}");
            }
        }
    }

    #[test]
    fn losses_are_smooth() {
        for codec in ["opus", "pcm"] {
            let heard = round_trip(codec, 2, |seq| seq % 25 == 24);
            let left: Vec<f32> = heard[96_000..].iter().step_by(2).copied().collect();
            let jump = left.windows(2).fold(0f32, |m, w| m.max((w[1] - w[0]).abs()));
            assert!(jump < 0.1, "{codec}: щелчок {jump}"); // у самого тона не больше 0,03
        }
    }

    #[test]
    fn long_backlog_is_dropped() {
        let p = params("pcm", 1);
        let jitter = Arc::new(Mutex::new(Jitter::default()));
        let mut rx = Receiver::new(&p, jitter.clone()).unwrap();
        rx.tune(40, 0.0);
        // кадр k несёт постоянный уровень k: видно, какой кадр играет; номера переходят через ноль
        for k in 0..100u32 {
            jitter.lock().unwrap().put(k.wrapping_sub(50), &(k as i16 * 100).to_le_bytes().repeat(480));
        }
        let mut out = [0.0; 960];
        rx.read(&mut out);
        let playing = (out[958] * 32768.0 / 100.0).round() as i32;
        assert!((94..=97).contains(&playing), "начинаем с целевой задержки, а не с начала: {playing}");
    }

    #[test]
    fn jitter_reorders_and_restarts() {
        let p = params("pcm", 1);
        let jitter = Arc::new(Mutex::new(Jitter::default()));
        let mut rx = Receiver::new(&p, jitter.clone()).unwrap();
        rx.tune(20, 0.0);
        let put = |seq: u32, v: i16| jitter.lock().unwrap().put(seq, &v.to_le_bytes().repeat(480));
        let mut level = || {
            let mut out = [0.0; 960];
            rx.read(&mut out);
            (out[600] * 32768.0).round() as i16
        };
        put(5000, 1000);
        put(5002, 3000);
        put(5001, 2000);
        put(5001, 9); // повтор
        assert_eq!([level(), level()], [1000, 2000]);
        put(4999, 7); // опоздал
        put(5003, 4000);
        jitter.lock().unwrap().put(5004, &[0; 5000]); // слишком большой
        assert_eq!(level(), 3000);
        (1..4).for_each(|seq| put(seq, 500)); // отправитель начал заново
        level();
        assert_eq!(level(), 500);
    }

    #[test]
    fn garbage_is_harmless() {
        let p = params("opus", 2);
        let jitter = Arc::new(Mutex::new(Jitter::default()));
        let mut rx = Receiver::new(&p, jitter.clone()).unwrap();
        rx.tune(10, 0.0);
        for seq in 0..400 {
            let junk = crypto::random::<64>();
            jitter.lock().unwrap().put(seq, &junk[..seq as usize % 65]);
            let mut out = [0.0; 960];
            rx.read(&mut out);
            assert!(out.iter().all(|v| v.is_finite() && v.abs() <= 1.0));
        }
    }
}
