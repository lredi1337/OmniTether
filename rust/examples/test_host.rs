//! Стенд для перекрёстной проверки: сервер на Rust, которым управляет самопроверка на C#
//! (`dotnet run --project pc\OmniTether.Tests -- --rust <путь к test_host.exe>`).
//! Команды приходят строками на stdin, на каждую — одна строка JSON в stdout. Ввод записывается, а не выполняется;
//! вместо звуковых устройств — тон 440 Гц и запись.

use std::{
    collections::VecDeque,
    io::{BufRead, Read},
    path::Path,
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
use serde_json::{Value, json};

#[derive(Default)]
struct Record {
    x: i32,
    y: i32,
    held: i32,
    typed: Vec<u16>,
}

#[derive(Clone, Default)]
struct FakeSink(Arc<Mutex<Record>>);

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
struct FakeAudio(Arc<Mutex<Heard>>);

#[derive(Default)]
struct Heard {
    mic: VecDeque<f32>,
    captures: i32,
    outputs: i32,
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
    fn freq(&self) -> usize {
        self.mic.iter().zip(self.mic.iter().skip(1)).filter(|(a, b)| **a < 0.0 && **b >= 0.0).count() * 2
    }
}

/// Виртуальная камера, которая запоминает последний кадр.
#[derive(Clone, Default)]
struct FakeScreen(Arc<Mutex<Seen>>);

#[derive(Default)]
struct Seen {
    frames: u32,
    size: (usize, usize),
    /// Яркость в середине левой и правой половин.
    luma: (u8, u8),
    view: View,
    idle: bool,
    starting: bool,
    watched: bool,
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

struct Control {
    approval: Approval,
    code: String,
    windows: usize,
    cam: bool,
    echo: bool,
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

fn main() {
    let port = std::env::args().nth(1).and_then(|a| a.parse().ok()).expect("порт первым параметром");
    let sink = FakeSink::default();
    let control = Arc::new(Mutex::new(Control { approval: Approval::Yes, code: String::new(), windows: 0, cam: true, echo: false }));
    let input = InputModule::new(sink.clone());
    let audio = FakeAudio::default();
    let sound = SoundModule::new(audio.clone(), Default::default());
    let screen = FakeScreen::default();
    let cam = CamModule::new(screen.clone(), CamSettings::default());
    let host = TestHost { cam: cam.clone(), input: input.clone(), sound: sound.clone(), control: control.clone() };
    let server = Server::new(Settings::in_memory("test-pc", "ТЕСТ", port), host);

    for line in std::io::stdin().lock().lines() {
        let line = line.expect("stdin");
        let (cmd, arg) = line.split_once(' ').unwrap_or((&line, ""));
        let mut result = json!({});
        match cmd {
            "start" => server.start().expect("порт занят"),
            "stop" => server.stop(),
            "approve" => {
                control.lock().unwrap().approval = match arg {
                    "yes" => Approval::Yes,
                    "no" => Approval::No,
                    _ => Approval::NoAnswer,
                }
            }
            "cam" => {
                let mut c = control.lock().unwrap();
                (c.cam, c.echo) = (arg != "off", arg == "echo");
            }
            "watch" => screen.0.lock().unwrap().watched = arg == "on",
            "video" => {
                let s = screen.0.lock().unwrap();
                result = json!({"phones": cam.count(), "frames": s.frames, "w": s.size.0, "h": s.size.1, "left": s.luma.0, "right": s.luma.1,
                    "rot": s.view.rotation, "mirror": s.view.mirror, "fps": s.view.fps, "idle": s.idle, "starting": s.starting});
            }
            "qr" => result["key"] = server.settings.begin_pairing(Duration::from_secs(60)).into(),
            "avail" => server.announce_available(),
            "request" => server.sessions().iter().for_each(|s| s.request(arg, true)),
            "state" => {
                let (r, c) = (sink.0.lock().unwrap(), control.lock().unwrap());
                let sessions: Vec<Value> = server
                    .sessions()
                    .iter()
                    .filter(|s| s.is_ready())
                    .map(|s| {
                        let p = s.phone();
                        json!({"id": s.device_id(), "fg": p.foreground, "input": p.is_on("input"), "mic": p.is_on("mic"), "camHidden": p.is_hidden("cam"), "ask": s.ask_text("mic")})
                    })
                    .collect();
                result = json!({"x": r.x, "y": r.y, "held": r.held, "typed": String::from_utf16_lossy(&r.typed), "inputs": input.count(),
                    "code": c.code, "windows": c.windows, "sessions": sessions});
            }
            "sound" => {
                let h = audio.0.lock().unwrap();
                let peak = h.mic.iter().fold(0f32, |m, v| m.max(v.abs()));
                result = json!({"phones": sound.count(), "captures": h.captures, "outputs": h.outputs, "freq": h.freq(), "peak": peak});
            }
            // взаимное чтение файла настроек: C# записал, Rust прочитал и дописал
            "settings" => {
                let s = Settings::load(Path::new(arg));
                result = json!({"token": s.token_of("cs"), "id": s.server_id(), "added": s.trust("rust", "Телефон 2")});
            }
            _ => panic!("неизвестная команда {cmd}"),
        }
        println!("{result}");
    }
}
