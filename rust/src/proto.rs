//! Константы и кадры OmniLink (protocol/PROTOCOL.md).

use std::io::{self, Read};

use base64::{Engine, engine::general_purpose::STANDARD};
use serde_json::Value;

pub const VERSION: i64 = 1;
pub const DEFAULT_PORT: u16 = 59140;
pub const DISCOVER_REQUEST: &[u8] = b"OMNITETHER_DISCOVER";

pub const FRAME_JSON: u8 = 1;
/// Движение мыши внутри канала ввода.
pub const FRAME_PACKET: u8 = 2;
pub const FRAME_SEALED: u8 = 3;
/// Внутри зашифрованного кадра: байты потока канала.
pub const INNER_STREAM: u8 = 5;

pub const DATAGRAM_MAGIC: u8 = 0xD7;
pub const DATAGRAM_HEADER: usize = 9;
pub const TAG_LEN: usize = 16;

pub const CHANNELS: [&str; 4] = ["spk", "mic", "cam", "input"];

/// Кадр TCP: `[kind u8][len u16][payload]`.
pub fn frame(kind: u8, payload: &[u8]) -> Vec<u8> {
    let len = u16::try_from(payload.len()).expect("кадр слишком большой");
    let mut f = Vec::with_capacity(3 + payload.len());
    f.push(kind);
    f.extend(len.to_be_bytes());
    f.extend(payload);
    f
}

pub fn json_frame(o: &Value) -> Vec<u8> {
    frame(FRAME_JSON, o.to_string().as_bytes())
}

/// Прочитать кадр в `buf`; возвращает заголовок.
pub fn read_frame(r: &mut impl Read, buf: &mut Vec<u8>) -> io::Result<[u8; 3]> {
    let mut head = [0; 3];
    r.read_exact(&mut head)?;
    buf.resize(u16::from_be_bytes([head[1], head[2]]).into(), 0);
    r.read_exact(buf)?;
    Ok(head)
}

/// Объект JSON; всё остальное — None.
pub fn parse(b: &[u8]) -> Option<Value> {
    serde_json::from_slice(b).ok().filter(Value::is_object)
}

/// Строка по ключу; нет или другой тип — пусто.
pub fn text<'a>(o: &'a Value, key: &str) -> &'a str {
    o[key].as_str().unwrap_or("")
}

pub fn flag(o: &Value, key: &str) -> bool {
    o[key].as_bool().unwrap_or(false)
}

/// Короткие строки из массива: имена функций и клавиш-модификаторов.
pub fn list(o: &Value, key: &str) -> Vec<String> {
    let items = o[key].as_array().map(Vec::as_slice).unwrap_or_default();
    items.iter().filter_map(Value::as_str).filter(|s| !s.is_empty() && s.len() < 16).take(16).map(Into::into).collect()
}

pub fn b64(b: &[u8]) -> String {
    STANDARD.encode(b)
}

pub fn from_b64<const N: usize>(s: &str) -> Option<[u8; N]> {
    STANDARD.decode(s).ok()?.try_into().ok()
}

/// Имя телефона для окна подтверждения: без управляющих и невидимых символов (в том числе меняющих направление письма).
pub fn clean_name(s: &str) -> Option<String> {
    let invisible = |c: char| {
        c.is_control()
            || matches!(c, '\u{ad}' | '\u{600}'..='\u{605}' | '\u{61c}' | '\u{6dd}' | '\u{70f}' | '\u{180e}' | '\u{200b}'..='\u{200f}'
                | '\u{2028}'..='\u{202e}' | '\u{2060}'..='\u{206f}' | '\u{feff}' | '\u{fff9}'..='\u{fffb}' | '\u{e0000}'..='\u{e007f}')
    };
    let s: String = s.chars().filter(|&c| !invisible(c)).collect();
    trim(s.trim(), 40)
}

pub fn trim(s: &str, max: usize) -> Option<String> {
    (!s.trim().is_empty()).then(|| s.chars().take(max).collect())
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn names() {
        assert_eq!(clean_name(" Pixel\n 8\u{202e} ").as_deref(), Some("Pixel 8"));
        assert_eq!(clean_name("\u{200b}\t"), None);
        assert_eq!(clean_name(&"я".repeat(60)).unwrap().chars().count(), 40);
    }
}
