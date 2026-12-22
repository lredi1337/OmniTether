//! Общие настройки: тот же файл `%APPDATA%\OmniTether\settings.json`, что у прежних версий.

use std::{
    fs::{self, File},
    io::{self, Write},
    path::{Path, PathBuf},
    sync::Mutex,
    thread::sleep,
    time::{Duration, Instant},
};

use base64::{Engine, engine::general_purpose::STANDARD};
use serde::{Deserialize, Deserializer, Serialize, de::DeserializeOwned};
use serde_json::{Map, Value};

use crate::{crypto, proto::DEFAULT_PORT, win};

/// null в файле — то же, что отсутствие поля.
pub(crate) fn or_default<'de, D: Deserializer<'de>, T: Default + Deserialize<'de>>(d: D) -> Result<T, D::Error> {
    Ok(Option::deserialize(d)?.unwrap_or_default())
}

/// Настройки окна и подключения, которые меняет человек.
#[derive(Clone, Debug, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "PascalCase", default)]
pub struct Options {
    pub start_with_windows: bool,
    pub minimize_to_tray: bool,
    /// Для какой версии правила брандмауэра уже спрашивали и для какого exe.
    pub firewall_asked: i64,
    pub firewall_path: Option<String>,
    /// Сам делать `adb reverse` телефону с отладкой по USB.
    pub auto_adb: bool,
    pub require_approval: bool,
}

impl Default for Options {
    fn default() -> Self {
        Self { start_with_windows: false, minimize_to_tray: true, firewall_asked: 0, firewall_path: None, auto_adb: false, require_approval: true }
    }
}

#[derive(Serialize, Deserialize)]
#[serde(rename_all = "PascalCase", default)]
struct Data {
    #[serde(deserialize_with = "or_default")]
    disabled_modules: Vec<String>,
    port: i64,
    #[serde(deserialize_with = "or_default")]
    server_id: String,
    server_name: Option<String>,
    #[serde(flatten)]
    options: Options,
    #[serde(deserialize_with = "or_default")]
    trusted: Vec<Trusted>,
    /// Поля, о которых эта программа пока не знает, сохраняются как были.
    #[serde(flatten)]
    other: Map<String, Value>,
}

impl Default for Data {
    fn default() -> Self {
        Self {
            disabled_modules: vec![],
            port: DEFAULT_PORT.into(),
            server_id: String::new(),
            server_name: None,
            options: Options::default(),
            trusted: vec![],
            other: Map::new(),
        }
    }
}

/// Доверенный телефон. Ключ в файле зашифрован DPAPI.
#[derive(Default, Serialize, Deserialize)]
#[serde(rename_all = "PascalCase", default)]
struct Trusted {
    #[serde(deserialize_with = "or_default")]
    id: String,
    #[serde(deserialize_with = "or_default")]
    name: String,
    token_protected: Option<String>,
    #[serde(deserialize_with = "or_default")]
    last_seen: String,
    #[serde(skip)]
    token: String,
    /// Прежний формат: ключ открытым текстом. Только читается.
    #[serde(rename = "Token", skip_serializing)]
    legacy: Option<String>,
}

impl Trusted {
    fn set_token(&mut self, token: String) {
        self.token_protected = win::protect(token.as_bytes()).map(|b| STANDARD.encode(b));
        self.token = token;
    }

    fn unlock(&mut self) {
        let legacy = self.legacy.take().unwrap_or_default();
        let plain = self.token_protected.as_ref().and_then(|p| win::unprotect(&STANDARD.decode(p).ok()?));
        match plain.and_then(|b| String::from_utf8(b.to_vec()).ok()) {
            Some(t) => self.token = t,
            None if !legacy.is_empty() => self.set_token(legacy),
            None => {} // файл другого пользователя: телефону придётся подключиться заново
        }
    }
}

#[derive(Default)]
struct Pairing {
    key: String,
    until: Option<Instant>,
}

impl Pairing {
    fn open(&self) -> Option<&str> {
        self.until.filter(|&t| Instant::now() <= t).map(|_| self.key.as_str())
    }
}

pub struct Settings {
    data: Mutex<Data>,
    pairing: Mutex<Pairing>,
    /// None — не писать файл: проверка или файл не удалось прочитать.
    file: Option<PathBuf>,
    /// Что случилось при чтении настроек.
    pub problem: Option<&'static str>,
}

impl Settings {
    /// Только в памяти.
    pub fn in_memory(server_id: &str, name: &str, port: u16) -> Self {
        let data = Data { server_id: server_id.into(), server_name: Some(name.into()), port: port.into(), ..Data::default() };
        Self { data: data.into(), pairing: Default::default(), file: None, problem: None }
    }

    pub fn default_dir() -> Option<PathBuf> {
        Some(PathBuf::from(std::env::var_os("APPDATA")?).join("OmniTether"))
    }

    pub fn load(dir: &Path) -> Self {
        let file = dir.join("settings.json");
        let (mut data, mut problem, mut save, mut keep) = (Data::default(), None, false, true);
        match read_patiently(&file) {
            Ok(text) => match parse(&text) {
                Some(d) => data = d,
                None => {
                    save = true;
                    let _ = fs::copy(&file, with_suffix(&file, ".bad"));
                    match fs::read_to_string(with_suffix(&file, ".bak")).ok().and_then(|t| parse(&t)) {
                        Some(d) => {
                            data = d;
                            problem = Some("Файл настроек был повреждён, восстановлена его копия.");
                        }
                        None => problem = Some("Файл настроек был повреждён, телефоны нужно сопрячь заново. Прежний файл: settings.json.bad."),
                    }
                }
            },
            Err(e) if e.kind() == io::ErrorKind::NotFound => {}
            Err(_) => {
                // не читается — и не затираем: в файле остались сопряжения
                keep = false;
                problem = Some("Файл настроек занят или недоступен. Сопряжённые телефоны временно не узнаются.");
            }
        }
        if !(1024..=65535).contains(&data.port) {
            data.port = DEFAULT_PORT.into();
        }
        // id компьютера постоянный: по нему телефон находит свой ключ
        if data.server_id.is_empty() {
            data.server_id = crypto::hex(&crypto::random::<16>());
            save = true;
        }
        let s = Self { data: data.into(), pairing: Default::default(), file: keep.then_some(file), problem };
        if save {
            s.save(&s.data.lock().unwrap());
        }
        s
    }

    pub fn port(&self) -> u16 {
        self.data.lock().unwrap().port as u16
    }

    pub fn server_id(&self) -> String {
        self.data.lock().unwrap().server_id.clone()
    }

    /// Имя, которое видит телефон.
    pub fn name(&self) -> String {
        let name = self.data.lock().unwrap().server_name.clone();
        name.filter(|n| !n.trim().is_empty()).unwrap_or_else(win::computer_name)
    }

    pub fn require_approval(&self) -> bool {
        self.data.lock().unwrap().options.require_approval
    }

    pub fn options(&self) -> Options {
        self.data.lock().unwrap().options.clone()
    }

    pub fn change(&self, f: impl FnOnce(&mut Options)) {
        let mut d = self.data.lock().unwrap();
        f(&mut d.options);
        self.save(&d);
    }

    pub fn set_port(&self, port: u16) {
        let mut d = self.data.lock().unwrap();
        d.port = port.into();
        self.save(&d);
    }

    pub fn set_enabled(&self, module: &str, on: bool) {
        let mut d = self.data.lock().unwrap();
        d.disabled_modules.retain(|m| m != module);
        if !on {
            d.disabled_modules.push(module.into());
        }
        self.save(&d);
    }

    /// Модули: sound, cam, input.
    pub fn is_enabled(&self, module: &str) -> bool {
        !self.data.lock().unwrap().disabled_modules.iter().any(|m| m == module)
    }

    // ── доверенные телефоны ──

    pub fn token_of(&self, id: &str) -> Option<String> {
        let d = self.data.lock().unwrap();
        d.trusted.iter().find(|t| t.id == id).map(|t| t.token.clone()).filter(|t| !t.is_empty())
    }

    /// Под каким именем телефон с этим id уже сопряжён.
    pub fn name_of(&self, id: &str) -> Option<String> {
        self.data.lock().unwrap().trusted.iter().find(|t| t.id == id).map(|t| t.name.clone())
    }

    /// Добавить телефон и выдать ему новый ключ. Прежний ключ этого id перестаёт действовать.
    pub fn trust(&self, id: &str, name: &str) -> String {
        let token = crypto::hex(&crypto::random::<16>());
        let mut t = Trusted { id: id.into(), name: name.into(), last_seen: win::now_iso(), ..Default::default() };
        t.set_token(token.clone());
        let mut d = self.data.lock().unwrap();
        d.trusted.retain(|t| t.id != id);
        d.trusted.push(t);
        self.save(&d);
        token
    }

    pub fn touch(&self, id: &str, name: &str) {
        let mut d = self.data.lock().unwrap();
        if let Some(t) = d.trusted.iter_mut().find(|t| t.id == id) {
            t.name = name.into();
            t.last_seen = win::now_iso();
            self.save(&d);
        }
    }

    /// Id, имя и время последнего подключения; недавние — первыми.
    pub fn trusted(&self) -> Vec<(String, String, String)> {
        let mut all: Vec<_> = self.data.lock().unwrap().trusted.iter().map(|t| (t.id.clone(), t.name.clone(), t.last_seen.clone())).collect();
        all.sort_by(|a, b| b.2.cmp(&a.2));
        all
    }

    pub fn forget(&self, id: &str) {
        let mut d = self.data.lock().unwrap();
        d.trusted.retain(|t| t.id != id);
        self.save(&d);
    }

    // ── одноразовый ключ из QR-кода: только в памяти, сгорает при первом сопряжении ──

    pub fn begin_pairing(&self, how_long: Duration) -> String {
        let key = crypto::hex(&crypto::random::<12>());
        *self.pairing.lock().unwrap() = Pairing { key: key.clone(), until: Some(Instant::now() + how_long) };
        key
    }

    /// Окно с QR-кодом закрыто: у телефона остаётся немного времени, чтобы успеть подключиться.
    pub fn shorten_pairing(&self, left: Duration) {
        let mut p = self.pairing.lock().unwrap();
        p.until = p.until.map(|t| t.min(Instant::now() + left));
    }

    pub fn pairing_key(&self) -> Option<String> {
        self.pairing.lock().unwrap().open().map(Into::into)
    }

    pub fn consume_pairing(&self, key: &str) -> bool {
        let mut p = self.pairing.lock().unwrap();
        let ok = p.open().is_some_and(|k| crypto::same(k.as_bytes(), key.as_bytes()));
        if ok {
            *p = Pairing::default();
        }
        ok
    }

    // ── запись ──

    fn save(&self, d: &Data) {
        let Some(file) = &self.file else { return };
        if save_json(file, d) {
            let _ = fs::copy(file, with_suffix(file, ".bak"));
        }
    }
}

static SAVE_ERROR: Mutex<Option<String>> = Mutex::new(None);

/// Почему настройки не сохранились; каждая ошибка возвращается один раз.
pub fn take_save_error() -> Option<String> {
    SAVE_ERROR.lock().unwrap().take()
}

fn save_json(file: &Path, data: &impl Serialize) -> bool {
    let json = serde_json::to_vec_pretty(data).expect("настройки всегда представимы в JSON");
    let mut left = 6;
    loop {
        match write_durable(file, &json) {
            Ok(()) => return true,
            Err(_) if left > 1 => sleep(Duration::from_millis(50)), // файл на миг занял антивирус
            Err(e) => {
                *SAVE_ERROR.lock().unwrap() = Some(format!("{}: {e}", file.display()));
                return false;
            }
        }
        left -= 1;
    }
}

/// Настройки одной функции: `settings.json` в своей папке. `default()` — только в памяти.
#[derive(Default)]
pub struct Store<T> {
    data: Mutex<T>,
    /// Держится всё сохранение, чтобы чтение не ждало диска.
    saving: Mutex<()>,
    /// None — не писать: проверка или файл не удалось прочитать.
    file: Option<PathBuf>,
}

/// Привести прочитанное к допустимым значениям.
pub trait Stored: Clone + Default + Serialize + DeserializeOwned {
    fn fix(&mut self) {}
}

impl<T: Stored> Store<T> {
    pub fn load(dir: &Path) -> Self {
        let file = dir.join("settings.json");
        let (mut data, keep) = match read_patiently(&file) {
            Ok(text) => serde_json::from_str::<T>(text.trim_start_matches('\u{feff}')).map_or_else(
                |_| {
                    let _ = fs::copy(&file, with_suffix(&file, ".bad"));
                    (T::default(), true)
                },
                |d| (d, true),
            ),
            Err(e) => (T::default(), e.kind() == io::ErrorKind::NotFound),
        };
        data.fix();
        Self { data: data.into(), saving: Default::default(), file: keep.then_some(file) }
    }

    pub fn get(&self) -> T {
        self.data.lock().unwrap().clone()
    }

    pub fn update(&self, f: impl FnOnce(&mut T)) {
        let _one = self.saving.lock().unwrap();
        let data = {
            let mut d = self.data.lock().unwrap();
            f(&mut d);
            d.clone()
        };
        if let Some(file) = &self.file {
            save_json(file, &data);
        }
    }
}

fn parse(text: &str) -> Option<Data> {
    let mut d: Data = serde_json::from_str(text.trim_start_matches('\u{feff}')).ok()?;
    d.trusted.iter_mut().for_each(Trusted::unlock);
    Some(d)
}

fn with_suffix(p: &Path, suffix: &str) -> PathBuf {
    let mut s = p.as_os_str().to_owned();
    s.push(suffix);
    s.into()
}

fn read_patiently(p: &Path) -> io::Result<String> {
    let mut left = 10;
    loop {
        match fs::read(p) {
            Ok(b) => return Ok(String::from_utf8_lossy(&b).into_owned()),
            Err(e) if e.kind() != io::ErrorKind::NotFound && left > 1 => {
                left -= 1;
                sleep(Duration::from_millis(150));
            }
            Err(e) => return Err(e),
        }
    }
}

fn write_durable(p: &Path, data: &[u8]) -> io::Result<()> {
    if let Some(dir) = p.parent() {
        fs::create_dir_all(dir)?;
    }
    let tmp = with_suffix(p, ".tmp");
    let mut f = File::create(&tmp)?;
    f.write_all(data)?;
    f.sync_all()?; // до переименования данные должны быть на диске
    drop(f);
    fs::rename(tmp, p)
}

#[cfg(test)]
mod tests {
    use std::{fs::OpenOptions, os::windows::fs::OpenOptionsExt};

    use super::*;

    struct TempDir(PathBuf);
    impl TempDir {
        fn new() -> Self {
            Self(std::env::temp_dir().join(format!("omnitether-rs-{}", crypto::hex(&crypto::random::<8>()))))
        }
    }
    impl Drop for TempDir {
        fn drop(&mut self) {
            let _ = fs::remove_dir_all(&self.0);
        }
    }

    #[test]
    fn saves_and_recovers() {
        let dir = TempDir::new();
        let file = dir.0.join("settings.json");
        let s = Settings::load(&dir.0);
        let key = s.trust("p", "Телефон");
        assert!(!fs::read_to_string(&file).unwrap().contains(&key), "ключ не лежит открытым");
        assert_eq!(Settings::load(&dir.0).token_of("p"), Some(key.clone()));

        fs::write(&file, r#"{ "Port": 59"#).unwrap();
        let b = Settings::load(&dir.0);
        assert!(b.problem.is_some() && b.server_id() == s.server_id());
        assert_eq!(b.token_of("p"), Some(key.clone()));
        assert!(dir.0.join("settings.json.bad").exists());

        let lock = OpenOptions::new().read(true).share_mode(0).open(&file).unwrap();
        let c = Settings::load(&dir.0);
        assert!(c.problem.is_some());
        drop(lock);
        c.trust("x", "x");
        let d = Settings::load(&dir.0);
        assert_eq!(d.token_of("p"), Some(key), "занятый файл не затёрт");
        assert_eq!(d.token_of("x"), None);
    }

    #[test]
    fn keeps_unknown_fields_and_reads_old_format() {
        let dir = TempDir::new();
        let file = dir.0.join("settings.json");
        fs::create_dir_all(&dir.0).unwrap();
        let old = r#"{"MinimizeToTray":false,"FirewallPath":"C:\\x","Port":80,"ServerId":"id","DisabledModules":null,
            "Trusted":[{"Id":"a","Name":"A","Token":"secret","LastSeen":"2026-01-02T03:04:05.1234567+03:00"}]}"#;
        fs::write(&file, format!("\u{feff}{old}")).unwrap();
        let s = Settings::load(&dir.0);
        assert_eq!((s.port(), s.token_of("a").as_deref()), (DEFAULT_PORT, Some("secret")));
        s.touch("a", "B");
        let text = fs::read_to_string(&file).unwrap();
        let v: Value = serde_json::from_str(&text).unwrap();
        assert_eq!(v["MinimizeToTray"], false);
        assert_eq!(v["FirewallPath"], "C:\\x");
        assert!(!text.contains("secret"));
        assert_eq!(Settings::load(&dir.0).token_of("a").as_deref(), Some("secret"));
    }

    #[test]
    fn pairing_key_is_one_time() {
        let s = Settings::in_memory("id", "n", 1);
        assert!(s.pairing_key().is_none() && !s.consume_pairing(""));
        let k = s.begin_pairing(Duration::from_secs(60));
        assert!(!s.consume_pairing("x"));
        assert!(s.consume_pairing(&k) && !s.consume_pairing(&k));
        s.begin_pairing(Duration::ZERO);
        sleep(Duration::from_millis(50));
        assert!(s.pairing_key().is_none(), "срок вышел");
    }
}
