//! Канал одной функции проверенного телефона: поток TCP и датаграммы UDP, всё зашифровано.

use std::{
    io::{self, Read, Write},
    net::{Shutdown, SocketAddr, TcpStream},
    sync::{
        Arc, Mutex, OnceLock,
        atomic::{AtomicBool, Ordering::SeqCst},
    },
    time::Duration,
};

use super::Session;
use crate::{
    crypto::{ChannelKeys, DatagramCipher, FrameCipher, MAX_INNER},
    proto::{self, FRAME_SEALED, INNER_STREAM},
    win,
};

type Handler = Box<dyn Fn(&[u8]) + Send + Sync>;

pub struct Channel {
    pub session: Arc<Session>,
    /// spk, mic, cam или input.
    pub name: &'static str,
    pub cid: u32,
    pub remote: SocketAddr,
    tcp: TcpStream,
    rx: Mutex<Option<FrameCipher>>,
    tx: Mutex<FrameCipher>,
    udp_rx: Mutex<DatagramCipher>,
    udp_tx: Mutex<DatagramCipher>,
    /// Адрес телефона из последней подлинной датаграммы.
    peer: Mutex<Option<SocketAddr>>,
    handler: OnceLock<Handler>,
    closed: AtomicBool,
}

impl Channel {
    pub(super) fn new(session: Arc<Session>, tcp: TcpStream, remote: SocketAddr, name: &'static str, cid: u32, k: &ChannelKeys) -> Self {
        Self {
            session,
            name,
            cid,
            remote,
            tcp,
            rx: Some(FrameCipher::new(&k.c2s)).into(),
            tx: FrameCipher::new(&k.s2c).into(),
            udp_rx: DatagramCipher::new(&k.udp_c2s, cid).into(),
            udp_tx: DatagramCipher::new(&k.udp_s2c, cid).into(),
            peer: None.into(),
            handler: OnceLock::new(),
            closed: false.into(),
        }
    }

    /// Обработчик подлинных датаграмм; вызывается из потока UDP. Не должен удерживать `Arc` этого канала.
    pub fn on_received(&self, f: impl Fn(&[u8]) + Send + Sync + 'static) {
        let _ = self.handler.set(Box::new(f));
    }

    /// Поток байтов от телефона. Читатель один: второй вызов вернёт None.
    pub fn reader(self: &Arc<Self>) -> Option<ChannelReader> {
        let cipher = self.rx.lock().unwrap().take()?;
        Some(ChannelReader { ch: self.clone(), cipher, buf: vec![], pos: 0, end: 0 })
    }

    /// Тишина дольше срока завершит чтение ошибкой.
    pub fn set_read_timeout(&self, t: Duration) -> io::Result<()> {
        self.tcp.set_read_timeout(Some(t))
    }

    pub(super) fn write_plain(&self, data: &[u8]) -> io::Result<()> {
        (&self.tcp).write_all(data)
    }

    /// Записать байты в поток. После ошибки канал закрыт.
    pub fn write(&self, data: &[u8]) -> io::Result<()> {
        let result = {
            let mut tx = self.tx.lock().unwrap();
            data.chunks(MAX_INNER).try_for_each(|part| (&self.tcp).write_all(&tx.seal(INNER_STREAM, part)))
        };
        if result.is_err() {
            self.close();
        }
        result
    }

    pub(super) fn on_datagram(&self, raw: &mut [u8], from: SocketAddr) {
        if self.is_closed() {
            return;
        }
        let Some((data, newest)) = self.udp_rx.lock().unwrap().open(raw) else { return };
        // адрес берём только из свежего подлинного пакета: повтор старого пакета с чужого адреса звук не уведёт
        if newest {
            *self.peer.lock().unwrap() = Some(from);
        }
        if let Some(f) = self.handler.get() {
            f(data);
        }
    }

    /// Отправить датаграмму телефону. false — канал закрыт или адрес ещё неизвестен (телефон не прислал ни одной).
    pub fn send_datagram(&self, data: &[u8]) -> bool {
        let peer = *self.peer.lock().unwrap();
        let Some(to) = peer.filter(|_| !self.is_closed()) else { return false };
        let sealed = self.udp_tx.lock().unwrap().seal(data);
        match sealed {
            Some(d) => self.session.server.send_udp(&d, to),
            None => self.close(),
        }
        !self.is_closed()
    }

    /// Закончить передачу, чтобы последний кадр дошёл до телефона раньше закрытия.
    pub fn shutdown_send(&self) {
        let _ = self.tcp.shutdown(Shutdown::Write);
    }

    pub fn is_closed(&self) -> bool {
        self.closed.load(SeqCst)
    }

    pub fn close(&self) {
        if !self.closed.swap(true, SeqCst) {
            win::hang_up(&self.tcp);
            self.session.server.remove_channel(self.cid);
        }
    }
}

/// Расшифрованный поток канала: внутри — прежний протокол модуля.
pub struct ChannelReader {
    ch: Arc<Channel>,
    cipher: FrameCipher,
    buf: Vec<u8>,
    pos: usize,
    end: usize,
}

impl Read for ChannelReader {
    fn read(&mut self, out: &mut [u8]) -> io::Result<usize> {
        if out.is_empty() {
            return Ok(0);
        }
        while self.pos == self.end {
            let head = match proto::read_frame(&mut &self.ch.tcp, &mut self.buf) {
                Err(e) if e.kind() == io::ErrorKind::UnexpectedEof => return Ok(0),
                r => r?,
            };
            let opened = if head[0] == FRAME_SEALED { self.cipher.open(&head, &mut self.buf) } else { None };
            match opened {
                // данные лежат в buf сразу после байта вида
                Some((INNER_STREAM, data)) => (self.pos, self.end) = (1, 1 + data.len()),
                _ => return Err(io::Error::new(io::ErrorKind::InvalidData, "кадр не прошёл проверку подлинности")),
            }
        }
        let n = out.len().min(self.end - self.pos);
        out[..n].copy_from_slice(&self.buf[self.pos..self.pos + n]);
        self.pos += n;
        Ok(n)
    }
}
