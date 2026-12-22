//! Единственный порт OmniTether: TCP (управление и каналы функций), UDP (датаграммы каналов и обнаружение).

mod channel;
mod session;

use std::{
    collections::HashMap,
    io::{self, Read, Write},
    net::{IpAddr, Ipv4Addr, Shutdown, SocketAddr, TcpListener, TcpStream, UdpSocket},
    os::windows::io::AsRawSocket,
    sync::{
        Arc, Mutex,
        atomic::{AtomicBool, Ordering::SeqCst},
        mpsc,
    },
    thread::{self, JoinHandle, sleep},
    time::{Duration, Instant},
};

use serde_json::{Value, json};
use socket2::{Domain, SockRef, Socket, Type};
use windows_sys::Win32::{
    Networking::WinSock::{SO_EXCLUSIVEADDRUSE, SOCKET, SOL_SOCKET, WSAIoctl, setsockopt},
    System::Threading::{GetCurrentThread, SetThreadPriority, THREAD_PRIORITY_ABOVE_NORMAL},
};

pub use channel::{Channel, ChannelReader};
pub use session::Session;

use crate::{
    crypto,
    proto::{self, CHANNELS, DISCOVER_REQUEST, FRAME_JSON, from_b64, text},
    settings::Settings,
};

const MAX_SESSIONS: usize = 16;
const MAX_OPENING: usize = 32;
const MAX_OPENING_PER_IP: usize = 8;
const MAX_UNAUTH_PER_IP: usize = 2;
const MAX_PENDING: usize = 3;
const MAX_ABORTED_PER_MINUTE: usize = 3;
const MAX_UNFINISHED_PER_MINUTE: usize = 30;

const WRITE_TIMEOUT: Duration = Duration::from_secs(3);
/// Тишина дольше этой — связь потеряна: телефон шлёт ping раз в секунду.
pub const SILENCE: Duration = Duration::from_secs(6);

/// Ответ на вопрос «пустить новый телефон?».
#[derive(Clone, Copy, PartialEq, Eq)]
pub enum Approval {
    Yes,
    No,
    /// Человек не ответил: вышло время или телефон отменил сам.
    NoAnswer,
}

/// Программа вокруг сервера: окна, журнал и модули функций.
pub trait Host: Send + Sync + 'static {
    /// Вызывается в отдельном потоке и может ждать; если `s.is_closed()`, ответ уже не нужен.
    fn approve(&self, s: &Session) -> Approval;
    /// Работает ли функция на компьютере.
    fn available(&self, channel: &str) -> bool;
    /// Принять открытый канал. Не должен задерживать вызывающего.
    fn opened(&self, ch: Arc<Channel>);
    fn log(&self, text: &str);
}

/// Открытый канал функции: что показать на компьютере.
#[derive(Clone, Debug, PartialEq)]
pub struct Activity {
    pub device_id: String,
    /// spk, mic, cam или input.
    pub func: &'static str,
    pub on: bool,
    pub state: String,
}

type Times = HashMap<IpAddr, Vec<Instant>>;

#[derive(Default)]
struct State {
    sessions: Vec<Arc<Session>>,
    channels: HashMap<u32, Arc<Channel>>,
    /// Соединения, которые ещё не представились.
    opening: HashMap<IpAddr, usize>,
    denied_until: HashMap<IpAddr, Instant>,
    /// Когда с адреса бросили сверку кода и рукопожатие.
    aborted: Times,
    unfinished: Times,
}

/// Потоки одного запуска сервера.
struct Run {
    stop: Arc<AtomicBool>,
    addr: SocketAddr,
    udp: Arc<UdpSocket>,
    /// Закрывается при остановке и будит сторожа.
    _watchdog: mpsc::Sender<()>,
    threads: Vec<JoinHandle<()>>,
}

pub struct Server {
    pub settings: Settings,
    host: Box<dyn Host>,
    state: Mutex<State>,
    run: Mutex<Option<Run>>,
    /// Вход телефона: проверка «нет ли подключения новее» и сам вход неделимы.
    entry: Mutex<()>,
}

fn spawn(name: &str, f: impl FnOnce() + Send + 'static) -> io::Result<JoinHandle<()>> {
    thread::Builder::new().name(name.into()).spawn(f)
}

/// События адреса за последнюю минуту.
fn recent(times: &mut Times, ip: IpAddr) -> &mut Vec<Instant> {
    times.retain(|_, v| {
        v.retain(|t| t.elapsed() < Duration::from_secs(60));
        !v.is_empty()
    });
    times.entry(ip).or_default()
}

fn bind(ty: Type, addr: SocketAddr) -> io::Result<Socket> {
    let s = Socket::new(Domain::IPV4, ty, None)?;
    let on = 1i32;
    // порт не должна перехватить другая программа с SO_REUSEADDR
    // SAFETY: сокет открыт, указатель и длина описывают одно значение i32
    let r = unsafe { setsockopt(s.as_raw_socket() as SOCKET, SOL_SOCKET, SO_EXCLUSIVEADDRUSE, (&raw const on).cast(), 4) };
    if r != 0 {
        return Err(io::Error::last_os_error());
    }
    s.bind(&addr.into())?;
    Ok(s)
}

fn open_udp(addr: SocketAddr) -> io::Result<UdpSocket> {
    let s = bind(Type::DGRAM, addr)?;
    s.set_recv_buffer_size(1 << 20)?;
    s.set_send_buffer_size(1 << 20)?;
    const SIO_UDP_CONNRESET: u32 = 0x9800_000C; // ICMP «порт недоступен» — не ошибка чтения
    let (off, mut returned) = (0u32, 0u32);
    // SAFETY: сокет открыт, входной буфер — четыре байта, остальные указатели разрешено не задавать
    unsafe {
        WSAIoctl(
            s.as_raw_socket() as SOCKET,
            SIO_UDP_CONNRESET,
            (&raw const off).cast(),
            4,
            std::ptr::null_mut(),
            0,
            &mut returned,
            std::ptr::null_mut(),
            None,
        );
    }
    Ok(s.into())
}

/// Чтение с общим сроком на всё сообщение: по байту в секунду соединение не удержать.
struct Deadline<'a>(&'a TcpStream, Instant);
impl Read for Deadline<'_> {
    fn read(&mut self, buf: &mut [u8]) -> io::Result<usize> {
        let left = self.1.saturating_duration_since(Instant::now());
        if left.is_zero() {
            return Err(io::ErrorKind::TimedOut.into());
        }
        self.0.set_read_timeout(Some(left))?;
        self.0.read(buf)
    }
}

/// Место среди ещё не представившихся соединений.
struct Opening {
    server: Arc<Server>,
    ip: IpAddr,
}
impl Drop for Opening {
    fn drop(&mut self) {
        let mut st = self.server.state.lock().unwrap();
        if let Some(n) = st.opening.get_mut(&self.ip) {
            *n -= 1;
            if *n == 0 {
                st.opening.remove(&self.ip);
            }
        }
    }
}

/// Отправить последний кадр и дать телефону его прочитать.
fn farewell(tcp: &TcpStream, o: &Value) -> io::Result<()> {
    let mut w = tcp;
    w.write_all(&proto::json_frame(o))?;
    tcp.shutdown(Shutdown::Write)?;
    sleep(Duration::from_millis(200));
    Ok(())
}

impl Server {
    pub fn new(settings: Settings, host: impl Host) -> Arc<Self> {
        Arc::new(Self { settings, host: Box::new(host), state: Default::default(), run: Default::default(), entry: Default::default() })
    }

    pub fn log(&self, s: &str) {
        self.host.log(s);
    }

    pub fn sessions(&self) -> Vec<Arc<Session>> {
        self.state.lock().unwrap().sessions.clone()
    }

    // ───────── запуск ─────────

    pub fn start(self: &Arc<Self>) -> io::Result<()> {
        let mut run = self.run.lock().unwrap();
        if run.is_some() {
            return Ok(());
        }
        let port = self.settings.port();
        let addr = SocketAddr::from((Ipv4Addr::UNSPECIFIED, port));
        let tcp = bind(Type::STREAM, addr)?;
        tcp.listen(128)?;
        let udp = Arc::new(open_udp(addr)?);
        let stop = Arc::new(AtomicBool::new(false));
        let (watchdog, ticks) = mpsc::channel();
        let mut r = Run { stop: stop.clone(), addr: SocketAddr::from((Ipv4Addr::LOCALHOST, port)), udp: udp.clone(), _watchdog: watchdog, threads: vec![] };
        let (a, b, c, stop2) = (self.clone(), self.clone(), self.clone(), stop.clone());
        r.threads.push(spawn("OmniLink TCP", move || a.accept_loop(&tcp.into(), &stop))?);
        r.threads.push(spawn("OmniLink UDP", move || b.udp_loop(&udp, &stop2))?);
        r.threads.push(spawn("OmniLink watchdog", move || {
            while ticks.recv_timeout(Duration::from_secs(1)) == Err(mpsc::RecvTimeoutError::Timeout) {
                c.watchdog();
            }
        })?);
        *run = Some(r);
        self.log(&format!("Сервер запущен: порт {port} (TCP и UDP)"));
        Ok(())
    }

    pub fn is_running(&self) -> bool {
        self.run.lock().unwrap().is_some()
    }

    pub fn stop(&self) {
        let Some(run) = self.run.lock().unwrap().take() else { return };
        run.stop.store(true, SeqCst);
        // телефон увидит «OmniTether на компьютере остановлен», а не просто обрыв
        let ready: Vec<_> = self.sessions().into_iter().filter(|s| s.is_ready()).collect();
        ready.iter().for_each(|s| s.say_bye());
        if !ready.is_empty() {
            sleep(Duration::from_millis(120));
        }
        let st = std::mem::take(&mut *self.state.lock().unwrap());
        st.sessions.iter().for_each(|s| s.shutdown());
        st.channels.values().for_each(|c| c.close());
        // разбудить ожидающие потоки, чтобы они увидели остановку и освободили порт
        let woken = TcpStream::connect_timeout(&run.addr, Duration::from_secs(1)).is_ok() && run.udp.send_to(&[], run.addr).is_ok();
        drop(run.udp);
        drop(run._watchdog);
        if woken {
            for t in run.threads {
                let _ = t.join();
            }
        }
        self.log("Сервер остановлен");
    }

    // ───────── TCP ─────────

    fn accept_loop(self: &Arc<Self>, listener: &TcpListener, stop: &Arc<AtomicBool>) {
        loop {
            let conn = listener.accept();
            if stop.load(SeqCst) {
                return;
            }
            let Ok((tcp, from)) = conn else {
                sleep(Duration::from_millis(10)); // клиент оборвал связь раньше, чем мы её приняли
                continue;
            };
            let ip = from.ip();
            let place = {
                let mut st = self.state.lock().unwrap();
                // не представившиеся соединения не занимают все места
                if st.opening.values().sum::<usize>() >= MAX_OPENING || st.opening.get(&ip).is_some_and(|&n| n >= MAX_OPENING_PER_IP) {
                    continue;
                }
                *st.opening.entry(ip).or_default() += 1;
                Opening { server: self.clone(), ip }
            };
            let (me, stop) = (self.clone(), stop.clone());
            // чужой клиент, обрыв или мусор вместо JSON — просто закрываем
            let _ = spawn("OmniLink phone", move || drop(me.greet(tcp, from, place, &stop)));
        }
    }

    /// Первый кадр решает, что это за соединение: управление, канал или вопрос «кто ты».
    fn greet(self: &Arc<Self>, tcp: TcpStream, from: SocketAddr, place: Opening, stop: &AtomicBool) -> io::Result<()> {
        tcp.set_nodelay(true)?;
        tcp.set_write_timeout(Some(WRITE_TIMEOUT))?;
        let mut r = Deadline(&tcp, Instant::now() + Duration::from_secs(5));
        let mut head = [0; 3];
        r.read_exact(&mut head)?;
        let len = u16::from_be_bytes([head[1], head[2]]).into();
        if head[0] != FRAME_JSON || len > 4096 {
            return Ok(());
        }
        let mut raw = vec![0; len];
        r.read_exact(&mut raw)?;
        tcp.set_read_timeout(None)?;
        let Some(o) = proto::parse(&raw) else { return Ok(()) };
        match text(&o, "t") {
            "who" => farewell(&tcp, &self.announce()),
            "attach" => self.attach(tcp, from, &o, stop),
            "hello" => {
                let Some(s) = self.add_session(tcp, from, stop) else { return Ok(()) };
                drop(place);
                s.run(&o, &raw);
                if !s.is_keyed() {
                    recent(&mut self.state.lock().unwrap().unfinished, from.ip()).push(Instant::now());
                }
                Ok(())
            }
            _ => Ok(()),
        }
    }

    fn add_session(self: &Arc<Self>, tcp: TcpStream, from: SocketAddr, stop: &AtomicBool) -> Option<Arc<Session>> {
        let ip = from.ip();
        let mut st = self.state.lock().unwrap();
        // иначе код сверки можно незаметно подбирать, бросая попытку за попыткой
        let tries = recent(&mut st.unfinished, ip);
        if tries.len() >= MAX_UNFINISHED_PER_MINUTE {
            if tries.len() == MAX_UNFINISHED_PER_MINUTE {
                tries.push(Instant::now());
                drop(st);
                self.log(&format!("{ip}: слишком много незавершённых подключений, пауза до минуты"));
            }
            return None;
        }
        let unauth = st.sessions.iter().filter(|s| !s.is_ready() && s.remote.ip() == ip).count();
        if stop.load(SeqCst) || st.sessions.len() >= MAX_SESSIONS || unauth >= MAX_UNAUTH_PER_IP {
            return None;
        }
        let s = Arc::new(Session::new(self.clone(), tcp, from));
        st.sessions.push(s.clone());
        Some(s)
    }

    fn attach(self: &Arc<Self>, tcp: TcpStream, from: SocketAddr, o: &Value, stop: &AtomicBool) -> io::Result<()> {
        let (sid, name, nc_text) = (text(o, "sid"), text(o, "ch"), text(o, "nc"));
        let session = self.sessions().into_iter().find(|s| s.is_ready() && s.sid == sid);
        let checked = session.and_then(|s| {
            let nc = from_b64::<{ crypto::CHANNEL_NONCE_LEN }>(nc_text)?;
            let mac = from_b64::<32>(text(o, "mac"))?;
            let key = *s.chan_key()?;
            let name = CHANNELS.into_iter().find(|c| *c == name)?;
            let ok = crypto::same(&crypto::mac(&key, &["attach", sid, name, nc_text]), &mac) && s.take_nonce(nc_text);
            ok.then_some((s, key, name, nc))
        });
        let Some((s, key, name, nc)) = checked else {
            return farewell(&tcp, &json!({"t": "error", "code": "session"}));
        };
        let module = if matches!(name, "spk" | "mic") { "sound" } else { name };
        if !self.settings.is_enabled(module) || !self.host.available(name) {
            return farewell(&tcp, &json!({"t": "error", "code": "off"}));
        }

        let ns = crypto::random::<{ crypto::CHANNEL_NONCE_LEN }>();
        let ns_text = proto::b64(&ns);
        let keys = crypto::derive_channel(&key, name, &nc, &ns);
        if name == "cam" {
            SockRef::from(&tcp).set_recv_buffer_size(1 << 20)?;
        }
        let (ch, old) = {
            let mut st = self.state.lock().unwrap();
            if stop.load(SeqCst) || !s.is_ready() {
                return Ok(());
            }
            let cid = loop {
                let cid = u32::from_ne_bytes(crypto::random());
                if cid != 0 && !st.channels.contains_key(&cid) {
                    break cid;
                }
            };
            let old = st.channels.values().find(|c| c.name == name && Arc::ptr_eq(&c.session, &s)).cloned();
            let ch = Arc::new(Channel::new(s.clone(), tcp, from, name, cid, &keys));
            st.channels.insert(cid, ch.clone());
            (ch, old)
        };
        if let Some(old) = old {
            old.close(); // телефон переоткрыл канал — прежнее соединение уже мёртвое
        }
        let mac = crypto::mac(&key, &["attached", sid, name, nc_text, &ns_text, &ch.cid.to_string()]);
        let reply = json!({"t": "attached", "cid": ch.cid, "ns": ns_text, "mac": proto::b64(&mac)});
        if let Err(e) = ch.write_plain(&proto::json_frame(&reply)) {
            ch.close();
            return Err(e);
        }
        self.host.opened(ch);
        Ok(())
    }

    // ───────── UDP ─────────

    fn udp_loop(&self, udp: &UdpSocket, stop: &AtomicBool) {
        // SAFETY: псевдодескриптор текущего потока всегда действителен
        unsafe { SetThreadPriority(GetCurrentThread(), THREAD_PRIORITY_ABOVE_NORMAL) };
        let mut buf = vec![0; 65536];
        loop {
            let got = udp.recv_from(&mut buf);
            if stop.load(SeqCst) {
                return;
            }
            let Ok((n, from)) = got else {
                sleep(Duration::from_millis(10));
                continue;
            };
            let d = &mut buf[..n];
            if let Some(cid) = crypto::datagram_cid(d) {
                let ch = self.state.lock().unwrap().channels.get(&cid).cloned();
                if let Some(ch) = ch {
                    ch.on_datagram(d, from);
                }
            } else if n < 64 && d.starts_with(DISCOVER_REQUEST) {
                let _ = udp.send_to(self.announce().to_string().as_bytes(), from);
            }
        }
    }

    fn send_udp(&self, d: &[u8], to: SocketAddr) {
        let udp = self.run.lock().unwrap().as_ref().map(|r| r.udp.clone());
        if let Some(udp) = udp {
            let _ = udp.send_to(d, to);
        }
    }

    fn announce(&self) -> Value {
        let s = &self.settings;
        json!({"t": "server", "proto": proto::VERSION, "name": s.name(), "id": s.server_id(), "port": s.port()})
    }

    // ───────── сессии ─────────

    fn watchdog(&self) {
        for s in self.sessions() {
            if s.silence() > SILENCE || (!s.is_keyed() && s.connected.elapsed() > Duration::from_secs(10)) {
                s.shutdown();
            }
        }
    }

    fn remove_session(&self, s: &Arc<Session>, reason: &str) {
        let (removed, channels) = {
            let mut st = self.state.lock().unwrap();
            let before = st.sessions.len();
            st.sessions.retain(|x| !Arc::ptr_eq(x, s));
            let ch: Vec<_> = st.channels.values().filter(|c| Arc::ptr_eq(&c.session, s)).cloned().collect();
            (st.sessions.len() < before, ch)
        };
        channels.iter().for_each(|c| c.close());
        if removed && s.was_ready() {
            self.log(&format!("Отключено: {} ({reason})", s.device()));
        }
    }

    fn remove_channel(&self, cid: u32) {
        self.state.lock().unwrap().channels.remove(&cid);
    }

    /// Другие действующие подключения того же телефона.
    fn twins(&self, s: &Session) -> Vec<Arc<Session>> {
        self.sessions().into_iter().filter(|x| x.is_ready() && x.device_id() == s.device_id() && x.number != s.number).collect()
    }

    /// Функцию выключили на компьютере.
    pub fn close_channels(&self, names: &[&str]) {
        let channels: Vec<_> = self.state.lock().unwrap().channels.values().filter(|c| names.contains(&c.name)).cloned().collect();
        channels.iter().for_each(|c| c.close());
    }

    /// Сказать телефонам, что на компьютере включили функцию: пусть откроют её канал заново.
    pub fn announce_available(&self) {
        self.sessions().iter().for_each(|s| s.say_available());
    }

    /// Одно окно «Разрешить» на адрес, не чаще раза в 30 с после отказа.
    fn try_begin_pending(&self, s: &Session) -> bool {
        let st = self.state.lock().unwrap();
        let ip = s.remote.ip();
        if st.denied_until.get(&ip).is_some_and(|&t| Instant::now() < t) {
            return false;
        }
        let pending: Vec<_> = st.sessions.iter().filter(|x| x.pending.load(SeqCst)).collect();
        if pending.len() >= MAX_PENDING || pending.iter().any(|x| x.remote.ip() == ip) {
            return false;
        }
        s.pending.store(true, SeqCst);
        true
    }

    fn end_pending(&self, s: &Session, answer: Approval) {
        let mut st = self.state.lock().unwrap();
        s.pending.store(false, SeqCst);
        let ip = s.remote.ip();
        match answer {
            Approval::Yes => {
                st.denied_until.remove(&ip);
                st.aborted.remove(&ip);
                return;
            }
            Approval::No => {}
            // без ответа можно сразу пробовать снова, но не засыпать экран окнами
            Approval::NoAnswer => {
                let list = recent(&mut st.aborted, ip);
                list.push(Instant::now());
                if list.len() < MAX_ABORTED_PER_MINUTE {
                    return;
                }
            }
        }
        st.denied_until.insert(ip, Instant::now() + Duration::from_secs(30));
    }

    /// Отключить телефон («Забыть»).
    pub fn kick(&self, device_id: &str) {
        self.sessions().iter().filter(|s| s.device_id() == device_id).for_each(|s| s.kick("kicked"));
    }
}
