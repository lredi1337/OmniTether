//! Настройки камеры из `%APPDATA%\CamTether\settings.json`. Меняет их пока только версия на C#, здесь файл читается.

use std::path::Path;

use serde::Deserialize;

use crate::settings::read_patiently;

#[derive(Clone, Deserialize)]
#[serde(rename_all = "PascalCase", default)]
pub struct CamSettings {
    /// Поворот поверх того, что сообщает телефон: 0, 90, 180 или 270 по часовой.
    #[serde(rename = "UserRotation")]
    pub rotation: i32,
    pub mirror: bool,
    /// Телефон снимает, только пока камеру смотрит какая-нибудь программа.
    pub phone_standby: bool,
    /// Человек сам удалил камеру — не ставить её снова.
    pub camera_removed: bool,
}

impl Default for CamSettings {
    fn default() -> Self {
        Self { rotation: 0, mirror: false, phone_standby: true, camera_removed: false }
    }
}

impl CamSettings {
    pub fn load(dir: &Path) -> Self {
        let text = read_patiently(&dir.join("settings.json")).unwrap_or_default();
        serde_json::from_str(text.trim_start_matches('\u{feff}')).unwrap_or_default()
    }
}
