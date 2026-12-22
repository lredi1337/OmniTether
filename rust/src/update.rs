//! Есть ли на GitHub выпуск новее. Только по нажатию; о компьютере ничего не сообщает.

use std::{ffi::c_void, io, ptr::null};

use windows_sys::Win32::Networking::WinHttp::{
    INTERNET_DEFAULT_HTTPS_PORT, WINHTTP_ACCESS_TYPE_AUTOMATIC_PROXY, WINHTTP_FLAG_SECURE, WINHTTP_QUERY_FLAG_NUMBER, WINHTTP_QUERY_STATUS_CODE,
    WinHttpCloseHandle, WinHttpConnect, WinHttpOpen, WinHttpOpenRequest, WinHttpQueryHeaders, WinHttpReadData, WinHttpReceiveResponse, WinHttpSendRequest,
    WinHttpSetTimeouts,
};

use crate::win::wide;

pub const PAGE: &str = "https://github.com/lredi1337/OmniTether/releases/latest";
const HOST: &str = "api.github.com";
const PATH: &str = "/repos/lredi1337/OmniTether/releases/latest";

pub type Version = [u32; 3];

pub fn current() -> Version {
    parse(env!("CARGO_PKG_VERSION")).expect("номер версии из Cargo.toml")
}

pub fn show(v: Version) -> String {
    format!("{}.{}.{}", v[0], v[1], v[2])
}

/// «v0.4.0» → [0, 4, 0].
fn parse(tag: &str) -> Option<Version> {
    let mut parts = tag.trim_start_matches('v').split('.').map(|p| p.parse().ok());
    let v = [parts.next()??, parts.next()??, parts.next().unwrap_or(Some(0))?];
    parts.next().is_none().then_some(v)
}

/// Номер последнего выпуска.
pub fn latest() -> io::Result<Version> {
    let body: serde_json::Value = serde_json::from_slice(&get()?)?;
    body["tag_name"].as_str().and_then(parse).ok_or_else(|| io::Error::other("непонятный номер версии"))
}

struct Handle(*mut c_void);
impl Handle {
    fn new(h: *mut c_void) -> io::Result<Self> {
        if h.is_null() { Err(io::Error::last_os_error()) } else { Ok(Self(h)) }
    }
}
impl Drop for Handle {
    fn drop(&mut self) {
        // SAFETY: дескриптор наш и закрывается один раз
        unsafe { WinHttpCloseHandle(self.0) };
    }
}

fn check(ok: i32) -> io::Result<()> {
    if ok == 0 { Err(io::Error::last_os_error()) } else { Ok(()) }
}

fn get() -> io::Result<Vec<u8>> {
    let (agent, host, path) = (wide("OmniTether"), wide(HOST), wide(PATH)); // без имени программы GitHub не отвечает
    // SAFETY: строки заканчиваются нулём и живут до конца функции; размеры буферов переданы верно
    unsafe {
        let session = Handle::new(WinHttpOpen(agent.as_ptr(), WINHTTP_ACCESS_TYPE_AUTOMATIC_PROXY, null(), null(), 0))?;
        check(WinHttpSetTimeouts(session.0, 10_000, 10_000, 10_000, 10_000))?;
        let server = Handle::new(WinHttpConnect(session.0, host.as_ptr(), INTERNET_DEFAULT_HTTPS_PORT, 0))?;
        let request = Handle::new(WinHttpOpenRequest(server.0, null(), path.as_ptr(), null(), null(), null(), WINHTTP_FLAG_SECURE))?;
        check(WinHttpSendRequest(request.0, null(), 0, null(), 0, 0, 0))?;
        check(WinHttpReceiveResponse(request.0, std::ptr::null_mut()))?;
        let (mut status, mut size) = (0u32, 4u32);
        let what = WINHTTP_QUERY_STATUS_CODE | WINHTTP_QUERY_FLAG_NUMBER;
        check(WinHttpQueryHeaders(request.0, what, null(), (&raw mut status).cast(), &mut size, std::ptr::null_mut()))?;
        if status != 200 {
            return Err(io::Error::other(format!("GitHub ответил {status}")));
        }
        let (mut body, mut part) = (vec![], [0u8; 8192]);
        loop {
            let mut n = 0;
            check(WinHttpReadData(request.0, part.as_mut_ptr().cast(), part.len() as u32, &mut n))?;
            if n == 0 {
                return Ok(body);
            }
            body.extend(&part[..n as usize]);
            if body.len() > 1 << 20 {
                return Err(io::Error::other("слишком длинный ответ"));
            }
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn versions() {
        assert_eq!(parse("v0.4.0"), Some([0, 4, 0]));
        assert_eq!(parse("1.2"), Some([1, 2, 0]));
        assert!(["", "v", "1", "1.x", "1.2.3.4", "1.2.3-beta"].iter().all(|t| parse(t).is_none()));
        assert!(parse("v0.10.0") > parse("0.9.9"));
        assert_eq!(show(current()), env!("CARGO_PKG_VERSION"));
    }
}
