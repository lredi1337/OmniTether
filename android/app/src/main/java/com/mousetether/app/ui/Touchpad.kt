package com.mousetether.app.ui

import androidx.compose.foundation.gestures.awaitEachGesture
import androidx.compose.foundation.gestures.awaitFirstDown
import androidx.compose.ui.Modifier
import androidx.compose.ui.geometry.Offset
import androidx.compose.ui.input.pointer.pointerInput
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Job
import kotlinx.coroutines.delay
import kotlinx.coroutines.isActive
import kotlinx.coroutines.launch
import kotlin.math.abs
import kotlin.math.max
import kotlin.math.sqrt

/** Параметры тачпада (читаются на каждом жесте, так что настройки применяются сразу). */
data class PadConfig(
    val sensitivity: Float = 1f,
    val acceleration: Float = 0.6f,
    val scrollSpeed: Float = 1f,
    val naturalScroll: Boolean = true,
    val tapToClick: Boolean = true,
    val two: String = "right",
    val three: String = "middle",
    val slides: Boolean = false,
)

/** Что тачпад делает с компьютером. */
interface PadActions {
    fun move(dx: Float, dy: Float)
    fun scroll(vertical: Float, horizontal: Float)
    fun click(button: String)
    fun buttonDown()
    fun buttonUp()
    fun keyDown(k: String)
    fun keyUp(k: String)
    fun key(k: String, mods: List<String> = emptyList())
    /** Тактильный отклик: true — сильный (начало перетаскивания), false — лёгкий (клик). */
    fun feedback(strong: Boolean)
}

private enum class Mode { Idle, Drag }

private const val TAP_MS = 350L        // одним пальцем (дольше 380 мс — уже перетаскивание)
private const val MULTI_TAP_MS = 450L  // двумя-тремя: пальцы касаются и отрываются не одновременно
private const val LONG_PRESS_MS = 380L

/**
 * Жесты как у тачпада ноутбука:
 * 1 палец — курсор (с ускорением), касание — левый клик, удержание — перетаскивание;
 * 2 пальца — прокрутка с инерцией, касание — правый клик; 3 пальца — касание — средний клик,
 * влево/вправо — Alt+Tab, вверх — все окна (Win+Tab), вниз — рабочий стол (Win+D).
 */
fun Modifier.touchpad(scope: CoroutineScope, config: () -> PadConfig, actions: PadActions): Modifier = pointerInput(Unit) {
    val dp = density
    val tapSlop = 10f * dp
    val holdSlop = 4f * dp // для «удержать и тащить» палец должен стоять почти неподвижно
    var fling: Job? = null

    awaitEachGesture {
        val first = awaitFirstDown(requireUnconsumed = false)
        // касание, остановившее прокрутку по инерции, — не клик
        val stoppedFling = fling?.isActive == true
        fling?.cancel()
        val cfg = config()
        val start = first.uptimeMillis
        var lastTime = start
        var maxPointers = 1
        var disp = Offset.Zero // смещение от точки касания
        var moved = false
        var holdBroken = false
        var mode = Mode.Idle
        var speed = 0f // dp/мс, сглаженная

        // прокрутка
        val scroll = com.mousetether.app.ScrollGesture()
        var velV = 0f; var velH = 0f
        var lastScrollTime = 0L

        // три пальца
        var swipe = Offset.Zero
        var swipeAxis = 0
        var altHeld = false
        var swipeDone = false

        first.consume()
        var cancelled = false

        try {
        while (true) {
            val waitLong = mode == Mode.Idle && maxPointers == 1 && !moved && !holdBroken
            val ev = if (waitLong) {
                val left = LONG_PRESS_MS - (lastTime - start)
                withTimeoutOrNull(max(left, 1L)) { awaitPointerEvent() }
            } else awaitPointerEvent()

            if (ev == null) {
                // удержание без движения — начинаем перетаскивание
                mode = Mode.Drag
                actions.buttonDown()
                actions.feedback(true)
                continue
            }

            val now = ev.changes.maxOf { it.uptimeMillis }
            val dt = (now - lastTime).coerceAtLeast(4L).toFloat() // два события в одну мс не дают всплеска скорости
            lastTime = now
            val pressed = ev.changes.count { it.pressed }
            // касание забрала система (жест «назад», шторка): все пальцы «сняты» уже обработанным событием
            cancelled = pressed == 0 && ev.changes.all { it.isConsumed }
            maxPointers = max(maxPointers, pressed)

            // средний сдвиг пальцев, которые были на экране и до, и после события;
            // при перетаскивании — сдвиг пальца, который движется сильнее (второй обычно держит)
            var sx = 0f; var sy = 0f; var n = 0
            var bx = 0f; var by = 0f
            for (c in ev.changes) {
                if (c.pressed && c.previousPressed) {
                    val cx = c.position.x - c.previousPosition.x
                    val cy = c.position.y - c.previousPosition.y
                    sx += cx; sy += cy; n++
                    if (cx * cx + cy * cy > bx * bx + by * by) { bx = cx; by = cy }
                }
                c.consume()
            }
            if (pressed == 0) break
            if (n == 0) continue
            val dx = if (mode == Mode.Drag) bx else sx / n
            val dy = if (mode == Mode.Drag) by else sy / n
            disp += Offset(sx / n, sy / n)
            if (disp.getDistance() > holdSlop) holdBroken = true
            if (!moved && disp.getDistance() > tapSlop) moved = true
            if (!moved && mode != Mode.Drag && maxPointers != 2) continue

            when {
                mode == Mode.Drag || maxPointers == 1 -> {
                    val v = sqrt(dx * dx + dy * dy) / dp / dt
                    val alpha = 1f - kotlin.math.exp(-dt / 24f)
                    speed += (v - speed) * alpha
                    val g = gain(speed, cfg)
                    actions.move(dx / dp * g, dy / dp * g)
                }
                maxPointers == 2 -> {
                    val (x, y) = scroll.step(dx / dp, dy / dp) ?: continue
                    moved = true
                    val k = 6f * cfg.scrollSpeed * (if (cfg.naturalScroll) 1 else -1)
                    val v = y * k
                    val h = -x * k
                    actions.scroll(v, h)
                    val alpha = 1f - kotlin.math.exp(-dt / 24f)
                    velV += (v / dt - velV) * alpha
                    velH += (h / dt - velH) * alpha
                    lastScrollTime = now
                }
                else -> if (!swipeDone) {
                    swipe += Offset(dx / dp, dy / dp)
                    if (swipeAxis == 0 && swipe.getDistance() > 45f) swipeAxis = if (abs(swipe.x) > abs(swipe.y)) 2 else 1
                    if (swipeAxis == 2 && cfg.slides) {
                        actions.key(if (swipe.x < 0) "pgdn" else "pgup")
                        actions.feedback(false)
                        swipeDone = true
                    } else if (swipeAxis == 2) {
                        // каждые ~70 dp — следующее окно
                        while (abs(swipe.x) > (if (altHeld) 70f else 45f)) {
                            val right = swipe.x > 0
                            val firstStep = !altHeld
                            if (!altHeld) { actions.keyDown("alt"); altHeld = true }
                            actions.key("tab", if (right) emptyList() else listOf("shift"))
                            actions.feedback(false)
                            // после шага — в ноль: обратно и дальше одинаково по 70 dp
                            swipe = if (firstStep) Offset.Zero else Offset(swipe.x - (if (right) 70f else -70f), 0f)
                        }
                    } else if (swipeAxis == 1) {
                        if (swipe.y < 0) actions.key("tab", listOf("win")) else actions.key("d", listOf("win"))
                        actions.feedback(false)
                        swipeDone = true
                    }
                }
            }
        }

        } finally {
            // жест прерван (экран сменился, система перехватила касание) — ничего не оставляем зажатым
            if (mode == Mode.Drag) { actions.buttonUp(); mode = Mode.Idle; moved = true }
            if (altHeld) { actions.keyUp("alt"); altHeld = false }
        }

        if (cancelled) return@awaitEachGesture

        // все пальцы сняты
        val duration = lastTime - start
        val tapLimit = if (maxPointers == 1) TAP_MS else MULTI_TAP_MS
        if (!moved && !stoppedFling && cfg.tapToClick && duration < tapLimit && mode == Mode.Idle) {
            val button = when (maxPointers) { 1 -> "left"; 2 -> cfg.two; else -> cfg.three }
            if (button != "off") {
                actions.click(button)
                actions.feedback(false)
            }
        }

        // инерция прокрутки
        if (maxPointers == 2 && moved && lastTime - lastScrollTime < 60 && (abs(velV) > 0.25f || abs(velH) > 0.25f)) {
            var vv = velV; var vh = velH
            fling = scope.launch {
                while (isActive && (abs(vv) > 0.03f || abs(vh) > 0.03f)) {
                    actions.scroll(vv * 16f, vh * 16f)
                    vv *= 0.94f; vh *= 0.94f
                    delay(16)
                }
            }
        }
    }
}

/** Ускорение: медленно — точно, быстро — далеко. Возвращает пиксели ПК на 1 dp пальца. */
private fun gain(speed: Float, cfg: PadConfig): Float {
    val t = ((speed - 0.05f) / (1.4f - 0.05f)).coerceIn(0f, 1f)
    val smooth = t * t * (3 - 2 * t)
    return 1.3f * cfg.sensitivity * (1f + cfg.acceleration * 3.5f * smooth)
}
