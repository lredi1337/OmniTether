package com.omnitether.app

import android.Manifest
import android.content.Context
import android.content.SharedPreferences
import android.content.pm.PackageManager
import android.widget.Toast
import androidx.core.content.ContextCompat
import com.camtether.app.cam.Streamer
import com.omnitether.app.link.Discovery
import com.omnitether.app.link.LinkProto
import com.omnitether.app.link.OmniLink
import com.omnitether.app.link.Pc
import com.soundtether.app.AppState
import com.soundtether.app.AudioService
import com.soundtether.app.Status
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.Job
import kotlinx.coroutines.SupervisorJob
import kotlinx.coroutines.delay
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.update
import kotlinx.coroutines.launch
import org.json.JSONArray
import org.json.JSONObject
import com.camtether.app.Settings as CamSettings
import com.camtether.app.net.Remote as CamRemote
import com.mousetether.app.Settings as MouseSettings
import com.mousetether.app.net.Remote as MouseRemote
import com.soundtether.app.Settings as SoundSettings

/**
 * Функции OmniTether. background — работает в фоне (звук), остальные занимают экран.
 * key — имя в просьбах компьютера, states — имена в сообщении state (в протоколе мышь и клавиатура раздельные).
 */
enum class Fn(val title: String, val sub: String, val icon: Int, val background: Boolean, val key: String, val states: List<String>) {
    SPK("Динамик", "Звук ПК играет здесь", R.drawable.ic_speaker, true, "spk", listOf("spk")),
    MIC("Микрофон", "Телефон вместо микрофона", R.drawable.ic_mic, true, "mic", listOf("mic")),
    CAM("Камера", "Телефон вместо вебки", R.drawable.ic_videocam, false, "cam", listOf("cam")),
    INPUT("Мышь и клавиатура", "Тачпад и ввод текста", R.drawable.ic_mouse, false, "input", listOf("mouse", "kbd")),
}

/** Наборы с главного экрана. keyboard — сразу открыть клавиатуру. */
data class Preset(val name: String, val desc: String, val fns: Set<Fn>, val keyboard: Boolean = false)

val PRESETS = listOf(
    Preset("Созвон", "Камера и микрофон", setOf(Fn.CAM, Fn.MIC)),
    Preset("Только вебка", "Камера", setOf(Fn.CAM)),
    Preset("Диван", "Мышь и динамик", setOf(Fn.INPUT, Fn.SPK)),
    Preset("Печать и звук", "Текст и динамик", setOf(Fn.INPUT, Fn.SPK), keyboard = true),
)

/**
 * Связывает функции с общим подключением ([OmniLink]). [on] — что хочет пользователь; [sync] приводит к этому
 * модули: функция работает, пока она включена и есть связь с компьютером. Всё здесь — в главном потоке.
 */
object Omni {
    lateinit var app: Context; private set
    lateinit var sound: SoundSettings; private set
    lateinit var cam: CamSettings; private set
    lateinit var mouse: MouseSettings; private set
    private lateinit var prefs: SharedPreferences
    private val scope = CoroutineScope(SupervisorJob() + Dispatchers.Main.immediate)

    private val _pc = MutableStateFlow<Pc?>(null)
    val pc: StateFlow<Pc?> = _pc
    private val _on = MutableStateFlow<Set<Fn>>(emptySet())
    val on: StateFlow<Set<Fn>> = _on
    private val _front = MutableStateFlow<Fn?>(null)
    /** Что занимает экран, если включены и камера, и тачпад: то, что включили или открыли последним. */
    val front: StateFlow<Fn?> = _front
    private val _hidden = MutableStateFlow<Set<Fn>>(emptySet())
    val hidden: StateFlow<Set<Fn>> = _hidden
    private val _allowRemote = MutableStateFlow(true)
    /** Компьютер может включать функции (выключать может всегда). */
    val allowRemote: StateFlow<Boolean> = _allowRemote
    /** Растёт, когда компьютер включил функцию: интерфейс возвращается на главный экран. */
    private val _shown = MutableStateFlow(0)
    val shown: StateFlow<Int> = _shown

    /** Спросить доступ к микрофону и камере; задаёт открытая Activity. Получив его, она включит эти функции. */
    var askAccess: ((Set<Fn>) -> Unit)? = null

    private var foreground = false
    private var suspendJob: Job? = null
    /** Связь отпустили сами, потому что приложение свернули: вернулись на экран — подключаемся снова. */
    private var lettingGo = false
    private var moving: Job? = null
    /** Новый адрес после неудачи уже искали; снова — после нажатия пользователя или подключения. */
    private var movedAfterFail = false

    /** Сколько держать связь после ухода с экрана, если звук не идёт. */
    private const val BACKGROUND_MS = 15_000L
    /** Сколько ждать в фоне, пока пользователь сверяет код. */
    private const val PENDING_MS = 60_000L

    /** true — процесс только что запущен. */
    fun init(ctx: Context): Boolean {
        if (::app.isInitialized) return false
        app = ctx.applicationContext
        sound = SoundSettings(app)
        cam = CamSettings(app)
        mouse = MouseSettings(app)
        prefs = app.getSharedPreferences("omnitether", Context.MODE_PRIVATE)
        Streamer.init(cam)
        OmniLink.init(app)
        val hide = prefs.getStringSet("hidden", emptySet())!!
        _hidden.value = Fn.entries.filter { it.name in hide }.toSet() +
            // до версии 0.3 мышь и клавиатура скрывались по отдельности
            (if ("MOUSE" in hide && "KBD" in hide) setOf(Fn.INPUT) else emptySet())
        _allowRemote.value = prefs.getBoolean("allowRemote", true)
        val last = prefs.getString("last", null)
        _pc.value = saved.find { it.host == last }
        watch()
        return true
    }

    /** Android выгрузил приложение из памяти, а пользователь вернулся: включено то же, что было. Связь поднимет [setForeground]. */
    fun restore(names: List<String>, frontName: String?) {
        if (_pc.value == null) return
        _on.value = Fn.entries.filter { it.name in names && it !in _hidden.value && !needsAccess(it) }.toSet()
        _front.value = Fn.entries.find { it.name == frontName && it in _on.value }
    }

    private fun watch() {
        OmniLink.onSet = { fn, enable -> scope.launch(Dispatchers.Main) { onRemoteSet(fn, enable) } }
        OmniLink.onAvailable = { scope.launch(Dispatchers.Main) { sync(restartFailed = true) } }
        AppState.onUserStop = { mode -> set(if (mode == "mic") Fn.MIC else Fn.SPK, false) }
        scope.launch {
            OmniLink.state.collect { st ->
                when (st) {
                    is OmniLink.State.Connected -> {
                        movedAfterFail = false
                        _pc.value = st.pc
                        remember(st.pc)
                        sync(restartFailed = true)
                    }
                    // ключ из QR-кода одноразовый: второй раз с ним не пустят
                    is OmniLink.State.Failed -> {
                        _pc.update { if (it?.host == st.pc.host) it.copy(pairKey = null) else it }
                        sync()
                        if (st.retryable && !movedAfterFail) { movedAfterFail = true; findMoved(st.pc) }
                    }
                    is OmniLink.State.Connecting -> { if (st.attempt % 5 == 3) findMoved(st.pc); sync() }
                    is OmniLink.State.Idle -> {
                        sync()
                        // вернулись на экран, пока связь ещё закрывалась
                        if (lettingGo && foreground) autoConnect()
                        lettingGo = false
                    }
                    else -> sync()
                }
            }
        }
        scope.launch { CamRemote.state.collect { if (it is CamRemote.State.Idle) sync() } }
        scope.launch { MouseRemote.state.collect { if (it is MouseRemote.State.Idle) sync() } }
        scope.launch { AppState.speaker.collect { if (it.status == Status.IDLE) sync() } }
        scope.launch { AppState.mic.collect { if (it.status == Status.IDLE) sync() } }
    }

    /** Приводит модули к тому, что включено. Можно вызывать сколько угодно раз. */
    private fun sync(restartFailed: Boolean = false) {
        val fns = _on.value
        val linked = OmniLink.isConnected

        for (fn in listOf(Fn.SPK, Fn.MIC)) {
            val mode = if (fn == Fn.SPK) "speaker" else "mic"
            val st = AppState.of(mode).value.status
            if (fn !in fns) { if (st != Status.IDLE) AudioService.stop(app, mode) }
            // сервис сам переподключается; запускать его из фона Android не даёт
            else if (linked && foreground && !needsAccess(fn) && (st == Status.IDLE || (restartFailed && st == Status.ERROR))) AudioService.start(app, mode)
        }

        val c = CamRemote.state.value
        if (Fn.CAM !in fns) { if (c !is CamRemote.State.Idle) CamRemote.disconnect() }
        else if (linked && (c is CamRemote.State.Idle || (restartFailed && c is CamRemote.State.Failed))) CamRemote.connect()

        val m = MouseRemote.state.value
        if (Fn.INPUT !in fns) { if (m !is MouseRemote.State.Idle) MouseRemote.disconnect() }
        else if (linked && (m is MouseRemote.State.Idle || (restartFailed && m is MouseRemote.State.Failed))) MouseRemote.connect()

        OmniLink.sendState(
            JSONObject().put("t", "state").put("fg", foreground).put("allow", _allowRemote.value)
                .put("on", JSONArray(Fn.entries.filter { it in fns }.flatMap { it.states }))
                .put("hidden", JSONArray(Fn.entries.filter { it in _hidden.value }.flatMap { it.states })),
        )
    }

    // ───────────── функции ─────────────

    fun toggle(fn: Fn) = set(fn, fn !in _on.value)

    fun set(fn: Fn, enable: Boolean) {
        val p = _pc.value ?: return
        if (enable == fn in _on.value) return
        if (enable && needsAccess(fn)) {
            askAccess?.invoke(setOf(fn))
            if (fn == Fn.MIC) return // включится, когда разрешат; камера сама покажет, чего ей не хватает
        }
        if (enable && !fn.background) _front.value = fn
        _on.update { if (enable) it + fn else it - fn }
        // функцию включил пользователь — заодно подключаемся
        if (enable && OmniLink.state.value.let { it is OmniLink.State.Idle || it is OmniLink.State.Failed }) OmniLink.connect(p, user = true)
        sync()
    }

    /** Вывести на экран уже включённую камеру или тачпад. */
    fun show(fn: Fn) { if (fn in _on.value && !fn.background) _front.value = fn }

    /** Предупреждение об эхе показываем, пока его не закроют. */
    var echoSeen: Boolean
        get() = prefs.getBoolean("echoSeen", false)
        set(v) = prefs.edit().putBoolean("echoSeen", v).apply()

    /** Повторить подключение функции после ошибки. */
    fun retry(fn: Fn) {
        if (!OmniLink.isConnected) return reconnect()
        if (fn == Fn.MIC && needsAccess(fn)) { askAccess?.invoke(setOf(fn)); return }
        if (fn == Fn.CAM) CamRemote.connect() else if (!fn.background) MouseRemote.connect()
        else AudioService.start(app, if (fn == Fn.SPK) "speaker" else "mic")
    }

    /** Подключиться к выбранному компьютеру по нажатию пользователя. */
    fun reconnect() { movedAfterFail = false; _pc.value?.let { OmniLink.connect(it, user = true) } }

    /** К знакомому компьютеру подключаемся сами. */
    private fun autoConnect() {
        val p = _pc.value ?: return
        if (OmniLink.isPaired(p)) OmniLink.connect(p, user = false)
    }

    /** Отменить подключение (например, код сверки не совпал). Включённое выключается. */
    fun cancelLink() { allOff(); OmniLink.disconnect() }

    fun apply(preset: Preset) {
        // два запроса подряд Android не показывает — спрашиваем обо всём сразу
        val ask = preset.fns.filter { it !in _hidden.value && needsAccess(it) }.toSet()
        if (ask.size > 1) {
            val full = askAccess
            askAccess = null
            try { applyFns(preset) } finally { askAccess = full }
            full?.invoke(ask)
        } else applyFns(preset)
    }

    private fun applyFns(preset: Preset) {
        Fn.entries.filter { it !in _hidden.value }.forEach { set(it, it in preset.fns) }
    }

    fun allOff() = Fn.entries.forEach { set(it, false) }

    fun setHidden(fn: Fn, hide: Boolean) {
        if (hide) set(fn, false)
        _hidden.update { if (hide) it + fn else it - fn }
        prefs.edit().putStringSet("hidden", _hidden.value.map { it.name }.toSet()).apply()
        sync()
    }

    fun setAllowRemote(allow: Boolean) {
        _allowRemote.value = allow
        prefs.edit().putBoolean("allowRemote", allow).apply()
        sync()
    }

    /** Кнопка «Включить» или «Выключить» на компьютере. */
    private fun onRemoteSet(key: String, enable: Boolean) {
        val fn = Fn.entries.find { it.key == key } ?: return
        if (!enable) {
            set(fn, false)
            OmniLink.reply(key, null)
            return
        }
        val why = when {
            !_allowRemote.value -> "off"
            !foreground -> "bg"
            fn in _hidden.value -> "hidden"
            needsAccess(fn) -> "perm"
            else -> null
        }
        OmniLink.reply(key, why)
        if (why == "perm") { _shown.value++; askAccess?.invoke(setOf(fn)) }
        if (why != null) return
        if (fn in _on.value) return
        set(fn, true)
        _shown.value++
        Toast.makeText(app, "Компьютер включил: " + fn.title.lowercase(), Toast.LENGTH_LONG).show()
    }

    /** Функции нужен доступ, которого ещё не дали. */
    fun needsAccess(fn: Fn): Boolean = when (fn) {
        Fn.MIC -> !granted(Manifest.permission.RECORD_AUDIO)
        Fn.CAM -> !granted(Manifest.permission.CAMERA)
        else -> false
    }

    private fun granted(p: String) = ContextCompat.checkSelfPermission(app, p) == PackageManager.PERMISSION_GRANTED

    // ───────────── экран и фон ─────────────

    /** На экране — держим связь с компьютером; в фоне без звука — отпускаем, чтобы не тратить батарею. */
    fun setForeground(fg: Boolean) {
        foreground = fg
        suspendJob?.cancel(); suspendJob = null
        if (fg) {
            val st = OmniLink.state.value
            if (st is OmniLink.State.Idle || (st is OmniLink.State.Failed && st.retryable)) { lettingGo = false; movedAfterFail = false; autoConnect() }
        } else {
            suspendJob = scope.launch {
                delay(BACKGROUND_MS)
                // звук идёт — связь нужна; проверяем снова, когда он закончится
                while (_on.value.any { it.background }) delay(5000)
                // сверяют код на экране компьютера — не обрываем сразу
                if (OmniLink.state.value is OmniLink.State.Pending) delay(PENDING_MS)
                // что было включено, остаётся в _on и вернётся вместе со связью
                if (OmniLink.state.value !is OmniLink.State.Idle) { lettingGo = true; OmniLink.disconnect() }
            }
        }
        sync(restartFailed = fg)
    }

    // ───────────── компьютеры ─────────────

    /** user — компьютер выбрал сам пользователь: можно сопрягаться с новым. Иначе подключаемся только к знакомому. */
    fun select(p: Pc, user: Boolean = true) {
        val cur = _pc.value
        val st = OmniLink.state.value
        if (cur != null && cur.host == p.host && p.pairKey == null && st is OmniLink.State.Connected) return
        // тот же компьютер по другому пути (кабель вместо Wi-Fi) — включённые функции остаются
        if (cur != null && cur.host != p.host && (cur.id.isEmpty() || cur.id != p.id)) allOff()
        _pc.value = p
        prefs.edit().putString("last", p.host).apply()
        remember(p)
        if (user || OmniLink.isPaired(p)) OmniLink.connect(p, user)
        else if (st !is OmniLink.State.Idle) OmniLink.disconnect()
    }

    /** Роутер мог выдать компьютеру другой адрес: ищем его по id. Подлинность всё равно проверит рукопожатие. */
    private fun findMoved(p: Pc) {
        if (p.id.isEmpty() || moving?.isActive == true || !OmniLink.isPaired(p)) return
        moving = scope.launch {
            val now = scan().find { it.id == p.id && it.host != p.host } ?: return@launch
            val host = when (val st = OmniLink.state.value) {
                is OmniLink.State.Connecting -> st.pc.host
                is OmniLink.State.Failed -> st.pc.host
                else -> null
            }
            if (host != p.host || _pc.value?.host != p.host) return@launch
            _pc.value = now
            prefs.edit().putString("last", now.host).apply()
            store(listOf(now) + saved.filter { it.host != p.host && it.host != now.host })
            OmniLink.connect(now, user = false)
        }
    }

    /** Сохранённые компьютеры (без ключей сопряжения). */
    val saved: List<Pc>
        get() = try {
            val arr = JSONArray(prefs.getString("pcs", "[]"))
            List(arr.length()) {
                val o = arr.getJSONObject(it)
                Pc(o.getString("name"), o.getString("host"), o.optInt("port").takeIf { p -> p in 1..65535 } ?: LinkProto.PORT,
                    o.optString("id"), o.optString("via", "Wi-Fi"))
            }
        } catch (_: Exception) { emptyList() }

    private fun store(list: List<Pc>) {
        val arr = JSONArray()
        list.take(12).forEach { x -> arr.put(JSONObject().put("name", x.name).put("host", x.host).put("port", x.port).put("id", x.id).put("via", x.via)) }
        prefs.edit().putString("pcs", arr.toString()).apply()
    }

    private fun remember(p: Pc) = store(listOf(p) + saved.filter { it.host != p.host })

    fun forget(p: Pc) {
        if (_pc.value?.host == p.host) { cancelLink(); _pc.value = null }
        store(saved.filter { it.host != p.host })
        OmniLink.forget(p.id)
    }

    suspend fun scan(): List<Pc> = try { Discovery.scan(app) } catch (e: kotlinx.coroutines.CancellationException) { throw e } catch (_: Exception) { emptyList() }
}
