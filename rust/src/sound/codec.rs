//! Кодеки звука: Opus (libopus) и PCM 16 бит.

use opus::{Application, Bitrate, Channels, Signal};

use super::{CODEC_PCM, Params, RATE};

/// 120 мс — самый длинный пакет Opus.
const MAX_FRAME: usize = 5760;

fn layout(channels: usize) -> Channels {
    if channels == 1 { Channels::Mono } else { Channels::Stereo }
}

pub(super) enum Encoder {
    Pcm,
    Opus(opus::Encoder),
}

impl Encoder {
    pub fn new(p: &Params) -> opus::Result<Self> {
        if p.codec == CODEC_PCM {
            return Ok(Self::Pcm);
        }
        let mut e = opus::Encoder::new(RATE as u32, layout(p.channels), Application::LowDelay)?;
        e.set_bitrate(Bitrate::Bits(p.bitrate))?;
        e.set_complexity(8)?;
        e.set_signal(Signal::Music)?;
        e.set_vbr(true)?;
        e.set_vbr_constraint(true)?;
        Ok(Self::Opus(e))
    }

    /// Дописать к `out` закодированный кадр (каналы чередуются).
    pub fn encode(&mut self, pcm: &[f32], out: &mut Vec<u8>) -> opus::Result<()> {
        match self {
            // приведение as само ограничивает значение пределами i16
            Self::Pcm => out.extend(pcm.iter().flat_map(|v| ((v * 32767.0).round() as i16).to_le_bytes())),
            Self::Opus(e) => {
                let start = out.len();
                out.resize(start + pcm.len() * 2 + 64, 0);
                let n = e.encode_float(pcm, &mut out[start..])?;
                out.truncate(start + n);
            }
        }
        Ok(())
    }
}

enum Kind {
    Pcm { last: Vec<f32>, lost: bool },
    Opus(opus::Decoder),
}

pub(super) struct Decoder {
    kind: Kind,
    channels: usize,
    buf: Vec<f32>,
}

impl Decoder {
    pub fn new(p: &Params) -> opus::Result<Self> {
        let kind =
            if p.codec == CODEC_PCM { Kind::Pcm { last: vec![], lost: false } } else { Kind::Opus(opus::Decoder::new(RATE as u32, layout(p.channels))?) };
        Ok(Self { kind, channels: p.channels, buf: vec![0.0; MAX_FRAME * p.channels] })
    }

    /// Раскодировать пакет: сколько сэмплов готово, сами они — в `decoded`. None — пакет испорчен.
    pub fn decode(&mut self, data: &[u8]) -> Option<usize> {
        let ch = self.channels;
        match &mut self.kind {
            Kind::Pcm { last, lost } => {
                let frames = (data.len() / 2).min(self.buf.len()) / ch;
                let out = &mut self.buf[..frames * ch];
                for (o, b) in out.iter_mut().zip(data.as_chunks::<2>().0) {
                    *o = f32::from(i16::from_le_bytes(*b)) / 32768.0;
                }
                last.clear();
                last.extend_from_slice(out);
                // после пропуска звук входит плавно (2 мс), иначе слышен щелчок
                if std::mem::take(lost) {
                    let ramp = frames.min(96);
                    for (f, frame) in out[..ramp * ch].chunks_exact_mut(ch).enumerate() {
                        frame.iter_mut().for_each(|v| *v *= (f + 1) as f32 / (ramp + 1) as f32);
                    }
                }
                Some(frames)
            }
            // пустой пакет для libopus — это просьба замаскировать потерю на весь буфер
            Kind::Opus(d) if !data.is_empty() => d.decode_float(data, &mut self.buf, false).ok(),
            Kind::Opus(_) => None,
        }
    }

    /// Первые `frames` сэмплов последнего раскодированного кадра.
    pub fn decoded(&self, frames: usize) -> &[f32] {
        &self.buf[..frames * self.channels]
    }

    /// Замаскировать потерянный кадр длиной `frames`.
    pub fn conceal(&mut self, frames: usize) -> &[f32] {
        let ch = self.channels;
        let out = &mut self.buf[..frames.min(MAX_FRAME) * ch];
        match &mut self.kind {
            Kind::Pcm { last, lost } => {
                out.fill(0.0);
                // последний кадр задом наперёд с затуханием до тишины: на стыке нет скачка
                if !std::mem::replace(lost, true) {
                    let n = last.len() / ch;
                    for (f, (o, s)) in out.chunks_exact_mut(ch).zip(last.chunks_exact(ch).rev()).enumerate() {
                        let gain = 1.0 - (f + 1) as f32 / n as f32;
                        o.iter_mut().zip(s).for_each(|(o, s)| *o = s * gain);
                    }
                }
            }
            Kind::Opus(d) => {
                if d.decode_float(&[], out, false).is_err() {
                    out.fill(0.0);
                }
            }
        }
        out
    }
}
