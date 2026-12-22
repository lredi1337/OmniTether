//! Мелочи Windows: время, имя компьютера, DPAPI.

use std::{
    marker::PhantomData,
    net::{Shutdown, TcpStream},
    os::windows::io::AsRawSocket,
    ptr::{null, null_mut},
};

use windows::Win32::System::Com::{COINIT_MULTITHREADED, CoInitializeEx, CoUninitialize};
use windows_sys::Win32::{
    Foundation::{HANDLE, LocalFree},
    Security::Cryptography::{CRYPT_INTEGER_BLOB, CRYPTPROTECT_UI_FORBIDDEN, CryptProtectData, CryptUnprotectData},
    System::{IO::CancelIoEx, SystemInformation::GetLocalTime},
};
use zeroize::Zeroizing;

/// Строка UTF-16 с нулём на конце.
pub fn wide(s: &str) -> Vec<u16> {
    s.encode_utf16().chain([0]).collect()
}

/// Местное время без пояса: так оно записано и в файлах прежних версий.
pub fn now_iso() -> String {
    // SAFETY: функция только заполняет переданную структуру из чисел
    let t = unsafe {
        let mut t = std::mem::zeroed();
        GetLocalTime(&mut t);
        t
    };
    format!("{:04}-{:02}-{:02}T{:02}:{:02}:{:02}", t.wYear, t.wMonth, t.wDay, t.wHour, t.wMinute, t.wSecond)
}

pub fn computer_name() -> String {
    std::env::var("COMPUTERNAME").unwrap_or_else(|_| "PC".into())
}

/// Та же добавка, что в прежних версиях: иначе сохранённые ключи телефонов не прочитать.
const ENTROPY: &[u8] = b"CamTether trusted token v1";

fn blob(b: &[u8]) -> CRYPT_INTEGER_BLOB {
    CRYPT_INTEGER_BLOB { cbData: b.len() as u32, pbData: b.as_ptr().cast_mut() }
}

fn dpapi(data: &[u8], protect: bool) -> Option<Zeroizing<Vec<u8>>> {
    let (input, entropy) = (blob(data), blob(ENTROPY));
    let mut out = CRYPT_INTEGER_BLOB { cbData: 0, pbData: null_mut() };
    // SAFETY: входные буферы живут до конца вызова и не изменяются; выходной выделяет Windows, освобождаем его один раз
    unsafe {
        let ok = if protect {
            CryptProtectData(&input, null(), &entropy, null(), null(), CRYPTPROTECT_UI_FORBIDDEN, &mut out)
        } else {
            CryptUnprotectData(&input, null_mut(), &entropy, null(), null(), CRYPTPROTECT_UI_FORBIDDEN, &mut out)
        };
        if ok == 0 || out.pbData.is_null() {
            return None;
        }
        let v = Zeroizing::new(std::slice::from_raw_parts(out.pbData, out.cbData as usize).to_vec());
        std::ptr::write_bytes(out.pbData, 0, out.cbData as usize);
        LocalFree(out.pbData.cast());
        Some(v)
    }
}

/// Зашифровать для текущего пользователя Windows.
pub fn protect(data: &[u8]) -> Option<Vec<u8>> {
    dpapi(data, true).map(|v| v.to_vec())
}

pub fn unprotect(data: &[u8]) -> Option<Zeroizing<Vec<u8>>> {
    dpapi(data, false)
}

/// COM в этом потоке. Не `Send`: закрывать нужно там же, где открыли.
pub(crate) struct Com(bool, PhantomData<*const ()>);
impl Com {
    pub fn new() -> Self {
        // SAFETY: парный CoUninitialize вызывается в том же потоке
        Self(unsafe { CoInitializeEx(None, COINIT_MULTITHREADED) }.is_ok(), PhantomData)
    }
}
impl Drop for Com {
    fn drop(&mut self) {
        if self.0 {
            // SAFETY: инициализация в этом потоке удалась
            unsafe { CoUninitialize() };
        }
    }
}

/// Оборвать соединение и разбудить потоки, которые ждут на нём данных.
pub fn hang_up(tcp: &TcpStream) {
    let _ = tcp.shutdown(Shutdown::Both);
    // в Windows shutdown не прерывает уже начатое чтение; новые после него сразу завершаются ошибкой
    // SAFETY: сокет открыт, пока жива ссылка; null отменяет все операции этого сокета
    unsafe { CancelIoEx(tcp.as_raw_socket() as HANDLE, null()) };
}

#[cfg(test)]
mod tests {
    use std::{io::Read, net::TcpListener, sync::mpsc, thread, time::Duration};

    use super::*;

    #[test]
    fn hang_up_wakes_reader() {
        let l = TcpListener::bind("127.0.0.1:0").unwrap();
        let _phone = TcpStream::connect(l.local_addr().unwrap()).unwrap();
        let tcp = std::sync::Arc::new(l.accept().unwrap().0);
        let (done, wait) = mpsc::channel();
        let reader = tcp.clone();
        thread::spawn(move || done.send((&*reader).read(&mut [0; 8]).is_ok_and(|n| n > 0)));
        thread::sleep(Duration::from_millis(100));
        hang_up(&tcp);
        assert_eq!(wait.recv_timeout(Duration::from_secs(2)), Ok(false), "поток чтения не проснулся");
    }
}
