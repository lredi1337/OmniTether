package com.mousetether.app.ui

import android.view.HapticFeedbackConstants
import androidx.compose.foundation.ExperimentalFoundationApi
import androidx.compose.foundation.background
import androidx.compose.foundation.border
import androidx.compose.foundation.clickable
import androidx.compose.foundation.combinedClickable
import androidx.compose.foundation.gestures.awaitEachGesture
import androidx.compose.foundation.gestures.awaitFirstDown
import androidx.compose.foundation.gestures.waitForUpOrCancellation
import androidx.compose.foundation.horizontalScroll
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.ExperimentalLayoutApi
import androidx.compose.foundation.layout.FlowRow
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.WindowInsets
import androidx.compose.foundation.layout.fillMaxHeight
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.height
import androidx.compose.foundation.layout.imePadding
import androidx.compose.foundation.layout.isImeVisible
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.layout.width
import androidx.compose.foundation.layout.widthIn
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.foundation.systemGestureExclusion
import androidx.compose.foundation.verticalScroll
import androidx.compose.material.icons.Icons
import androidx.compose.material.icons.automirrored.filled.KeyboardArrowLeft
import androidx.compose.material.icons.automirrored.filled.KeyboardArrowRight
import androidx.compose.material.icons.filled.KeyboardArrowDown
import androidx.compose.material.icons.filled.KeyboardArrowUp
import androidx.compose.material3.CircularProgressIndicator
import androidx.compose.material3.Icon
import androidx.compose.material3.Text
import androidx.compose.runtime.Composable
import androidx.compose.runtime.DisposableEffect
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.runtime.collectAsState
import androidx.compose.runtime.getValue
import androidx.compose.runtime.key
import androidx.compose.runtime.mutableIntStateOf
import androidx.compose.runtime.mutableStateListOf
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.rememberCoroutineScope
import androidx.compose.runtime.rememberUpdatedState
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.clip
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.graphics.vector.ImageVector
import androidx.compose.ui.input.pointer.pointerInput
import androidx.compose.ui.platform.LocalView
import androidx.compose.ui.res.painterResource
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.text.style.TextAlign
import androidx.compose.ui.unit.dp
import androidx.compose.ui.unit.sp
import androidx.compose.ui.viewinterop.AndroidView
import androidx.lifecycle.Lifecycle
import androidx.lifecycle.LifecycleEventObserver
import androidx.lifecycle.compose.LocalLifecycleOwner
import com.mousetether.app.Settings
import com.mousetether.app.input.KeySink
import com.mousetether.app.input.KeyboardCapture
import com.mousetether.app.net.Remote
import com.mousetether.app.padHint
import com.omnitether.app.R
import kotlinx.coroutines.cancelChildren
import kotlinx.coroutines.delay
import kotlinx.coroutines.isActive
import kotlinx.coroutines.launch

private val MODS = listOf("ctrl", "alt", "shift", "win")
private val MOD_LABELS = mapOf("ctrl" to "Ctrl", "alt" to "Alt", "shift" to "Shift", "win" to "Win")

/**
 * Модификаторы на телефоне. Касание — «на одно нажатие» (Ctrl, потом C = Ctrl+C),
 * удержание — залипание: клавиша реально зажата на ПК, пока не коснуться её снова (удобно для Alt+Tab, Shift+стрелки).
 */
class Modifiers {
    val oneShot = mutableStateListOf<String>()
    val locked = mutableStateListOf<String>()

    fun tap(m: String) {
        when {
            m in locked -> { locked.remove(m); Remote.keyUp(m) }
            m in oneShot -> oneShot.remove(m)
            else -> oneShot.add(m)
        }
    }

    fun lock(m: String) {
        oneShot.remove(m)
        if (m !in locked) { locked.add(m); Remote.keyDown(m) }
    }

    /** Модификаторы для очередного нажатия; одноразовые после этого гаснут. */
    fun consume(): List<String> = oneShot.toList().also { oneShot.clear() }

    val hasCombo get() = (oneShot + locked).any { it != "shift" }

    fun releaseAll() {
        locked.forEach { Remote.keyUp(it) }
        locked.clear(); oneShot.clear()
    }
}

/** Состояние тачпада, которым управляет панель OmniTether. */
class PadUi {
    /** Открыты спецклавиши; [tab] — клавиши, медиа или слайды. */
    var keys by mutableStateOf(false)
    var tab by mutableIntStateOf(0)
    /** Открыть клавиатуру, как только подключимся (набор «Печать и звук»). */
    var openKeyboard by mutableStateOf(false)
    var toggleKeyboard: (() -> Unit)? = null
    internal var hint by mutableStateOf(true)
}

/** Тачпад на всю рабочую область. land — телефон лежит набок, square — поле доходит до краёв экрана. */
@OptIn(ExperimentalLayoutApi::class)
@Composable
fun PadScreen(settings: Settings, ui: PadUi, land: Boolean, square: Boolean) {
    val state by Remote.state.collectAsState()
    val view = LocalView.current
    val scope = rememberCoroutineScope()
    val mods = remember { Modifiers() }
    var capture by remember { mutableStateOf<KeyboardCapture?>(null) }
    val imeVisible = WindowInsets.isImeVisible
    val imeNow by rememberUpdatedState(imeVisible)
    DisposableEffect(ui) {
        ui.toggleKeyboard = { if (imeNow) capture?.hide() else capture?.show() }
        onDispose { ui.toggleKeyboard = null }
    }

    fun haptic(strong: Boolean) {
        if (!settings.haptics) return
        val strength = settings.strength
        // своя сила вибрации — только если вибрация при касании включена в системе
        val systemHaptics = android.provider.Settings.System.getInt(
            view.context.contentResolver, android.provider.Settings.System.HAPTIC_FEEDBACK_ENABLED, 1) != 0
        if (!systemHaptics) return
        if (strength >= .05f && view.isHapticFeedbackEnabled) {
            val vibrator = view.context.getSystemService(android.os.Vibrator::class.java)
            if (vibrator?.hasVibrator() == true) {
                val amplitude = if (vibrator.hasAmplitudeControl()) (255 * strength).toInt() else -1
                vibrator.vibrate(android.os.VibrationEffect.createOneShot(
                    (6 + strength * (if (strong) 32 else 18)).toLong(), amplitude))
                return
            }
        }
        view.performHapticFeedback(if (strong) HapticFeedbackConstants.LONG_PRESS else HapticFeedbackConstants.KEYBOARD_TAP)
    }

    // уходим с экрана (настройки, отключение) — залипшие клавиши на ПК отпускаем
    val lifecycle = LocalLifecycleOwner.current.lifecycle
    DisposableEffect(lifecycle) {
        fun clearInput() {
            scope.coroutineContext.cancelChildren()
            mods.releaseAll()
            Remote.releaseAll()
            capture?.forget()
        }
        val observer = LifecycleEventObserver { _, event ->
            if (event == Lifecycle.Event.ON_STOP) clearInput()
        }
        lifecycle.addObserver(observer)
        onDispose { lifecycle.removeObserver(observer); clearInput() }
    }
    // связь оборвалась — сервер уже отпустил всё сам, гасим и подсветку
    val connectedNow = state is Remote.State.Connected
    val pcId = (state as? Remote.State.Connected)?.pc?.id.orEmpty()
    LaunchedEffect(connectedNow, pcId) {
        settings.activePc = pcId
        scope.coroutineContext.cancelChildren()
        capture?.forget()
        mods.locked.clear()
        mods.oneShot.clear()
    }

    LaunchedEffect(ui.openKeyboard, connectedNow, capture) {
        if (ui.openKeyboard && connectedNow && capture != null) {
            delay(250) // экран должен успеть появиться, иначе система клавиатуру не покажет
            capture?.show()
            ui.openKeyboard = false
        }
    }

    fun pressKey(k: String) {
        Remote.key(k, mods.consume())
        capture?.forget() // курсор на ПК сдвинулся — старый текст больше не перед ним
        haptic(false)
    }

    val actions = remember {
        object : PadActions {
            override fun move(dx: Float, dy: Float) { if (ui.hint) ui.hint = false; Remote.move(dx, dy) }
            override fun scroll(vertical: Float, horizontal: Float) = Remote.scroll(vertical, horizontal)
            override fun click(button: String) { Remote.click(button); capture?.forget() }
            override fun buttonDown() { Remote.buttonDown(); capture?.forget() }
            override fun buttonUp() = Remote.buttonUp()
            // Alt, залипший кнопкой, жест трёх пальцев не трогает
            override fun keyDown(k: String) { if (k !in mods.locked) Remote.keyDown(k) }
            override fun keyUp(k: String) { if (k !in mods.locked) Remote.keyUp(k) }
            override fun key(k: String, mods: List<String>) { capture?.forget(); Remote.key(k, mods) }
            override fun feedback(strong: Boolean) = haptic(strong)
        }
    }

    val sink = remember {
        object : KeySink {
            override fun text(s: String) {
                val shiftOnly = mods.oneShot.isNotEmpty() && mods.oneShot.all { it == "shift" }
                when {
                    // Shift + Enter — новая строка в мессенджерах, а не отправка
                    shiftOnly && s == "\n" -> { mods.consume(); Remote.key("enter", listOf("shift")) }
                    shiftOnly -> { mods.consume(); Remote.text(s.uppercase()) }
                    // подсказка, свайп, голос — это текст, а не сочетания: модификатор ждёт следующей клавиши
                    else -> Remote.text(s)
                }
            }
            override fun backspace(n: Int) {
                // Ctrl/Alt + Backspace — только одиночное стирание с клавиатуры, не правка автозамены
                val m = if (n == 1 && mods.hasCombo) mods.consume() else emptyList()
                if (n == 1) Remote.key("backspace", m)
                else Remote.text("\b".repeat(n))
                if (m.isNotEmpty()) capture?.forget() // на ПК стёрто слово — буфер телефона больше не совпадает
            }
            override fun key(name: String) = Remote.key(name, mods.consume())
            override fun comboChar(c: Char): Boolean {
                if (!mods.hasCombo || c == '\n') return false
                Remote.key(c.lowercaseChar().toString(), mods.consume())
                return true
            }
            override fun hardwareKey(name: String, mods: List<String>) = Remote.key(name, mods)
        }
    }

    val surface: @Composable (Modifier) -> Unit = { m ->
        Box(
            m.clip(RoundedCornerShape(if (square) 0.dp else 20.dp)).background(Color(0xFF15161A))
                .systemGestureExclusion() // «назад» от края не должен перехватывать движение курсора
                .touchpad(scope, {
                    PadConfig(settings.sensitivity, settings.acceleration, settings.scrollSpeed, settings.naturalScroll, settings.tapToClick,
                        settings.tapTwo, settings.tapThree, settings.slidesSwipe || (ui.keys && ui.tab == TAB_SLIDES))
                }, actions),
            contentAlignment = Alignment.Center,
        ) {
            if (state !is Remote.State.Connected) CircularProgressIndicator(color = Ar.Red, strokeWidth = 3.dp, modifier = Modifier.size(36.dp))
            else if (ui.hint && !imeVisible) Text(
                padHint(settings.tapToClick, settings.tapTwo, settings.tapThree),
                color = Ar.Dim, fontSize = 13.sp, textAlign = TextAlign.Center, lineHeight = 22.sp, modifier = Modifier.padding(16.dp),
            )
        }
    }
    val basic: @Composable () -> Unit = {
        MODS.forEach { m ->
            ModKey(MOD_LABELS[m]!!, m in mods.oneShot, m in mods.locked, onTap = { mods.tap(m); haptic(false) }, onLong = { mods.lock(m); haptic(true) })
        }
        TextKey("Esc") { pressKey("esc") }
        TextKey("Tab") { pressKey("tab") }
        TextKey("Del", repeat = true) { pressKey("delete") }
        IconKey(Icons.AutoMirrored.Filled.KeyboardArrowLeft, "Влево") { pressKey("left") }
        IconKey(Icons.Filled.KeyboardArrowUp, "Вверх") { pressKey("up") }
        IconKey(Icons.Filled.KeyboardArrowDown, "Вниз") { pressKey("down") }
        IconKey(Icons.AutoMirrored.Filled.KeyboardArrowRight, "Вправо") { pressKey("right") }
        settings.shortcuts.filter { it in 'A'..'Z' }.toList().distinct().forEach { letter ->
            TextKey("Ctrl+$letter") {
                Remote.key(letter.lowercase(), listOf("ctrl"))
                capture?.forget()
                haptic(false)
            }
        }
    }
    val keySet: @Composable () -> Unit = {
        when (ui.tab) {
            TAB_MEDIA -> {
                MediaKey(R.drawable.ic_prev, "Предыдущий трек") { pressKey("prev") }
                MediaKey(R.drawable.ic_play_pause, "Пауза / воспроизведение") { pressKey("play") }
                MediaKey(R.drawable.ic_next, "Следующий трек") { pressKey("next") }
                MediaKey(R.drawable.ic_vol_mute, "Без звука") { pressKey("mute") }
                MediaKey(R.drawable.ic_vol_down, "Тише", repeat = true) { pressKey("voldown") }
                MediaKey(R.drawable.ic_vol_up, "Громче", repeat = true) { pressKey("volup") }
            }
            TAB_SLIDES -> {
                TextKey("← Назад") { pressKey("pgup") }
                TextKey("Вперёд →") { pressKey("pgdn") }
                TextKey("F5") { pressKey("f5") }
                TextKey("Esc") { pressKey("esc") }
            }
            else -> {
                basic()
                TextKey("Home") { pressKey("home") }
                TextKey("End") { pressKey("end") }
                TextKey("PgUp", repeat = true) { pressKey("pgup") }
                TextKey("PgDn", repeat = true) { pressKey("pgdn") }
                TextKey("Ins") { pressKey("insert") }
                TextKey("PrtSc") { pressKey("printscreen") }
                TextKey("Меню") { pressKey("menu") }
                (1..12).forEach { n -> TextKey("F$n") { pressKey("f$n") } }
            }
        }
    }
    val tabs: @Composable () -> Unit = {
        Row(Modifier.fillMaxWidth(), horizontalArrangement = Arrangement.spacedBy(4.dp)) {
            TABS.forEachIndexed { i, t ->
                val sel = ui.tab == i
                Box(
                    Modifier.weight(1f).height(40.dp).clip(RoundedCornerShape(12.dp)).background(if (sel) Color(0xFF3A3B42) else Color.Transparent).clickable { ui.tab = i },
                    contentAlignment = Alignment.Center,
                ) { Text(t, fontSize = 13.sp, fontWeight = FontWeight.SemiBold, color = if (sel) Color.White else Color(0xFFA6A7AF), maxLines = 1) }
            }
        }
    }

    Box(Modifier.fillMaxSize().imePadding()) {
        val keys = ui.keys && !imeVisible
        if (keys && land) Row(Modifier.fillMaxSize()) {
            surface(Modifier.weight(1f).fillMaxHeight())
            Column(Modifier.width(236.dp).fillMaxHeight().padding(8.dp), verticalArrangement = Arrangement.spacedBy(6.dp)) {
                tabs()
                FlowRow(
                    Modifier.fillMaxWidth().weight(1f).verticalScroll(rememberScrollState()),
                    horizontalArrangement = Arrangement.spacedBy(5.dp), verticalArrangement = Arrangement.spacedBy(5.dp),
                ) { keySet() }
            }
        } else Column(Modifier.fillMaxSize()) {
            surface(Modifier.weight(1f).fillMaxWidth())
            if (imeVisible) Row(Modifier.padding(horizontal = 6.dp, vertical = 5.dp), verticalAlignment = Alignment.CenterVertically) {
                Row(Modifier.weight(1f).horizontalScroll(rememberScrollState()), horizontalArrangement = Arrangement.spacedBy(5.dp)) { basic() }
                Box(
                    Modifier.padding(start = 5.dp).size(44.dp, 42.dp).clip(KeyShape).background(Color(0xFFC62828)).clickable { capture?.hide() },
                    contentAlignment = Alignment.Center,
                ) { Icon(Icons.Filled.KeyboardArrowDown, "Убрать клавиатуру", tint = Color.White) }
            } else if (keys) Column(Modifier.padding(start = 8.dp, end = 8.dp, top = 8.dp, bottom = 4.dp), verticalArrangement = Arrangement.spacedBy(6.dp)) {
                tabs()
                // у каждой вкладки своя прокрутка
                key(ui.tab) { Row(Modifier.fillMaxWidth().horizontalScroll(rememberScrollState()), horizontalArrangement = Arrangement.spacedBy(5.dp)) { keySet() } }
            }
        }
        // невидимое поле для системной клавиатуры; всегда на одном месте, чтобы поворот её не закрывал
        AndroidView(
            factory = { ctx -> KeyboardCapture(ctx).also { it.sink = sink; capture = it } },
            modifier = Modifier.size(1.dp).align(Alignment.TopStart),
        )
    }
}

private const val TAB_MEDIA = 1
private const val TAB_SLIDES = 2
private val TABS = listOf("Клавиши", "Медиа", "Слайды")

private val KeyShape = RoundedCornerShape(10.dp)

@OptIn(ExperimentalFoundationApi::class)
@Composable
private fun ModKey(label: String, oneShot: Boolean, locked: Boolean, onTap: () -> Unit, onLong: () -> Unit) {
    val bg = when { locked -> Ar.Red; oneShot -> Ar.RedSoft; else -> Ar.Card2 }
    val border = if (oneShot || locked) Ar.Red else Ar.Line
    Box(
        Modifier.height(44.dp).width(56.dp).clip(KeyShape).background(bg).border(1.dp, border, KeyShape)
            .combinedClickable(onClick = onTap, onLongClick = onLong),
        contentAlignment = Alignment.Center,
    ) {
        Text(label, fontSize = 13.sp, fontWeight = FontWeight.SemiBold, color = if (locked) Color.White else if (oneShot) Ar.RedHi else Ar.Text)
    }
}

@Composable
private fun TextKey(label: String, repeat: Boolean = false, onClick: () -> Unit) {
    Box(
        Modifier.height(44.dp).widthIn(min = 48.dp).clip(KeyShape).background(Ar.Card2)
            .border(1.dp, Ar.Line, KeyShape).pressable(repeat, onClick).padding(horizontal = 9.dp),
        contentAlignment = Alignment.Center,
    ) { Text(label, fontSize = 13.sp, fontWeight = FontWeight.Medium) }
}

@Composable
private fun IconKey(icon: ImageVector, description: String, onClick: () -> Unit) {
    Box(
        Modifier.height(44.dp).width(48.dp).clip(KeyShape).background(Ar.Card2).border(1.dp, Ar.Line, KeyShape).pressable(true, onClick),
        contentAlignment = Alignment.Center,
    ) { Icon(icon, description, tint = Ar.Text) }
}

@Composable
private fun MediaKey(icon: Int, description: String, repeat: Boolean = false, onClick: () -> Unit) {
    Box(
        Modifier.height(44.dp).width(52.dp).clip(KeyShape).background(Ar.Card2).border(1.dp, Ar.Line, KeyShape).then(if (repeat) Modifier.pressable(true, onClick) else Modifier.clickable(onClick = onClick)),
        contentAlignment = Alignment.Center,
    ) { Icon(painterResource(icon), description, tint = Ar.Text, modifier = Modifier.size(22.dp)) }
}

/**
 * Нажатие при отпускании пальца (так ряд клавиш можно листать, ничего не нажимая);
 * repeat — при удержании автоповтор (стрелки, Del, громкость).
 */
@Composable
private fun Modifier.pressable(repeat: Boolean, onClick: () -> Unit): Modifier {
    val scope = rememberCoroutineScope()
    val current by rememberUpdatedState(onClick)
    return this.pointerInput(repeat) {
        awaitEachGesture {
            awaitFirstDown()
            var fired = false
            val job = if (repeat) scope.launch { delay(420); fired = true; while (isActive) { current(); delay(55) } } else null
            // null — палец ушёл в прокрутку ряда или жест отменён
            val up = try { waitForUpOrCancellation() } finally { job?.cancel() }
            if (up != null && !fired) current()
        }
    }
}