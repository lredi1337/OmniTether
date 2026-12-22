//! Самопроверка всего протокола: поддельный телефон подключается к настоящему серверу по сети этого компьютера.
//! Настоящих мыши, звука и камеры не касается, настройки пользователя не трогает.

mod pc;
mod phone;

use std::{
    f32::consts::TAU,
    io::{Read, Write},
    net::{Ipv4Addr, TcpStream, UdpSocket},
    thread::{self, sleep},
    time::{Duration, Instant},
};

use omnitether::{
    link::Approval,
    proto::{self, FRAME_PACKET, text},
};
use pc::Pc;
use phone::{Line, Login, Phone};
use serde_json::{Value, json};

fn until(what: &str, f: impl Fn() -> bool) {
    let end = Instant::now() + Duration::from_secs(3);
    while !f() {
        assert!(Instant::now() < end, "не дождались: {what}");
        sleep(Duration::from_millis(10));
    }
}

/// Код отказа при входе.
fn refused(port: u16, id: &'static str, how: Login) -> String {
    let (_, r) = Phone::login(port, id, how);
    assert_eq!(text(&r, "t"), "error", "{r}");
    text(&r, "code").into()
}

fn paired(pc: &Pc, id: &'static str) -> Phone {
    let (p, r) = Phone::pair(pc.port, id);
    assert_eq!(text(&r, "t"), "welcome", "{r}");
    p
}

fn motion(a: f32, b: f32) -> Vec<u8> {
    [&[1][..], &a.to_be_bytes(), &b.to_be_bytes()].concat()
}

#[test]
fn discovery() {
    let pc = Pc::start();
    let mut buf = [0; 1024];
    let u = UdpSocket::bind((Ipv4Addr::LOCALHOST, 0)).unwrap();
    u.set_read_timeout(Some(Duration::from_secs(2))).unwrap();
    u.send_to(b"OMNITETHER_DISCOVER 1", (Ipv4Addr::LOCALHOST, pc.port)).unwrap();
    let n = u.recv(&mut buf).unwrap();
    let o = proto::parse(&buf[..n]).unwrap();
    assert_eq!((text(&o, "id"), text(&o, "name"), &o["port"]), ("test-pc", "ТЕСТ", &json!(pc.port)));

    // через adb UDP не проходит, поэтому то же самое можно спросить по TCP
    let mut t = TcpStream::connect((Ipv4Addr::LOCALHOST, pc.port)).unwrap();
    t.set_read_timeout(Some(Duration::from_secs(2))).unwrap();
    t.write_all(&proto::json_frame(&json!({"t": "who"}))).unwrap();
    let n = t.read(&mut buf).unwrap();
    assert_eq!(text(&proto::parse(&buf[3..n]).unwrap(), "id"), "test-pc");
}

#[test]
fn pairing() {
    let pc = Pc::start();
    let p = paired(&pc, "phone-1");
    assert!(p.sas.len() == 7 && p.sas == pc.control.lock().unwrap().code, "код сверки одинаковый на обоих экранах");
    let token = p.token.clone();
    assert!(!token.is_empty());
    drop(p);

    let by_token = |psk| Login { mode: "token", psk, ..Default::default() };
    let by_qr = |psk| Login { mode: "pair", psk, ..Default::default() };
    drop(Phone::enter(pc.port, "phone-1", &token));
    assert_eq!(refused(pc.port, "phone-1", by_token("0123")), "auth", "чужой ключ");
    assert_eq!(refused(pc.port, "phone-9", by_token(&token)), "auth", "чужой id с верным ключом");
    assert_eq!(refused(pc.port, "phone-1", Login { bad_commit: true, ..by_token(&token) }), "auth", "подменённое обязательство");
    assert_eq!(refused(pc.port, "phone-2", by_qr("x")), "auth", "QR-код не показан");

    let qr = pc.server.settings.begin_pairing(Duration::from_secs(60));
    let (p, r) = Phone::login(pc.port, "phone-2", by_qr(&qr));
    assert!(text(&r, "t") == "welcome" && !p.token.is_empty(), "{r}");
    assert_eq!(refused(pc.port, "phone-3", by_qr(&qr)), "auth", "QR-код одноразовый");
    assert!(pc.server.settings.token_of("phone-3").is_none());
    assert_eq!(pc.control.lock().unwrap().windows, 1, "о знакомых и пришедших по QR-коду не спрашивают");
}

#[test]
fn refusals() {
    let pc = Pc::start();
    pc.control(|c| c.approval = Approval::No);
    let (_, r) = Phone::pair(pc.port, "phone-5");
    assert_eq!(text(&r, "code"), "denied");
    assert!(pc.server.settings.token_of("phone-5").is_none());
    assert_eq!(refused(pc.port, "phone-5", Login { mode: "new", ..Default::default() }), "denied");
    assert_eq!(pc.control.lock().unwrap().windows, 1, "сразу после отказа снова не спрашивают");
}

#[test]
fn cancelled_requests() {
    let pc = Pc::start();
    pc.control(|c| c.approval = Approval::NoAnswer);
    let answers: Vec<String> = (0..4)
        .map(|_| {
            let (p, r) = Phone::login(pc.port, "phone-7", Login { mode: "new", ..Default::default() });
            drop(p);
            sleep(Duration::from_millis(300));
            text(&r, if r["code"].is_string() { "code" } else { "t" }).into()
        })
        .collect();
    assert_eq!(answers, ["pending", "pending", "pending", "denied"], "отменить и попробовать снова можно, засыпать окнами — нет");
}

#[test]
fn channels_and_input() {
    let pc = Pc::start();
    let mut p = paired(&pc, "phone-1");
    let (sid, chan) = (p.sid.clone(), p.chan);
    assert_eq!(p.attach_as("input", &"0".repeat(32), &chan).err().unwrap(), "session", "чужая сессия");
    assert_eq!(p.attach_as("input", &sid, &[0; 32]).err().unwrap(), "session", "неверная подпись");
    assert_eq!(p.attach("disk").err().unwrap(), "session", "неизвестный канал");
    pc.control(|c| c.cam = false);
    assert_eq!(p.attach("cam").err().unwrap(), "off", "выключенная функция");

    let mut line = p.attach("input").unwrap();
    line.read_json("welcome");
    let at = |x, y| {
        let r = pc.sink.0.lock().unwrap();
        (r.x, r.y) == (x, y)
    };
    let first = line.datagram(&motion(10.0, 5.0));
    until("движение мыши по UDP", || at(10, 5));
    line.udp.send(&first).unwrap();
    let mut forged = line.datagram(&motion(1.0, 0.0));
    until("ещё одно движение", || at(11, 5));
    forged[8] += 1;
    forged[12] ^= 1;
    line.udp.send(&forged).unwrap();
    sleep(Duration::from_millis(200));
    assert!(at(11, 5), "повтор и подделка датаграммы отброшены");
    line.send_frame(FRAME_PACKET, &motion(4.0, 0.0));
    until("движение по TCP", || at(15, 5));
    line.send(json!({"t": "text", "s": "Привет 😀"}));
    until("текст", || String::from_utf16_lossy(&pc.sink.0.lock().unwrap().typed) == "Привет 😀");
    line.send(json!({"t": "ping", "ts": 77}));
    let pong = line.read_json("pong");
    assert_eq!((&pong["ts"], &pong["udp"]), (&json!(77), &json!(2)));
    line.send(json!({"t": "btn", "b": "left", "a": "down"}));
    until("кнопка нажата", || pc.sink.0.lock().unwrap().held == 1);
    line.set_wait(Duration::from_secs(3));

    // запрос input был последним: его повтор не должен открыть ещё один канал
    let (_, r) = p.attach_raw(&p.last_attach);
    assert_eq!(text(&r, "code"), "session", "повтор запроса");
    drop(line);
    until("оборванный канал отпускает кнопку", || pc.input.count() == 0 && pc.sink.0.lock().unwrap().held == 0);
}

#[test]
fn big_stream_both_ways() {
    let pc = Pc::start();
    pc.control(|c| c.echo = true);
    let mut p = paired(&pc, "phone-1");
    let mut line = p.attach("cam").unwrap();
    let big: Vec<u8> = (0..65000u32).map(|i| (i * 7) as u8).collect();
    for _ in 0..20 {
        line.send_frame(2, &big);
        assert!(line.read().unwrap() == (2, big.clone()));
    }
    line.datagram(&big[..1200]);
    assert_eq!(line.receive_datagram(), big[..1200]);
}

fn start(mode: &str, codec: &str, channels: usize, udp: bool) -> Value {
    json!({"t": "start", "mode": mode, "codec": codec, "bitrate": 96000, "frameMs": 10, "channels": channels, "transport": if udp { "udp" } else { "tcp" }})
}

fn layout(channels: usize) -> opus::Channels {
    if channels == 2 { opus::Channels::Stereo } else { opus::Channels::Mono }
}

fn header(kind: u8, codec: u8, channels: u8, numbers: [u32; 3]) -> Vec<u8> {
    let mut h = vec![0xA7, kind, codec, channels];
    numbers.iter().for_each(|n| h.extend(n.to_be_bytes()));
    h
}

/// Секунда звука компьютера так, как её слышит телефон: частота и громкость.
fn listen(line: &mut Line, session: u32, codec: &str, channels: usize, udp: bool) -> (usize, f32) {
    let id = u8::from(codec == "opus");
    let mut dec = opus::Decoder::new(48000, layout(channels)).unwrap();
    let (mut heard, mut pcm, mut last) = (vec![], vec![0f32; 5760 * 2], None);
    while heard.len() < 48000 {
        let d = if udp { line.receive_datagram() } else { line.read_packet() };
        let number = |at: usize| u32::from_be_bytes(d[at..at + 4].try_into().unwrap());
        assert_eq!((&d[..4], number(4)), (&[0xA7, 1, id, channels as u8][..], session));
        let seq = number(8);
        assert!(last.is_none_or(|l| seq == l + 1) && number(12) == seq * 480, "пакеты по порядку");
        last = Some(seq);
        if codec == "opus" {
            let n = dec.decode_float(&d[16..], &mut pcm, false).unwrap();
            heard.extend(pcm[..n * channels].iter().step_by(channels));
        } else {
            heard.extend(d[16..].as_chunks::<2>().0.iter().step_by(channels).map(|&b| f32::from(i16::from_le_bytes(b)) / 32768.0));
        }
    }
    let tail = &heard[heard.len() - 24000..];
    let ups = tail.windows(2).filter(|w| w[0] < 0.0 && w[1] >= 0.0).count();
    (ups * 2, tail.iter().fold(0f32, |m, v| m.max(v.abs())))
}

#[test]
fn speaker() {
    let pc = Pc::start();
    let mut p = paired(&pc, "phone-1");
    let mut line = p.attach("spk").unwrap();
    let session = line.read_json("welcome")["session"].as_u64().unwrap() as u32;
    for (codec, channels, udp) in [("opus", 2, true), ("opus", 1, false), ("pcm", 2, false)] {
        p.alive();
        line.send(start("speaker", codec, channels, udp));
        assert_eq!(line.read_json("started")["channels"], channels);
        if udp {
            line.datagram(&header(2, 0, 0, [session, 0, 0]));
        }
        let (freq, peak) = listen(&mut line, session, codec, channels, udp);
        assert!(freq.abs_diff(440) <= 4 && (0.45..0.55).contains(&peak), "{codec} {channels} {udp}: {freq} Гц, {peak}");
    }
    line.send(json!({"t": "ping", "ts": 5}));
    assert_eq!(line.read_json("pong")["ts"], 5);
    assert_eq!(pc.audio.0.lock().unwrap().captures, 1, "захват один на все запуски");
    line.send(json!({"t": "stop"}));
    assert_eq!(text(&line.read_json("stopped"), "reason"), "user");
    assert_eq!(pc.audio.0.lock().unwrap().captures, 0);
    line.send(start("speaker", "opus", 2, false));
    line.read_json("started");
    drop(line);
    until("обрыв останавливает захват", || pc.sound.count() == 0 && pc.audio.0.lock().unwrap().captures == 0);
}

#[test]
fn microphone() {
    let pc = Pc::start();
    let mut p = paired(&pc, "phone-1");
    let mut line = p.attach("mic").unwrap();
    let session = line.read_json("welcome")["session"].as_u64().unwrap() as u32;
    for (codec, udp) in [("opus", true), ("pcm", false)] {
        p.alive();
        line.send(start("mic", codec, 1, udp));
        assert_eq!(line.read_json("started")["mode"], "mic");
        let mut enc = opus::Encoder::new(48000, opus::Channels::Mono, opus::Application::Audio).unwrap();
        let clock = Instant::now();
        for seq in 0..120u32 {
            let pcm: Vec<f32> = (0..480).map(|i| ((seq * 480 + i) as f32 * 1000.0 * TAU / 48000.0).sin() * 0.5).collect();
            let mut d = header(1, u8::from(codec == "opus"), 1, [session, seq, seq * 480]);
            if codec == "opus" {
                d.extend(enc.encode_vec_float(&pcm, 2000).unwrap());
            } else {
                d.extend(pcm.iter().flat_map(|v| ((v * 32767.0) as i16).to_le_bytes()));
            }
            if udp {
                drop(line.datagram(&d))
            } else {
                line.send_frame(FRAME_PACKET, &d)
            }
            sleep((Duration::from_millis(10) * (seq + 1)).saturating_sub(clock.elapsed()));
        }
        let heard = pc.audio.0.lock().unwrap();
        let peak = heard.mic.iter().fold(0f32, |m, v| m.max(v.abs()));
        assert!(heard.freq().abs_diff(1000) <= 12 && (0.45..0.6).contains(&peak), "{codec}: {} Гц, {peak}", heard.freq());
    }
    drop(line);
    until("обрыв закрывает вывод", || pc.audio.0.lock().unwrap().outputs == 0 && pc.sound.count() == 0);
}

/// Ролик 640×360 по кадрам: слева белое, справа чёрное, каждый десятый кадр — ключевой.
fn clip() -> Vec<&'static [u8]> {
    let data = include_bytes!("../data/cam.h264");
    let mut at: Vec<_> = (0..data.len() - 4).filter(|&i| data[i..].starts_with(&[0, 0, 0, 1, 9])).collect();
    at.push(data.len());
    at.windows(2).map(|w| &data[w[0]..w[1]]).collect()
}

#[test]
fn camera() {
    let pc = Pc::start();
    let mut p = paired(&pc, "phone-1");
    let watch = |on| pc.screen.0.lock().unwrap().watched = on;
    watch(true);
    let mut line = p.attach("cam").unwrap();
    assert_eq!(text(&line.read_json("welcome"), "id"), "test-pc");
    line.send(json!({"t": "stream", "on": true, "w": 640, "h": 360, "fps": 30, "rot": 90, "mirror": true, "cam": "back"}));
    let clip = clip();
    let mut number = 0u32;
    let mut send = |line: &mut Line, frames: std::ops::Range<usize>| {
        for n in frames {
            let parts = clip[n].chunks(50).count();
            for (i, part) in clip[n].chunks(50).enumerate() {
                let flags = u8::from(n % 10 == 0) | u8::from(i == 0) << 1 | u8::from(i + 1 == parts) << 2;
                let head = [&number.to_be_bytes()[..], &[flags], &(u64::from(number) * 33333).to_be_bytes()].concat();
                line.send_frame(4, &[&head, part].concat());
            }
            number += 1;
        }
    };
    send(&mut line, 3..4);
    line.read_json("keyframe"); // без ключевого кадра показывать нечего
    send(&mut line, 0..10);
    until("десять кадров", || pc.screen.0.lock().unwrap().frames == 10);
    {
        let s = pc.screen.0.lock().unwrap();
        assert!(s.size == (640, 360) && s.luma.0 > 225 && s.luma.1 < 25, "{:?} {:?}", s.size, s.luma);
        assert_eq!((s.view.rotation, s.view.mirror, s.view.fps), (90, true, 30));
    }
    line.send(json!({"t": "ping", "ts": 9}));
    let pong = line.read_json("pong");
    assert!(pong["ts"] == 9 && pong["fps"].as_f64() > Some(0.0), "{pong}");

    watch(false);
    let since = Instant::now();
    line.set_wait(Duration::from_millis(500));
    let demand = loop {
        p.alive();
        line.send(json!({"t": "ping", "ts": 1}));
        match line.read() {
            Ok((1, d)) if text(&proto::parse(&d).unwrap(), "t") == "demand" => break proto::parse(&d).unwrap(),
            _ => assert!(since.elapsed() < Duration::from_secs(8), "телефон не поставлен на паузу"),
        }
        sleep(Duration::from_millis(100));
    };
    assert!(demand["on"] == false && since.elapsed() > Duration::from_millis(4500), "пауза через 5 с после закрытия камеры");
    line.set_wait(Duration::from_secs(3));
    watch(true);
    assert_eq!(line.read_json("demand")["on"], true);
    send(&mut line, 10..20);
    until("видео продолжилось", || {
        let s = pc.screen.0.lock().unwrap();
        s.frames == 20 && !s.idle && s.starting
    });
    line.send(json!({"t": "stream", "on": false, "err": "Камера занята"}));
    until("телефон не снимает — заставка", || {
        let s = pc.screen.0.lock().unwrap();
        s.idle && !s.starting
    });
    drop(line);
    until("канал закрыт", || pc.cam.count() == 0);
}

#[test]
fn requests_from_pc() {
    let pc = Pc::start();
    let mut p = paired(&pc, "phone-1");
    let state = |on: &str, hidden: &[&str]| json!({"t": "state", "fg": true, "allow": true, "on": [on], "hidden": hidden});
    let s = pc.session().unwrap();
    p.send(state("mouse", &["cam"]));
    until("состояние телефона", || {
        let p = s.phone();
        p.foreground && p.allow_remote && p.is_on("input") && !p.is_on("mic") && p.is_hidden("cam")
    });
    s.request("mic", true);
    assert_eq!(p.read().unwrap(), json!({"t": "set", "fn": "mic", "on": true}));
    p.send(json!({"t": "res", "fn": "mic", "ok": false, "why": "bg"}));
    until("отказ телефона", || s.ask_text("mic").is_some_and(|t| t.contains("откройте")));
    p.send(state("mic", &[]));
    until("после включения пояснение убрано", || s.phone().is_on("mic") && s.ask_text("mic").is_none());
    pc.server.announce_available();
    assert_eq!(text(&p.read().unwrap(), "t"), "avail");
}

#[test]
fn replaced_and_stopped() {
    let pc = Pc::start();
    let mut old = paired(&pc, "phone-1");
    let token = old.token.clone();
    let mut input = old.attach("input").unwrap();
    input.send(json!({"t": "btn", "b": "left", "a": "down"}));
    until("кнопка нажата", || pc.sink.0.lock().unwrap().held == 1);
    let mut speaker = old.attach("spk").unwrap();
    speaker.send(start("speaker", "opus", 2, false));
    speaker.read_json("started");

    let mut new = Phone::enter(pc.port, "phone-1", &token);
    assert_eq!(text(&old.read().unwrap(), "code"), "replaced");
    until("каналы старой сессии закрыты", || pc.input.count() + pc.sound.count() == 0);
    assert_eq!((pc.sink.0.lock().unwrap().held, pc.audio.0.lock().unwrap().captures), (0, 0), "кнопка отпущена, звук остановлен");
    new.send_raw(&proto::frame(3, &[0; 40]));
    assert!(new.closed_by_server(Duration::from_secs(2)), "подделанный кадр рвёт соединение");

    let mut quick = None;
    let mut overtake = || quick = Some(Phone::enter(pc.port, "phone-1", &token));
    let late = Login { mode: "token", psk: &token, before_auth: Some(&mut overtake), ..Default::default() };
    assert_eq!(refused(pc.port, "phone-1", late), "replaced", "запоздавший вход не вытесняет новый");
    assert!(pc.session().is_some());

    let mut quick = quick.unwrap();
    let goodbye = thread::spawn(move || quick.read().map(|o| text(&o, "t").to_owned()).unwrap_or_default());
    pc.server.stop();
    assert_eq!(goodbye.join().unwrap(), "bye");

    pc.server.start().expect("тот же порт сразу после остановки");
    let mut silent = Phone::enter(pc.port, "phone-1", &token);
    assert!(silent.closed_by_server(Duration::from_secs(9)), "замолчавший телефон отключён");
}
