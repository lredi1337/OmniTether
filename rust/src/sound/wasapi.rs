//! Звуковые устройства Windows (WASAPI). Приведение к 48 кГц стерео делает сама Windows.

use std::{
    sync::{
        Arc, Mutex,
        atomic::{AtomicBool, AtomicU64, Ordering::SeqCst},
        mpsc,
    },
    thread::{self, JoinHandle, sleep},
    time::{Duration, Instant},
};

use windows::{
    Win32::{
        Devices::FunctionDiscovery::PKEY_Device_FriendlyName,
        Foundation::{CloseHandle, HANDLE, PROPERTYKEY},
        Media::Audio::{
            AUDCLNT_BUFFERFLAGS_SILENT, AUDCLNT_SHAREMODE_SHARED, AUDCLNT_STREAMFLAGS_AUTOCONVERTPCM, AUDCLNT_STREAMFLAGS_EVENTCALLBACK,
            AUDCLNT_STREAMFLAGS_LOOPBACK, AUDCLNT_STREAMFLAGS_SRC_DEFAULT_QUALITY, DEVICE_STATE, DEVICE_STATE_ACTIVE, EDataFlow, ERole,
            Endpoints::IAudioEndpointVolume, IAudioCaptureClient, IAudioClient, IAudioRenderClient, IMMDevice, IMMDeviceEnumerator, IMMNotificationClient,
            IMMNotificationClient_Impl, MMDeviceEnumerator, WAVEFORMATEX, eConsole, eMultimedia, eRender,
        },
        System::{
            Com::{CLSCTX_ALL, CoCreateInstance, CoTaskMemFree, STGM_READ},
            Threading::{AvSetMmThreadCharacteristicsW, CreateEventW, WaitForSingleObject},
        },
    },
    core::{GUID, HRESULT, HSTRING, IUnknown, PCWSTR, PWSTR, Result, implement, interface, w},
};

use super::{Audio, Guard, RATE, Sink, SoundSettings, Source};
use crate::win::Com;

/// Смена устройства вывода Windows. Открытого API нет; этот интерфейс вызывает и панель «Звук».
#[interface("f8679f50-850a-41cf-9c72-430f290290c8")]
unsafe trait IPolicyConfig: IUnknown {
    // порядок методов важен; ненужные объявлены заглушками
    unsafe fn unused_0(&self) -> HRESULT;
    unsafe fn unused_1(&self) -> HRESULT;
    unsafe fn unused_2(&self) -> HRESULT;
    unsafe fn unused_3(&self) -> HRESULT;
    unsafe fn unused_4(&self) -> HRESULT;
    unsafe fn unused_5(&self) -> HRESULT;
    unsafe fn unused_6(&self) -> HRESULT;
    unsafe fn unused_7(&self) -> HRESULT;
    unsafe fn unused_8(&self) -> HRESULT;
    unsafe fn unused_9(&self) -> HRESULT;
    unsafe fn set_default_endpoint(&self, id: PCWSTR, role: ERole) -> HRESULT;
}
const POLICY_CONFIG: GUID = GUID::from_u128(0x870af99c_171d_4f9e_af0d_e63df40c2bc9);

struct Shared {
    settings: Arc<SoundSettings>,
    log: Box<dyn Fn(&str) + Send + Sync>,
    /// Растёт при каждой перемене звуковых устройств.
    changes: AtomicU64,
    /// Устройство, которое сейчас приглушено нами.
    muted: Mutex<Option<String>>,
}

pub struct WinAudio(Arc<Shared>);

impl WinAudio {
    /// Возвращает громкость и устройство вывода, если прошлый запуск не успел это сделать, и следит за устройствами.
    pub fn new(settings: Arc<SoundSettings>, log: impl Fn(&str) + Send + Sync + 'static) -> Self {
        let shared = Arc::new(Shared { settings, log: Box::new(log), changes: 0.into(), muted: None.into() });
        let (ready, wait) = mpsc::channel();
        let me = shared.clone();
        // поток живёт до конца программы
        let _ = thread::Builder::new().name("Audio devices".into()).spawn(move || {
            let _com = Com::new();
            me.restore_mutes();
            me.restore_default(None);
            let (changed, changes) = mpsc::channel();
            let client: IMMNotificationClient = Watcher { shared: me.clone(), changed }.into();
            // SAFETY: client живёт, пока живёт поток
            let en = enumerator().and_then(|en| unsafe { en.RegisterEndpointNotificationCallback(&client) }.map(|()| en));
            if let Err(e) = &en {
                (me.log)(&format!("Смена звуковых устройств не отслеживается: {e}"));
            }
            drop(ready);
            while changes.recv().is_ok() {
                sleep(Duration::from_millis(700)); // устройству нужно время, чтобы заработать
                while changes.try_recv().is_ok() {}
                me.restore_mutes();
            }
        });
        let _: std::result::Result<(), _> = wait.recv();
        Self(shared)
    }
}

#[implement(IMMNotificationClient)]
struct Watcher {
    shared: Arc<Shared>,
    changed: mpsc::Sender<()>,
}

impl Watcher {
    fn notify(&self) -> Result<()> {
        self.shared.changes.fetch_add(1, SeqCst);
        let _ = self.changed.send(());
        Ok(())
    }
}

impl IMMNotificationClient_Impl for Watcher_Impl {
    fn OnDeviceStateChanged(&self, _: &PCWSTR, _: DEVICE_STATE) -> Result<()> {
        self.notify()
    }
    fn OnDeviceAdded(&self, _: &PCWSTR) -> Result<()> {
        self.notify()
    }
    fn OnDeviceRemoved(&self, _: &PCWSTR) -> Result<()> {
        self.notify()
    }
    fn OnDefaultDeviceChanged(&self, _: EDataFlow, _: ERole, _: &PCWSTR) -> Result<()> {
        self.notify()
    }
    fn OnPropertyValueChanged(&self, _: &PCWSTR, _: &PROPERTYKEY) -> Result<()> {
        Ok(())
    }
}

// ───────── устройства ─────────

fn enumerator() -> Result<IMMDeviceEnumerator> {
    // SAFETY: обычное создание COM-объекта
    unsafe { CoCreateInstance(&MMDeviceEnumerator, None, CLSCTX_ALL) }
}

fn take_string(p: PWSTR) -> String {
    // SAFETY: строку выделила Windows, она заканчивается нулём; освобождаем один раз
    unsafe {
        let s = p.to_string().unwrap_or_default();
        CoTaskMemFree(Some(p.as_ptr().cast()));
        s
    }
}

fn id_of(d: &IMMDevice) -> Result<String> {
    // SAFETY: вызов метода живого объекта
    unsafe { d.GetId() }.map(take_string)
}

fn name_of(d: &IMMDevice) -> String {
    // SAFETY: вызовы методов живых объектов
    let name = unsafe { d.OpenPropertyStore(STGM_READ).and_then(|s| s.GetValue(&PKEY_Device_FriendlyName)) };
    name.map_or_else(|_| "?".into(), |v| v.to_string())
}

/// Включённое устройство с этим id.
fn active(en: &IMMDeviceEnumerator, id: &str) -> Option<IMMDevice> {
    // SAFETY: строка живёт до конца вызова
    unsafe { en.GetDevice(&HSTRING::from(id)).ok().filter(|d| d.GetState().is_ok_and(|s| s == DEVICE_STATE_ACTIVE)) }
}

/// Выбранное устройство, а если его нет — вывод Windows по умолчанию.
fn pick(en: &IMMDeviceEnumerator, id: Option<&str>) -> Result<IMMDevice> {
    match id.and_then(|id| active(en, id)) {
        Some(d) => Ok(d),
        // SAFETY: вызов метода живого объекта
        None => unsafe { en.GetDefaultAudioEndpoint(eRender, eMultimedia) },
    }
}

fn outputs(en: &IMMDeviceEnumerator) -> Result<Vec<IMMDevice>> {
    // SAFETY: вызовы методов живых объектов
    unsafe {
        let list = en.EnumAudioEndpoints(eRender, DEVICE_STATE_ACTIVE)?;
        Ok((0..list.GetCount()?).filter_map(|i| list.Item(i).ok()).collect())
    }
}

/// Устройство вывода для списка в окне.
#[derive(Clone, Debug, PartialEq)]
pub struct Device {
    pub id: String,
    pub name: String,
    pub is_cable: bool,
}

pub fn devices() -> Vec<Device> {
    let _com = Com::new();
    let Ok(en) = enumerator() else { return vec![] };
    let cable = find_cable(&en);
    let describe = |d: &IMMDevice| id_of(d).ok().map(|id| Device { name: name_of(d), is_cable: cable.as_ref() == Some(&id), id });
    outputs(&en).unwrap_or_default().iter().filter_map(describe).collect()
}

/// Вход VB-Cable: «CABLE Input (VB-Audio Virtual Cable)».
fn find_cable(en: &IMMDeviceEnumerator) -> Option<String> {
    let all = outputs(en).ok()?;
    let names: Vec<String> = all.iter().map(|d| name_of(d).to_lowercase()).collect();
    let i = ["cable input", "vb-audio"].iter().find_map(|s| names.iter().position(|n| n.contains(s)))?;
    id_of(&all[i]).ok()
}

/// Выключить или включить звук устройства. Возвращает, был ли он выключен.
fn set_mute(d: &IMMDevice, mute: bool) -> Result<bool> {
    // SAFETY: вызовы методов живых объектов
    unsafe {
        let v: IAudioEndpointVolume = d.Activate(CLSCTX_ALL, None)?;
        let was = v.GetMute()?.as_bool();
        v.SetMute(mute, std::ptr::null())?;
        Ok(was)
    }
}

/// Сделать устройством вывода Windows. Роль «связь» не трогаем.
fn set_default(id: &str) -> Result<()> {
    let id = HSTRING::from(id);
    // SAFETY: порядок методов интерфейса одинаков в Windows 7–11, строка живёт до конца вызовов
    unsafe {
        let p: IPolicyConfig = CoCreateInstance(&POLICY_CONFIG, None, CLSCTX_ALL)?;
        p.set_default_endpoint(PCWSTR(id.as_ptr()), eConsole).ok()?;
        p.set_default_endpoint(PCWSTR(id.as_ptr()), eMultimedia).ok()
    }
}

/// Когда сверить, на том ли устройстве мы работаем: через полсекунды после последней перемены.
struct Changes {
    seen: u64,
    at: Option<Instant>,
}

impl Shared {
    fn changes(&self) -> Changes {
        Changes { seen: self.changes.load(SeqCst), at: None }
    }

    fn settled(&self, c: &mut Changes) -> bool {
        let now = self.changes.load(SeqCst);
        if now != c.seen {
            *c = Changes { seen: now, at: Some(Instant::now()) };
        }
        c.at.take_if(|t| t.elapsed() > Duration::from_millis(500)).is_some()
    }

    fn mic_target(&self, en: &IMMDeviceEnumerator) -> Option<String> {
        self.settings.get().mic_output_device_id.or_else(|| find_cable(en))
    }

    // ── приглушение компьютера на время трансляции ──

    fn mute(&self, d: &IMMDevice, id: &str) {
        let mut muted = self.muted.lock().unwrap();
        if muted.as_deref() == Some(id) {
            return;
        }
        // захват переехал на другое устройство — прежнему вернуть звук
        *muted = None;
        self.unmute_recorded(None);
        // сначала запись, потом действие: сбой между ними не оставит компьютер без звука
        self.settings.update(|s| s.restore_mute_device_ids.push(id.into()));
        if set_mute(d, true).is_ok_and(|was| !was) {
            *muted = Some(id.into());
        } else {
            // звук выключил сам человек или устройство не далось: возвращать нечего
            self.settings.update(|s| s.restore_mute_device_ids.retain(|x| x != id));
        }
    }

    fn unmute(&self) {
        *self.muted.lock().unwrap() = None;
        self.restore_mutes();
    }

    /// Вернуть звук и тем устройствам, с которыми не удалось раньше: выдернутые наушники подключили снова.
    fn restore_mutes(&self) {
        let muted = self.muted.lock().unwrap();
        self.unmute_recorded(muted.as_deref());
    }

    fn unmute_recorded(&self, except: Option<&str>) {
        let mut ids = self.settings.get().restore_mute_device_ids;
        ids.retain(|id| Some(id.as_str()) != except);
        if ids.is_empty() {
            return;
        }
        let Ok(en) = enumerator() else { return };
        ids.retain(|id| active(&en, id).is_some_and(|d| set_mute(&d, false).is_ok()));
        if !ids.is_empty() {
            self.settings.update(|s| s.restore_mute_device_ids.retain(|x| !ids.contains(x)));
        }
    }

    // ── устройство вывода Windows на время трансляции ──

    /// Возвращает устройство, на которое переключили.
    fn switch_default(&self) -> Option<String> {
        let s = self.settings.get();
        let target = s.loopback_device_id.filter(|_| s.switch_default_while_streaming)?;
        let en = enumerator().ok()?;
        let device = active(&en, &target)?;
        let prev = pick(&en, None).ok()?;
        let prev_id = id_of(&prev).ok().filter(|p| *p != target)?;
        if self.mic_target(&en).as_ref() == Some(&target) {
            (self.log)("Внимание: динамик слушает устройство, в которое выводится микрофон, — телефон услышит сам себя");
        }
        self.settings.update(|s| s.restore_default_device_id = Some(prev_id));
        if let Err(e) = set_default(&target) {
            (self.log)(&format!("Не удалось сменить устройство вывода Windows: {e}"));
            self.restore_default(None);
            return None;
        }
        (self.log)(&format!("Устройство вывода Windows на время трансляции: {} (было {})", name_of(&device), name_of(&prev)));
        Some(target)
    }

    fn restore_default(&self, switched: Option<&str>) {
        let Some(prev) = self.settings.get().restore_default_device_id else { return };
        let Ok(en) = enumerator() else { return };
        let current = pick(&en, None).and_then(|d| id_of(&d)).ok();
        // человек за это время сам выбрал другое устройство — не трогаем
        let theirs = switched.is_some() && current.as_deref() != switched;
        if !theirs && current.as_ref() != Some(&prev) {
            let Some(d) = active(&en, &prev).filter(|_| set_default(&prev).is_ok()) else {
                // отключено (наушники вынуты) — запись остаётся до следующего запуска
                return (self.log)("Прежнее устройство вывода Windows сейчас недоступно, вернуть его не удалось");
            };
            (self.log)(&format!("Устройство вывода Windows возвращено: {}", name_of(&d)));
        }
        self.settings.update(|s| s.restore_default_device_id = None);
    }
}

// ───────── потоки звука ─────────

struct Event(HANDLE);
impl Drop for Event {
    fn drop(&mut self) {
        // SAFETY: дескриптор наш и закрывается один раз
        let _ = unsafe { CloseHandle(self.0) };
    }
}

/// Открытое устройство: float 32 бита, 48 кГц, стерео.
struct Client {
    client: IAudioClient,
    event: Event,
    size: u32,
}

impl Client {
    fn open(d: &IMMDevice, flags: u32, buffer: Duration) -> Result<Self> {
        let format = WAVEFORMATEX {
            wFormatTag: 3, // WAVE_FORMAT_IEEE_FLOAT
            nChannels: 2,
            nSamplesPerSec: RATE as u32,
            nAvgBytesPerSec: RATE as u32 * 8,
            nBlockAlign: 8,
            wBitsPerSample: 32,
            cbSize: 0,
        };
        let flags = flags | AUDCLNT_STREAMFLAGS_EVENTCALLBACK | AUDCLNT_STREAMFLAGS_AUTOCONVERTPCM | AUDCLNT_STREAMFLAGS_SRC_DEFAULT_QUALITY;
        // SAFETY: format живёт до конца вызова, событие закрывается после клиента (порядок полей)
        unsafe {
            let client: IAudioClient = d.Activate(CLSCTX_ALL, None)?;
            client.Initialize(AUDCLNT_SHAREMODE_SHARED, flags, buffer.as_nanos() as i64 / 100, 0, &format, None)?;
            let event = Event(CreateEventW(None, false, false, None)?);
            client.SetEventHandle(event.0)?;
            let size = client.GetBufferSize()?;
            Ok(Self { client, event, size })
        }
    }

    fn start(&self) -> Result<()> {
        // SAFETY: клиент инициализирован, событие задано
        unsafe { self.client.Start() }
    }

    /// Дождаться, пока устройству что-то понадобится.
    fn wait(&self) {
        // SAFETY: событие открыто
        unsafe { WaitForSingleObject(self.event.0, 200) };
    }
}

struct Output {
    io: Client,
    render: IAudioRenderClient,
}

impl Output {
    fn open(d: &IMMDevice, buffer: Duration) -> Result<Self> {
        let io = Client::open(d, 0, buffer)?;
        // SAFETY: клиент инициализирован на вывод
        let render = unsafe { io.client.GetService()? };
        Ok(Self { io, render })
    }

    /// Дополнить буфер устройства. None — тишиной.
    fn fill(&self, source: Option<&mut Source>) -> Result<()> {
        // SAFETY: GetBuffer даёт n кадров по два f32; обнуляем их до создания среза и возвращаем столько же
        unsafe {
            let n = self.io.size - self.io.client.GetCurrentPadding()?;
            if n == 0 {
                return Ok(());
            }
            let p = self.render.GetBuffer(n)?.cast::<f32>();
            let flags = match source {
                Some(f) => {
                    p.write_bytes(0, n as usize * 2);
                    f(std::slice::from_raw_parts_mut(p, n as usize * 2));
                    0
                }
                None => AUDCLNT_BUFFERFLAGS_SILENT.0 as u32,
            };
            self.render.ReleaseBuffer(n, flags)
        }
    }
}

/// Поток звука; при уничтожении останавливается и дожидается конца.
struct Worker {
    stop: Arc<AtomicBool>,
    thread: Option<JoinHandle<()>>,
}

impl Worker {
    fn spawn(name: &str, f: impl FnOnce(&AtomicBool) + Send + 'static) -> std::io::Result<Self> {
        let stop = Arc::new(AtomicBool::new(false));
        let flag = stop.clone();
        let thread = thread::Builder::new().name(name.into()).spawn(move || {
            let _com = Com::new();
            let mut task = 0;
            // SAFETY: приоритет звукового потока; снимется вместе с потоком
            let _ = unsafe { AvSetMmThreadCharacteristicsW(w!("Audio"), &mut task) };
            f(&flag);
        })?;
        Ok(Self { stop, thread: Some(thread) })
    }
}

impl Drop for Worker {
    fn drop(&mut self) {
        self.stop.store(true, SeqCst);
        if let Some(t) = self.thread.take() {
            let _ = t.join();
        }
    }
}

/// Подождать, но не дольше остановки.
fn pause(stop: &AtomicBool, time: Duration) {
    let end = Instant::now() + time;
    while !stop.load(SeqCst) && Instant::now() < end {
        sleep(Duration::from_millis(20));
    }
}

impl Shared {
    fn capture_loop(&self, stop: &AtomicBool, sink: &mut Sink) {
        let switched = self.switch_default();
        let mut last = String::new();
        while !stop.load(SeqCst) {
            if let Err(e) = self.capture(stop, switched.is_some(), sink) {
                let e = e.to_string();
                if e != last {
                    (self.log)(&format!("Захват звука прерван: {e}"));
                    last = e;
                }
                pause(stop, Duration::from_secs(1));
            }
        }
        self.unmute();
        if switched.is_some() {
            self.restore_default(switched.as_deref());
        }
    }

    /// Слушать одно устройство. Ok — остановка или пора перейти на другое.
    fn capture(&self, stop: &AtomicBool, switched: bool, sink: &mut Sink) -> Result<()> {
        let mut changes = self.changes();
        let en = enumerator()?;
        let wanted = self.settings.get();
        let selected = wanted.loopback_device_id.as_deref();
        let device = pick(&en, selected)?;
        let id = id_of(&device)?;
        let input = Client::open(&device, AUDCLNT_STREAMFLAGS_LOOPBACK, Duration::from_millis(100))?;
        // SAFETY: клиент инициализирован на захват
        let packets: IAudioCaptureClient = unsafe { input.client.GetService()? };
        // когда ничего не играет, захват молчит; своя тишина на том же устройстве делает поток непрерывным
        let quiet = Output::open(&device, Duration::from_millis(500))?;
        quiet.fill(None)?;
        quiet.io.start()?;
        input.start()?;
        if wanted.mute_pc_while_streaming && !switched {
            self.mute(&device, &id);
        }
        (self.log)(&format!("Захват звука: {}", name_of(&device)));
        let mut silence = vec![];
        loop {
            input.wait();
            if stop.load(SeqCst) || (self.settled(&mut changes) && pick(&en, selected).and_then(|d| id_of(&d)).is_ok_and(|now| now != id)) {
                return Ok(());
            }
            quiet.fill(None)?;
            // SAFETY: GetBuffer даёт n кадров по два f32, действительных до ReleaseBuffer
            unsafe {
                while packets.GetNextPacketSize()? > 0 {
                    let (mut p, mut n, mut flags) = (std::ptr::null_mut(), 0, 0);
                    packets.GetBuffer(&mut p, &mut n, &mut flags, None, None)?;
                    let len = n as usize * 2;
                    if flags & AUDCLNT_BUFFERFLAGS_SILENT.0 as u32 != 0 {
                        silence.resize(len, 0.0);
                        sink(&silence);
                    } else if len > 0 {
                        sink(std::slice::from_raw_parts(p.cast::<f32>(), len));
                    }
                    packets.ReleaseBuffer(n)?;
                }
            }
        }
    }

    /// Играть в одно устройство. Ok — остановка или пора перейти на другое.
    fn playback(&self, stop: &AtomicBool, source: &mut Source, opened: &mut dyn FnMut(String)) -> Result<()> {
        let mut changes = self.changes();
        let en = enumerator()?;
        let device = pick(&en, self.mic_target(&en).as_deref())?;
        let id = id_of(&device)?;
        let out = Output::open(&device, Duration::from_millis(30))?;
        out.fill(None)?;
        out.io.start()?;
        opened(name_of(&device));
        let moved = || pick(&en, self.mic_target(&en).as_deref()).and_then(|d| id_of(&d)).is_ok_and(|now| now != id);
        loop {
            out.io.wait();
            if stop.load(SeqCst) || (self.settled(&mut changes) && moved()) {
                return Ok(());
            }
            out.fill(Some(source))?;
        }
    }
}

impl Audio for WinAudio {
    fn listen(&self, mut sink: Sink) -> Guard {
        let me = self.0.clone();
        match Worker::spawn("Audio capture", move |stop| me.capture_loop(stop, &mut sink)) {
            Ok(w) => Box::new(w),
            Err(e) => {
                (self.0.log)(&format!("Захват звука не запущен: {e}"));
                Box::new(())
            }
        }
    }

    fn play(&self, mut source: Source, failed: Box<dyn FnOnce(&str) + Send>) -> std::result::Result<(String, Guard), String> {
        let me = self.0.clone();
        let (tx, ready) = mpsc::channel();
        let worker = Worker::spawn("Audio playback", move |stop| {
            let mut first = Some(tx);
            let mut attempts = 0;
            while !stop.load(SeqCst) {
                let result = me.playback(stop, &mut source, &mut |name| {
                    attempts = 0;
                    match first.take() {
                        Some(tx) => drop(tx.send(Ok(name))),
                        None => (me.log)(&format!("Вывод микрофона: {name}")),
                    }
                });
                let Err(e) = result else { continue };
                if let Some(tx) = first.take() {
                    return drop(tx.send(Err(e.to_string())));
                }
                attempts += 1;
                if attempts == 5 {
                    return failed(&e.to_string());
                }
                pause(stop, Duration::from_millis(500));
            }
        })
        .map_err(|e| e.to_string())?;
        let name = ready.recv().map_err(|_| "поток вывода не запустился")??;
        Ok((name, Box::new(worker)))
    }

    fn refresh(&self) {
        self.0.changes.fetch_add(1, SeqCst);
    }
}
