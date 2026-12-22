//! Приём звука: джиттер-буфер → декодер → очередь сэмплов → подстройка скорости под часы телефона.

use std::{
    collections::VecDeque,
    sync::{Arc, Mutex},
};

use super::{Params, RATE, codec::Decoder};

const SLOTS: u32 = 512;
/// PCM 20 мс стерео — 3840 байт; крупнее — мусор.
const MAX_PAYLOAD: usize = 4096;
/// Предел подстройки скорости: на слух незаметен.
const MAX_ADJUST: f64 = 0.005;

enum Pulled {
    Packet(Vec<u8>),
    Lost,
    Empty,
}

/// Закодированные кадры по порядку номеров. Кладёт поток сети, забирает поток звука.
pub(super) struct Jitter {
    slots: Vec<Option<Vec<u8>>>,
    count: usize,
    /// Следующий кадр для воспроизведения; None — ещё ничего не пришло.
    next: Option<u32>,
    max: u32,
}

impl Default for Jitter {
    fn default() -> Self {
        Self { slots: vec![None; SLOTS as usize], count: 0, next: None, max: 0 }
    }
}

impl Jitter {
    pub fn put(&mut self, seq: u32, payload: &[u8]) {
        if payload.len() > MAX_PAYLOAD {
            return;
        }
        let ahead = seq.wrapping_sub(self.next.unwrap_or(seq)) as i32;
        if (-1000..0).contains(&ahead) {
            return; // опоздал
        }
        if self.next.is_none() || !(0..SLOTS as i32).contains(&ahead) {
            // начало, или отправитель перезапустился
            self.slots.fill(None);
            self.count = 0;
            self.next = Some(seq);
        }
        // номер не дальше SLOTS от next, поэтому место занято только у повтора
        let slot = &mut self.slots[(seq % SLOTS) as usize];
        if slot.is_none() {
            *slot = Some(payload.to_vec());
            self.count += 1;
            if self.count == 1 || seq.wrapping_sub(self.max) as i32 > 0 {
                self.max = seq;
            }
        }
    }

    /// Кадров в очереди вместе с пропусками.
    fn pending(&self) -> usize {
        match self.next {
            Some(next) if self.count > 0 => self.max.wrapping_sub(next) as usize + 1,
            _ => 0,
        }
    }

    fn pull(&mut self) -> Pulled {
        let Some(next) = self.next.filter(|_| self.count > 0) else { return Pulled::Empty };
        self.next = Some(next.wrapping_add(1));
        match self.slots[(next % SLOTS) as usize].take() {
            Some(p) => {
                self.count -= 1;
                Pulled::Packet(p)
            }
            None => Pulled::Lost, // более поздние кадры уже пришли
        }
    }
}

struct Drift {
    ratio: f64,
    integral: f64,
    average: Option<f64>,
    since: usize,
}

const NO_DRIFT: Drift = Drift { ratio: 1.0, integral: 0.0, average: None, since: 0 };

impl Drift {
    fn adjust(&mut self, played: usize, fill: usize, target: usize) {
        let (fill, target) = (fill as f64, target as f64);
        let average = self.average.map_or(fill, |a| a + 0.05 * (fill - a));
        self.average = Some(average);
        self.since += played;
        if self.since < RATE / 10 {
            return;
        }
        let dt = std::mem::take(&mut self.since) as f64 / RATE as f64;
        let err = (average - target) / target;
        let raw = 0.003 * err + 0.0003 * self.integral;
        // интеграл копится, только пока регулятор не упёрся в предел: иначе после лага он долго тянет в одну сторону
        if raw.abs() < MAX_ADJUST {
            self.integral = (self.integral + err * dt).clamp(-5.0, 5.0);
        }
        self.ratio = 1.0 + raw.clamp(-MAX_ADJUST, MAX_ADJUST);
    }
}

/// Источник для устройства вывода: 48 кГц, стерео.
pub(super) struct Receiver {
    jitter: Arc<Mutex<Jitter>>,
    dec: Decoder,
    channels: usize,
    fifo: VecDeque<[f32; 2]>,
    /// Длина последнего кадра в сэмплах.
    frame: usize,
    target_ms: usize,
    gain: f32,
    playing: bool,
    /// Сколько кадров подряд придумано при пустом буфере.
    invented: u32,
    frac: f64,
    fade: f32,
    drift: Drift,
}

impl Receiver {
    pub fn new(p: &Params, jitter: Arc<Mutex<Jitter>>) -> opus::Result<Self> {
        Ok(Self {
            jitter,
            dec: Decoder::new(p)?,
            channels: p.channels,
            fifo: VecDeque::new(),
            frame: p.frame_samples(),
            target_ms: 40,
            gain: 1.0,
            playing: false,
            invented: 0,
            frac: 0.0,
            fade: 0.0,
            drift: NO_DRIFT,
        })
    }

    /// Сколько звука копить и насколько усиливать.
    pub fn tune(&mut self, target_ms: usize, gain_db: f32) {
        (self.target_ms, self.gain) = (target_ms, 10f32.powf(gain_db / 20.0));
    }

    /// Сколько звука накоплено, в сэмплах.
    fn fill(&self) -> usize {
        self.jitter.lock().unwrap().pending() * self.frame + self.fifo.len()
    }

    /// Заполнить `out` (стерео); чего не хватило — тишина.
    pub fn read(&mut self, out: &mut [f32]) {
        out.fill(0.0);
        let target = (self.target_ms * RATE / 1000).max(self.frame * 2);
        let fill = self.fill();
        if !self.playing {
            if fill < target {
                return;
            }
            self.playing = true;
            self.frac = 0.0;
            self.fade = 0.0;
            self.drift = NO_DRIFT;
            // после провала пакеты приходят пачкой: начинаем с целевой задержки, а не со всего накопленного
            if fill > target + self.frame {
                self.shrink(target);
            }
        } else if fill > target * 3 + self.frame * 2 {
            self.shrink(target); // подстройка скорости съедала бы такой излишек минутами
        }

        for o in out.as_chunks_mut::<2>().0 {
            while self.fifo.len() < 2 && self.refill() {}
            let (Some(&a), Some(&b)) = (self.fifo.front(), self.fifo.get(1)) else {
                self.playing = false; // буфер опустел: копим заново
                break;
            };
            self.fade = (self.fade + 1.0 / 240.0).min(1.0);
            for c in 0..2 {
                o[c] = ((a[c] + (b[c] - a[c]) * self.frac as f32) * self.fade * self.gain).clamp(-1.0, 1.0);
            }
            self.frac += self.drift.ratio;
            while self.frac >= 1.0 && self.fifo.pop_front().is_some() {
                self.frac -= 1.0;
            }
        }
        if self.playing {
            self.drift.adjust(out.len() / 2, self.fill(), target);
        }
    }

    /// Раскодировать следующий кадр в очередь. false — брать нечего.
    fn refill(&mut self) -> bool {
        let next = self.jitter.lock().unwrap().pull();
        let pcm = match next {
            Pulled::Packet(p) => {
                self.invented = 0;
                match self.dec.decode(&p) {
                    Some(n) if n > 0 => {
                        self.frame = n;
                        self.dec.decoded(n)
                    }
                    _ => self.dec.conceal(self.frame),
                }
            }
            Pulled::Lost => self.dec.conceal(self.frame),
            // пара придуманных кадров сглаживает короткий провал
            Pulled::Empty if self.invented < 2 => {
                self.invented += 1;
                self.dec.conceal(self.frame)
            }
            Pulled::Empty => return false,
        };
        self.fifo.extend(pcm.chunks_exact(self.channels).map(|f| [f[0], f[self.channels - 1]]));
        true
    }

    /// Выбросить старое, оставив около `keep` сэмплов. Кадры всё равно раскодируются, чтобы не сбить состояние Opus.
    fn shrink(&mut self, keep: usize) {
        loop {
            let excess = self.fill().saturating_sub(keep);
            let n = excess.min(self.fifo.len().saturating_sub(2));
            self.fifo.drain(..n);
            if excess == n || self.jitter.lock().unwrap().pending() == 0 || !self.refill() {
                break;
            }
        }
        self.drift = NO_DRIFT;
    }
}
