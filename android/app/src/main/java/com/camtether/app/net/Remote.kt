package com.camtether.app.net

import android.os.SystemClock
import com.omnitether.app.link.ChannelException
import com.omnitether.app.link.LinkChannel
import com.omnitether.app.link.OmniLink
import com.omnitether.app.link.Pc
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.StateFlow
import org.json.JSONObject
import java.io.DataInputStream
import java.util.concurrent.Executors
import java.util.concurrent.ScheduledFuture
import java.util.concurrent.TimeUnit
import java.util.concurrent.atomic.AtomicInteger
import java.util.concurrent.atomic.AtomicLong

/**
 * Камера: канал «cam» общего подключения ([OmniLink]). Сопряжение и шифрование — там же.
 * Всё идёт по одному TCP-соединению: команды — JSON, видео — кадры H.264, порезанные на части.
 * Если сеть не успевает, кадры отбрасываются до следующего ключевого (его просим у кодировщика).
 */
object Remote {

    sealed interface State {
        data object Idle : State
        /** attempt > 0 — канал был и оборвался, открываем снова. */
        data class Connecting(val pc: Pc?, val attempt: Int = 0) : State
        data class Connected(val pc: Pc) : State
        data class Failed(val message: String) : State
    }

    private val _state = MutableStateFlow<State>(State.Idle)
    val state: StateFlow<State> = _state
    private val _rtt = MutableStateFlow(-1)
    val rttMs: StateFlow<Int> = _rtt
    /** Сколько кадров в секунду доходит до ПК (по его ответам на пинг), -1 — неизвестно. */
    private val _pcFps = MutableStateFlow(-1f)
    val pcFps: StateFlow<Float> = _pcFps
    /** Отправлено видео, кбит/с (за последнюю секунду). */
    private val _kbps = MutableStateFlow(0)
    val kbps: StateFlow<Int> = _kbps

    /** ПК просит включить (true) или поставить на паузу (false) камеру: её никто не смотрит. Поток io. */
    @Volatile var onDemand: ((Boolean) -> Unit)? = null
    /** Последнее решение ПК в этом соединении; новое соединение начинается с «снимать». */
    @Volatile var demand = true
        private set
    /** Сеть не успевает: 1 — очередь растёт, 2 — пришлось выбросить кадры. Сбрасывается при чтении. */
    private val congestion = AtomicInteger(0)
    fun takeCongestion(): Int = congestion.getAndSet(0)

    /** Команды от ПК для камеры: "cam" (facing), "torch" (on). Вызывается в потоке io. */
    @Volatile var onCommand: ((JSONObject) -> Unit)? = null
    /** ПК (или очередь) просит ключевой кадр. Вызывается в потоке io. */
    @Volatile var onKeyframeNeeded: (() -> Unit)? = null

    private val io = Executors.newSingleThreadScheduledExecutor { r -> Thread(r, "CamTether-io").apply { priority = Thread.MAX_PRIORITY } }

    // всё ниже меняется только в потоке io
    private var gen = 0
    private var channel: LinkChannel? = null
    private var lastRx = 0L
    private var pinger: ScheduledFuture<*>? = null
    private var attemptNow = 0
    private var ready = false

    // видео: очередь кадров в потоке io; если она растёт — сеть не успевает
    private val queuedFrames = AtomicInteger(0)
    private val queuedBytes = AtomicLong(0)
    @Volatile private var waitKey = true     // отбрасывать кадры до ключевого
    private var frameNo = 0
    private var sentBytes = 0L
    private var sentWindowStart = 0L
    /** Последнее описание трансляции (JSON stream) — отправляется при подключении и при изменениях. */
    @Volatile private var streamInfo: JSONObject? = null

    val isConnected get() = _state.value is State.Connected

    fun connect() {
        _state.value = State.Connecting(null)
        io.execute { closeLocked(); open(0) }
    }

    fun disconnect() = io.execute {
        sendJsonLocked(JSONObject().put("t", "bye"))
        closeLocked()
        _state.value = State.Idle
    }

    // ───────── видео ─────────

    /** Описание трансляции изменилось (размер, поворот, камера, фонарик…). */
    fun setStream(info: JSONObject) {
        streamInfo = info
        io.execute { if (isConnected) sendJsonLocked(info) }
    }

    /**
     * Готовый кадр H.264 (Annex B; ключевой — вместе с SPS/PPS). Вызывается из потока кодировщика.
     * Пока нет соединения или сеть не успевает — кадр отбрасывается и до ключевого кадра ничего не идёт.
     */
    fun sendVideo(au: ByteArray, key: Boolean, ptsUs: Long) {
        if (!isConnected) { waitKey = true; return }
        if (waitKey && !key) return
        // Очередь считает и кадр, который сейчас уходит в сокет. Буфер сокета маленький (см. open), поэтому
        // отставание видно сразу: 3 кадра (~0,1 с) — сеть не успевает, просим кодировщик сбавить битрейт;
        // 8 кадров (~0,25 с) — выбрасываем до ключевого кадра, чтобы задержка не копилась.
        val q = queuedFrames.get()
        if (q >= 8 || queuedBytes.get() > 2_000_000) {
            congestion.set(2)
            if (!waitKey) { waitKey = true; io.execute { onKeyframeNeeded?.invoke() } }
            return
        }
        if (q >= 3) congestion.compareAndSet(0, 1)
        waitKey = false
        queuedFrames.incrementAndGet()
        queuedBytes.addAndGet(au.size.toLong())
        io.execute {
            try {
                if (ready) sendAuLocked(au, key, ptsUs)
            } finally {
                queuedFrames.decrementAndGet()
                queuedBytes.addAndGet(-au.size.toLong())
            }
        }
    }

    private val chunkHead = ByteArray(Proto.VIDEO_HEADER)

    private fun sendAuLocked(au: ByteArray, key: Boolean, ptsUs: Long) {
        val c = channel ?: return
        val n = frameNo++
        var off = 0
        try {
            while (off < au.size || off == 0) {
                val len = minOf(Proto.VIDEO_CHUNK, au.size - off)
                var flags = if (key) Proto.VIDEO_KEY else 0
                if (off == 0) flags = flags or Proto.VIDEO_FIRST
                if (off + len >= au.size) flags = flags or Proto.VIDEO_LAST
                val h = chunkHead
                h[0] = (n ushr 24).toByte(); h[1] = (n ushr 16).toByte(); h[2] = (n ushr 8).toByte(); h[3] = n.toByte()
                h[4] = flags.toByte()
                for (i in 0 until 8) h[5 + i] = (ptsUs ushr (56 - 8 * i)).toByte()
                c.sendFrame(Proto.FRAME_VIDEO, au, off, len, h)
                off += len
                if (len == 0) break
            }
        } catch (_: Exception) {
            c.close() // чтение заметит и переподключится
            return
        }
        sentBytes += au.size
        val now = SystemClock.elapsedRealtime()
        if (now - sentWindowStart >= 1000) {
            _kbps.value = if (sentWindowStart == 0L) 0 else (sentBytes * 8 / (now - sentWindowStart)).toInt()
            sentWindowStart = now; sentBytes = 0
        }
    }

    // ───────── соединение (поток io) ─────────

    private fun open(attempt: Int) {
        val my = ++gen
        attemptNow = attempt
        _state.value = State.Connecting((OmniLink.state.value as? OmniLink.State.Connected)?.pc, attempt)
        _rtt.value = -1
        val ch = try {
            // небольшой буфер отправки: иначе Android накапливает в ядре секунды видео и задержка растёт незаметно
            OmniLink.open("cam", sndBuf = 160 * 1024)
        } catch (e: ChannelException) {
            failOrRetry(e.message ?: "Компьютер не отвечает.", e.fatal)
            return
        }
        channel = ch
        lastRx = SystemClock.elapsedRealtime()
        waitKey = true
        if (!demand) { demand = true; onDemand?.invoke(true) }
        Thread({ readLoop(my, ch) }, "CamTether-read").start()

        pinger = io.scheduleWithFixedDelay({
            if (gen != my) return@scheduleWithFixedDelay
            if (SystemClock.elapsedRealtime() - lastRx > 5000) { connectionLost(my, "нет ответа от компьютера"); return@scheduleWithFixedDelay }
            if (ready) sendJsonLocked(JSONObject().put("t", "ping").put("ts", SystemClock.elapsedRealtime()).put("rtt", _rtt.value))
        }, 1000, 1000, TimeUnit.MILLISECONDS)
    }

    private fun readLoop(my: Int, ch: LinkChannel) {
        val input = DataInputStream(ch.input)
        var reason = "соединение закрыто"
        try {
            while (true) {
                val kind = input.readUnsignedByte()
                val data = ByteArray(input.readUnsignedShort()).also(input::readFully)
                if (kind != Proto.FRAME_JSON) continue
                val msg = try { JSONObject(String(data, Charsets.UTF_8)) } catch (_: Exception) { continue }
                io.execute { if (gen == my) onMessage(ch, msg) }
            }
        } catch (e: Exception) {
            reason = e.message ?: reason
        }
        io.execute { connectionLost(my, reason) }
    }

    private fun onMessage(ch: LinkChannel, m: JSONObject) {
        lastRx = SystemClock.elapsedRealtime()
        when (m.optString("t")) {
            "welcome" -> {
                ready = true
                attemptNow = 0
                _state.value = State.Connected(ch.pc)
                // описание трансляции и сразу ключевой кадр — без него ПК не начнёт показывать
                streamInfo?.let { sendJsonLocked(it) }
                waitKey = true
                onKeyframeNeeded?.invoke()
            }
            "demand" -> { demand = m.optBoolean("on", true); onDemand?.invoke(demand) }
            "pong" -> {
                _rtt.value = (SystemClock.elapsedRealtime() - m.optLong("ts")).toInt().coerceAtLeast(0)
                if (m.has("fps")) _pcFps.value = m.optDouble("fps", -1.0).toFloat()
            }
            "keyframe" -> { waitKey = true; onKeyframeNeeded?.invoke() }
            "cam", "torch" -> onCommand?.invoke(m)
            "error" -> {
                closeLocked()
                _state.value = State.Failed(m.optString("msg").ifBlank { "Компьютер отключил камеру." })
            }
        }
    }

    private fun connectionLost(my: Int, reason: String) {
        if (gen != my) return
        closeLocked()
        failOrRetry("Связь прервалась: $reason", fatal = false)
    }

    /** До 4 попыток с паузой. Дальше ждём: когда вернётся общее подключение, камеру запустит Omni. */
    private fun failOrRetry(msg: String, fatal: Boolean) {
        val next = attemptNow + 1
        if (fatal || next > 4) { _state.value = State.Failed(msg); return }
        val my = gen
        _state.value = State.Connecting((OmniLink.state.value as? OmniLink.State.Connected)?.pc, next)
        io.schedule({ if (gen == my) open(next) }, 500L * next, TimeUnit.MILLISECONDS)
    }

    private fun sendJsonLocked(o: JSONObject) {
        val c = channel ?: return
        try { c.sendFrame(Proto.FRAME_JSON, o.toString().toByteArray(Charsets.UTF_8)) } catch (_: Exception) { c.close() }
    }

    private fun closeLocked() {
        gen++
        pinger?.cancel(false); pinger = null
        channel?.close(); channel = null
        ready = false
        waitKey = true
        _rtt.value = -1
        _pcFps.value = -1f
        _kbps.value = 0
        sentWindowStart = 0; sentBytes = 0
    }
}
