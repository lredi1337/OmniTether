//! Окружение программы: автозапуск, брандмауэр, сетевые адреса, USB-модем и adb.

use std::{
    ffi::OsString,
    io::Read,
    net::Ipv4Addr,
    os::windows::process::CommandExt,
    path::{Path, PathBuf},
    process::{Command, Stdio},
    sync::mpsc,
    thread::{self, sleep},
    time::{Duration, Instant},
};

use windows::Win32::{
    NetworkManagement::WindowsFirewall::{INetFwPolicy2, NET_FW_ACTION_ALLOW, NetFwPolicy2},
    System::Com::{CLSCTX_INPROC_SERVER, CoCreateInstance},
};
use windows_core::BSTR;
use windows_sys::Win32::{
    Foundation::{CloseHandle, ERROR_BUFFER_OVERFLOW, ERROR_SUCCESS, INVALID_HANDLE_VALUE, WAIT_OBJECT_0},
    NetworkManagement::{
        IpHelper::{
            GAA_FLAG_INCLUDE_GATEWAYS, GAA_FLAG_SKIP_ANYCAST, GAA_FLAG_SKIP_DNS_SERVER, GAA_FLAG_SKIP_MULTICAST, GetAdaptersAddresses,
            IF_TYPE_SOFTWARE_LOOPBACK, IF_TYPE_TUNNEL, IP_ADAPTER_ADDRESSES_LH,
        },
        Ndis::IfOperStatusUp,
    },
    Networking::WinSock::{AF_INET, SOCKADDR_IN, SOCKET_ADDRESS},
    System::{
        Diagnostics::ToolHelp::{CreateToolhelp32Snapshot, PROCESSENTRY32W, Process32FirstW, Process32NextW, TH32CS_SNAPPROCESS},
        Registry::{HKEY_CURRENT_USER, REG_SZ, RegDeleteKeyValueW, RegSetKeyValueW},
        Threading::{GetExitCodeProcess, OpenProcess, PROCESS_SYNCHRONIZE, PROCESS_TERMINATE, TerminateProcess, WaitForSingleObject},
    },
    UI::{
        Shell::{SEE_MASK_NOASYNC, SEE_MASK_NOCLOSEPROCESS, SHELLEXECUTEINFOW, ShellExecuteExW},
        WindowsAndMessaging::SW_HIDE,
    },
};

use crate::win::{Com, wide};

pub fn exe_path() -> String {
    std::env::current_exe().map(|p| p.to_string_lossy().into_owned()).unwrap_or_default()
}

// ───────── автозапуск ─────────

const RUN_KEY: &str = r"Software\Microsoft\Windows\CurrentVersion\Run";
/// С этим параметром программа запускается сразу в трей.
pub const MINIMIZED: &str = "--minimized";

/// Запускать программу вместе с Windows. Запись общая с версией на C#: действует та, что записана последней.
pub fn set_autostart(on: bool) -> std::io::Result<()> {
    set_run_value(RUN_KEY, on.then(|| format!("\"{}\" {MINIMIZED}", exe_path())))
}

fn set_run_value(key: &str, command: Option<String>) -> std::io::Result<()> {
    let (key, name) = (wide(key), wide("OmniTether"));
    // SAFETY: строки заканчиваются нулём и живут до конца вызова, размер данных — в байтах вместе с нулём
    let r = unsafe {
        match command.map(|c| wide(&c)) {
            Some(c) => RegSetKeyValueW(HKEY_CURRENT_USER, key.as_ptr(), name.as_ptr(), REG_SZ, c.as_ptr().cast(), size_of_val(&c[..]) as u32),
            None => match RegDeleteKeyValueW(HKEY_CURRENT_USER, key.as_ptr(), name.as_ptr()) {
                2 => 0, // записи и не было
                r => r,
            },
        }
    };
    if r == ERROR_SUCCESS { Ok(()) } else { Err(std::io::Error::from_raw_os_error(r as i32)) }
}

// ───────── сеть ─────────

/// Включённый сетевой адаптер с адресами IPv4.
#[derive(Debug, Default)]
pub struct Adapter {
    pub name: String,
    pub description: String,
    pub gateway: bool,
    pub addresses: Vec<Ipv4Addr>,
}

pub fn adapters() -> Vec<Adapter> {
    let flags = GAA_FLAG_INCLUDE_GATEWAYS | GAA_FLAG_SKIP_ANYCAST | GAA_FLAG_SKIP_MULTICAST | GAA_FLAG_SKIP_DNS_SERVER;
    let mut size = 16 << 10;
    let mut all = vec![];
    for _ in 0..4 {
        let mut buf = vec![0u64; size as usize / 8 + 1];
        size = size_of_val(&buf[..]) as u32;
        // SAFETY: буфер выровнен по 8 байт, его размер передан; список и строки лежат внутри буфера, а он живёт до конца разбора
        unsafe {
            match GetAdaptersAddresses(AF_INET.into(), flags, std::ptr::null(), buf.as_mut_ptr().cast(), &mut size) {
                ERROR_BUFFER_OVERFLOW => continue, // size теперь равен нужному
                ERROR_SUCCESS => {}
                _ => return all,
            }
            let mut next = buf.as_ptr().cast::<IP_ADAPTER_ADDRESSES_LH>();
            while let Some(a) = next.as_ref() {
                next = a.Next;
                if a.OperStatus != IfOperStatusUp || matches!(a.IfType, IF_TYPE_SOFTWARE_LOOPBACK | IF_TYPE_TUNNEL) {
                    continue;
                }
                let mut x = Adapter { name: text(a.FriendlyName), description: text(a.Description), ..Adapter::default() };
                let mut ip = a.FirstUnicastAddress;
                while let Some(i) = ip.as_ref() {
                    x.addresses.extend(address(&i.Address).filter(|a| !a.is_link_local()));
                    ip = i.Next;
                }
                let mut gateway = a.FirstGatewayAddress;
                while let Some(g) = gateway.as_ref() {
                    x.gateway |= address(&g.Address).is_some_and(|a| !a.is_unspecified());
                    gateway = g.Next;
                }
                all.push(x);
            }
        }
        break;
    }
    all
}

/// # Safety
/// `p` — null или строка, которая заканчивается нулём.
unsafe fn text(p: *const u16) -> String {
    if p.is_null() {
        return String::new();
    }
    // SAFETY: обещано вызывающим
    unsafe {
        let len = (0..).take_while(|&i| *p.add(i) != 0).count();
        String::from_utf16_lossy(std::slice::from_raw_parts(p, len))
    }
}

/// # Safety
/// Указатель внутри `a` — null или адрес, вид которого назван в его первом поле.
unsafe fn address(a: &SOCKET_ADDRESS) -> Option<Ipv4Addr> {
    // SAFETY: обещано вызывающим
    unsafe {
        let sa = a.lpSockaddr.as_ref()?;
        (sa.sa_family == AF_INET).then(|| Ipv4Addr::from_bits(u32::from_be((*a.lpSockaddr.cast::<SOCKADDR_IN>()).sin_addr.S_un.S_addr)))
    }
}

/// Адреса компьютера: сначала сети с выходом наружу, виртуальные — последними.
pub fn local_addresses(all: &[Adapter]) -> Vec<Ipv4Addr> {
    let rank = |a: &Adapter| {
        let d = format!("{} {}", a.description, a.name).to_lowercase();
        let made_up = ["virtual", "vmware", "hyper-v", "vethernet", "wsl", "tap"].iter().any(|s| d.contains(s));
        i32::from(!a.gateway) * 2 + i32::from(made_up)
    };
    let mut sorted: Vec<_> = all.iter().collect();
    sorted.sort_by_key(|a| rank(a));
    let mut out = vec![];
    for ip in sorted.iter().flat_map(|a| &a.addresses) {
        if !out.contains(ip) {
            out.push(*ip);
        }
    }
    out
}

/// Адрес компьютера в сети USB-модема телефона: Windows видит модем как сетевую карту. None — модем не включён.
pub fn usb_tether(all: &[Adapter]) -> Option<Ipv4Addr> {
    let is_tether = |a: &&Adapter| {
        let d = a.description.to_lowercase();
        ["remote ndis", "rndis", "usbncm"].iter().any(|s| d.contains(s))
    };
    all.iter().filter(is_tether).find_map(|a| a.addresses.first().copied())
}

// ───────── чужие программы ─────────

/// Запустить без окна и дождаться конца. Код выхода и весь вывод; None — не запустилась или не успела.
fn run(exe: &Path, args: &str, limit: Duration) -> Option<(i32, String)> {
    const CREATE_NO_WINDOW: u32 = 0x0800_0000;
    let mut cmd = Command::new(exe);
    // строка параметров передаётся как есть: netsh не понимает кавычек вокруг всего параметра
    cmd.raw_arg(args).creation_flags(CREATE_NO_WINDOW).stdin(Stdio::null()).stdout(Stdio::piped()).stderr(Stdio::piped());
    let mut p = cmd.spawn().ok()?;
    let (tx, output) = mpsc::channel();
    let pipes: [Box<dyn Read + Send>; 2] = [Box::new(p.stdout.take()?), Box::new(p.stderr.take()?)];
    for mut pipe in pipes {
        let tx = tx.clone();
        thread::spawn(move || {
            let mut b = vec![];
            let _ = pipe.read_to_end(&mut b);
            let _ = tx.send(b);
        });
    }
    let end = Instant::now() + limit;
    let code = loop {
        match p.try_wait().ok()? {
            Some(status) => break status.code()?,
            None if Instant::now() > end => {
                let _ = p.kill();
                return None;
            }
            None => sleep(Duration::from_millis(20)),
        }
    };
    // сервер adb остаётся работать и может держать вывод открытым — вечно его не ждём
    let text: Vec<u8> = (0..2).filter_map(|_| output.recv_timeout(Duration::from_secs(1)).ok()).flatten().collect();
    Some((code, String::from_utf8_lossy(&text).trim().to_owned()))
}

/// Номера процессов, имя exe которых начинается с `name`.
pub fn processes(name: &str) -> Vec<u32> {
    let mut found = vec![];
    // SAFETY: размер структуры указан, имя в ней заканчивается нулём; дескриптор закрывается один раз
    unsafe {
        let all = CreateToolhelp32Snapshot(TH32CS_SNAPPROCESS, 0);
        if all == INVALID_HANDLE_VALUE {
            return found;
        }
        let mut p = PROCESSENTRY32W { dwSize: size_of::<PROCESSENTRY32W>() as u32, ..Default::default() };
        let mut more = Process32FirstW(all, &mut p);
        while more != 0 {
            if text(p.szExeFile.as_ptr()).to_lowercase().starts_with(&name.to_lowercase()) {
                found.push(p.th32ProcessID);
            }
            more = Process32NextW(all, &mut p);
        }
        CloseHandle(all);
    }
    found
}

pub fn end_process(pid: u32) -> bool {
    // SAFETY: дескриптор наш и закрывается один раз
    unsafe {
        let p = OpenProcess(PROCESS_TERMINATE | PROCESS_SYNCHRONIZE, 0, pid);
        if p.is_null() {
            return false;
        }
        let done = TerminateProcess(p, 1) != 0 && WaitForSingleObject(p, 3000) == WAIT_OBJECT_0;
        CloseHandle(p);
        done
    }
}

// ───────── брандмауэр ─────────

/// Одно правило на весь OmniTether: входящие TCP и UDP для exe, только из локальной сети. Профиль любой: сеть USB-модема,
/// а часто и домашний Wi-Fi Windows считает общественной. Новый телефон всё равно проходит сопряжение.
pub mod firewall {
    use super::*;

    const RULE: &str = "OmniTether LAN";
    /// До версии 0.3.1 правило действовало только в частных сетях и не пускало телефон через USB-модем.
    const OLD_RULE: &str = "OmniTether";
    /// Если она выросла, предложение открыть доступ показывается ещё раз.
    pub const VERSION: i64 = 2;
    /// С этим параметром программа запускает сама себя от администратора, чтобы добавить правило.
    pub const ELEVATED: &str = "--omni-firewall-rule";

    pub fn is_open() -> bool {
        let _com = Com::new();
        // SAFETY: обычные вызовы COM
        let rule = unsafe {
            CoCreateInstance::<_, INetFwPolicy2>(&NetFwPolicy2, None, CLSCTX_INPROC_SERVER)
                .and_then(|p| p.Rules()?.Item(&BSTR::from(RULE)))
                .and_then(|r| Ok((String::from_utf16_lossy(&r.ApplicationName()?), r.Enabled()?.as_bool() && r.Action()? == NET_FW_ACTION_ALLOW)))
        };
        rule.is_ok_and(|(path, on)| on && path.to_lowercase() == exe_path().to_lowercase())
    }

    /// Показывает окно UAC и ждёт ответа. true — правило добавлено.
    pub fn open() -> bool {
        let (verb, exe, args) = (wide("runas"), wide(&exe_path()), wide(ELEVATED));
        let mut info = SHELLEXECUTEINFOW {
            cbSize: size_of::<SHELLEXECUTEINFOW>() as u32,
            fMask: SEE_MASK_NOCLOSEPROCESS | SEE_MASK_NOASYNC,
            lpVerb: verb.as_ptr(),
            lpFile: exe.as_ptr(),
            lpParameters: args.as_ptr(),
            nShow: SW_HIDE,
            ..Default::default()
        };
        let _com = Com::new();
        // SAFETY: строки живут до конца вызова; дескриптор процесса наш и закрывается один раз
        unsafe {
            if ShellExecuteExW(&mut info) == 0 || info.hProcess.is_null() {
                return false;
            }
            let mut code = 1;
            let done = WaitForSingleObject(info.hProcess, 30_000) == WAIT_OBJECT_0 && GetExitCodeProcess(info.hProcess, &mut code) != 0;
            CloseHandle(info.hProcess);
            done && code == 0
        }
    }

    /// Выполняется в копии программы с правами администратора.
    pub fn add_rule() -> bool {
        let exe = exe_path();
        // полный путь: копия с правами администратора не должна искать netsh по PATH
        let netsh = std::env::var_os("SystemRoot").map_or_else(|| r"C:\Windows".into(), PathBuf::from).join(r"System32\netsh.exe");
        let rule = |args: &str| run(&netsh, &format!("advfirewall firewall {args}"), Duration::from_secs(5)).is_some_and(|r| r.0 == 0);
        // все правила для этого exe, в том числе запрещающие: Windows создаёт их, если в её окне нажать «Отмена»
        rule(&format!("delete rule name=all program=\"{exe}\""));
        rule(&format!("delete rule name=\"{RULE}\""));
        rule(&format!("delete rule name=\"{OLD_RULE}\""));
        ["TCP", "UDP"].iter().all(|protocol| {
            rule(&format!("add rule name=\"{RULE}\" dir=in action=allow program=\"{exe}\" protocol={protocol} profile=any remoteip=localsubnet enable=yes"))
        })
    }

    pub fn instructions(port: u16) -> String {
        format!(
            "Как открыть доступ вручную:\n\
             1. Откройте «Брандмауэр Защитника Windows» → «Разрешение взаимодействия с приложением» → «Разрешить другое приложение».\n\
             2. Выберите OmniTether.exe и отметьте «Частная». Для USB-модема отметьте и «Публичная».\n\
             Или откройте для входящих подключений порт {port} (TCP и UDP)."
        )
    }
}

// ───────── adb ─────────

/// Подключение через отладку по USB: `adb reverse` делает порт компьютера портом телефона.
pub mod adb {
    use super::*;

    const LIMIT: Duration = Duration::from_secs(8);

    pub fn find() -> Option<PathBuf> {
        let here = std::env::current_exe().ok()?.parent()?.to_owned();
        let var = |name: &str| std::env::var_os(name).filter(|v| !v.is_empty()).map(PathBuf::from);
        let sdk = [var("ANDROID_HOME"), var("ANDROID_SDK_ROOT"), var("LOCALAPPDATA").map(|p| p.join(r"Android\Sdk")), Some(here.clone())];
        let path: OsString = std::env::var_os("PATH").unwrap_or_default();
        [here]
            .into_iter()
            .chain(sdk.into_iter().flatten().map(|p| p.join("platform-tools")))
            .chain(std::env::split_paths(&path))
            .map(|d| d.join("adb.exe"))
            .find(|p| p.is_file())
    }

    /// Телефоны, на которых отладка разрешена.
    pub fn devices(adb: &Path) -> Vec<String> {
        run(adb, "devices", LIMIT).filter(|r| r.0 == 0).map(|r| parse(&r.1)).unwrap_or_default()
    }

    pub(super) fn parse(list: &str) -> Vec<String> {
        // имя попадёт в строку параметров: с пробелом или кавычкой оно не настоящее
        let good = |id: &str| !id.is_empty() && id.chars().all(|c| c.is_ascii_graphic() && c != '"');
        list.lines().filter_map(|l| l.trim_end().split_once('\t')).filter(|(id, state)| *state == "device" && good(id)).map(|(id, _)| id.to_owned()).collect()
    }

    /// Пробросить порт. Err — что ответил adb.
    pub fn reverse(adb: &Path, device: &str, port: u16) -> Result<(), String> {
        match run(adb, &format!("-s {device} reverse tcp:{port} tcp:{port}"), LIMIT) {
            Some((0, _)) => Ok(()),
            Some((_, text)) => Err(text),
            None => Err("adb не отвечает".into()),
        }
    }
}

#[cfg(test)]
mod tests {
    use windows_sys::Win32::System::Registry::{RRF_RT_REG_SZ, RegDeleteKeyW, RegGetValueW};

    use super::*;

    fn adapter(description: &str, gateway: bool, ip: [u8; 4]) -> Adapter {
        Adapter { name: "Сеть".into(), description: description.into(), gateway, addresses: vec![ip.into()] }
    }

    #[test]
    fn real_network_goes_first() {
        let all = [
            adapter("Hyper-V Virtual Ethernet Adapter", false, [172, 20, 0, 1]),
            adapter("Remote NDIS based Internet Sharing Device", false, [192, 168, 42, 7]),
            adapter("Realtek Gaming GbE", true, [192, 168, 1, 10]),
        ];
        assert_eq!(local_addresses(&all).iter().map(|a| a.octets()[2]).collect::<Vec<_>>(), [1, 42, 0]);
        assert_eq!(usb_tether(&all), Some([192, 168, 42, 7].into()));
        assert_eq!(usb_tether(&all[2..]), None);
        assert_eq!(usb_tether(&[adapter("UsbNcm Host Device", true, [10, 1, 2, 3])]), Some([10, 1, 2, 3].into()));
        assert!(adapters().iter().flat_map(|a| &a.addresses).all(|a| !a.is_loopback() && !a.is_link_local()));
    }

    #[test]
    fn adb_list() {
        let text =
            "* daemon started successfully\r\nList of devices attached\r\nR5CW\tdevice\r\n192.168.1.5:5555\tdevice\r\nABC\tunauthorized\r\nx y\tdevice\r\n";
        assert_eq!(adb::parse(text), ["R5CW", "192.168.1.5:5555"]);
    }

    #[test]
    fn runs_and_times_out() {
        let cmd = PathBuf::from(std::env::var_os("ComSpec").unwrap());
        assert_eq!(run(&cmd, "/c echo hi& exit 3", Duration::from_secs(5)), Some((3, "hi".into())));
        assert_eq!(run(&cmd, "/c ping -n 5 127.0.0.1 >nul", Duration::from_millis(200)), None);
        assert_eq!(run(Path::new("нет такой программы.exe"), "", Duration::from_secs(1)), None);
    }

    #[test]
    fn autostart_entry() {
        let key = format!(r"Software\OmniTetherTest{}", std::process::id());
        let (wkey, name) = (wide(&key), wide("OmniTether"));
        let read = || {
            let (mut buf, mut size) = ([0u16; 64], 128);
            // SAFETY: размер буфера в байтах передан
            let r = unsafe {
                RegGetValueW(HKEY_CURRENT_USER, wkey.as_ptr(), name.as_ptr(), RRF_RT_REG_SZ, std::ptr::null_mut(), buf.as_mut_ptr().cast(), &mut size)
            };
            (r == 0).then(|| String::from_utf16_lossy(&buf[..size as usize / 2 - 1]))
        };
        set_run_value(&key, Some("\"C:\\Мои\\o.exe\" --minimized".into())).unwrap();
        assert_eq!(read().as_deref(), Some("\"C:\\Мои\\o.exe\" --minimized"));
        set_run_value(&key, None).unwrap();
        set_run_value(&key, None).unwrap();
        assert_eq!(read(), None);
        // SAFETY: строка заканчивается нулём
        unsafe { RegDeleteKeyW(HKEY_CURRENT_USER, wkey.as_ptr()) };
    }
}
