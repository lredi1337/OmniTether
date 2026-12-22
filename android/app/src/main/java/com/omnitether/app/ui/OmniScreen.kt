package com.omnitether.app.ui

import android.Manifest
import android.app.Activity
import android.content.pm.PackageManager
import android.os.SystemClock
import android.view.OrientationEventListener
import android.view.WindowManager
import android.widget.Toast
import androidx.activity.compose.BackHandler
import androidx.activity.compose.LocalActivity
import androidx.compose.foundation.background
import androidx.compose.foundation.border
import androidx.compose.foundation.clickable
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.BoxScope
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.ExperimentalLayoutApi
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.WindowInsets
import androidx.compose.foundation.layout.displayCutout
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.heightIn
import androidx.compose.foundation.layout.isImeVisible
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.layout.systemBars
import androidx.compose.foundation.layout.union
import androidx.compose.foundation.layout.widthIn
import androidx.compose.foundation.layout.windowInsetsPadding
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.shape.CircleShape
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.foundation.verticalScroll
import androidx.compose.material3.Button
import androidx.compose.material3.ButtonDefaults
import androidx.compose.material3.CircularProgressIndicator
import androidx.compose.material3.Text
import androidx.compose.material3.TextButton
import androidx.compose.runtime.Composable
import androidx.compose.runtime.DisposableEffect
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.runtime.collectAsState
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableFloatStateOf
import androidx.compose.runtime.mutableLongStateOf
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.saveable.rememberSaveable
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.clip
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.platform.LocalConfiguration
import androidx.compose.ui.platform.LocalContext
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.text.style.TextAlign
import androidx.compose.ui.unit.dp
import androidx.compose.ui.unit.sp
import androidx.core.view.WindowCompat
import androidx.core.view.WindowInsetsCompat
import androidx.core.view.WindowInsetsControllerCompat
import androidx.lifecycle.Lifecycle
import androidx.lifecycle.LifecycleEventObserver
import androidx.lifecycle.compose.LocalLifecycleOwner
import com.camtether.app.cam.Streamer
import com.camtether.app.ui.Ar
import com.camtether.app.ui.CameraScreen
import com.camtether.app.ui.rememberDisplayRotation
import com.mousetether.app.ui.PadScreen
import com.mousetether.app.ui.PadUi
import com.omnitether.app.Fn
import com.omnitether.app.Omni
import com.omnitether.app.Preset
import com.omnitether.app.R
import com.omnitether.app.link.OmniLink
import com.soundtether.app.AppState
import com.soundtether.app.Status
import com.soundtether.app.UiState
import kotlinx.coroutines.delay
import kotlin.math.abs
import com.camtether.app.net.Remote as CamRemote
import com.mousetether.app.net.Remote as MouseRemote

private const val PC_SHEET = "pc"

/**
 * Главный экран. Ничего не включено — плитки функций ([HomePane]). Включено — весь экран занимает функция
 * (камера, тачпад или звук), а всё управление собрано в одной панели ([Dock]) внизу, а набок — справа.
 */
@OptIn(ExperimentalLayoutApi::class)
@Composable
fun OmniScreen(onToggle: (Fn) -> Unit, onOpenPcs: () -> Unit, onOpenSettings: () -> Unit, onOpenFnSettings: (Fn) -> Unit) {
    val pc by Omni.pc.collectAsState()
    val on by Omni.on.collectAsState()
    val hidden by Omni.hidden.collectAsState()
    val front by Omni.front.collectAsState()
    val link by OmniLink.state.collectAsState()
    val land = LocalConfiguration.current.let { it.screenWidthDp > it.screenHeightDp }
    val pad = remember { PadUi() }
    val onPreset: (Preset) -> Unit = { Omni.apply(it); pad.keys = false; pad.openKeyboard = it.keyboard }

    // ПК ещё не выбран: ищем сами, единственный найденный выбираем сразу
    LaunchedEffect(pc == null) {
        while (Omni.pc.value == null) {
            val found = Omni.scan() // один и тот же ПК может найтись и по кабелю, и по Wi-Fi
            if (found.distinctBy { it.id }.size == 1 && Omni.pc.value == null) Omni.select(found[0], user = false)
            delay(4000)
        }
    }

    val st = link
    val bars = Modifier.windowInsetsPadding(WindowInsets.systemBars.union(WindowInsets.displayCutout))
    when {
        st is OmniLink.State.Pending -> Box(Modifier.fillMaxSize().background(Ar.Bg).then(bars).padding(16.dp), contentAlignment = Alignment.Center) { CodeCard(st) }
        pc == null || on.isEmpty() -> Box(Modifier.fillMaxSize().background(Ar.Bg).then(bars)) {
            HomePane(land, pc, st, hidden, onTap = { if (pc == null) onOpenPcs() else onToggle(it) }, onPreset, onOpenPcs, onOpenSettings)
        }
        else -> Work(
            land, on, hidden, front?.takeIf { it in on } ?: Fn.INPUT.takeIf { it in on } ?: Fn.CAM.takeIf { it in on },
            st, pad, onToggle, onPreset, onOpenPcs, onOpenSettings, onOpenFnSettings,
        )
    }
}

/** Рабочий экран. [view] — камера или тачпад; null — включён только звук. */
@OptIn(ExperimentalLayoutApi::class)
@Composable
private fun Work(
    land: Boolean, on: Set<Fn>, hidden: Set<Fn>, view: Fn?, link: OmniLink.State, pad: PadUi,
    onToggle: (Fn) -> Unit, onPreset: (Preset) -> Unit, onOpenPcs: () -> Unit, onOpenSettings: () -> Unit, onOpenFnSettings: (Fn) -> Unit,
) {
    val activity = LocalActivity.current ?: return
    val pc by Omni.pc.collectAsState()
    val cam by CamRemote.state.collectAsState()
    val input by MouseRemote.state.collectAsState()
    val spk by AppState.speaker.collectAsState()
    val mic by AppState.mic.collectAsState()
    val info by Streamer.info.collectAsState()
    var sheet by rememberSaveable { mutableStateOf("") } // "", PC_SHEET или имя функции
    var mini by rememberSaveable { mutableStateOf(false) }
    var dim by remember { mutableStateOf(false) }

    val ime = WindowInsets.isImeVisible
    val fns = Fn.entries.filter { it !in hidden }
    val camReady = ready(cam)
    val inputReady = input is MouseRemote.State.Connected || (input as? MouseRemote.State.Connecting)?.attempt?.let { it > 0 } == true
    val lost = link is OmniLink.State.Connecting && link.attempt > 0
    val stageBg = if (view == Fn.CAM) Color.Black else Ar.Bg


    LaunchedEffect(view, on) {
        if (view != Fn.CAM) dim = false
        if (view != Fn.INPUT) pad.keys = false
        if (Fn.entries.any { it.name == sheet && it !in on }) sheet = ""
    }
    if (mini || land) Immersive(activity)

    var lastBack by remember { mutableLongStateOf(0L) }
    BackHandler(enabled = dim || sheet.isNotEmpty() || pad.keys || view == Fn.INPUT) {
        val now = SystemClock.elapsedRealtime()
        when {
            dim -> dim = false
            sheet.isNotEmpty() -> sheet = ""
            pad.keys -> pad.keys = false
            // тачпад доходит до краёв экрана: жест «назад» легко задеть случайно
            now - lastBack < 2500 -> activity.moveTaskToBack(true)
            else -> { lastBack = now; Toast.makeText(activity, "Ещё раз «назад» — свернуть OmniTether", Toast.LENGTH_SHORT).show() }
        }
    }

    val tap: (Fn) -> Unit = { f ->
        when {
            f !in on -> { sheet = ""; pad.keys = false; onToggle(f) }
            !f.background && f != view -> { sheet = ""; pad.keys = false; Omni.show(f) }
            else -> { pad.keys = false; sheet = if (sheet == f.name) "" else f.name }
        }
    }

    Box(Modifier.fillMaxSize().background(stageBg)) {
        Box(Modifier.fillMaxSize().windowInsetsPadding(WindowInsets.systemBars.union(WindowInsets.displayCutout))) {
            val dock = !mini && !ime
            Box(Modifier.fillMaxSize().padding(bottom = if (dock && !land) DOCK_SIZE else 0.dp, end = if (dock && land) DOCK_SIZE else 0.dp)) {
                when {
                    link is OmniLink.State.Failed -> Centered { LinkFailCard(link.message, onOpenPcs) }
                    link is OmniLink.State.Idle -> Centered { LinkFailCard("Телефон сейчас не подключён к компьютеру.", onOpenPcs, "Подключиться") }
                    // связи ещё не было: показываем одно общее ожидание, а не по каждой функции
                    link !is OmniLink.State.Connected && !lost -> Connecting("Подключаемся к компьютеру…")
                    view == Fn.CAM -> when {
                        camReady -> CameraScreen { Omni.askAccess?.invoke(setOf(Fn.CAM)) }
                        cam is CamRemote.State.Failed -> Centered { FailCard((cam as CamRemote.State.Failed).message, Fn.CAM) }
                        else -> Connecting("Камера подключается…")
                    }
                    view == Fn.INPUT -> when {
                        inputReady -> PadScreen(Omni.mouse, pad, land, square = mini || land)
                        input is MouseRemote.State.Failed -> Centered { FailCard((input as MouseRemote.State.Failed).message, Fn.INPUT) }
                        else -> Connecting("Мышь и клавиатура подключаются…")
                    }
                    else -> AudioPane(land)
                }
                if (!ime) Banner(on, view, lost, spk, mic) { sheet = it.name }
                Fn.entries.find { it.name == sheet && it in on }?.let { f -> FnSheet(f, onSettings = { onOpenFnSettings(f) }, onClose = { sheet = "" }) }
                if (sheet == PC_SHEET) PcSheet(
                    pc, link, hidden, onOpenPcs, onPreset = { sheet = ""; onPreset(it) }, onHideDock = { sheet = ""; mini = true },
                    onSettings = onOpenSettings, onClose = { sheet = "" },
                )
            }
            if (dock) Dock(
                land, fns, on, view, marks(cam, input, spk, mic), pcDot(link), stageBg, if (view == Fn.CAM) iconRot else 0f,
                tools = when (view) {
                    Fn.INPUT -> listOf(
                        DockTool("Клавиатура", R.drawable.ic_keyboard, enabled = inputReady) { sheet = ""; pad.keys = false; pad.toggleKeyboard?.invoke() },
                        DockTool("Клавиши, медиа, слайды", null, pad.keys, "Fn", enabled = inputReady) { sheet = ""; pad.keys = !pad.keys },
                    )
                    Fn.CAM -> listOfNotNull(
                        if (info.cams.size > 1) DockTool("Сменить камеру", R.drawable.ic_switch_cam) { Streamer.switchCamera() } else null,
                        DockTool("Погасить экран", R.drawable.ic_moon) { sheet = ""; dim = true },
                    )
                    else -> emptyList()
                },
                onPc = { pad.keys = false; sheet = if (sheet == PC_SHEET) "" else PC_SHEET }, onTap = tap, onHide = { sheet = ""; pad.keys = false; mini = true },
            )
            if (mini && !ime) DockHandle(fns, on) { mini = false }
        }
        if (dim) DimScreen(activity) { dim = false }
    }
}

/** Цвет черты под включёнными функциями. */
private fun marks(cam: CamRemote.State, input: MouseRemote.State, spk: UiState, mic: UiState): Map<Fn, Color> {
    fun audio(u: UiState) = when { u.status != Status.STREAMING -> Ar.Yellow; u.muted -> Color(0xFF85868F); else -> Ar.RedHi }
    return mapOf(
        Fn.SPK to audio(spk), Fn.MIC to audio(mic),
        Fn.CAM to if (cam is CamRemote.State.Connected) Ar.RedHi else Ar.Yellow,
        Fn.INPUT to if (input is MouseRemote.State.Connected) Ar.RedHi else Ar.Yellow,
    )
}

/** Сообщение поверх рабочей области: обрыв связи, ошибка звука или предупреждение об эхе — по одному, по важности. */
@Composable
private fun BoxScope.Banner(on: Set<Fn>, view: Fn?, lost: Boolean, spk: UiState, mic: UiState, onOpen: (Fn) -> Unit) {
    var echoSeen by remember { mutableStateOf(Omni.echoSeen) }
    // на экране звука ошибка и так видна в карточке
    val bad = if (view == null) null else Fn.SPK.takeIf { it in on && spk.status == Status.ERROR } ?: Fn.MIC.takeIf { it in on && mic.status == Status.ERROR }
    val frame = Modifier.align(Alignment.TopCenter).padding(horizontal = 12.dp, vertical = 8.dp).widthIn(max = 520.dp).fillMaxWidth()
        .clip(RoundedCornerShape(14.dp)).background(Color(0xFF3A3214))
    val ink = Color(0xFFF7DC84)
    when {
        lost -> Row(frame.padding(horizontal = 14.dp, vertical = 11.dp), verticalAlignment = Alignment.CenterVertically) {
            Box(Modifier.size(9.dp).clip(CircleShape).background(Ar.Yellow))
            Text("Связь пропала, подключаемся снова…", color = ink, fontSize = 13.5.sp, modifier = Modifier.padding(start = 10.dp))
        }
        bad != null -> Text(
            "${bad.title}: " + audioText(if (bad == Fn.SPK) spk else mic, bad == Fn.MIC).first, color = ink, fontSize = 13.5.sp, lineHeight = 18.sp,
            modifier = frame.clickable { onOpen(bad) }.padding(horizontal = 14.dp, vertical = 11.dp),
        )
        Fn.SPK in on && Fn.MIC in on && !echoSeen -> Row(frame.padding(start = 14.dp, end = 4.dp), verticalAlignment = Alignment.CenterVertically) {
            Text(
                "Динамик и микрофон вместе: может быть эхо, лучше в наушниках", color = ink, fontSize = 13.sp, lineHeight = 17.sp,
                modifier = Modifier.weight(1f).padding(vertical = 8.dp),
            )
            Box(Modifier.heightIn(min = 44.dp).clip(RoundedCornerShape(11.dp)).clickable { echoSeen = true; Omni.echoSeen = true }.padding(horizontal = 12.dp), contentAlignment = Alignment.Center) {
                Text("Понятно", color = Color(0xFFFFF0BD), fontSize = 13.sp, fontWeight = FontWeight.SemiBold)
            }
        }
    }
}

/** Прячет строку состояния и кнопки навигации, пока панель спрятана или телефон лежит набок. */
@Composable
private fun Immersive(activity: Activity) = DisposableEffect(Unit) {
    val c = WindowCompat.getInsetsController(activity.window, activity.window.decorView)
    c.systemBarsBehavior = WindowInsetsControllerCompat.BEHAVIOR_SHOW_TRANSIENT_BARS_BY_SWIPE
    c.hide(WindowInsetsCompat.Type.systemBars())
    onDispose { c.show(WindowInsetsCompat.Type.systemBars()) }
}

/** «Тёмный экран»: минимальная яркость и чёрный экран, камера продолжает работать. */
@Composable
private fun DimScreen(activity: Activity, onClose: () -> Unit) {
    DisposableEffect(Unit) {
        fun brightness(v: Float) { activity.window.attributes = activity.window.attributes.apply { screenBrightness = v } }
        brightness(0.01f)
        onDispose { brightness(WindowManager.LayoutParams.BRIGHTNESS_OVERRIDE_NONE) }
    }
    Box(Modifier.fillMaxSize().background(Color.Black).clickable(interactionSource = null, indication = null, onClick = onClose), contentAlignment = Alignment.Center) {
        Text("Камера работает.\nКоснитесь экрана, чтобы вернуть изображение.", color = Color(0xFF3A3A40), textAlign = TextAlign.Center, fontSize = 13.sp)
    }
}

/**
 * Камера работает, пока OmniTether на экране, — даже если развёрнут тачпад или открыты настройки. Здесь же положение
 * телефона от датчика: по нему компьютер поворачивает видео, а панель — значки ([iconRot]).
 */
@Composable
fun CameraKeeper() {
    val on by Omni.on.collectAsState()
    val cam by CamRemote.state.collectAsState()
    if (Fn.CAM in on && ready(cam)) KeepCamera { iconRot = it }
}

/** Канал камеры открыт или только что оборвался и восстанавливается. */
private fun ready(cam: CamRemote.State) = cam is CamRemote.State.Connected || (cam is CamRemote.State.Connecting && cam.attempt > 0)

/** На сколько повернуть значки панели, если экран не повернулся сам. */
private var iconRot by mutableFloatStateOf(0f)

@Composable
private fun KeepCamera(onIconRot: (Float) -> Unit) {
    val ctx = LocalContext.current
    val lifecycle = LocalLifecycleOwner.current.lifecycle
    val display = rememberDisplayRotation()
    var device by remember { mutableStateOf(-1) } // -1 — датчик ещё не знает, например телефон лежит на столе
    LaunchedEffect(device, display) {
        if (device < 0) { onIconRot(0f); return@LaunchedEffect }
        // 90° датчика — телефон повёрнут по часовой: значки крутим против часовой, если этого уже не сделал экран
        val d = (device - (360 - display * 90) % 360 + 360) % 360
        onIconRot(-(if (d > 180) d - 360 else d).toFloat())
    }
    DisposableEffect(lifecycle) {
        fun granted() = ctx.checkSelfPermission(Manifest.permission.CAMERA) == PackageManager.PERMISSION_GRANTED
        var last = -1
        var had = granted()
        val sensor = object : OrientationEventListener(ctx) {
            override fun onOrientationChanged(o: Int) {
                if (o == ORIENTATION_UNKNOWN) return
                // с запасом в 20°, чтобы не дёргалось на границе
                if (last >= 0 && abs(((o - last + 540) % 360) - 180) < 45 + 20) return
                last = ((o + 45) / 90 % 4) * 90
                Streamer.setDeviceOrientation(last)
                device = last
            }
        }
        val obs = LifecycleEventObserver { _, e ->
            when (e) {
                Lifecycle.Event.ON_START -> { if (sensor.canDetectOrientation()) sensor.enable(); Streamer.start() } // без доступа сообщит компьютеру причину
                // доступ дали, пока экран был открыт
                Lifecycle.Event.ON_RESUME -> if (granted() && !had) { had = true; Streamer.start() }
                Lifecycle.Event.ON_STOP -> { sensor.disable(); Streamer.stop() }
                else -> {}
            }
        }
        lifecycle.addObserver(obs) // уже открытому экрану ON_START придёт сразу
        onDispose { lifecycle.removeObserver(obs); sensor.disable(); Streamer.stop() }
    }
}

// ───────────── подключение ─────────────

@Composable
private fun Centered(content: @Composable () -> Unit) =
    Box(Modifier.fillMaxSize().padding(16.dp), contentAlignment = Alignment.Center) { content() }

@Composable
private fun Connecting(text: String) {
    Column(Modifier.fillMaxSize(), horizontalAlignment = Alignment.CenterHorizontally, verticalArrangement = Arrangement.Center) {
        CircularProgressIndicator(color = Ar.Red, strokeWidth = 3.dp, modifier = Modifier.size(34.dp))
        Text(text, color = Ar.Dim, fontSize = 13.sp, textAlign = TextAlign.Center, modifier = Modifier.padding(top = 14.dp, start = 20.dp, end = 20.dp))
    }
}

/** Первое подключение: код сверки подтверждают и здесь, и на компьютере. */
@Composable
private fun CodeCard(st: OmniLink.State.Pending) {
    Column(Modifier.widthIn(max = 480.dp).verticalScroll(rememberScrollState())) {
        Column(Modifier.fillMaxWidth().clip(RoundedCornerShape(16.dp)).background(Ar.Card).border(1.dp, Ar.Line, RoundedCornerShape(16.dp)).padding(16.dp)) {
            Text("Код сверки", color = Ar.Dim, fontSize = 13.sp)
            Text(st.code, fontSize = 34.sp, fontWeight = FontWeight.Bold, letterSpacing = 2.sp)
            Text(
                when {
                    !st.phoneOk && st.pcOk -> "Компьютер разрешил подключение. Если на его экране был такой же код — нажмите «Код совпадает». Если другой — отмените."
                    !st.phoneOk -> "На экране ${st.pc.name} появилось окно с кодом. Если код такой же — нажмите «Код совпадает» здесь и «Разрешить» на компьютере. Если другой — отмените."
                    !st.pcOk -> "Теперь нажмите «Разрешить» в окне на компьютере."
                    else -> "Подключаемся…"
                },
                color = Ar.Dim, fontSize = 13.sp, lineHeight = 18.sp, modifier = Modifier.padding(top = 6.dp),
            )
            Row(Modifier.padding(top = 12.dp), horizontalArrangement = Arrangement.spacedBy(10.dp), verticalAlignment = Alignment.CenterVertically) {
                if (!st.phoneOk) Button(
                    onClick = { OmniLink.confirmCode() }, shape = RoundedCornerShape(12.dp),
                    colors = ButtonDefaults.buttonColors(containerColor = Ar.Red, contentColor = Color.White),
                ) { Text("Код совпадает") }
                else CircularProgressIndicator(Modifier.size(20.dp), color = Ar.Red, strokeWidth = 2.5.dp)
                TextButton(onClick = { Omni.cancelLink() }) { Text("Отмена", color = Ar.Dim) }
            }
            Text(
                "Это один раз: дальше телефон подключается сам, и все функции работают через одно сопряжение.",
                color = Ar.Dim, fontSize = 12.5.sp, lineHeight = 17.sp, modifier = Modifier.padding(top = 10.dp),
            )
        }
    }
}

@Composable
fun LinkFailCard(message: String, onOpenPcs: () -> Unit, action: String = "Повторить") {
    Column(Modifier.widthIn(max = 480.dp).fillMaxWidth().clip(RoundedCornerShape(16.dp)).background(Ar.RedSoft).border(1.dp, Ar.RedDeep, RoundedCornerShape(16.dp)).padding(16.dp)) {
        Text("Нет связи с компьютером", fontWeight = FontWeight.SemiBold, fontSize = 15.sp)
        Text(message, color = Color(0xFFD9D9DE), fontSize = 13.sp, lineHeight = 18.sp, modifier = Modifier.padding(top = 6.dp))
        Row(Modifier.padding(top = 12.dp), horizontalArrangement = Arrangement.spacedBy(10.dp)) {
            Button(
                onClick = { Omni.reconnect() }, shape = RoundedCornerShape(12.dp),
                colors = ButtonDefaults.buttonColors(containerColor = Ar.Red, contentColor = Color.White),
            ) { Text(action) }
            TextButton(onClick = onOpenPcs) { Text("Другой компьютер", color = Ar.Dim) }
        }
    }
}

@Composable
private fun FailCard(message: String, fn: Fn) {
    Column(Modifier.widthIn(max = 480.dp).fillMaxWidth().clip(RoundedCornerShape(16.dp)).background(Ar.RedSoft).border(1.dp, Ar.RedDeep, RoundedCornerShape(16.dp)).padding(16.dp)) {
        Text("${fn.title}: не подключено", fontWeight = FontWeight.SemiBold, fontSize = 15.sp)
        Text(message, color = Color(0xFFD9D9DE), fontSize = 13.sp, lineHeight = 18.sp, modifier = Modifier.padding(top = 6.dp))
        Row(Modifier.padding(top = 12.dp), horizontalArrangement = Arrangement.spacedBy(10.dp)) {
            Button(
                onClick = { Omni.retry(fn) }, shape = RoundedCornerShape(12.dp),
                colors = ButtonDefaults.buttonColors(containerColor = Ar.Red, contentColor = Color.White),
            ) { Text("Повторить") }
            TextButton(onClick = { Omni.set(fn, false) }) { Text("Выключить", color = Ar.Dim) }
        }
    }
}

@Composable
fun InfoCard(title: String, text: String) {
    Column(Modifier.fillMaxWidth().clip(RoundedCornerShape(16.dp)).background(Ar.Card).border(1.dp, Ar.Line, RoundedCornerShape(16.dp)).padding(16.dp)) {
        Text(title, fontSize = 15.sp, fontWeight = FontWeight.SemiBold)
        Text(text, color = Ar.Dim, fontSize = 13.sp, lineHeight = 19.sp, modifier = Modifier.padding(top = 6.dp))
    }
}
