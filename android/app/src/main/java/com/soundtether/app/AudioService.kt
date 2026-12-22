package com.soundtether.app

import com.omnitether.app.MainActivity
import com.omnitether.app.link.ChannelException
import com.omnitether.app.link.LinkChannel
import com.omnitether.app.link.OmniLink
import com.omnitether.app.R
import android.Manifest
import android.app.NotificationChannel
import android.app.NotificationManager
import android.app.PendingIntent
import android.app.Service
import android.content.BroadcastReceiver
import android.content.Context
import android.content.Intent
import android.content.IntentFilter
import android.content.pm.PackageManager
import android.content.pm.ServiceInfo
import android.media.AudioAttributes
import android.media.AudioFocusRequest
import android.media.AudioManager
import android.net.wifi.WifiManager
import android.os.Build
import android.os.IBinder
import android.os.PowerManager
import android.os.SystemClock
import androidx.core.app.NotificationCompat
import androidx.core.app.ServiceCompat
import androidx.core.content.ContextCompat
import com.soundtether.app.audio.Engine
import com.soundtether.app.audio.MicEngine
import com.soundtether.app.audio.SpeakerEngine
import com.soundtether.app.net.Connection
import com.soundtether.app.net.Proto
import com.soundtether.app.net.StreamParams
import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.CompletableDeferred
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.Job
import kotlinx.coroutines.NonCancellable
import kotlinx.coroutines.SupervisorJob
import kotlinx.coroutines.cancel
import kotlinx.coroutines.delay
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.update
import kotlinx.coroutines.isActive
import kotlinx.coroutines.launch
import kotlinx.coroutines.runInterruptible
import kotlinx.coroutines.withContext
import kotlinx.coroutines.withTimeoutOrNull
import org.json.JSONObject

enum class Status { IDLE, CONNECTING, STREAMING, RECONNECTING, ERROR }

data class UiState(
    val status: Status = Status.IDLE,
    val mode: String? = null,
    val serverName: String? = null,
    val message: String? = null,
    val rttMs: Int = -1,
    val bufferMs: Int = -1,
    val lost: Long = 0,
    val levelDb: Float = -100f,
    val muted: Boolean = false,
    val ducked: Boolean = false,
    val codecDesc: String = "",
)

/** Общее состояние для интерфейса. */
object AppState {
    internal val speakerState = MutableStateFlow(UiState())
    internal val micState = MutableStateFlow(UiState())
    /** Динамик и микрофон — два независимых сервиса, у каждого своё состояние. */
    internal fun of(mode: String): MutableStateFlow<UiState> = if (mode == "mic") micState else speakerState
    val speaker: StateFlow<UiState> = speakerState
    val mic: StateFlow<UiState> = micState
    /** «Стоп» в уведомлении: функцию выключил пользователь. Главный поток. */
    var onUserStop: ((mode: String) -> Unit)? = null
}

private class FatalError(msg: String) : Exception(msg)

/**
 * Foreground Service: держит соединение и звук, пока экран выключен.
 * Переподключается при обрыве связи.
 */
/** Сервис динамика: звук ПК играет на телефоне. */
class SpeakerService : AudioService("speaker")

/** Сервис микрофона: телефон — микрофон ПК. Работает одновременно с динамиком. */
class MicService : AudioService("mic")

abstract class AudioService(private val slot: String) : Service() {
    private val ui get() = AppState.of(slot)
    private val notifId get() = if (slot == "mic") 2 else 1

    companion object {
        const val ACTION_START = "com.soundtether.START"
        const val ACTION_STOP = "com.soundtether.STOP"
        private const val ACTION_USER_STOP = "com.soundtether.USER_STOP"
        const val ACTION_VOL_UP = "com.soundtether.VOL_UP"
        const val ACTION_VOL_DOWN = "com.soundtether.VOL_DOWN"
        const val ACTION_TOGGLE_MUTE = "com.soundtether.MUTE"
        private const val CHANNEL = "soundtether"
        private const val RECONNECT_GIVE_UP_MS = 5 * 60_000L

        private fun cls(mode: String): Class<out AudioService> = if (mode == "mic") MicService::class.java else SpeakerService::class.java

        /** Подключается к компьютеру общего подключения. Вызывать, пока приложение на экране. */
        fun start(ctx: Context, mode: String) {
            // без доступа Android не даст запустить сервис микрофона и закроет приложение
            if (mode == "mic" && ContextCompat.checkSelfPermission(ctx, Manifest.permission.RECORD_AUDIO) != PackageManager.PERMISSION_GRANTED) {
                AppState.of(mode).value = UiState(status = Status.ERROR, mode = mode, message = ctx.getString(R.string.err_mic_permission))
                return
            }
            AppState.of(mode).value = UiState(status = Status.CONNECTING, mode = mode, serverName = pcName())
            try {
                ContextCompat.startForegroundService(ctx, Intent(ctx, cls(mode)).setAction(ACTION_START))
            } catch (e: Exception) { // Android запретил запуск из фона
                AppState.of(mode).value = UiState(status = Status.ERROR, mode = mode, message = e.message)
            }
        }

        fun stop(ctx: Context, mode: String) {
            val st = AppState.of(mode)
            if (st.value.status == Status.IDLE) return
            // после ошибки сервис уже остановился сам
            if (st.value.status == Status.ERROR) { st.value = UiState(); return }
            try { ctx.startService(Intent(ctx, cls(mode)).setAction(ACTION_STOP)) } catch (_: Exception) { st.value = UiState() }
        }

        private fun pcName(): String? = (OmniLink.state.value as? OmniLink.State.Connected)?.pc?.name

        fun send(ctx: Context, mode: String, action: String) {
            if (AppState.of(mode).value.status.let { it == Status.IDLE || it == Status.ERROR }) return
            ctx.startService(Intent(ctx, cls(mode)).setAction(action))
        }
    }

    private val scope = CoroutineScope(SupervisorJob() + Dispatchers.IO)
    @Volatile private var job: Job? = null
    /** Идущая остановка: новый запуск ждёт её, чтобы она не освободила его блокировки и не остановила сервис. */
    @Volatile private var stopJob: Job? = null
    @Volatile private var engine: Engine? = null
    @Volatile private var conn: Connection? = null
    private lateinit var settings: Settings
    private lateinit var am: AudioManager
    private var wakeLock: PowerManager.WakeLock? = null
    private var wifiLocks = emptyList<WifiManager.WifiLock>()
    /** Номер последней команды: остановка с ним не погасит сервис, если следом уже пришёл новый запуск. */
    private var lastStart = 0
    private var focusRequest: AudioFocusRequest? = null
    private var noisyRegistered = false
    @Volatile private var focusDucked = false
    @Volatile private var streamedOk = false

    override fun onBind(intent: Intent?): IBinder? = null

    override fun onCreate() {
        super.onCreate()
        settings = Settings(this)
        am = getSystemService(AUDIO_SERVICE) as AudioManager
        val nm = getSystemService(NOTIFICATION_SERVICE) as NotificationManager
        nm.createNotificationChannel(
            NotificationChannel(CHANNEL, getString(R.string.notif_channel), NotificationManager.IMPORTANCE_LOW).apply { setShowBadge(false) }
        )
    }

    override fun onStartCommand(intent: Intent?, flags: Int, startId: Int): Int {
        lastStart = startId
        when (intent?.action) {
            ACTION_START -> {
                val mode = slot
                // на каждый запуск Android ждёт перехода на передний план, даже если сервис уже там
                if (!goForeground(mode)) { stopSelf(startId); return START_NOT_STICKY }
                // Тот же режим уже идёт — не рвём соединение повторным запуском.
                if (job?.isActive == true && ui.value.status != Status.ERROR) return START_NOT_STICKY
                startSession(mode)
            }
            ACTION_STOP -> stopAll()
            ACTION_USER_STOP -> { stopAll(); AppState.onUserStop?.invoke(slot) }
            ACTION_VOL_UP -> am.adjustStreamVolume(AudioManager.STREAM_MUSIC, AudioManager.ADJUST_RAISE, AudioManager.FLAG_SHOW_UI)
            ACTION_VOL_DOWN -> am.adjustStreamVolume(AudioManager.STREAM_MUSIC, AudioManager.ADJUST_LOWER, AudioManager.FLAG_SHOW_UI)
            ACTION_TOGGLE_MUTE -> {
                val m = !ui.value.muted
                // включаем звук снова — снова забираем аудиофокус (его могли отдать другому приложению)
                if (!m && ui.value.mode == "speaker" && ui.value.status == Status.STREAMING) requestFocus()
                engine?.muted = m
                ui.update { it.copy(muted = m) }
                updateNotification()
            }
            null -> stopSelf()
        }
        return START_NOT_STICKY
    }

    private fun goForeground(mode: String): Boolean {
        if (mode == "mic" && ContextCompat.checkSelfPermission(this, Manifest.permission.RECORD_AUDIO) != PackageManager.PERMISSION_GRANTED) {
            ui.value = UiState(status = Status.ERROR, message = getString(R.string.err_mic_permission))
            return false
        }
        val type = if (Build.VERSION.SDK_INT >= 29) {
            if (mode == "mic") ServiceInfo.FOREGROUND_SERVICE_TYPE_MICROPHONE else ServiceInfo.FOREGROUND_SERVICE_TYPE_MEDIA_PLAYBACK
        } else 0
        return try {
            ui.update { it.copy(mode = mode) }
            ServiceCompat.startForeground(this, notifId, buildNotification(), type)
            true
        } catch (e: Exception) {
            ui.value = UiState(status = Status.ERROR, message = e.message)
            false
        }
    }

    // ───────────── Сессия ─────────────

    private fun startSession(mode: String) {
        val old = job
        val pendingStop = stopJob
        job = scope.launch {
            old?.let { it.cancel(); it.join() }
            pendingStop?.join()
            acquireLocks(mode)
            ui.value = UiState(status = Status.CONNECTING, mode = mode, serverName = pcName())
            updateNotification()
            var attempt = 0
            var failingSince = SystemClock.elapsedRealtime()
            while (isActive) {
                streamedOk = false
                try {
                    runSession(mode)
                } catch (e: CancellationException) {
                    throw e
                } catch (e: FatalError) {
                    setState(Status.ERROR, e.message)
                    break
                } catch (e: Exception) {
                    ui.update { it.copy(message = e.message ?: e.toString()) }
                }
                if (!settings.autoReconnect) { setState(Status.ERROR, ui.value.message ?: getString(R.string.st_disconnected)); break }
                // после успешной трансляции начинаем отсчёт заново: быстрый первый повтор
                if (streamedOk) { attempt = 0; failingSince = SystemClock.elapsedRealtime() }
                // ПК выключен или ушёл из сети — не пытаться вечно (батарея), сообщить пользователю
                if (SystemClock.elapsedRealtime() - failingSince > RECONNECT_GIVE_UP_MS) {
                    setState(Status.ERROR, getString(R.string.err_gave_up, ui.value.message ?: getString(R.string.st_disconnected)))
                    break
                }
                attempt++
                setState(Status.RECONNECTING, ui.value.message)
                delay(minOf(500L * attempt, 3000L))
            }
            if (ui.value.status == Status.ERROR) {
                val me = coroutineContext[Job]
                withContext(Dispatchers.Main + NonCancellable) {
                    // за это время могли запустить новую сессию — тогда её не трогаем
                    if (job === me) { job = null; releaseLocks(); stopForegroundCompat(); stopSelf(lastStart) }
                }
            }
        }
    }

    private fun setState(s: Status, msg: String? = null) {
        ui.update { it.copy(status = s, message = msg, levelDb = -100f) }
        updateNotification()
    }

    private suspend fun runSession(mode: String) {
        val welcome = CompletableDeferred<JSONObject>()
        val started = CompletableDeferred<JSONObject>()
        val closed = CompletableDeferred<String>()

        // общее подключение уже проверило телефон и компьютер: сразу открываем канал
        var opened: LinkChannel? = null
        val ch = try {
            runInterruptible(Dispatchers.IO) { OmniLink.open(if (mode == "mic") "mic" else "spk").also { opened = it } }
        } catch (e: CancellationException) { opened?.close(); throw e
        } catch (e: ChannelException) { if (e.fatal) throw FatalError(e.message ?: "") else throw e }

        val c = Connection(ch, object : Connection.Listener {
            override fun onJson(msg: JSONObject) {
                when (msg.optString("t")) {
                    "welcome" -> welcome.complete(msg)
                    "started" -> started.complete(msg)
                    "error" -> {
                        val text = msg.optString("msg", "error")
                        if (!started.isCompleted) started.completeExceptionally(Exception(text))
                        if (!welcome.isCompleted) welcome.completeExceptionally(Exception(text))
                        closed.complete(text)
                    }
                    "stopped" -> closed.complete(getString(R.string.st_server_stopped))
                    "bye" -> closed.complete(getString(R.string.st_server_stopped))
                    "ping" -> conn?.sendJson(JSONObject().put("t", "pong").put("ts", msg.opt("ts")))
                    "pong" -> {
                        val rtt = (SystemClock.elapsedRealtime() - msg.optLong("ts")).toInt()
                        ui.update { it.copy(rttMs = rtt) }
                    }
                }
            }
            override fun onAudioFrame(data: ByteArray, len: Int) { engine?.onTcpAudio(data, len) }
            override fun onClosed(reason: String) {
                closed.complete(reason)
                welcome.completeExceptionally(Exception(reason))
                started.completeExceptionally(Exception(reason))
            }
        })
        conn = c
        try {
            c.start()
            // withTimeoutOrNull, а не withTimeout: таймаут withTimeout — это CancellationException,
            // и цикл переподключения принимал его за «Стоп» и навсегда замолкал.
            val w = withTimeoutOrNull(4000) { welcome.await() } ?: throw Exception(getString(R.string.st_timeout))
            val session = w.optLong("session").toInt()
            val serverName = w.optString("name", ch.pc.name)

            val transport = if (ch.hasUdp) settings.resolveTransport(ch.pc.host) else "tcp"
            val req = StreamParams(
                mode = mode,
                codec = if (settings.codec == "pcm") Proto.CODEC_PCM else Proto.CODEC_OPUS,
                bitrate = settings.bitrateKbps * 1000,
                frameMs = settings.frameMs,
                channels = if (mode == "mic") (if (settings.micStereo) 2 else 1) else (if (settings.speakerStereo) 2 else 1),
                transport = transport,
            )
            c.sendJson(JSONObject().put("t", "start").put("mode", req.mode).put("codec", Proto.codecName(req.codec))
                .put("bitrate", req.bitrate).put("frameMs", req.frameMs).put("channels", req.channels).put("transport", req.transport))
            val st = withTimeoutOrNull(4000) { started.await() } ?: throw Exception(getString(R.string.st_timeout))
            val p = StreamParams(
                mode = st.optString("mode", req.mode),
                codec = if (st.optString("codec") == "pcm") Proto.CODEC_PCM else Proto.CODEC_OPUS,
                bitrate = st.optInt("bitrate", req.bitrate),
                frameMs = st.optInt("frameMs", req.frameMs),
                channels = st.optInt("channels", req.channels),
                transport = st.optString("transport", req.transport),
            )

            val e: Engine = if (p.isSpeaker) SpeakerEngine(this, p, session, ch, settings)
            else MicEngine(this, p, session, c, settings)
            e.muted = ui.value.muted
            engine = e
            e.start()
            // звук выключен — чужую музыку не прерываем
            if (p.isSpeaker) { if (!ui.value.muted) requestFocus() } else abandonFocus()

            val desc = (if (p.codec == Proto.CODEC_OPUS) "Opus ${p.bitrate / 1000} ${getString(R.string.kbps)}" else "PCM") +
                " · ${p.frameMs} ${getString(R.string.unit_ms)} · ${getString(if (p.channels == 2) R.string.ch_stereo else R.string.ch_mono)} · ${p.transport.uppercase()}"
            streamedOk = true
            ui.update { it.copy(status = Status.STREAMING, serverName = serverName, codecDesc = desc, message = null) }
            updateNotification()

            val power = getSystemService(POWER_SERVICE) as PowerManager
            var tick = 0
            while (!closed.isCompleted) {
                delay(250)
                tick++
                if (SystemClock.elapsedRealtime() - c.lastRxMs > 5000) { c.close(getString(R.string.st_timeout)); break }
                if (tick % 4 == 0) c.sendJson(JSONObject().put("t", "ping").put("ts", SystemClock.elapsedRealtime()))
                if (e is SpeakerEngine) {
                    e.error?.let { throw Exception(it) }
                    val inCall = am.mode == AudioManager.MODE_IN_CALL || am.mode == AudioManager.MODE_IN_COMMUNICATION
                    e.ducked = inCall || focusDucked
                    e.screenOff = !power.isInteractive
                    e.volume = settings.volume
                    if (tick % 2 == 0) c.sendJson(JSONObject().put("t", "stats").put("bufferMs", e.bufferMs).put("lost", e.lost))
                } else if (e is MicEngine) {
                    e.gainDb = settings.micGainDb
                    e.error?.let { throw Exception(it) }
                    if (tick % 2 == 0) c.sendJson(JSONObject().put("t", "level").put("db", e.levelDb.toDouble()))
                }
                ui.update {
                    it.copy(levelDb = e.levelDb, bufferMs = e.bufferMs, lost = e.lost, ducked = (e as? SpeakerEngine)?.ducked ?: false)
                }
            }
            throw Exception(closed.await())
        } finally {
            withContext(NonCancellable) {
                engine?.stop()
                engine = null
                if (!c.isClosed) {
                    c.sendJson(JSONObject().put("t", "stop"))
                    c.bye()
                }
                conn = null
            }
        }
    }

    // ───────────── Звук: фокус, наушники ─────────────

    private val focusListener = AudioManager.OnAudioFocusChangeListener { change ->
        when (change) {
            AudioManager.AUDIOFOCUS_LOSS_TRANSIENT -> focusDucked = true
            // короткий сигнал навигатора или уведомления: Android сам сделает нас тише на это время
            AudioManager.AUDIOFOCUS_LOSS_TRANSIENT_CAN_DUCK -> {}
            AudioManager.AUDIOFOCUS_LOSS -> {
                // на телефоне включили другую музыку или видео — выключаем звук ПК, а не играем поверх
                focusDucked = false
                focusRequest = null
                engine?.muted = true
                ui.update { it.copy(muted = true) }
                updateNotification()
            }
            else -> focusDucked = false
        }
    }

    private fun requestFocus() {
        if (focusRequest != null) return
        val req = AudioFocusRequest.Builder(AudioManager.AUDIOFOCUS_GAIN)
            .setAudioAttributes(AudioAttributes.Builder().setUsage(AudioAttributes.USAGE_MEDIA).setContentType(AudioAttributes.CONTENT_TYPE_MUSIC).build())
            .setOnAudioFocusChangeListener(focusListener)

            .build()
        am.requestAudioFocus(req)
        focusRequest = req
    }

    private fun abandonFocus() {
        focusRequest?.let { am.abandonAudioFocusRequest(it) }
        focusRequest = null
        focusDucked = false
    }

    private val noisyReceiver = object : BroadcastReceiver() {
        override fun onReceive(context: Context, intent: Intent) {
            if (intent.action == AudioManager.ACTION_AUDIO_BECOMING_NOISY && ui.value.mode == "speaker" && settings.muteOnHeadphonesUnplug) {
                engine?.muted = true
                ui.update { it.copy(muted = true) }
                updateNotification()
            }
        }
    }

    private fun acquireLocks(mode: String) {
        if (wakeLock == null) {
            val pm = getSystemService(POWER_SERVICE) as PowerManager
            wakeLock = pm.newWakeLock(PowerManager.PARTIAL_WAKE_LOCK, "SoundTether:stream").apply { setReferenceCounted(false); acquire() }
        }
        if (wifiLocks.isEmpty()) {
            val wm = applicationContext.getSystemService(WIFI_SERVICE) as WifiManager
            // режим низкой задержки действует, только пока приложение на экране; с погашенным экраном работает HIGH_PERF
            @Suppress("DEPRECATION")
            val modes = listOfNotNull(WifiManager.WIFI_MODE_FULL_HIGH_PERF, if (Build.VERSION.SDK_INT >= 29) WifiManager.WIFI_MODE_FULL_LOW_LATENCY else null)
            wifiLocks = modes.map { m -> wm.createWifiLock(m, "SoundTether:wifi$m").apply { setReferenceCounted(false); acquire() } }
        }
        if (!noisyRegistered) {
            ContextCompat.registerReceiver(this, noisyReceiver, IntentFilter(AudioManager.ACTION_AUDIO_BECOMING_NOISY), ContextCompat.RECEIVER_NOT_EXPORTED)
            noisyRegistered = true
        }
    }

    private fun releaseLocks() {
        try { wakeLock?.release() } catch (_: Exception) {}
        wakeLock = null
        wifiLocks.forEach { try { it.release() } catch (_: Exception) {} }
        wifiLocks = emptyList()
        if (noisyRegistered) { try { unregisterReceiver(noisyReceiver) } catch (_: Exception) {}; noisyRegistered = false }
        abandonFocus()
    }

    // ───────────── Остановка ─────────────

    private fun stopAll() {
        val j = job
        job = null
        stopJob = scope.launch {
            j?.cancel()
            j?.join()
            withContext(Dispatchers.Main + NonCancellable) {
                // «Стоп» и сразу «Старт»: новая сессия уже идёт — не освобождаем её блокировки и не гасим сервис
                if (job != null) return@withContext
                releaseLocks()
                stopForegroundCompat(); stopSelf(lastStart)
                // последним: по этому состоянию функцию могут тут же включить снова
                ui.value = UiState(status = Status.IDLE)
            }
        }
    }

    private fun stopForegroundCompat() {
        ServiceCompat.stopForeground(this, ServiceCompat.STOP_FOREGROUND_REMOVE)
    }

    override fun onDestroy() {
        // остановились сами — состояние уже записано, и там может быть уже следующий запуск
        val own = job != null
        job?.cancel()
        engine?.stop()
        conn?.close()
        releaseLocks()
        scope.cancel()
        if (own && ui.value.status != Status.ERROR) ui.value = UiState(status = Status.IDLE)
        super.onDestroy()
    }

    // ───────────── Уведомление ─────────────

    private fun pending(action: String, code: Int): PendingIntent =
        PendingIntent.getService(this, code, Intent(this, javaClass).setAction(action), PendingIntent.FLAG_IMMUTABLE or PendingIntent.FLAG_UPDATE_CURRENT)

    private fun buildNotification(): android.app.Notification {
        val s = ui.value
        val isMic = s.mode == "mic"
        val title = getString(if (isMic) R.string.mode_mic else R.string.mode_speaker) + " — " + (s.serverName ?: "")
        val text = when (s.status) {
            Status.CONNECTING -> getString(R.string.st_connecting)
            Status.RECONNECTING -> getString(R.string.st_reconnecting)
            Status.STREAMING -> if (s.muted) getString(R.string.st_muted) else getString(R.string.st_streaming)
            Status.ERROR -> s.message ?: getString(R.string.st_error)
            Status.IDLE -> ""
        }
        val open = PendingIntent.getActivity(this, 0, Intent(this, MainActivity::class.java).addFlags(Intent.FLAG_ACTIVITY_SINGLE_TOP), PendingIntent.FLAG_IMMUTABLE)
        val b = NotificationCompat.Builder(this, CHANNEL)
            .setSmallIcon(R.drawable.ic_notification)
            .setContentTitle(title)
            .setContentText(text)
            .setContentIntent(open)
            .setOngoing(true)
            .setOnlyAlertOnce(true)
            .setSilent(true)
            .setCategory(NotificationCompat.CATEGORY_SERVICE)
            .setForegroundServiceBehavior(NotificationCompat.FOREGROUND_SERVICE_IMMEDIATE)
            .addAction(0, getString(R.string.btn_stop), pending(ACTION_USER_STOP, 1))
        if (isMic) {
            b.addAction(0, getString(if (s.muted) R.string.btn_unmute else R.string.btn_mute), pending(ACTION_TOGGLE_MUTE, 2))
        } else if (s.muted) {
            b.addAction(0, getString(R.string.btn_unmute), pending(ACTION_TOGGLE_MUTE, 2))
        } else {
            b.addAction(0, getString(R.string.btn_vol_down), pending(ACTION_VOL_DOWN, 3))
            b.addAction(0, getString(R.string.btn_vol_up), pending(ACTION_VOL_UP, 4))
        }
        return b.build()
    }

    private fun updateNotification() {
        if (ui.value.status == Status.IDLE) return
        try {
            (getSystemService(NOTIFICATION_SERVICE) as NotificationManager).notify(notifId, buildNotification())
        } catch (_: Exception) {}
    }
}
