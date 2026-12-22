//! Настройки звука: тот же файл `%APPDATA%\SoundTether\settings.json`, что у прежних версий.

use serde::{Deserialize, Serialize};
use serde_json::{Map, Value};

use crate::settings::{Store, Stored, or_default};

#[derive(Clone, Serialize, Deserialize)]
#[serde(rename_all = "PascalCase", default)]
pub struct SoundOptions {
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

impl Default for SoundOptions {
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

impl Stored for SoundOptions {
    fn fix(&mut self) {
        self.mic_buffer_ms = self.mic_buffer_ms.clamp(10, 500);
        self.mic_gain_db = self.mic_gain_db.clamp(-20.0, 30.0);
        self.restore_mute_device_ids.extend(self.restore_mute_device_id.take());
    }
}

pub type SoundSettings = Store<SoundOptions>;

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

        // испорченный файл не мешает сохранять дальше, а его копия остаётся
        fs::write(&file, "{").unwrap();
        SoundSettings::load(&dir).update(|d| d.mic_gain_db = 1.0);
        assert_eq!(SoundSettings::load(&dir).get().mic_gain_db, 1.0);
        assert_eq!(fs::read_to_string(dir.join("settings.json.bad")).unwrap(), "{");
        fs::remove_dir_all(dir).unwrap();
    }
}
