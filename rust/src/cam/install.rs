//! Установка виртуальной камеры: фильтр DirectShow (native/cam) вшит в exe и регистрируется для текущего пользователя.

use std::{
    fs, io,
    os::windows::process::CommandExt,
    path::{Path, PathBuf},
    process::{Command, ExitStatus},
};

use ring::digest::{Context, SHA256};
use windows::{
    Win32::System::Registry::{HKEY_CURRENT_USER, REG_ROUTINE_FLAGS, RRF_RT_REG_SZ, RRF_SUBKEY_WOW6432KEY, RRF_SUBKEY_WOW6464KEY, RegGetValueW},
    core::w,
};

use crate::crypto;

struct Filter {
    folder: &'static str,
    /// regsvr32 той же разрядности.
    system: &'static str,
    registry: REG_ROUTINE_FLAGS,
    dll: &'static [u8],
}

const FILTERS: [Filter; 2] = [
    Filter {
        folder: "x64",
        system: "System32",
        registry: RRF_SUBKEY_WOW6464KEY,
        // нет файла — сначала соберите его: native\build.ps1
        dll: include_bytes!("../../../native/bin/x64/CamTetherCam.dll"),
    },
    Filter { folder: "x86", system: "SysWOW64", registry: RRF_SUBKEY_WOW6432KEY, dll: include_bytes!("../../../native/bin/x86/CamTetherCam.dll") },
];

impl Filter {
    fn registered(&self) -> Option<PathBuf> {
        let mut buf = [0u16; 1024];
        let mut size = size_of_val(&buf) as u32;
        let key = w!(r"Software\Classes\CLSID\{5BF40252-FC5E-41A3-BE5F-83684746EB7C}\InprocServer32");
        // SAFETY: размер буфера передан в байтах; строка в ответе всегда заканчивается нулём
        let r = unsafe { RegGetValueW(HKEY_CURRENT_USER, key, None, RRF_RT_REG_SZ | self.registry, None, Some(buf.as_mut_ptr().cast()), Some(&mut size)) };
        r.ok().ok()?;
        let len = buf.iter().position(|&c| c == 0)?;
        Some(String::from_utf16_lossy(&buf[..len]).into())
    }

    /// Зарегистрирован именно этот фильтр, из какой бы папки он ни был.
    fn is_current(&self) -> bool {
        self.registered().is_some_and(|p| fs::read(p).is_ok_and(|d| d == self.dll))
    }

    /// regsvr32 только для текущего пользователя.
    fn regsvr32(&self, args: &[&str], dll: &Path) -> io::Result<ExitStatus> {
        const CREATE_NO_WINDOW: u32 = 0x0800_0000;
        let windows = std::env::var_os("SystemRoot").map_or_else(|| r"C:\Windows".into(), PathBuf::from);
        Command::new(windows.join(self.system).join("regsvr32.exe")).args(args).arg(dll).creation_flags(CREATE_NO_WINDOW).status()
    }

    fn install(&self, dir: &Path) -> io::Result<()> {
        let dir = dir.join(self.folder);
        let dll = dir.join("CamTetherCam.dll");
        if !fs::read(&dll).is_ok_and(|d| d == self.dll) {
            fs::create_dir_all(&dir)?;
            let temp = dir.join("CamTetherCam.dll.tmp");
            fs::write(&temp, self.dll)?;
            fs::rename(&temp, &dll)?;
        }
        let status = self.regsvr32(&["/s", "/n", "/i:user"], &dll)?;
        if !status.success() || !self.is_current() {
            return Err(io::Error::other(format!("regsvr32 ({}): {status}", self.folder)));
        }
        Ok(())
    }
}

/// Установить или обновить камеру. false — она уже на месте.
pub fn install() -> io::Result<bool> {
    if FILTERS.iter().all(Filter::is_current) {
        return Ok(false);
    }
    let local = std::env::var_os("LOCALAPPDATA").ok_or_else(|| io::Error::other("не найдена папка LOCALAPPDATA"))?;
    let root = PathBuf::from(local).join("CamTether").join("bin");
    let mut hash = Context::new(&SHA256);
    FILTERS.iter().for_each(|f| hash.update(f.dll));
    // папка зависит от содержимого: новая версия не мешает прежней, которую ещё держит открытой Zoom или браузер
    let dir = root.join(&crypto::hex(hash.finish().as_ref())[..12]);
    FILTERS.iter().try_for_each(|f| f.install(&dir))?;
    // прежние версии; занятые другими программами останутся до следующего обновления
    for old in fs::read_dir(&root)?.flatten().map(|e| e.path()).filter(|p| *p != dir) {
        let _ = fs::remove_dir_all(old);
    }
    Ok(true)
}

/// Видят ли камеру программы.
pub fn is_installed() -> bool {
    FILTERS[0].registered().is_some_and(|p| p.exists())
}

/// Убрать камеру из списка камер Windows. Файлы остаются: их могут держать открытые программы.
pub fn uninstall() -> io::Result<()> {
    for f in &FILTERS {
        let Some(dll) = f.registered() else { continue };
        let status = f.regsvr32(&["/s", "/u", "/n", "/i:user"], &dll)?;
        if f.registered().is_some() {
            return Err(io::Error::other(format!("камера осталась в реестре: regsvr32 ({}): {status}", f.folder)));
        }
    }
    Ok(())
}
