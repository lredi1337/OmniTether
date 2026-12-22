//! Декодер H.264 из Media Foundation: отдаёт кадры NV12 без задержки и без лишних копий.

use std::{mem::ManuallyDrop, slice};

use windows::{
    Win32::{
        Foundation::E_FAIL,
        Media::MediaFoundation::{
            CMSH264DecoderMFT, IMFMediaBuffer, IMFSample, IMFTransform, MF_E_NOTACCEPTING, MF_E_TRANSFORM_NEED_MORE_INPUT, MF_E_TRANSFORM_STREAM_CHANGE,
            MF_LOW_LATENCY, MF_MT_DEFAULT_STRIDE, MF_MT_FRAME_SIZE, MF_MT_INTERLACE_MODE, MF_MT_MAJOR_TYPE, MF_MT_MINIMUM_DISPLAY_APERTURE, MF_MT_SUBTYPE,
            MF_VERSION, MFCreateMediaType, MFCreateMemoryBuffer, MFCreateSample, MFMediaType_Video, MFSTARTUP_LITE, MFShutdown, MFStartup,
            MFT_MESSAGE_COMMAND_FLUSH, MFT_MESSAGE_NOTIFY_BEGIN_STREAMING, MFT_MESSAGE_NOTIFY_START_OF_STREAM, MFT_OUTPUT_DATA_BUFFER,
            MFT_OUTPUT_STREAM_CAN_PROVIDE_SAMPLES, MFT_OUTPUT_STREAM_PROVIDES_SAMPLES, MFVideoArea, MFVideoFormat_H264, MFVideoFormat_NV12,
            MFVideoInterlace_Progressive,
        },
        System::{
            Com::{CLSCTX_INPROC_SERVER, CoCreateInstance},
            LibraryLoader::{LOAD_LIBRARY_SEARCH_SYSTEM32, LoadLibraryExW},
        },
    },
    core::{Error, Result, w},
};

use crate::win::Com;

/// Кадр NV12: плоскость яркости, за ней цветность вдвое меньшей высоты. Действителен только во время вызова.
pub struct Frame<'a> {
    pub y: &'a [u8],
    pub uv: &'a [u8],
    /// Байт в строке обеих плоскостей.
    pub stride: usize,
    pub width: usize,
    pub height: usize,
}

/// Размер буфера декодера и его видимая часть: 1080 строк он хранит как 1088.
#[derive(Default)]
struct Layout {
    rows: usize,
    stride: usize,
    width: usize,
    height: usize,
}

struct Mf;
impl Drop for Mf {
    fn drop(&mut self) {
        // SAFETY: парный MFStartup удался
        let _ = unsafe { MFShutdown() };
    }
}

pub struct Decoder {
    // порядок полей — порядок уничтожения
    t: IMFTransform,
    out: Option<IMFSample>,
    layout: Layout,
    _mf: Mf,
    _com: Com,
}

fn sample(size: usize) -> Result<(IMFSample, IMFMediaBuffer)> {
    // SAFETY: обычные вызовы COM
    unsafe {
        let (s, b) = (MFCreateSample()?, MFCreateMemoryBuffer(size as u32)?);
        s.AddBuffer(&b)?;
        Ok((s, b))
    }
}

impl Decoder {
    /// Есть ли в Windows Media Foundation: в редакции N её ставят отдельно. Без проверки первый же вызов уронил бы программу.
    pub fn supported() -> bool {
        // SAFETY: системная библиотека из System32; остаётся загруженной
        unsafe { LoadLibraryExW(w!("mfplat.dll"), None, LOAD_LIBRARY_SEARCH_SYSTEM32) }.is_ok()
    }

    /// `width` и `height` — подсказка: настоящий размер декодер берёт из потока. Живёт в одном потоке.
    pub fn new(width: u32, height: u32) -> Result<Self> {
        let com = Com::new();
        // SAFETY: обычные вызовы COM; типы и указатели живут до конца вызова
        unsafe {
            MFStartup(MF_VERSION, MFSTARTUP_LITE)?;
            let mf = Mf;
            let t: IMFTransform = CoCreateInstance(&CMSH264DecoderMFT, None, CLSCTX_INPROC_SERVER)?;
            t.GetAttributes()?.SetUINT32(&MF_LOW_LATENCY, 1)?;
            let input = MFCreateMediaType()?;
            input.SetGUID(&MF_MT_MAJOR_TYPE, &MFMediaType_Video)?;
            input.SetGUID(&MF_MT_SUBTYPE, &MFVideoFormat_H264)?;
            input.SetUINT32(&MF_MT_INTERLACE_MODE, MFVideoInterlace_Progressive.0 as u32)?;
            if width > 0 && height > 0 {
                input.SetUINT64(&MF_MT_FRAME_SIZE, u64::from(width) << 32 | u64::from(height))?;
            }
            t.SetInputType(0, &input, 0)?;
            let mut d = Self { t, out: None, layout: Layout::default(), _mf: mf, _com: com };
            d.choose_nv12()?;
            d.t.ProcessMessage(MFT_MESSAGE_NOTIFY_BEGIN_STREAMING, 0)?;
            d.t.ProcessMessage(MFT_MESSAGE_NOTIFY_START_OF_STREAM, 0)?;
            Ok(d)
        }
    }

    fn choose_nv12(&mut self) -> Result<()> {
        // SAFETY: указатели ведут на живые переменные нужного размера
        unsafe {
            for i in 0.. {
                let ty = self.t.GetOutputAvailableType(0, i)?; // типы кончились — ошибка
                if ty.GetGUID(&MF_MT_SUBTYPE)? != MFVideoFormat_NV12 {
                    continue;
                }
                self.t.SetOutputType(0, &ty, 0)?;
                let size = ty.GetUINT64(&MF_MT_FRAME_SIZE)?;
                let (w, h) = ((size >> 32) as usize, size as u32 as usize);
                let stride = ty.GetUINT32(&MF_MT_DEFAULT_STRIDE).map_or(w, |s| usize::try_from(s as i32).unwrap_or(0).max(w));
                let mut area = MFVideoArea::default();
                let bytes = slice::from_raw_parts_mut((&raw mut area).cast::<u8>(), size_of::<MFVideoArea>());
                let (mut vw, mut vh) = (w, h);
                if ty.GetBlob(&MF_MT_MINIMUM_DISPLAY_APERTURE, bytes, None).is_ok() && area.Area.cx > 0 && area.Area.cy > 0 {
                    (vw, vh) = (w.min(area.Area.cx as usize), h.min(area.Area.cy as usize));
                }
                self.layout = Layout { rows: h, stride, width: vw & !1, height: vh & !1 };
                self.out = None;
                return Ok(());
            }
        }
        Err(E_FAIL.into())
    }

    /// Подать один кадр (Annex B). `show` получает готовые кадры — обычно сразу этот же.
    pub fn decode(&mut self, data: &[u8], pts_us: u64, mut show: impl FnMut(&Frame)) -> Result<()> {
        let (s, b) = sample(data.len())?;
        // SAFETY: буфер создан размером data.len() и заблокирован на время копирования
        unsafe {
            let mut p = std::ptr::null_mut();
            b.Lock(&mut p, None, None)?;
            p.copy_from_nonoverlapping(data.as_ptr(), data.len());
            b.Unlock()?;
            b.SetCurrentLength(data.len() as u32)?;
            s.SetSampleTime(pts_us.wrapping_mul(10) as i64)?;
            s.SetSampleDuration(333_333)?;
            match self.t.ProcessInput(0, &s, 0) {
                Err(e) if e.code() == MF_E_NOTACCEPTING => {
                    self.drain(&mut show)?;
                    self.t.ProcessInput(0, &s, 0)?;
                }
                r => r?,
            }
        }
        self.drain(&mut show)
    }

    fn drain(&mut self, show: &mut impl FnMut(&Frame)) -> Result<()> {
        for _ in 0..16 {
            // SAFETY: структуры живут до конца вызова, ссылки из ManuallyDrop освобождаются ровно один раз
            let (result, ready) = unsafe {
                let info = self.t.GetOutputStreamInfo(0)?;
                let theirs = (MFT_OUTPUT_STREAM_PROVIDES_SAMPLES.0 | MFT_OUTPUT_STREAM_CAN_PROVIDE_SAMPLES.0) as u32;
                if info.dwFlags & theirs == 0 && self.out.is_none() {
                    let size = (info.cbSize as usize).max(self.layout.stride * self.layout.rows * 3 / 2);
                    self.out = Some(sample(size)?.0);
                }
                if let Some(s) = &self.out {
                    s.GetBufferByIndex(0)?.SetCurrentLength(0)?; // занятый буфер декодер не примет
                }
                let mut status = 0;
                let mut buf = [MFT_OUTPUT_DATA_BUFFER { pSample: ManuallyDrop::new(self.out.clone()), ..Default::default() }];
                let r = self.t.ProcessOutput(0, &mut buf, &mut status);
                let [b] = buf;
                drop(ManuallyDrop::into_inner(b.pEvents));
                (r, ManuallyDrop::into_inner(b.pSample))
            };
            match result {
                Ok(()) => {}
                Err(e) if e.code() == MF_E_TRANSFORM_NEED_MORE_INPUT => return Ok(()),
                Err(e) if e.code() == MF_E_TRANSFORM_STREAM_CHANGE => {
                    self.choose_nv12()?;
                    continue;
                }
                Err(e) => return Err(e),
            }
            self.show(&ready.ok_or_else(|| Error::from(E_FAIL))?, show)?;
        }
        Ok(())
    }

    fn show(&self, s: &IMFSample, show: &mut impl FnMut(&Frame)) -> Result<()> {
        let l = &self.layout;
        // SAFETY: буфер заблокирован, пока жив срез; длину сообщил сам буфер
        unsafe {
            let buf = s.ConvertToContiguousBuffer()?;
            let (mut p, mut len) = (std::ptr::null_mut(), 0);
            buf.Lock(&mut p, None, Some(&mut len))?;
            let data = slice::from_raw_parts(p, len as usize);
            let luma = l.stride * l.rows;
            if l.width > 0 && l.height > 0 && data.len() >= luma * 3 / 2 {
                show(&Frame { y: &data[..luma], uv: &data[luma..], stride: l.stride, width: l.width, height: l.height });
            }
            buf.Unlock()
        }
    }

    /// Забыть всё принятое (после потерь); дальше нужен ключевой кадр.
    pub fn flush(&self) {
        // SAFETY: сообщение без параметров
        let _ = unsafe { self.t.ProcessMessage(MFT_MESSAGE_COMMAND_FLUSH, 0) };
    }
}
