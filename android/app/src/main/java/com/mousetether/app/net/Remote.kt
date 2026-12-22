package com.mousetether.app.net

import android.os.SystemClock
import com.omnitether.app.link.ChannelException
import com.omnitether.app.link.LinkChannel
import com.omnitether.app.link.OmniLink
import com.omnitether.app.link.Pc
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.StateFlow
import org.json.JSONArray
import org.json.JSONObject
import java.io.DataInputStream
import com.mousetether.app.DeliveryMonitor
import com.mousetether.app.textChunks
import java.util.concurrent.Executors
import java.util.concurrent.ScheduledFuture
import java.util.concurrent.TimeUnit

/**
 * Мышь и клавиатура: канал «input» общего подключения ([OmniLink]). Сопряжение и шифрование — там же.
 * Клики и клавиши идут по TCP, движение и прокрутка — по UDP (или по TCP, если UDP не доходит).
 */
object Remote {

    sealed interface State {
        data object Idle : State
        /** attempt > 0 — канал был и оборвался, открываем снова. */
        data class Connecting(val pc: Pc?, val attempt: Int = 0) : State
        data class Connected(val pc: Pc, val udp: Boolean) : State
        data class Failed(val message: String) : State
    }

    private val _state = MutableStateFlow<State>(State.Idle)
    val state: StateFlow<State> = _state
    private val _rtt = MutableStateFlow(-1)
    val rttMs: StateFlow<Int> = _rtt

    private val io = Executors.newSingleThreadScheduledExecutor { r -> Thread(r, "MouseTether-io").apply { priority = Thread.MAX_PRIORITY } }

    // всё ниже меняется только в потоке io
    @Volatile private var gen = 0
    private var channel: LinkChannel? = null
    private var motionOverTcp = false
    private var udpSent = 0L
    private var lastRx = 0L
    private var pinger: ScheduledFuture<*>? = null
    private var attemptNow = 0
    private val pingUdp = HashMap<Long, Long>() // ts пинга → сколько UDP было отправлено к тому моменту
    private var delivery = DeliveryMonitor()
    private data class Motion(val generation: Int, val type: Byte, var a: Float, var b: Float)
    private val motionLock = Any()
    private var pending: Motion? = null

    val isConnected get() = _state.value is State.Connected

    fun connect() {
        _state.value = State.Connecting(null)
        io.execute { closeLocked(); open(0) }
    }

    fun disconnect() = io.execute {
        sendJsonLocked(JSONObject().put("t", "releaseAll"))
        sendJsonLocked(JSONObject().put("t", "bye"))
        closeLocked()
        _state.value = State.Idle
    }

    // ───────── ввод ─────────

    fun move(dx: Float, dy: Float) = motion(Proto.TYPE_MOVE, dx, dy)
    fun scroll(vertical: Float, horizontal: Float) = motion(Proto.TYPE_SCROLL, vertical, horizontal)

    private fun motion(type: Byte, a: Float, b: Float) {
        if (!isConnected) return
        synchronized(motionLock) {
            val previous = pending
            val limit = if (type == Proto.TYPE_MOVE) 4000f else 12000f
            if (previous != null && previous.generation == gen && previous.type == type &&
                kotlin.math.abs(previous.a + a) <= limit && kotlin.math.abs(previous.b + b) <= limit) {
                previous.a += a
                previous.b += b
                return
            }
            val item = Motion(gen, type, a, b)
            pending = item
            io.execute {
                synchronized(motionLock) { if (pending === item) pending = null }
                if (item.generation == gen && isConnected) sendMotion(type, item.a, item.b)
            }
        }
    }

    private fun sendMotion(type: Byte, a: Float, b: Float) {
        val c = channel ?: return
        val packet = Proto.motion(type, a, b)
        if (!motionOverTcp) {
            try {
                c.sendDatagram(packet)
                udpSent++
                return
            } catch (_: Exception) { switchToTcp() }
        }
        try { c.sendFrame(Proto.FRAME_PACKET, packet) } catch (_: Exception) { c.close() }
    }

    fun click(button: String = "left") = json(JSONObject().put("t", "btn").put("b", button).put("a", "click"))
    fun buttonDown(button: String = "left") = json(JSONObject().put("t", "btn").put("b", button).put("a", "down"))
    fun buttonUp(button: String = "left") = json(JSONObject().put("t", "btn").put("b", button).put("a", "up"))
    fun text(s: String) { s.textChunks().forEach { json(JSONObject().put("t", "text").put("s", it)) } }
    fun key(k: String, mods: Collection<String> = emptyList()) =
        json(JSONObject().put("t", "key").put("k", k).put("m", JSONArray(mods.toList())))
    fun keyDown(k: String) = json(JSONObject().put("t", "keydown").put("k", k))
    fun keyUp(k: String) = json(JSONObject().put("t", "keyup").put("k", k))
    fun releaseAll() = json(JSONObject().put("t", "releaseAll"))

    private fun json(o: JSONObject) {
        if (!isConnected) return
        synchronized(motionLock) {
            pending = null // preserve ordering across clicks and keys
            val expected = gen
            io.execute { if (gen == expected && isConnected) sendJsonLocked(o) }
        }
    }

    // ───────── соединение (поток io) ─────────

    private fun open(attempt: Int) {
        val my = ++gen
        attemptNow = attempt
        _state.value = State.Connecting((OmniLink.state.value as? OmniLink.State.Connected)?.pc, attempt)
        _rtt.value = -1
        val ch = try {
            OmniLink.open("input")
        } catch (e: ChannelException) {
            failOrRetry(e.message ?: "Компьютер не отвечает.", e.fatal)
            return
        }
        channel = ch
        lastRx = SystemClock.elapsedRealtime()
        motionOverTcp = !ch.hasUdp
        udpSent = 0
        delivery = DeliveryMonitor()
        pingUdp.clear()
        Thread({ readLoop(my, ch) }, "MouseTether-read").start()

        pinger = io.scheduleWithFixedDelay({
            if (gen != my) return@scheduleWithFixedDelay
            if (SystemClock.elapsedRealtime() - lastRx > 5000) { connectionLost(my, "нет ответа от компьютера"); return@scheduleWithFixedDelay }
            if (!isConnected) return@scheduleWithFixedDelay
            val ts = SystemClock.elapsedRealtime()
            pingUdp[ts] = udpSent
            if (pingUdp.size > 20) pingUdp.remove(pingUdp.keys.min())
            sendJsonLocked(JSONObject().put("t", "ping").put("ts", ts))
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
                attemptNow = 0
                _state.value = State.Connected(ch.pc, !motionOverTcp)
            }
            "pong" -> {
                val ts = m.optLong("ts")
                _rtt.value = (SystemClock.elapsedRealtime() - ts).toInt().coerceAtLeast(0)
                // UDP режется (брандмауэр, изоляция клиентов) — движение по TCP.
                // Сравниваем с числом пакетов, отправленных ДО этого пинга, и ждём двух подтверждений подряд.
                val sentBefore = pingUdp.remove(ts)
                if (!motionOverTcp && sentBefore != null && delivery.lost(sentBefore, m.optLong("udp", -1))) {
                    switchToTcp()
                }
            }
            "error" -> {
                closeLocked()
                _state.value = State.Failed(m.optString("msg").ifBlank { "Компьютер отключил мышь и клавиатуру." })
            }
        }
    }

    private fun connectionLost(my: Int, reason: String) {
        if (gen != my) return
        closeLocked()
        failOrRetry("Связь прервалась: $reason", fatal = false)
    }

    private fun switchToTcp() {
        if (motionOverTcp) return
        motionOverTcp = true
        (_state.value as? State.Connected)?.let { _state.value = it.copy(udp = false) }
    }

    /** До 4 попыток с паузой. Дальше ждём: когда вернётся общее подключение, ввод запустит Omni. */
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
        _rtt.value = -1
    }
}
