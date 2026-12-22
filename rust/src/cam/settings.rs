//! Настройки камеры: тот же файл `%APPDATA%\CamTether\settings.json`, что у прежних версий.

use serde::{Deserialize, Serialize};
use serde_json::{Map, Value};

use crate::settings::{Store, Stored};

#[derive(Clone, Serialize, Deserialize)]
#[serde(rename_all = "PascalCase", default)]
pub struct CamOptions {
    /// Поворот поверх того, что сообщает телефон: 0, 90, 180 или 270 по часовой.
    #[serde(rename = "UserRotation")]
    pub rotation: i32,
    pub mirror: bool,
    /// Телефон снимает, только пока камеру смотрит какая-нибудь программа.
    pub phone_standby: bool,
    /// Человек сам удалил камеру — не ставить её снова.
    pub camera_removed: bool,
    /// Поля, о которых эта программа пока не знает, сохраняются как были.
    #[serde(flatten)]
    other: Map<String, Value>,
}

impl Default for CamOptions {
    fn default() -> Self {
        Self { rotation: 0, mirror: false, phone_standby: true, camera_removed: false, other: Map::new() }
    }
}

impl Stored for CamOptions {
    fn fix(&mut self) {
        self.rotation = self.rotation.rem_euclid(360) / 90 * 90;
    }
}

pub type CamSettings = Store<CamOptions>;
