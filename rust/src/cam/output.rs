//! Общая память с последним кадром, откуда его берёт фильтр камеры внутри Zoom, Discord и браузеров.
//! Разметка — native/common/ctshared.h и protocol/CAM.md, раздел 6.

use std::{
    ffi::c_void,
    mem::offset_of,
    process,
    sync::{
        Mutex,
        atomic::{AtomicI32, AtomicI64, AtomicU32, Ordering::SeqCst, fence},
    },
    time::Duration,
};

use windows::{
    Win32::{
        Foundation::{CloseHandle, HANDLE, HLOCAL, INVALID_HANDLE_VALUE, LocalFree},
        Security::{
            Authorization::{ConvertSidToStringSidW, ConvertStringSecurityDescriptorToSecurityDescriptorW},
            GetTokenInformation, PSECURITY_DESCRIPTOR, PSID, SECURITY_ATTRIBUTES, TOKEN_GROUPS, TOKEN_INFORMATION_CLASS, TOKEN_QUERY, TOKEN_USER, TokenGroups,
            TokenUser,
        },
        System::{
            Memory::{CreateFileMappingW, FILE_MAP_ALL_ACCESS, MEMORY_MAPPED_VIEW_ADDRESS, MapViewOfFile, PAGE_READWRITE, UnmapViewOfFile},
            SystemInformation::GetTickCount64,
            Threading::{GetCurrentProcess, OpenProcessToken},
        },
    },
    core::{Error, HSTRING, PWSTR, Result},
};

use super::{Frame, Screen, View};

const MAX_WIDTH: usize = 3840;
const MAX_HEIGHT: usize = 2160;
const DATA_OFFSET: usize = 256;
const SIZE: usize = DATA_OFFSET + MAX_WIDTH * MAX_HEIGHT * 3 / 2;
const FRAME_NAME: &str = "CamTetherFrame_v1";
const READERS_NAME: &str = "CamTetherReaders_v1";
const READ: u32 = 4;
const WRITE: u32 = 2;

#[repr(C)]
struct Header {
    magic: AtomicU32,
    data_offset: AtomicU32,
    /// Нечётное — кадр сейчас пишется.
    seq: AtomicI32,
    width: AtomicU32,
    height: AtomicU32,
    rotation: AtomicI32,
    mirror: AtomicI32,
    fps: AtomicU32,
    /// GetTickCount64 записи; 0 — трансляции нет.
    write_tick: AtomicI64,
    writer_pid: AtomicU32,
    /// Заставка без кадров: 0 — «Откройте CamTether на телефоне», 1 — «Включаем камеру телефона…».
    state: AtomicU32,
}
const _: () = assert!(offset_of!(Header, write_tick) == 32 && offset_of!(Header, state) == 44);

#[repr(C)]
struct Readers {
    magic: AtomicU32,
    _pad: u32,
    /// Когда кадр в последний раз читал какой-либо фильтр.
    read_tick: AtomicI64,
}

fn tick() -> i64 {
    // SAFETY: вызов без параметров
    unsafe { GetTickCount64() as i64 }
}

/// Именованная общая память.
struct Mapping {
    handle: HANDLE,
    view: MEMORY_MAPPED_VIEW_ADDRESS,
}
// SAFETY: дескриптор и адрес не привязаны к потоку; кто пишет данные, решает SharedCamera
unsafe impl Send for Mapping {}
unsafe impl Sync for Mapping {}

impl Mapping {
    /// `rights` получают все программы этого входа пользователя, в том числе песочницы браузеров; `label` — метка целостности.
    fn new(name: &str, size: usize, rights: u32, label: &str) -> Result<Self> {
        let everyone = logon_sids().map_or_else(|| format!("(A;;{rights:#x};;;WD)"), |(user, logon)| format!("(A;;GA;;;{user})(A;;{rights:#x};;;{logon})"));
        let sddl = HSTRING::from(format!("D:(A;;GA;;;SY)(A;;GA;;;OW)(A;;GA;;;BA){everyone}(A;;{rights:#x};;;AC)S:{label}"));
        let mut sd = PSECURITY_DESCRIPTOR::default();
        // SAFETY: описатель живёт до LocalFree, строки — до конца вызовов; MapViewOfFile сама проверяет, что объект не меньше size
        unsafe {
            ConvertStringSecurityDescriptorToSecurityDescriptorW(&sddl, 1, &mut sd, None)?;
            let sa = SECURITY_ATTRIBUTES { nLength: size_of::<SECURITY_ATTRIBUTES>() as u32, lpSecurityDescriptor: sd.0, bInheritHandle: false.into() };
            let handle = CreateFileMappingW(INVALID_HANDLE_VALUE, Some(&sa), PAGE_READWRITE, 0, size as u32, &HSTRING::from(name));
            LocalFree(Some(HLOCAL(sd.0)));
            let handle = handle?;
            let view = MapViewOfFile(handle, FILE_MAP_ALL_ACCESS, 0, 0, size);
            if view.Value.is_null() {
                let e = Error::from_thread();
                let _ = CloseHandle(handle);
                return Err(e);
            }
            Ok(Self { handle, view })
        }
    }

    fn at<T>(&self) -> *mut T {
        self.view.Value.cast()
    }
}

impl Drop for Mapping {
    fn drop(&mut self) {
        // SAFETY: и адрес, и дескриптор получены в new и больше не нужны
        unsafe {
            let _ = UnmapViewOfFile(self.view);
            let _ = CloseHandle(self.handle);
        }
    }
}

/// SID пользователя и SID входа. Второй есть у всех программ этого входа, но не у других пользователей компьютера.
fn logon_sids() -> Option<(String, String)> {
    const SE_GROUP_LOGON_ID: u32 = 0xC000_0000;
    // SAFETY: буферы выровнены по u64 и имеют размер, который назвала сама Windows; SID лежат внутри них
    unsafe {
        let mut token = HANDLE::default();
        OpenProcessToken(GetCurrentProcess(), TOKEN_QUERY, &mut token).ok()?;
        let info = |class: TOKEN_INFORMATION_CLASS| {
            let mut n = 0;
            let _ = GetTokenInformation(token, class, None, 0, &mut n);
            let mut buf = vec![0u64; (n as usize).div_ceil(8)];
            GetTokenInformation(token, class, Some(buf.as_mut_ptr().cast::<c_void>()), n, &mut n).ok()?;
            (n > 0).then_some(buf)
        };
        let (user, groups) = (info(TokenUser), info(TokenGroups));
        let _ = CloseHandle(token);
        let (user, groups) = (user?, groups?);
        let text = |sid: PSID| {
            let mut s = PWSTR::null();
            ConvertSidToStringSidW(sid, &mut s).ok()?;
            let out = s.to_string().ok();
            LocalFree(Some(HLOCAL(s.0.cast())));
            out
        };
        let g = groups.as_ptr().cast::<TOKEN_GROUPS>();
        let list = std::slice::from_raw_parts((&raw const (*g).Groups).cast::<windows::Win32::Security::SID_AND_ATTRIBUTES>(), (*g).GroupCount as usize);
        let logon = list.iter().find(|g| g.Attributes & SE_GROUP_LOGON_ID == SE_GROUP_LOGON_ID)?;
        Some((text((*user.as_ptr().cast::<TOKEN_USER>()).User.Sid)?, text(logon.Sid)?))
    }
}

/// Запись кадров для виртуальной камеры.
pub struct SharedCamera {
    frame: Mapping,
    /// Без отметок читателей камера работает, но телефон не узнает, что её открыли.
    readers: Option<Mapping>,
    /// Пишет всегда кто-то один.
    writing: Mutex<()>,
}

impl SharedCamera {
    pub fn open() -> Result<Self> {
        Self::named("")
    }

    fn named(suffix: &str) -> Result<Self> {
        // программы читают кадр, но не пишут; отметку читателя ставят и браузеры с низким уровнем целостности
        let frame = Mapping::new(&format!("{FRAME_NAME}{suffix}"), SIZE, READ, "(ML;;NW;;;LW)")?;
        let readers = Mapping::new(&format!("{READERS_NAME}{suffix}"), 64, READ | WRITE, "(ML;;;;;LW)").ok();
        let me = Self { frame, readers, writing: Mutex::new(()) };
        let h = me.header();
        // прошлый запуск могли завершить посреди записи: камера вечно ждала бы её конца
        if h.seq.load(SeqCst) & 1 == 1 {
            h.seq.fetch_add(1, SeqCst);
        }
        h.data_offset.store(DATA_OFFSET as u32, SeqCst);
        h.write_tick.store(0, SeqCst);
        h.state.store(0, SeqCst);
        h.writer_pid.store(process::id(), SeqCst);
        h.magic.store(u32::from_le_bytes(*b"CTF1"), SeqCst);
        if let Some(r) = me.marks() {
            r.magic.store(u32::from_le_bytes(*b"CDR1"), SeqCst);
        }
        Ok(me)
    }

    fn header(&self) -> &Header {
        // SAFETY: область больше заголовка, выровнена по странице и живёт вместе с self; все поля атомарные
        unsafe { &*self.frame.at() }
    }

    fn marks(&self) -> Option<&Readers> {
        // SAFETY: то же, что для заголовка
        self.readers.as_ref().map(|m| unsafe { &*m.at() })
    }
}

impl Screen for SharedCamera {
    fn show(&self, f: &Frame, view: View) {
        if f.width > MAX_WIDTH || f.height > MAX_HEIGHT {
            return;
        }
        let _one = self.writing.lock().unwrap();
        let h = self.header();
        h.seq.fetch_add(1, SeqCst);
        fence(SeqCst);
        h.width.store(f.width as u32, SeqCst);
        h.height.store(f.height as u32, SeqCst);
        h.rotation.store(view.rotation, SeqCst);
        h.mirror.store(view.mirror.into(), SeqCst);
        h.fps.store(view.fps, SeqCst);
        let rows = f.y.chunks(f.stride).take(f.height).chain(f.uv.chunks(f.stride).take(f.height / 2));
        for (i, row) in rows.enumerate() {
            // SAFETY: всего width × height × 3/2 байт, а это не больше SIZE − DATA_OFFSET; срез строки проверяет её длину
            unsafe { self.frame.at::<u8>().add(DATA_OFFSET + i * f.width).copy_from_nonoverlapping(row[..f.width].as_ptr(), f.width) };
        }
        h.write_tick.store(tick(), SeqCst);
        fence(SeqCst);
        h.seq.fetch_add(1, SeqCst);
    }

    fn idle(&self) {
        let _one = self.writing.lock().unwrap();
        self.header().write_tick.store(0, SeqCst);
    }

    fn set_starting(&self, on: bool) {
        self.header().state.store(on.into(), SeqCst);
    }

    fn last_read(&self) -> Option<Duration> {
        let t = self.marks()?.read_tick.load(SeqCst);
        // время из будущего — мусор: значит, никто не читал
        (t > 0).then(|| u64::try_from(tick() + 1000 - t).ok()).flatten().map(|ms| Duration::from_millis(ms.saturating_sub(1000)))
    }
}

impl Drop for SharedCamera {
    fn drop(&mut self) {
        self.set_starting(false);
        self.idle();
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn layout_matches_filter() {
        let suffix = format!("_test_{}", process::id());
        let cam = SharedCamera::named(&suffix).unwrap();
        // кадр 4×2 со строками по 6 байт: выравнивание не должно попасть в общую память
        let (y, uv) = ([1, 2, 3, 4, 99, 99, 5, 6, 7, 8, 99, 99], [10, 11, 12, 13, 99, 99]);
        cam.show(&Frame { y: &y, uv: &uv, stride: 6, width: 4, height: 2 }, View { rotation: 90, mirror: true, fps: 30 });

        let seen = Mapping::new(&format!("{FRAME_NAME}{suffix}"), SIZE, READ, "(ML;;NW;;;LW)").unwrap();
        // SAFETY: область не меньше SIZE, пока никто не пишет
        let b = unsafe { std::slice::from_raw_parts(seen.at::<u8>(), SIZE) };
        let word = |i: usize| i32::from_le_bytes(b[i..i + 4].try_into().unwrap());
        assert_eq!(&b[..4], b"CTF1");
        assert_eq!([4, 8, 12, 16, 20, 24, 28].map(word), [256, 2, 4, 2, 90, 1, 30]);
        assert_eq!(word(40), process::id() as i32);
        assert_eq!(b[256..268], [1, 2, 3, 4, 5, 6, 7, 8, 10, 11, 12, 13]);
        assert!(tick() - i64::from_le_bytes(b[32..40].try_into().unwrap()) < 1000);
        cam.set_starting(true);
        cam.idle();
        assert_eq!((word(32), word(36), word(44)), (0, 0, 1));

        assert_eq!(cam.last_read(), None);
        cam.marks().unwrap().read_tick.store(tick() - 500, SeqCst);
        assert!(cam.last_read().is_some_and(|d| (500..900).contains(&d.as_millis())));
        cam.marks().unwrap().read_tick.store(tick() + 60_000, SeqCst);
        assert_eq!(cam.last_read(), None);
    }
}
