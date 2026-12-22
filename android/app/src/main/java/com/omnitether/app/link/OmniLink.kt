package com.omnitether.app.link

import android.content.Context
import android.content.SharedPreferences
import android.os.BatteryManager
import android.os.Build
import android.os.SystemClock
import com.omnitether.app.BuildConfig
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.first
import kotlinx.coroutines.runBlocking
import kotlinx.coroutines.withTimeoutOrNull
import org.json.JSONObject
import java.io.BufferedInputStream
import java.io.DataInputStream
import java.io.IOException
import java.io.OutputStream
import java.net.InetSocketAddress
import java.net.Socket
import java.security.MessageDigest
import java.util.UUID
import java.util.concurrent.Executors
import java.util.concurrent.ScheduledFuture
import java.util.concurrent.TimeUnit

/**
 * Общее подключение к компьютеру: одно сопряжение и один порт на все функции (protocol/PROTOCOL.md).
 * Управляющее соединение живёт, пока OmniTether нужен; функции открывают через него свои каналы — [open].
 */
object OmniLink {

    sealed interface State {
        data object Idle : State
        /** attempt > 0 — связь была и пропала (или автоподключение повторяется), why — что не получилось. */
        data class Connecting(val pc: Pc, val attempt: Int = 0, val why: String? = null) : State
        /**
         * Первое подключение: тот же код должен быть в окне на ПК, иначе соединение подменено.
         * Подтверждают на обоих устройствах: phoneOk — «Код совпадает» на телефоне, pcOk — ПК уже разрешил.
         */
        data class Pending(val pc: Pc, val code: String, val phoneOk: Boolean = false, val pcOk: Boolean = false) : State
        data class Connected(val pc: Pc) : State
        /** retryable = false: компьютер сам отказал или отключил — без автоповтора. */
        data class Failed(val pc: Pc, val message: String, val retryable: Boolean = true) : State
    }

    private class Session(val pc: Pc, val sid: String, val chan: ByteArray)

    private const val GIVE_UP_MS = 5 * 60_000L
    private const val UNKNOWN_PC = "Компьютер не узнал этот телефон: это другой компьютер, или телефон «забыли» в программе на ПК. " +
        "Нажмите «Повторить», чтобы подключиться заново."

    private val _state = MutableStateFlow<State>(State.Idle)
    val state: StateFlow<State> = _state
    private val _rtt = MutableStateFlow(-1)
    val rttMs: StateFlow<Int> = _rtt

    /** Компьютер просит включить или выключить функцию: spk, mic, cam, input. Вызывается в потоке io. */
    @Volatile var onSet: ((fn: String, on: Boolean) -> Unit)? = null
    /** На компьютере заработала функция, которой не было: стоит открыть её канал заново. Поток io. */
    @Volatile var onAvailable: (() -> Unit)? = null

    private val io = Executors.newSingleThreadScheduledExecutor { r -> Thread(r, "OmniTether-link") }
    private lateinit var app: Context
    private lateinit var prefs: SharedPreferences

    private val channels = HashSet<LinkChannel>()
    @Volatile private var session: Session? = null

    // всё ниже меняется только в потоке io
    private var gen = 0
    private var socket: Socket? = null
    private var out: OutputStream? = null
    private var tx: FrameCipher? = null
    @Volatile private var rx: FrameCipher? = null // читает поток чтения
    private var lastRx = 0L
    private var pinger: ScheduledFuture<*>? = null
    private var attemptNow = 0
    private var ecdh: EcdhKey? = null
    private var nc: ByteArray? = null
    private var helloBytes: ByteArray? = null
    private var keys: LinkKeys? = null
    private var authMode = ""
    /** Вход по токену не прошёл — следующая попытка как новый телефон (с подтверждением на ПК). */
    private var skipToken = false
    /**
     * Подключение начал сам пользователь (выбрал компьютер, отсканировал QR, нажал «Повторить»). Только тогда можно
     * сопрягаться заново. Автоподключение — только по токену: иначе чужой «компьютер» с тем же адресом
     * получил бы камеру и микрофон, ни о чём не спрашивая.
     */
    private var userInitiated = false
    private var phoneConfirmed = false
    /** welcome уже пришёл, но код на телефоне ещё не подтверждён. */
    private var heldWelcome: JSONObject? = null
    private var failingSince = 0L
    /** Повторять попытки: связь уже была или подключаемся сами к знакомому ПК. */
    private var persistent = false
    private var lastState: JSONObject? = null

    fun init(ctx: Context) {
        app = ctx.applicationContext
        prefs = app.getSharedPreferences("omnitether", Context.MODE_PRIVATE)
    }

    private val deviceId: String
        get() = prefs.getString("deviceId", null) ?: UUID.randomUUID().toString().also { prefs.edit().putString("deviceId", it).apply() }

    private fun token(serverId: String): String? = if (serverId.isEmpty()) null else prefs.getString("token:$serverId", null)
    fun isPaired(pc: Pc) = token(pc.id) != null
    fun forget(serverId: String) { if (serverId.isNotEmpty()) prefs.edit().remove("token:$serverId").apply() }

    val isConnected get() = _state.value is State.Connected

    /** user — подключение начал пользователь; false — автоподключение к знакомому ПК. */
    fun connect(pc: Pc, user: Boolean) {
        _state.value = State.Connecting(pc)
        io.execute {
            closeLocked()
            skipToken = false
            userInitiated = user
            persistent = !user
            failingSince = SystemClock.elapsedRealtime()
            open(pc, 0)
        }
    }

    /** Пользователь сверил код: такой же, как на экране компьютера. */
    fun confirmCode() = io.execute {
        val st = _state.value as? State.Pending ?: return@execute
        phoneConfirmed = true
        val w = heldWelcome
        if (w != null) finishWelcome(st.pc, w) else _state.value = st.copy(phoneOk = true)
    }

    fun disconnect() = io.execute {
        sendLocked(JSONObject().put("t", "bye"))
        closeLocked()
        _state.value = State.Idle
    }

    /** Состояние телефона для ПК: что включено, на экране ли приложение. Повторяется при каждом подключении. */
    fun sendState(o: JSONObject) = io.execute {
        if (lastState?.toString() == o.toString()) return@execute
        lastState = o
        if (isConnected) sendLocked(o)
    }

    /** Ответ на просьбу ПК; why = null — сделано. */
    fun reply(fn: String, why: String?) = io.execute {
        if (isConnected) sendLocked(JSONObject().put("t", "res").put("fn", fn).put("ok", why == null).apply { if (why != null) put("why", why) })
    }

    // ───────────── каналы ─────────────

    /**
     * Открыть канал функции (spk, mic, cam, input). Блокирует: ждёт общее подключение до 4 с, затем соединяется сам.
     * sndBuf — размер буфера отправки (камере нужен маленький, чтобы задержка не копилась в ядре).
     */
    @Throws(IOException::class)
    fun open(name: String, sndBuf: Int = 0): LinkChannel {
        val st = runBlocking { withTimeoutOrNull(4000) { state.first { it is State.Connected || it is State.Failed || it is State.Idle } } }
        if (st is State.Failed) throw ChannelException(st.message, fatal = !st.retryable)
        val s = session?.takeIf { st is State.Connected } ?: throw ChannelException("Нет связи с компьютером.")
        val sock = try { LocalRoute.dial(app, s.pc.host, s.pc.port, 3000) } catch (_: Exception) { throw ChannelException("Компьютер не отвечает.") }
        try {
            if (sndBuf > 0) sock.sendBufferSize = sndBuf
            sock.soTimeout = 4000
            val ncB = Handshake.random(Handshake.CHANNEL_NONCE_LEN)
            val ncS = LinkProto.b64(ncB)
            val attach = JSONObject().put("t", "attach").put("sid", s.sid).put("ch", name).put("nc", ncS)
                .put("mac", LinkProto.b64(Handshake.mac(s.chan, "attach", s.sid, name, ncS)))
            sock.getOutputStream().write(LinkProto.frame(LinkProto.FRAME_JSON, attach.toString().toByteArray(Charsets.UTF_8)))
            // без буфера: за ответом сразу идут зашифрованные кадры, их читает уже канал
            val input = DataInputStream(sock.getInputStream())
            val kind = input.readUnsignedByte()
            val body = ByteArray(input.readUnsignedShort()).also(input::readFully)
            if (kind != LinkProto.FRAME_JSON) throw ChannelException("Компьютер ответил непонятно.")
            val r = JSONObject(String(body, Charsets.UTF_8))
            if (r.optString("t") == "error") throw when (r.optString("code")) {
                "off" -> ChannelException("Эта функция выключена в OmniTether на компьютере.", fatal = true)
                else -> ChannelException("Компьютер не принял подключение.")
            }
            val cid = r.optLong("cid")
            val nsS = r.optString("ns")
            val ns = LinkProto.fromB64(nsS, Handshake.CHANNEL_NONCE_LEN)
            val mac = LinkProto.fromB64(r.optString("mac"), 32)
            if (ns == null || mac == null || !MessageDigest.isEqual(mac, Handshake.mac(s.chan, "attached", s.sid, name, ncS, nsS, cid.toString())))
                throw ChannelException("Не удалось проверить подлинность компьютера.")
            sock.soTimeout = 0
            val ch = LinkChannel(s.pc, sock, cid.toInt(), Handshake.deriveChannel(s.chan, name, ncB, ns), LocalRoute.network(app, s.pc.host)) {
                synchronized(channels) { channels.remove(it) }
            }
            // общее подключение могло закрыться, пока открывался канал
            val ok = synchronized(channels) { (session === s).also { if (it) channels.add(ch) } }
            if (!ok) { ch.close(); throw ChannelException("Нет связи с компьютером.") }
            return ch
        } catch (e: Exception) {
            try { sock.close() } catch (_: Exception) {}
            throw e as? ChannelException ?: ChannelException("Компьютер не отвечает.")
        }
    }

    // ───────────── управляющее соединение (поток io) ─────────────

    private fun open(pc: Pc, attempt: Int, why: String? = null) {
        val my = ++gen
        attemptNow = attempt
        authMode = ""
        _state.value = State.Connecting(pc, attempt, why)
        _rtt.value = -1
        val s = try { LocalRoute.dial(app, pc.host, pc.port, 3000) } catch (_: Exception) {
            failOrRetry(pc, "Компьютер не отвечает (${pc.host}). Запущен ли на нём OmniTether и в одной ли вы сети?" +
                if (LocalRoute.vpn(app)) " На телефоне включён VPN — попробуйте его отключить." else "")
            return
        }
        socket = s
        out = s.getOutputStream()
        lastRx = SystemClock.elapsedRealtime()
        val input = DataInputStream(BufferedInputStream(s.getInputStream(), 16384))
        Thread({ readLoop(my, pc, input) }, "OmniTether-link-read").start()

        // hello несёт только обязательство на ключ ECDH; токен и ключ из QR по сети не идут никогда
        val key = EcdhKey()
        val nonce = Handshake.random(Handshake.NONCE_LEN)
        ecdh = key; nc = nonce
        val hello = JSONObject()
            .put("t", "hello").put("proto", LinkProto.VERSION).put("app", "OmniTether-Android").put("ver", BuildConfig.VERSION_NAME)
            .put("device", deviceName()).put("id", deviceId)
            .put("commit", LinkProto.b64(Handshake.commit(key.public, nonce)))
            .toString().toByteArray(Charsets.UTF_8)
        helloBytes = hello
        write(LinkProto.frame(LinkProto.FRAME_JSON, hello))

        pinger = io.scheduleWithFixedDelay({
            if (gen != my) return@scheduleWithFixedDelay
            if (SystemClock.elapsedRealtime() - lastRx > 5000 && _state.value !is State.Pending) {
                connectionLost(my, pc, "Компьютер перестал отвечать."); return@scheduleWithFixedDelay
            }
            if (tx == null) return@scheduleWithFixedDelay // до рукопожатия пингов нет
            val ping = JSONObject().put("t", "ping").put("ts", SystemClock.elapsedRealtime()).put("rtt", _rtt.value)
            battery().takeIf { it in 0..100 }?.let { ping.put("bat", it) }
            sendLocked(ping)
        }, 1000, 1000, TimeUnit.MILLISECONDS)
    }

    private fun readLoop(my: Int, pc: Pc, input: DataInputStream) {
        val buf = ByteArray(65536)
        var sealedSeen = false
        try {
            while (true) {
                val kind = input.readUnsignedByte()
                val len = input.readUnsignedShort()
                input.readFully(buf, 0, len)
                val data: ByteArray
                if (kind == LinkProto.FRAME_SEALED) {
                    val head = byteArrayOf(kind.toByte(), (len shr 8).toByte(), len.toByte())
                    val pt = rx?.open(head, buf, len) ?: throw IOException("кадр не прошёл проверку подлинности")
                    sealedSeen = true
                    if (pt[0].toInt() != LinkProto.FRAME_JSON) continue
                    data = pt.copyOfRange(1, pt.size)
                } else {
                    // открытые кадры — только до первого зашифрованного (challenge, error)
                    if (sealedSeen) throw IOException("незашифрованный кадр")
                    if (kind != LinkProto.FRAME_JSON) continue
                    data = buf.copyOf(len)
                }
                val msg = try { JSONObject(String(data, Charsets.UTF_8)) } catch (_: Exception) { continue }
                val sealed = kind == LinkProto.FRAME_SEALED
                io.execute { if (gen == my) onMessage(my, pc, msg, data, sealed) }
            }
        } catch (_: Exception) {}
        io.execute { connectionLost(my, pc, "Связь с компьютером прервалась.") }
    }

    private fun onMessage(my: Int, pc: Pc, m: JSONObject, raw: ByteArray, sealed: Boolean) {
        val t = m.optString("t")
        if (!LinkProto.accepts(t, keyed = tx != null, sealed = sealed)) return
        lastRx = SystemClock.elapsedRealtime()
        when (t) {
            "challenge" -> onChallenge(pc, m, raw)
            "pending" -> _state.value = State.Pending(pc, keys?.sas ?: "", phoneOk = phoneConfirmed)
            "welcome" ->
                // новый телефон: пока код не подтверждён и здесь, компьютеру не доверяем
                if (authMode == Handshake.MODE_NEW && !phoneConfirmed) {
                    heldWelcome = m
                    _state.value = State.Pending(pc, keys?.sas ?: "", phoneOk = false, pcOk = true)
                } else finishWelcome(pc, m)
            "pong" -> _rtt.value = (SystemClock.elapsedRealtime() - m.optLong("ts")).toInt().coerceAtLeast(0)
            "avail" -> if (isConnected) onAvailable?.invoke()
            "set" -> if (isConnected) onSet?.invoke(m.optString("fn"), m.optBoolean("on"))
            "bye" -> connectionLost(my, pc, "OmniTether на компьютере остановлен.")
            "error" -> onError(pc, m.optString("code"))
        }
    }

    private fun onError(pc: Pc, code: String) {
        // токен не подошёл (телефон «забыли» на ПК) — один раз пробуем как новый телефон
        if (code == "auth" && authMode == Handshake.MODE_TOKEN && !skipToken && userInitiated) {
            closeLocked()
            skipToken = true
            open(pc, attemptNow)
            return
        }
        fail(pc, when (code) {
            "auth" -> when (authMode) {
                Handshake.MODE_PAIR -> "QR-код устарел. Откройте QR-код на компьютере заново и отсканируйте его."
                Handshake.MODE_TOKEN -> UNKNOWN_PC
                else -> "Не удалось установить защищённое соединение с компьютером."
            }
            "denied" -> "Компьютер не разрешил подключение."
            "kicked" -> "Этот телефон отключили на компьютере."
            "replaced" -> "Телефон подключился к компьютеру заново."
            "proto" -> "Версии OmniTether на телефоне и компьютере не совпадают. Обновите обе."
            else -> "Компьютер отклонил подключение."
        })
    }

    /**
     * Ответ ПК на hello: его ключ ECDH и nonce. Раскрываем свой ключ и доказываем знание секрета —
     * токена этого компьютера (по его id), ключа из QR или ничего (новый телефон: сверка кода на экранах).
     */
    private fun onChallenge(pc: Pc, m: JSONObject, raw: ByteArray) {
        val key = ecdh ?: return
        val nonce = nc ?: return
        val hello = helloBytes ?: return
        ecdh = null
        val serverId = m.optString("id")
        val epkS = LinkProto.fromB64(m.optString("epk"), Handshake.PUB_LEN)
        if (m.optInt("proto") != LinkProto.VERSION || serverId.isEmpty() || epkS == null)
            return fail(pc, "Компьютер ответил непонятно. Обновите OmniTether на ПК.")
        val token = if (skipToken) null else token(serverId)
        // ключ из QR-кода — только для адреса в локальной сети (вторая линия защиты после MainActivity)
        val pairKey = pc.pairKey?.takeIf { m.optBoolean("pair") && LocalNet.isLocalIpv4(pc.host) }
        if (token == null && pairKey == null && !userInitiated) return fail(pc, UNKNOWN_PC)
        val (mode, psk) = when {
            token != null -> Handshake.MODE_TOKEN to token
            pairKey != null -> Handshake.MODE_PAIR to pairKey
            else -> Handshake.MODE_NEW to null
        }
        val k = try {
            Handshake.derive(key.agree(epkS), mode, psk, Handshake.transcript(hello, raw, key.public, nonce))
        } catch (_: Exception) {
            return fail(pc, "Не удалось установить защищённое соединение с компьютером.")
        }
        authMode = mode
        keys = k
        rx = FrameCipher(k.s2c) // до отправки auth: ответ уже будет зашифрован
        val auth = JSONObject().put("t", "auth").put("mode", mode)
            .put("epk", LinkProto.b64(key.public)).put("nc", LinkProto.b64(nonce)).put("proof", LinkProto.b64(k.proof))
        write(LinkProto.frame(LinkProto.FRAME_JSON, auth.toString().toByteArray(Charsets.UTF_8)))
        tx = FrameCipher(k.c2s)
    }

    private fun finishWelcome(pc: Pc, m: JSONObject) {
        val k = keys ?: return
        heldWelcome = null
        val serverId = m.optString("id")
        val token = m.optString("token")
        if (token.isNotEmpty() && serverId.isNotEmpty()) prefs.edit().putString("token:$serverId", token).apply()
        val now = pc.copy(name = m.optString("name").ifBlank { pc.name }, id = serverId, pairKey = null)
        skipToken = false
        persistent = true
        userInitiated = false // дальше переподключаемся сами — только по токену
        attemptNow = 0
        synchronized(channels) { session = Session(now, m.optString("sid"), k.chan) }
        _state.value = State.Connected(now)
        lastState?.let { sendLocked(it) }
    }

    private fun fail(pc: Pc, message: String) {
        closeLocked()
        _state.value = State.Failed(pc.copy(pairKey = null), message, retryable = false)
    }

    private fun connectionLost(my: Int, pc: Pc, reason: String) {
        if (gen != my) return
        val st = _state.value
        val was = st as? State.Connected
        closeLocked()
        if (was != null) {
            failingSince = SystemClock.elapsedRealtime()
            attemptNow = 0
        }
        // код ещё сверяли, а ПК закрыл соединение — само повторяться это не должно
        if (st is State.Pending) _state.value = State.Failed(pc.copy(pairKey = null), reason)
        else failOrRetry(was?.pc ?: pc.copy(pairKey = null), reason)
    }

    private fun failOrRetry(pc: Pc, msg: String) {
        if (!persistent || SystemClock.elapsedRealtime() - failingSince > GIVE_UP_MS) {
            closeLocked()
            _state.value = State.Failed(pc, msg)
            return
        }
        val my = gen
        val next = attemptNow + 1
        _state.value = State.Connecting(pc, next, msg)
        io.schedule({ if (gen == my) open(pc, next, msg) }, minOf(500L * next, 3000L), TimeUnit.MILLISECONDS)
    }

    private fun sendLocked(o: JSONObject) {
        val c = tx ?: return
        write(c.seal(LinkProto.FRAME_JSON, o.toString().toByteArray(Charsets.UTF_8)))
    }

    private fun write(f: ByteArray) {
        val o = out ?: return
        // чтение заметит закрытый сокет и запустит переподключение
        try { o.write(f); o.flush() } catch (_: Exception) { try { socket?.close() } catch (_: Exception) {} }
    }

    private fun closeLocked() {
        gen++
        pinger?.cancel(false); pinger = null
        try { socket?.close() } catch (_: Exception) {}
        socket = null; out = null
        ecdh = null; nc = null; helloBytes = null; tx = null; rx = null; keys = null
        heldWelcome = null; phoneConfirmed = false
        _rtt.value = -1
        // вместе с управляющим соединением закрываются все каналы
        val list = synchronized(channels) { session = null; channels.toList() }
        list.forEach { it.close() }
    }

    private fun battery(): Int = try {
        (app.getSystemService(Context.BATTERY_SERVICE) as BatteryManager).getIntProperty(BatteryManager.BATTERY_PROPERTY_CAPACITY)
    } catch (_: Exception) { -1 }

    private fun deviceName(): String {
        val m = Build.MODEL ?: "Android"
        val b = Build.MANUFACTURER ?: ""
        return if (m.startsWith(b, ignoreCase = true)) m else "${b.replaceFirstChar { it.uppercase() }} $m"
    }
}
