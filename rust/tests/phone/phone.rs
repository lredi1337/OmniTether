//! Телефон: вторая сторона протокола OmniLink. Шифрование сверено с приложением для Android контрольными векторами.

use std::{
    io::{self, Read, Write},
    net::{Ipv4Addr, TcpStream, UdpSocket},
    thread::sleep,
    time::{Duration, Instant},
};

use omnitether::{
    crypto::{self, DatagramCipher, EcdhKey, FrameCipher, LinkKeys},
    proto::{self, FRAME_JSON, FRAME_PACKET, FRAME_SEALED, INNER_STREAM, text},
};
use serde_json::{Value, json};

const WAIT: Duration = Duration::from_secs(3);

fn connect(port: u16) -> TcpStream {
    let s = TcpStream::connect((Ipv4Addr::LOCALHOST, port)).unwrap();
    s.set_nodelay(true).unwrap();
    s.set_read_timeout(Some(WAIT)).unwrap();
    s
}

pub struct Phone {
    port: u16,
    pub token: String,
    pub sas: String,
    pub sid: String,
    pub chan: [u8; 32],
    tcp: TcpStream,
    ciphers: Option<[FrameCipher; 2]>,
    /// Последний запрос на открытие канала целиком.
    pub last_attach: Vec<u8>,
}

/// Как входить: ключ и то, что идёт не так.
#[derive(Default)]
pub struct Login<'a> {
    pub mode: &'a str,
    pub psk: &'a str,
    /// Обязательство не от того ключа, который телефон потом покажет.
    pub bad_commit: bool,
    /// Что сделать между вопросом компьютера и ответом телефона.
    pub before_auth: Option<&'a mut dyn FnMut()>,
}

impl Phone {
    /// Рукопожатие. Возвращает и ответ сервера: welcome, pending или error.
    pub fn login(port: u16, id: &'static str, how: Login) -> (Self, Value) {
        // отвергнутые соединения закрываются через 0,3 с, а сервер держит не больше двух непроверенных с одного адреса
        sleep(Duration::from_millis(400));
        let mut p =
            Self { port, token: String::new(), sas: String::new(), sid: String::new(), chan: [0; 32], tcp: connect(port), ciphers: None, last_attach: vec![] };
        let (key, nc) = (EcdhKey::new(), crypto::random::<32>());
        let public = key.public;
        let commit = if how.bad_commit { crypto::random() } else { crypto::commit(&public, &nc) };
        let hello = json!({"t": "hello", "proto": 1, "app": "test", "ver": "1", "device": "Тест", "id": id, "commit": proto::b64(&commit)}).to_string();
        p.tcp.write_all(&proto::frame(FRAME_JSON, hello.as_bytes())).unwrap();
        let mut challenge = vec![];
        proto::read_frame(&mut p.tcp, &mut challenge).unwrap();
        let c = proto::parse(&challenge).unwrap();
        if text(&c, "t") != "challenge" {
            return (p, c);
        }
        let dh = key.agree(&proto::from_b64::<65>(text(&c, "epk")).unwrap()).unwrap();
        let k: LinkKeys = crypto::derive(&dh, how.mode, how.psk, &crypto::transcript(hello.as_bytes(), &challenge, &public, &nc));
        (p.sas, p.chan) = (k.sas.clone(), k.chan);
        if let Some(f) = how.before_auth {
            f();
        }
        p.send_raw(&proto::json_frame(
            &json!({"t": "auth", "mode": how.mode, "epk": proto::b64(&public), "nc": proto::b64(&nc), "proof": proto::b64(&k.proof)}),
        ));
        p.ciphers = Some([FrameCipher::new(&k.c2s), FrameCipher::new(&k.s2c)]);
        let answer = p.read().unwrap();
        (p, answer)
    }

    /// Новый телефон, которому на компьютере ответили.
    pub fn pair(port: u16, id: &'static str) -> (Self, Value) {
        let (mut p, mut r) = Self::login(port, id, Login { mode: "new", ..Default::default() });
        if text(&r, "t") == "pending" {
            r = p.read().unwrap();
        }
        (p, r)
    }

    /// Уже сопряжённый телефон.
    pub fn enter(port: u16, id: &'static str, token: &str) -> Self {
        let (p, r) = Self::login(port, id, Login { mode: "token", psk: token, ..Default::default() });
        assert_eq!(text(&r, "t"), "welcome", "{r}");
        p
    }

    /// Следующее сообщение, кроме ответов на ping.
    pub fn read(&mut self) -> io::Result<Value> {
        loop {
            let mut buf = vec![];
            let head = proto::read_frame(&mut self.tcp, &mut buf)?;
            let data = match (head[0], &mut self.ciphers) {
                (FRAME_SEALED, Some([_, rx])) => rx.open(&head, &mut buf).expect("сервер прислал неподлинный кадр").1,
                _ => &mut buf[..],
            };
            let o = proto::parse(data).unwrap();
            if text(&o, "t") == "welcome" {
                self.sid = text(&o, "sid").into();
                if let Some(t) = o["token"].as_str() {
                    self.token = t.into();
                }
            }
            if text(&o, "t") != "pong" {
                return Ok(o);
            }
        }
    }

    pub fn send(&mut self, o: Value) {
        let f = self.ciphers.as_mut().unwrap()[0].seal(FRAME_JSON, o.to_string().as_bytes());
        self.send_raw(&f);
    }

    pub fn send_raw(&mut self, b: &[u8]) {
        self.tcp.write_all(b).unwrap();
    }

    /// Замолчавший телефон отключают через 6 с.
    pub fn alive(&mut self) {
        self.send(json!({"t": "ping", "ts": 1}));
    }

    pub fn closed_by_server(&mut self, wait: Duration) -> bool {
        self.tcp.set_read_timeout(Some(wait)).unwrap();
        let mut buf = [0; 4096];
        loop {
            match self.tcp.read(&mut buf) {
                Ok(0) => return true,
                Ok(_) => {}
                Err(e) => return !matches!(e.kind(), io::ErrorKind::TimedOut | io::ErrorKind::WouldBlock),
            }
        }
    }

    /// Открыть канал; Err — код отказа.
    pub fn attach(&mut self, name: &str) -> Result<Line, String> {
        let (sid, chan) = (self.sid.clone(), self.chan);
        self.attach_as(name, &sid, &chan)
    }

    pub fn attach_as(&mut self, name: &str, sid: &str, chan: &[u8; 32]) -> Result<Line, String> {
        let nc = crypto::random::<16>();
        let ncs = proto::b64(&nc);
        let mac = crypto::mac(chan, &["attach", sid, name, &ncs]);
        self.last_attach = proto::json_frame(&json!({"t": "attach", "sid": sid, "ch": name, "nc": ncs, "mac": proto::b64(&mac)}));
        let (tcp, r) = self.attach_raw(&self.last_attach);
        if text(&r, "t") == "error" {
            return Err(text(&r, "code").into());
        }
        let (cid, ns) = (r["cid"].as_u64().unwrap() as u32, text(&r, "ns"));
        let mac = crypto::mac(chan, &["attached", sid, name, &ncs, ns, &cid.to_string()]);
        assert_eq!(text(&r, "mac"), proto::b64(&mac), "подпись attached");
        let k = crypto::derive_channel(chan, name, &nc, &proto::from_b64::<16>(ns).unwrap());
        let udp = UdpSocket::bind((Ipv4Addr::LOCALHOST, 0)).unwrap();
        udp.connect((Ipv4Addr::LOCALHOST, self.port)).unwrap();
        udp.set_read_timeout(Some(WAIT)).unwrap();
        Ok(Line {
            tcp,
            udp,
            tx: FrameCipher::new(&k.c2s),
            rx: FrameCipher::new(&k.s2c),
            udp_tx: DatagramCipher::new(&k.udp_c2s, cid),
            udp_rx: DatagramCipher::new(&k.udp_s2c, cid),
            got: vec![],
        })
    }

    pub fn attach_raw(&self, request: &[u8]) -> (TcpStream, Value) {
        let mut tcp = connect(self.port);
        tcp.write_all(request).unwrap();
        let mut buf = vec![];
        proto::read_frame(&mut tcp, &mut buf).unwrap();
        (tcp, proto::parse(&buf).unwrap())
    }
}

/// Открытый канал функции.
pub struct Line {
    tcp: TcpStream,
    pub udp: UdpSocket,
    tx: FrameCipher,
    rx: FrameCipher,
    udp_tx: DatagramCipher,
    udp_rx: DatagramCipher,
    /// Расшифровано, но ещё не прочитано.
    got: Vec<u8>,
}

impl Line {
    pub fn send_frame(&mut self, kind: u8, data: &[u8]) {
        for part in proto::frame(kind, data).chunks(crypto::MAX_INNER) {
            let f = self.tx.seal(INNER_STREAM, part);
            self.tcp.write_all(&f).unwrap();
        }
    }

    pub fn send(&mut self, o: Value) {
        self.send_frame(FRAME_JSON, o.to_string().as_bytes());
    }

    pub fn read(&mut self) -> io::Result<(u8, Vec<u8>)> {
        loop {
            if let [kind, a, b, rest @ ..] = &self.got[..] {
                let (kind, len) = (*kind, usize::from(u16::from_be_bytes([*a, *b])));
                if rest.len() >= len {
                    let data = rest[..len].to_vec();
                    self.got.drain(..3 + len);
                    return Ok((kind, data));
                }
            }
            let mut buf = vec![];
            let head = proto::read_frame(&mut self.tcp, &mut buf)?;
            let (kind, data) = self.rx.open(&head, &mut buf).expect("неподлинный кадр канала");
            assert_eq!(kind, INNER_STREAM);
            self.got.extend_from_slice(data);
        }
    }

    /// Сообщение нужного вида; остальное пропускается.
    pub fn read_json(&mut self, kind: &str) -> Value {
        let end = Instant::now() + WAIT;
        while Instant::now() < end {
            if let (FRAME_JSON, d) = self.read().unwrap_or_else(|e| panic!("не дождались {kind}: {e}")) {
                let o = proto::parse(&d).unwrap();
                if text(&o, "t") == kind {
                    return o;
                }
            }
        }
        panic!("не дождались {kind}");
    }

    /// Звук по TCP.
    pub fn read_packet(&mut self) -> Vec<u8> {
        loop {
            if let (FRAME_PACKET, d) = self.read().unwrap() {
                return d;
            }
        }
    }

    pub fn set_wait(&self, t: Duration) {
        self.tcp.set_read_timeout(Some(t)).unwrap();
    }

    /// Отправить датаграмму. Возвращает её в зашифрованном виде.
    pub fn datagram(&mut self, d: &[u8]) -> Vec<u8> {
        let sealed = self.udp_tx.seal(d).unwrap();
        self.udp.send(&sealed).unwrap();
        sealed
    }

    pub fn receive_datagram(&mut self) -> Vec<u8> {
        let mut buf = vec![0; 65536];
        let n = self.udp.recv(&mut buf).expect("датаграмма не пришла");
        self.udp_rx.open(&mut buf[..n]).expect("неподлинная датаграмма").0.to_vec()
    }
}
