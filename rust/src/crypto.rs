//! Криптография OmniLink (protocol/PROTOCOL.md): ECDH P-256, HKDF-SHA256, AES-256-GCM.

use ring::{
    aead::{AES_256_GCM, Aad, LessSafeKey, Nonce, UnboundKey},
    agreement::{ECDH_P256, EphemeralPrivateKey, UnparsedPublicKey, agree_ephemeral},
    digest, hkdf, hmac,
    rand::{SecureRandom, SystemRandom},
};
use subtle::ConstantTimeEq;
use zeroize::{Zeroize, Zeroizing};

use crate::proto::{DATAGRAM_HEADER, DATAGRAM_MAGIC, FRAME_SEALED, TAG_LEN};

pub type Key = [u8; 32];

pub const NONCE_LEN: usize = 32;
/// Несжатая точка P-256: 04 ‖ X ‖ Y.
pub const PUB_LEN: usize = 65;
pub const CHANNEL_NONCE_LEN: usize = 16;
/// Больше этого в один зашифрованный кадр не помещается.
pub const MAX_INNER: usize = u16::MAX as usize - TAG_LEN - 1;

pub fn random<const N: usize>() -> [u8; N] {
    let mut b = [0; N];
    SystemRandom::new().fill(&mut b).expect("системный генератор случайных чисел недоступен");
    b
}

pub fn hex(b: &[u8]) -> String {
    b.iter().map(|x| format!("{x:02x}")).collect()
}

/// Сравнение секретов за постоянное время.
pub fn same(a: &[u8], b: &[u8]) -> bool {
    a.ct_eq(b).into()
}

/// Временный ключ ECDH: новый на каждое соединение.
pub struct EcdhKey {
    private: EphemeralPrivateKey,
    pub public: [u8; PUB_LEN],
}

impl EcdhKey {
    #[allow(clippy::new_without_default)] // каждый вызов даёт новый секрет
    pub fn new() -> Self {
        let private = EphemeralPrivateKey::generate(&ECDH_P256, &SystemRandom::new()).expect("ключ ECDH не создан");
        let public = private.compute_public_key().expect("ключ ECDH не создан");
        Self { public: public.as_ref().try_into().expect("длина точки P-256"), private }
    }

    /// Общий секрет (координата X). None — точка не на кривой.
    pub fn agree(self, peer: &[u8]) -> Option<Zeroizing<Vec<u8>>> {
        agree_ephemeral(self.private, &UnparsedPublicKey::new(&ECDH_P256, peer), |s| Zeroizing::new(s.to_vec())).ok()
    }
}

fn sha256(parts: &[&[u8]]) -> Key {
    let mut h = digest::Context::new(&digest::SHA256);
    parts.iter().for_each(|p| h.update(p));
    h.finish().as_ref().try_into().unwrap()
}

/// Обязательство телефона в hello: SHA-256(epkC ‖ nc).
pub fn commit(epk: &[u8], nc: &[u8]) -> Key {
    sha256(&[epk, nc])
}

/// Хеш рукопожатия: точные байты hello и challenge, раскрытые ключ и nonce телефона.
pub fn transcript(hello: &[u8], challenge: &[u8], epk: &[u8], nc: &[u8]) -> Key {
    let len = |b: &[u8]| (b.len() as u32).to_be_bytes();
    sha256(&[&len(hello), hello, &len(challenge), challenge, epk, nc])
}

struct Len(usize);
impl hkdf::KeyType for Len {
    fn len(&self) -> usize {
        self.0
    }
}

fn expand<const N: usize>(prk: &hkdf::Prk, info: &str) -> [u8; N] {
    let mut out = [0; N];
    prk.expand(&[info.as_bytes()], Len(N)).and_then(|o| o.fill(&mut out)).expect("длина ключа HKDF");
    out
}

fn hmac256(key: &[u8], data: &[u8]) -> Key {
    hmac::sign(&hmac::Key::new(hmac::HMAC_SHA256, key), data).as_ref().try_into().unwrap()
}

/// Ключи управляющего соединения. `chan` — секрет сессии, из которого выводятся ключи каналов.
pub struct LinkKeys {
    pub c2s: Key,
    pub s2c: Key,
    pub chan: Key,
    pub proof: Key,
    /// Код для сверки глазами: «405 734».
    pub sas: String,
}

impl Drop for LinkKeys {
    fn drop(&mut self) {
        for k in [&mut self.c2s, &mut self.s2c, &mut self.chan, &mut self.proof] {
            k.zeroize();
        }
    }
}

pub fn derive(dh: &[u8], mode: &str, psk: &str, th: &Key) -> LinkKeys {
    let ikm = Zeroizing::new([dh, psk.as_bytes()].concat());
    let prk = hkdf::Salt::new(hkdf::HKDF_SHA256, th).extract(&ikm);
    let key = |l: &str| expand::<32>(&prk, &format!("OmniTether v1 {mode} {l}"));
    let sas = u32::from_be_bytes(expand(&prk, &format!("OmniTether v1 {mode} sas"))) % 1_000_000;
    LinkKeys { c2s: key("c2s"), s2c: key("s2c"), chan: key("chan"), proof: hmac256(&key("proof"), th), sas: format!("{:03} {:03}", sas / 1000, sas % 1000) }
}

/// Подпись открытия канала: доказывает знание секрета сессии.
pub fn mac(chan: &Key, parts: &[&str]) -> Key {
    hmac256(chan, parts.join("\n").as_bytes())
}

/// Ключи одного канала: поток TCP и датаграммы UDP, в каждую сторону свой.
pub struct ChannelKeys {
    pub c2s: Key,
    pub s2c: Key,
    pub udp_c2s: Key,
    pub udp_s2c: Key,
}

pub fn derive_channel(chan: &Key, name: &str, nc: &[u8], ns: &[u8]) -> ChannelKeys {
    let prk = hkdf::Salt::new(hkdf::HKDF_SHA256, &[nc, ns].concat()).extract(chan);
    let key = |l: &str| expand::<32>(&prk, &format!("OmniTether v1 ch {name} {l}"));
    ChannelKeys { c2s: key("c2s"), s2c: key("s2c"), udp_c2s: key("uc2s"), udp_s2c: key("us2c") }
}

fn aes(key: &Key) -> LessSafeKey {
    LessSafeKey::new(UnboundKey::new(&AES_256_GCM, key).expect("длина ключа AES"))
}

fn nonce(counter: u64) -> Nonce {
    let mut n = [0; 12];
    n[4..].copy_from_slice(&counter.to_be_bytes());
    Nonce::assume_unique_for_key(n)
}

/// Кадры TCP одного направления. Nonce — счётчик кадров, AAD — три байта заголовка.
pub struct FrameCipher {
    key: LessSafeKey,
    counter: u64,
}

impl FrameCipher {
    pub fn new(key: &Key) -> Self {
        Self { key: aes(key), counter: 0 }
    }

    /// Данные — не длиннее [`MAX_INNER`].
    pub fn seal(&mut self, inner: u8, data: &[u8]) -> Vec<u8> {
        assert!(data.len() <= MAX_INNER, "кадр слишком большой");
        let len = (1 + data.len() + TAG_LEN) as u16;
        let mut f = Vec::with_capacity(3 + len as usize);
        f.push(FRAME_SEALED);
        f.extend(len.to_be_bytes());
        f.push(inner);
        f.extend(data);
        let (head, body) = f.split_at_mut(3);
        let tag = self.key.seal_in_place_separate_tag(nonce(self.counter), Aad::from(&*head), body).expect("шифрование");
        self.counter += 1;
        f.extend(tag.as_ref());
        f
    }

    /// Расшифровать на месте: вид кадра и данные. None — подделка или не по порядку, соединение надо рвать.
    pub fn open<'a>(&mut self, head: &[u8; 3], payload: &'a mut [u8]) -> Option<(u8, &'a mut [u8])> {
        if payload.len() < 1 + TAG_LEN {
            return None;
        }
        let pt = self.key.open_in_place(nonce(self.counter), Aad::from(head), payload).ok()?;
        self.counter += 1;
        let (inner, data) = pt.split_first_mut()?;
        Some((*inner, data))
    }
}

/// Датаграммы одного направления: `[0xD7][cid u32][seq u32][AES-GCM(данные)][тег]`.
/// Приёмник отбрасывает подделки и повторы (окно на 64 номера).
pub struct DatagramCipher {
    key: LessSafeKey,
    cid: u32,
    seq: u32,
    last: u32,
    window: u64,
}

pub fn datagram_cid(d: &[u8]) -> Option<u32> {
    if d.len() < DATAGRAM_HEADER + TAG_LEN || d[0] != DATAGRAM_MAGIC {
        return None;
    }
    Some(u32::from_be_bytes(d[1..5].try_into().unwrap()))
}

impl DatagramCipher {
    pub fn new(key: &Key, cid: u32) -> Self {
        Self { key: aes(key), cid, seq: 0, last: 0, window: 0 }
    }

    /// None — номера кончились: канал нужно открыть заново (nonce не повторяем).
    pub fn seal(&mut self, data: &[u8]) -> Option<Vec<u8>> {
        self.seq = self.seq.checked_add(1)?;
        let mut d = Vec::with_capacity(DATAGRAM_HEADER + data.len() + TAG_LEN);
        d.push(DATAGRAM_MAGIC);
        d.extend(self.cid.to_be_bytes());
        d.extend(self.seq.to_be_bytes());
        d.extend(data);
        let (head, body) = d.split_at_mut(DATAGRAM_HEADER);
        let tag = self.key.seal_in_place_separate_tag(nonce(self.seq.into()), Aad::from(&*head), body).ok()?;
        d.extend(tag.as_ref());
        Some(d)
    }

    /// Данные и признак «номер больше всех прежних»: по такому пакету можно запомнить адрес отправителя.
    pub fn open<'a>(&mut self, d: &'a mut [u8]) -> Option<(&'a [u8], bool)> {
        if datagram_cid(d)? != self.cid {
            return None;
        }
        let seq = u32::from_be_bytes(d[5..9].try_into().unwrap());
        if seq == 0 {
            return None;
        }
        // старые и повторные отбрасываем до расшифровки, окно двигаем только после проверки подлинности
        if seq <= self.last {
            let back = self.last - seq;
            if back >= 64 || self.window & (1 << back) != 0 {
                return None;
            }
        }
        let (head, body) = d.split_at_mut(DATAGRAM_HEADER);
        let pt = self.key.open_in_place(nonce(seq.into()), Aad::from(&*head), body).ok()?;
        let newest = seq > self.last;
        if newest {
            let shift = seq - self.last;
            self.window = if shift >= 64 { 1 } else { self.window << shift | 1 };
            self.last = seq;
        } else {
            self.window |= 1 << (self.last - seq);
        }
        Some((pt, newest))
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    /// Те же векторы, что в LinkCryptoTest на Android. Расхождение — телефон и компьютер не договорятся.
    #[test]
    fn vectors() {
        use std::array::from_fn;
        let dh: [u8; 32] = from_fn(|i| i as u8 + 1);
        let epk: [u8; 65] = from_fn(|i| (i * 3) as u8);
        let nc: [u8; 32] = from_fn(|i| 200 - i as u8);
        let ns: [u8; 16] = from_fn(|i| 100 + i as u8);
        let key: Key = from_fn(|i| i as u8);
        let th = transcript(br#"{"t":"hello"}"#, br#"{"t":"challenge"}"#, &epk, &nc);
        let k = derive(&dh, "pair", "0123456789abcdef01234567", &th);
        assert_eq!(hex(&k.c2s), "3234db05f1ed8d1614e2d68c14ccc1047bb464c451431ca0f71f193a0b41a6fc");
        assert_eq!(hex(&k.chan), "d8f52b8a34e6825e31f7dd28222c41339ba861b66c367a5e7f019decfbdb1009");
        assert_eq!(hex(&k.proof), "a8b6b85580af655f61e595768dc21e5a2c13b151bebb0cadfd75b3198f4a9da6");
        assert_eq!(k.sas, "405 734");
        let new = derive(&dh, "new", "", &th);
        assert_eq!((&hex(&new.c2s)[..], &new.sas[..]), ("b2a9d26c6281ff551791d47849b30310134e7d6a972782cab4a00c6f9fabd88f", "696 567"));
        let ck = derive_channel(&key, "spk", &key[..16], &ns);
        assert_eq!(hex(&ck.c2s), "bcec8f82a76ff581d99d177f4861a7c0a17951c459ddefc16c6000ea4d23c3d1");
        assert_eq!(hex(&ck.udp_s2c), "0e817f210eee8becb30eb9acf2b631765be3f2be2ff84e696a65283dd7251625");
        assert_eq!(hex(&DatagramCipher::new(&key, 7).seal(b"abc").unwrap()), "d7000000070000000174b4dc96ce21895a801f8c1a6b5ffa85d93f5f");
    }

    #[test]
    fn ecdh_agrees_and_rejects_bad_point() {
        let (a, b) = (EcdhKey::new(), EcdhKey::new());
        let (pa, pb) = (a.public, b.public);
        assert_eq!(*a.agree(&pb).unwrap(), *b.agree(&pa).unwrap());
        let mut bad = pa;
        bad[40] ^= 1;
        assert!(EcdhKey::new().agree(&bad).is_none());
    }

    #[test]
    fn frames_are_ordered_and_authentic() {
        let key = [7; 32];
        let (mut tx, mut rx) = (FrameCipher::new(&key), FrameCipher::new(&key));
        let big = vec![9; MAX_INNER];
        let (one, two) = (tx.seal(1, b"abc"), tx.seal(5, &big));
        let mut open = |f: &[u8]| {
            let mut p = f[3..].to_vec();
            rx.open(f[..3].try_into().unwrap(), &mut p).map(|(k, d)| (k, d.to_vec()))
        };
        assert!(open(&two).is_none(), "кадр не по порядку");
        assert_eq!(open(&one), Some((1, b"abc".to_vec())));
        assert!(open(&one).is_none(), "повтор");
        assert_eq!(open(&two), Some((5, big)));
    }

    #[test]
    fn datagram_window() {
        let key = [7; 32];
        let (mut tx, mut rx) = (DatagramCipher::new(&key, 3), DatagramCipher::new(&key, 3));
        let d: Vec<_> = (0..70).map(|_| tx.seal(b"x").unwrap()).collect();
        let mut open = |i: usize| rx.open(&mut d[i].clone()).map(|(_, newest)| newest);
        assert_eq!(open(1), Some(true));
        assert_eq!(open(0), Some(false), "опоздавший принимается");
        assert_eq!(open(0), None, "повтор");
        assert_eq!(open(69), Some(true));
        assert_eq!(open(6), Some(false), "край окна");
        assert_eq!(open(5), None, "слишком старый");
        let mut forged = tx.seal(b"x").unwrap();
        forged[10] ^= 1;
        assert!(rx.open(&mut forged).is_none());
        assert!(rx.open(&mut tx.seal(b"x").unwrap()).is_some());
    }

    #[test]
    fn datagram_numbers_do_not_wrap() {
        let mut c = DatagramCipher::new(&[1; 32], 1);
        c.seq = u32::MAX - 1;
        assert!(c.seal(b"x").is_some());
        assert!(c.seal(b"x").is_none());
        assert!(c.seal(b"x").is_none());
    }
}
