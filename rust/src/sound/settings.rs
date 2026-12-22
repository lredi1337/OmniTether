//! Настройки звука: тот же файл `%APPDATA%\SoundTether\settings.json`, что и у версии на C#.

use std::{
    io,
    path::{Path, PathBuf},
    sync::Mutex,
};

use serde::{Deserialize, Serialize};
use serde_json::{Map, Value};

use crate::settings::{or_default, read_patiently, write_durable};

#[derive(Clone, Serialize, Deserialize)]
#[serde(rename_all = "PascalCase", default)]
pub(super) struct Data {
    /// Чей звук слушать. None — устройство вывода по умолчанию.
    pub loopback_device_id: Option<String>,
    /// Куда выводить микрофон телефона. None — VB-Cable, а без него устройство по умолчанию.
    pub mic_output_device_id: Option<String>,
    pub mute_pc_while_streaming: bool,
    /// На время трансляции делать `loopback_device_id` устройством вывода Windows.
    pub switch_default_while_streaming: bool,
    /// Что вернуть после трансляции; переживает сбой программы.
    pub restore_default_device_id: Option<String>,
    /// Запись прежних версий, теперь — список ниже.
    restore_mute_device_id: Option<String>,
    #[serde(deserialize_with = "or_default")]
    pub restore_mute_device_ids: Vec<String>,
    pub mic_buffer_ms: i64,
    pub mic_gain_db: f32,
    /// Поля, о которых эта программа пока не знает, сохраняются как были.
    #[serde(flatten)]
    other: Map<String, Value>,
}

impl Default for Data {
    fn default() -> Self {
        Self {
            loopback_device_id: None,
            mic_output_device_id: None,
            mute_pc_while_streaming: false,
            switch_default_while_streaming: false,
            restore_default_device_id: None,
            restore_mute_device_id: None,
            restore_mute_device_ids: vec![],
            mic_buffer_ms: 40,
            mic_gain_db: 0.0,
            other: Map::new(),
        }
    }
}

/// `default()` — только в памяти.
#[derive(Default)]
pub struct SoundSettings {
    data: Mutex<Data>,
    /// None — не писать: проверка или файл не удалось прочитать.
    file: Option<PathBuf>,
}

impl SoundSettings {
    pub fn default_dir() -> Option<PathBuf> {
        Some(PathBuf::from(std::env::var_os("APPDATA")?).join("SoundTether"))
    }

    pub fn load(dir: &Path) -> Self {
        let file = dir.join("settings.json");
        let (mut data, keep) = match read_patiently(&file) {
            Ok(text) => match serde_json::from_str::<Data>(text.trim_start_matches('\u{feff}')) {
                Ok(d) => (d, true),
                Err(_) => (Data::default(), false),
            },
            Err(e) => (Data::default(), e.kind() == io::ErrorKind::NotFound),
        };
        data.mic_buffer_ms = data.mic_buffer_ms.clamp(10, 500);
        data.mic_gain_db = data.mic_gain_db.clamp(-20.0, 30.0);
        data.restore_mute_device_ids.extend(data.restore_mute_device_id.take());
        Self { data: data.into(), file: keep.then_some(file) }
    }

    pub(super) fn get(&self) -> Data {
        self.data.lock().unwrap().clone()
    }

    pub(super) fn update(&self, f: impl FnOnce(&mut Data)) {
        let mut d = self.data.lock().unwrap();
        f(&mut d);
        let Some(file) = &self.file else { return };
        let json = serde_json::to_vec_pretty(&*d).expect("настройки всегда представимы в JSON");
        if let Err(e) = write_durable(file, &json) {
            eprintln!("Настройки звука не сохранились: {e}");
        }
    }
}

#[cfg(test)]
mod tests {
    use std::fs;

    use super::*;
    use crate::crypto;

    #[test]
    fn keeps_other_fields() {
        let dir = std::env::temp_dir().join(format!("omnitether-snd-{}", crypto::hex(&crypto::random::<8>())));
        fs::create_dir_all(&dir).unwrap();
        let file = dir.join("settings.json");
        fs::write(&file, r#"{"Port":59110,"MicBufferMs":5,"MicGainDb":3,"RestoreMuteDeviceId":"a","RestoreMuteDeviceIds":null}"#).unwrap();
        let s = SoundSettings::load(&dir);
        assert_eq!((s.get().mic_buffer_ms, s.get().mic_gain_db), (10, 3.0));
        assert_eq!(s.get().restore_mute_device_ids, ["a"]);
        s.update(|d| d.restore_mute_device_ids.clear());
        let v: Value = serde_json::from_slice(&fs::read(&file).unwrap()).unwrap();
        assert_eq!((&v["Port"], &v["RestoreMuteDeviceId"]), (&59110.into(), &Value::Null));

        // испорченный файл не затираем: его разберёт версия на C#
        fs::write(&file, "{").unwrap();
        SoundSettings::load(&dir).update(|d| d.mic_gain_db = 1.0);
        assert_eq!(fs::read_to_string(&file).unwrap(), "{");
        fs::remove_dir_all(dir).unwrap();
    }
}
