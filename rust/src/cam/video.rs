//! Видео одного телефона: части из сети → кадры H.264 → очередь → декодер в своём потоке.

use std::{
    collections::VecDeque,
    mem::take,
    sync::{Condvar, Mutex},
    time::{Duration, Instant},
};

use super::{Decoder, Frame};

/// `[frameNo u32][flags u8][ptsUs u64]`
const HEADER: usize = 13;
const KEY: u8 = 1;
const FIRST: u8 = 2;
const LAST: u8 = 4;
/// Больше один кадр H.264 не бывает.
const MAX_UNIT: usize = 8 << 20;
/// Декодер отстал примерно на секунду — остаток выбрасываем до ключевого кадра.
const MAX_QUEUE: usize = 30;
const MAX_QUEUE_BYTES: usize = 24 << 20;
/// Без кадров дольше этого декодер не нужен и освобождает память.
const IDLE: Duration = Duration::from_secs(5);
const ASK_EVERY: Duration = Duration::from_secs(1);

/// Кадр H.264 целиком.
#[derive(Debug, Default, PartialEq)]
pub struct Unit {
    pub data: Vec<u8>,
    pub key: bool,
    pub pts_us: u64,
}

/// Собирает кадр из частей. TCP сохраняет порядок, поэтому части идут подряд.
#[derive(Default)]
pub struct Assembler {
    data: Vec<u8>,
    /// None — кадр испорчен, ждём первую часть следующего.
    frame: Option<u32>,
}

impl Assembler {
    pub fn add(&mut self, part: &[u8]) -> Option<Unit> {
        let (head, data) = part.split_first_chunk::<HEADER>()?;
        let frame = u32::from_be_bytes(*head.first_chunk()?);
        let flags = head[4];
        if flags & FIRST != 0 {
            self.data.clear();
            self.frame = Some(frame);
        }
        if self.frame != Some(frame) || self.data.len() + data.len() > MAX_UNIT {
            self.frame = None;
            return None;
        }
        self.data.extend(data);
        if flags & LAST == 0 {
            return None;
        }
        self.frame = None;
        Some(Unit { data: take(&mut self.data), key: flags & KEY != 0, pts_us: u64::from_be_bytes(*head.last_chunk()?) })
    }
}

#[derive(Default)]
struct Queue {
    units: VecDeque<Unit>,
    bytes: usize,
    /// Часть кадров выброшена: до ключевого декодировать нечего.
    broken: bool,
    stop: bool,
}

struct Rate {
    frames: u32,
    bytes: usize,
    since: Instant,
    /// Кадров и мегабит в секунду за прошлый промежуток.
    shown: (f64, f64),
    last: Option<Instant>,
}

pub struct Video {
    queue: Mutex<Queue>,
    wake: Condvar,
    rate: Mutex<Rate>,
}

impl Default for Video {
    fn default() -> Self {
        Self {
            queue: Default::default(),
            wake: Condvar::new(),
            rate: Rate { frames: 0, bytes: 0, since: Instant::now(), shown: (0.0, 0.0), last: None }.into(),
        }
    }
}

impl Video {
    /// true — декодер безнадёжно отстал, нужен ключевой кадр.
    pub fn push(&self, u: Unit) -> bool {
        self.rate.lock().unwrap().bytes += u.data.len();
        let mut q = self.queue.lock().unwrap();
        let late = !u.key && (q.units.len() >= MAX_QUEUE || q.bytes + u.data.len() > MAX_QUEUE_BYTES);
        // ключевой кадр делает ненужным всё, что было до него
        if late || u.key {
            q.units.clear();
            q.bytes = 0;
            q.broken = late;
        }
        if !late {
            q.bytes += u.data.len();
            q.units.push_back(u);
            self.wake.notify_one();
        }
        late
    }

    pub fn stop(&self) {
        self.queue.lock().unwrap().stop = true;
        self.wake.notify_one();
    }

    /// Кадров в секунду с прошлого вопроса.
    pub fn take_fps(&self) -> f64 {
        let mut r = self.rate.lock().unwrap();
        let secs = r.since.elapsed().as_secs_f64().max(0.001);
        r.shown = ((f64::from(r.frames) / secs * 10.0).round() / 10.0, r.bytes as f64 * 8e-6 / secs);
        (r.frames, r.bytes, r.since) = (0, 0, Instant::now());
        r.shown.0
    }

    /// Идут ли кадры, сколько их в секунду и сколько это мегабит.
    pub fn stats(&self) -> (bool, f64, f64) {
        let r = self.rate.lock().unwrap();
        (r.last.is_some_and(|t| t.elapsed() < Duration::from_secs(2)), r.shown.0, r.shown.1)
    }

    /// Следующий кадр и признак потерь перед ним; `Err` — пора заканчивать, `Ok(None)` — давно тихо.
    fn next(&self) -> Result<Option<(Unit, bool)>, ()> {
        let q = self.queue.lock().unwrap();
        let mut q = self.wake.wait_timeout_while(q, IDLE, |q| q.units.is_empty() && !q.stop).unwrap().0;
        if q.stop {
            return Err(());
        }
        Ok(q.units.pop_front().map(|u| {
            q.bytes -= u.data.len();
            (u, take(&mut q.broken))
        }))
    }

    /// Декодировать до `stop`. `size` — размер кадра, о котором сообщил телефон.
    pub fn run(&self, size: impl Fn() -> (u32, u32), mut show: impl FnMut(&Frame), ask_keyframe: impl Fn(), log: impl Fn(&str)) {
        let mut decoder: Option<(Decoder, (u32, u32))> = None;
        let mut wait_key = true;
        let mut asked: Option<Instant> = None;
        let mut ask = || {
            if asked.is_none_or(|t| t.elapsed() > ASK_EVERY) {
                asked = Some(Instant::now());
                ask_keyframe();
            }
        };
        while let Ok(next) = self.next() {
            let Some((unit, broken)) = next else {
                (decoder, wait_key) = (None, true);
                continue;
            };
            wait_key |= broken;
            if wait_key && !unit.key {
                ask();
                continue;
            }
            let size = size();
            if decoder.as_ref().is_none_or(|d| unit.key && d.1 != size) {
                decoder = None; // сначала освобождаем прежний
                match Decoder::new(size.0, size.1) {
                    Ok(d) => decoder = Some((d, size)),
                    Err(e) => {
                        log(&format!("не удалось создать декодер H.264 — {}", e.message()));
                        wait_key = true;
                        std::thread::sleep(ASK_EVERY);
                        continue;
                    }
                }
            }
            let Some((d, _)) = &mut decoder else { continue };
            let result = d.decode(&unit.data, unit.pts_us, |f| {
                let mut r = self.rate.lock().unwrap();
                r.frames += 1;
                r.last = Some(Instant::now());
                drop(r);
                show(f);
            });
            wait_key = result.is_err();
            if wait_key {
                d.flush();
                ask();
            }
        }
    }
}

#[cfg(test)]
mod tests {
    use std::sync::Arc;

    use super::*;

    /// Кадры тестового ролика 640×360 (10 кадров между ключевыми): слева белое, справа чёрное.
    fn clip() -> Vec<Unit> {
        let data = include_bytes!("../../tests/data/cam.h264");
        let starts: Vec<_> = data.windows(5).enumerate().filter(|(_, w)| *w == [0, 0, 0, 1, 9]).map(|(i, _)| i).collect();
        let ends = starts.iter().skip(1).copied().chain([data.len()]);
        let unit = |(i, (&a, b))| Unit { data: data[a..b].to_vec(), key: i % 10 == 0, pts_us: i as u64 * 33_333 };
        starts.iter().zip(ends).enumerate().map(unit).collect()
    }

    fn part(frame: u32, flags: u8, data: &[u8]) -> Vec<u8> {
        [&frame.to_be_bytes()[..], &[flags], &7u64.to_be_bytes(), data].concat()
    }

    #[test]
    fn parts_make_a_frame() {
        let mut a = Assembler::default();
        assert_eq!(a.add(&part(1, FIRST | KEY, b"ab")), None);
        assert_eq!(a.add(&part(1, LAST | KEY, b"cd")), Some(Unit { data: b"abcd".into(), key: true, pts_us: 7 }));
        assert_eq!(a.add(&part(1, LAST, b"x")), None, "кадр уже закончен");
        a.add(&part(2, FIRST, b"ab"));
        assert_eq!(a.add(&part(3, 0, b"cd")), None);
        assert_eq!(a.add(&part(2, LAST, b"ef")), None, "в середине чужая часть");
        assert_eq!(a.add(&part(4, FIRST | LAST, b"z")).unwrap().data, b"z");
        a.add(&part(5, FIRST, &vec![0; MAX_UNIT]));
        assert_eq!(a.add(&part(5, LAST, b"1")), None, "слишком большой");
        assert_eq!(a.add(b"short"), None);
    }

    #[test]
    fn frames_come_out_at_once() {
        let clip = clip();
        assert_eq!(clip.len(), 30);
        let mut d = Decoder::new(0, 0).unwrap();
        for (i, u) in clip.iter().enumerate() {
            let mut seen = 0;
            d.decode(&u.data, u.pts_us, |f| {
                seen += 1;
                assert_eq!((f.width, f.height), (640, 360));
                let row = 180 * f.stride;
                assert!(f.y[row + 100] > 225 && f.y[row + 540] < 25);
                assert!(f.uv[90 * f.stride + 100].abs_diff(128) < 4);
            })
            .unwrap();
            assert_eq!(seen, 1, "кадр {i} задержался в декодере");
        }
    }

    #[test]
    fn backlog_waits_for_keyframe() {
        let v = Video::default();
        let unit = |key| Unit { data: vec![0; 10], key, pts_us: 0 };
        assert!(!v.push(unit(true)));
        assert!((0..29).all(|_| !v.push(unit(false))));
        assert!(v.push(unit(false)), "очередь переполнена");
        assert!(!v.push(unit(false)));
        assert!(v.next().unwrap().unwrap().1, "перед кадром были потери");
        v.push(unit(false));
        v.push(unit(true));
        let (u, broken) = v.next().unwrap().unwrap();
        assert!(u.key && !broken);
        assert_eq!(v.queue.lock().unwrap().bytes, 0);
    }

    #[test]
    fn recovers_after_garbage() {
        let v = Arc::new(Video::default());
        let (shown, asked) = (Arc::new(Mutex::new(0)), Arc::new(Mutex::new(0)));
        let (me, s, a) = (v.clone(), shown.clone(), asked.clone());
        let t = std::thread::spawn(move || me.run(|| (640, 360), |_| *s.lock().unwrap() += 1, || *a.lock().unwrap() += 1, |e| panic!("{e}")));
        let settle = |n| {
            let end = Instant::now() + Duration::from_secs(5);
            while *shown.lock().unwrap() < n && Instant::now() < end {
                std::thread::sleep(Duration::from_millis(5));
            }
            *shown.lock().unwrap()
        };
        // следующий кадр — только когда декодер забрал прежний: ключевой очищает очередь
        let send = |u| {
            v.push(u);
            while !v.queue.lock().unwrap().units.is_empty() {
                std::thread::yield_now();
            }
        };
        let mut clip = clip().into_iter();
        let mut push = |n: usize| clip.by_ref().take(n).for_each(send);
        send(Unit { data: vec![0, 0, 0, 1, 0x41, 1, 2, 3], ..Unit::default() });
        push(10);
        assert_eq!(settle(10), 10);
        assert_eq!(*asked.lock().unwrap(), 1, "поток начался не с ключевого кадра");
        send(Unit { data: junk(), ..Unit::default() });
        push(20);
        assert!(settle(20) >= 20, "после мусора картинка вернулась");
        v.stop();
        t.join().unwrap();
        assert!(v.take_fps() > 0.0);
    }

    fn junk() -> Vec<u8> {
        [&[0, 0, 0, 1, 0x65][..], &crate::crypto::random::<500>()].concat()
    }
}
