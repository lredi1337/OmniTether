//! Компьютер без мыши, звука и камеры: ввод записывается, а не выполняется, вместо звуковых устройств — тон 440 Гц и запись.

use std::{
    collections::VecDeque,
    io::Read,
    net::{Ipv4Addr, SocketAddr, TcpListener, UdpSocket},
    sync::{
        Arc, Mutex,
        atomic::{AtomicBool, Ordering::SeqCst},
    },
    thread,
    time::{Duration, Instant},
};

use omnitether::{
    cam::{CamModule, CamSettings, Frame, Screen, View},
    input::{Button, InputModule, Sink},
    link::{Approval, Channel, Host, Server, Session},
    settings::Settings,
    sound::{Audio, Guard, RATE, Sink as SoundSink, SoundModule, Source},
};

#[derive(Default)]
pub struct Record {
    pub x: i32,
    pub y: i32,
    pub held: i32,
    pub typed: Vec<u16>,
}

#[derive(Clone, Default)]
pub struct FakeSink(pub Arc<Mutex<Record>>);

impl Sink for FakeSink {
    fn move_by(&self, dx: i32, dy: i32) {
        let mut r = self.0.lock().unwrap();
        r.x += dx;
        r.y += dy;
    }
    fn wheel(&self, _: i32, _: i32) {}
    fn button(&self, _: Button, down: bool) {
        self.0.lock().unwrap().held += if down { 1 } else { -1 };
    }
    fn key(&self, _: u16, _: bool) {}
    fn unicode(&self, unit: u16) {
        self.0.lock().unwrap().typed.push(unit);
    }
}

/// Компьютер без звуковых устройств: играет тон 440 Гц и запоминает последние полсекунды микрофона.
#[derive(Clone, Default)]
pub struct FakeAudio(pub Arc<Mutex<Heard>>);

#[derive(Default)]
pub struct Heard {
    pub mic: VecDeque<f32>,
    pub captures: i32,
    pub outputs: i32,
}

/// Каждые 10 мс зовёт `f`, пока живо возвращённое значение.
struct Ticker(Arc<AtomicBool>, Option<thread::JoinHandle<()>>, Box<dyn Fn() + Send>);
impl Ticker {
    fn start(mut f: impl FnMut() + Send + 'static, ended: impl Fn() + Send + 'static) -> Guard {
        let stop = Arc::new(AtomicBool::new(false));
        let flag = stop.clone();
        let t = thread::spawn(move || {
            let mut next = Instant::now();
            while !flag.load(SeqCst) {
                f();
                next += Duration::from_millis(10);
                thread::sleep(next.saturating_duration_since(Instant::now()));
            }
        });
        Box::new(Self(stop, Some(t), Box::new(ended)))
    }
}
impl Drop for Ticker {
    fn drop(&mut self) {
        self.0.store(true, SeqCst);
        let _ = self.1.take().map(|t| t.join());
        (self.2)();
    }
}

impl Audio for FakeAudio {
    fn listen(&self, mut sink: SoundSink) -> Guard {
        self.0.lock().unwrap().captures += 1;
        let mut n = 0u64;
        let me = self.clone();
        let tone = move || {
            let pcm: Vec<f32> = (n..n + 480).flat_map(|i| [(i as f64 * 440.0 * std::f64::consts::TAU / RATE as f64).sin() as f32 * 0.5; 2]).collect();
            n += 480;
            sink(&pcm);
        };
        Ticker::start(tone, move || me.0.lock().unwrap().captures -= 1)
    }

    fn play(&self, mut source: Source, _: Box<dyn FnOnce(&str) + Send>) -> Result<(String, Guard), String> {
        self.0.lock().unwrap().outputs += 1;
        let (me, end) = (self.clone(), self.clone());
        let record = move || {
            let mut pcm = [0.0; 960];
            source(&mut pcm);
            let mut h = me.0.lock().unwrap();
            h.mic.extend(pcm.iter().step_by(2));
            let extra = h.mic.len().saturating_sub(RATE / 2);
            h.mic.drain(..extra);
        };
        Ok(("запись".into(), Ticker::start(record, move || end.0.lock().unwrap().outputs -= 1)))
    }
}

impl Heard {
    /// Частота последних полсекунды по переходам через ноль.
    pub fn freq(&self) -> usize {
        self.mic.iter().zip(self.mic.iter().skip(1)).filter(|(a, b)| **a < 0.0 && **b >= 0.0).count() * 2
    }
}

/// Виртуальная камера, которая запоминает последний кадр.
#[derive(Clone, Default)]
pub struct FakeScreen(pub Arc<Mutex<Seen>>);

#[derive(Default)]
pub struct Seen {
    pub frames: u32,
    pub size: (usize, usize),
    /// Яркость в середине левой и правой половин.
    pub luma: (u8, u8),
    pub view: View,
    pub idle: bool,
    pub starting: bool,
    pub watched: bool,
}

impl Screen for FakeScreen {
    fn show(&self, f: &Frame, view: View) {
        let mut s = self.0.lock().unwrap();
        let row = f.height / 2 * f.stride;
        s.frames += 1;
        s.size = (f.width, f.height);
        s.luma = (f.y[row + f.width / 4], f.y[row + f.width * 3 / 4]);
        s.view = view;
        s.idle = false;
    }
    fn idle(&self) {
        self.0.lock().unwrap().idle = true;
    }
    fn set_starting(&self, on: bool) {
        self.0.lock().unwrap().starting = on;
    }
    fn last_read(&self) -> Option<Duration> {
        self.0.lock().unwrap().watched.then_some(Duration::ZERO)
    }
}

/// Что ответит человек за компьютером и какие функции доступны.
pub struct Control {
    pub approval: Approval,
    /// Код сверки в последнем вопросе.
    pub code: String,
    /// Сколько раз спросили.
    pub windows: usize,
    pub cam: bool,
    pub echo: bool,
}

/// Сервер OmniTether с поддельными устройствами на свободном порту.
pub struct Pc {
    pub server: Arc<Server>,
    pub port: u16,
    pub input: Arc<InputModule>,
    pub sound: Arc<SoundModule>,
    pub cam: Arc<CamModule>,
    pub sink: FakeSink,
    pub audio: FakeAudio,
    pub screen: FakeScreen,
    pub control: Arc<Mutex<Control>>,
}

/// Порт, свободный и для TCP, и для UDP.
fn free_port() -> u16 {
    loop {
        let tcp = TcpListener::bind((Ipv4Addr::UNSPECIFIED, 0)).unwrap();
        let port = tcp.local_addr().unwrap().port();
        if UdpSocket::bind(SocketAddr::from((Ipv4Addr::UNSPECIFIED, port))).is_ok() {
            return port;
        }
    }
}

impl Pc {
    pub fn start() -> Self {
        let port = free_port();
        let (sink, audio, screen) = (FakeSink::default(), FakeAudio::default(), FakeScreen::default());
        let control = Arc::new(Mutex::new(Control { approval: Approval::Yes, code: String::new(), windows: 0, cam: true, echo: false }));
        let input = InputModule::new(sink.clone());
        let sound = SoundModule::new(audio.clone(), Default::default());
        let cam = CamModule::new(screen.clone(), CamSettings::default());
        let host = TestHost { cam: cam.clone(), input: input.clone(), sound: sound.clone(), control: control.clone() };
        let server = Server::new(Settings::in_memory("test-pc", "ТЕСТ", port), host);
        server.start().expect("порт занят");
        Self { server, port, input, sound, cam, sink, audio, screen, control }
    }

    pub fn control(&self, f: impl FnOnce(&mut Control)) {
        f(&mut self.control.lock().unwrap());
    }

    /// Работающая сессия, если она одна.
    pub fn session(&self) -> Option<Arc<Session>> {
        let mut all: Vec<_> = self.server.sessions().into_iter().filter(|s| s.is_ready()).collect();
        if all.len() == 1 { all.pop() } else { None }
    }
}

impl Drop for Pc {
    fn drop(&mut self) {
        self.server.stop();
    }
}

struct TestHost {
    cam: Arc<CamModule>,
    input: Arc<InputModule>,
    sound: Arc<SoundModule>,
    control: Arc<Mutex<Control>>,
}

/// Канал, который возвращает телефону всё, что получил.
fn echo(ch: Arc<Channel>) {
    let weak = Arc::downgrade(&ch);
    ch.on_received(move |d| {
        if let Some(ch) = weak.upgrade() {
            ch.send_datagram(d);
        }
    });
    thread::spawn(move || {
        let Some(mut r) = ch.reader() else { return };
        let mut buf = vec![0; 100_000];
        while let Ok(n @ 1..) = r.read(&mut buf) {
            let _ = ch.write(&buf[..n]);
        }
        ch.close();
    });
}

impl Host for TestHost {
    fn approve(&self, s: &Session) -> Approval {
        let answer = {
            let mut c = self.control.lock().unwrap();
            c.code = s.pair_code().into();
            c.windows += 1;
            c.approval
        };
        while answer == Approval::NoAnswer && !s.is_closed() {
            thread::sleep(Duration::from_millis(20));
        }
        answer
    }
    fn available(&self, channel: &str) -> bool {
        channel != "cam" || self.control.lock().unwrap().cam
    }
    fn opened(&self, ch: Arc<Channel>) {
        match ch.name {
            "input" => self.input.attach(ch),
            "cam" if self.control.lock().unwrap().echo => echo(ch),
            "cam" => self.cam.attach(ch),
            _ => self.sound.attach(ch),
        }
    }
    fn log(&self, text: &str) {
        eprintln!("{text}");
    }
}
