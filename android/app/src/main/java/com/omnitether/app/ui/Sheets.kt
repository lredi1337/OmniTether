package com.omnitether.app.ui

import androidx.compose.foundation.background
import androidx.compose.foundation.border
import androidx.compose.foundation.clickable
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.Spacer
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.heightIn
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.layout.widthIn
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.foundation.verticalScroll
import androidx.compose.material3.Icon
import androidx.compose.material3.Slider
import androidx.compose.material3.Text
import androidx.compose.runtime.Composable
import androidx.compose.runtime.collectAsState
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableFloatStateOf
import androidx.compose.runtime.mutableIntStateOf
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.clip
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.platform.LocalContext
import androidx.compose.ui.res.painterResource
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.text.style.TextAlign
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.ui.unit.dp
import androidx.compose.ui.unit.sp
import com.camtether.app.cam.Streamer
import com.camtether.app.ui.Ar
import com.camtether.app.ui.arSliderColors
import com.omnitether.app.Fn
import com.omnitether.app.Omni
import com.omnitether.app.PRESETS
import com.omnitether.app.Preset
import com.omnitether.app.R
import com.omnitether.app.link.OmniLink
import com.omnitether.app.link.Pc
import com.soundtether.app.AppState
import com.soundtether.app.AudioService
import com.soundtether.app.Status
import java.util.Locale
import kotlin.math.roundToInt
import com.camtether.app.net.Remote as CamRemote
import com.mousetether.app.net.Remote as MouseRemote

private class Opt(val title: String, val active: Boolean = false, val onClick: () -> Unit)

/** Карточка поверх рабочей области: затемнение и блок у панели. Касание мимо закрывает. */
@Composable
private fun SheetFrame(onClose: () -> Unit, content: @Composable () -> Unit) {
    Box(
        Modifier.fillMaxSize().background(Color(0x73000000)).clickable(interactionSource = null, indication = null, onClickLabel = "Закрыть", onClick = onClose),
        contentAlignment = Alignment.BottomEnd,
    ) {
        Column(
            Modifier.padding(8.dp).widthIn(max = 380.dp).fillMaxWidth().clip(RoundedCornerShape(24.dp)).background(Ar.Card2)
                .clickable(interactionSource = null, indication = null) {} // касания внутри карточки её не закрывают
                .verticalScroll(rememberScrollState()).padding(16.dp),
            verticalArrangement = Arrangement.spacedBy(10.dp),
        ) { content() }
    }
}

@Composable
private fun SheetHead(icon: Int, title: String, sub: String, action: String, red: Boolean, onAction: () -> Unit) {
    Row(verticalAlignment = Alignment.CenterVertically) {
        Icon(painterResource(icon), null, tint = Ar.RedHi, modifier = Modifier.size(24.dp))
        Column(Modifier.weight(1f).padding(horizontal = 12.dp)) {
            Text(title, fontSize = 16.sp, fontWeight = FontWeight.SemiBold, maxLines = 1, overflow = TextOverflow.Ellipsis)
            Text(sub, fontSize = 12.5.sp, lineHeight = 16.sp, color = Color(0xFFA6A7AF), maxLines = 3, overflow = TextOverflow.Ellipsis)
        }
        Box(
            Modifier.heightIn(min = 44.dp).clip(RoundedCornerShape(14.dp)).background(if (red) Color(0xFFC62828) else Color(0xFF3A3B42))
                .clickable(onClick = onAction).padding(horizontal = 16.dp),
            contentAlignment = Alignment.Center,
        ) { Text(action, color = Color.White, fontSize = 14.sp, fontWeight = FontWeight.SemiBold, maxLines = 1) }
    }
}

@Composable
private fun Options(list: List<Opt>) {
    Column(verticalArrangement = Arrangement.spacedBy(8.dp)) {
        list.chunked(2).forEach { row ->
            Row(horizontalArrangement = Arrangement.spacedBy(8.dp)) {
                row.forEach { o ->
                    Box(
                        Modifier.weight(1f).heightIn(min = 46.dp).clip(RoundedCornerShape(13.dp)).background(if (o.active) Color(0xFF4A2023) else Color.Transparent)
                            .border(1.dp, if (o.active) Ar.Red else Color(0xFF3A3B42), RoundedCornerShape(13.dp)).clickable(onClick = o.onClick)
                            .padding(horizontal = 12.dp, vertical = 6.dp),
                        contentAlignment = Alignment.CenterStart,
                    ) { Text(o.title, fontSize = 13.sp, lineHeight = 16.sp) }
                }
                if (row.size == 1) Spacer(Modifier.weight(1f))
            }
        }
    }
}

/** Ползунок с подписью слева и значением справа. */
@Composable
fun LabeledSlider(label: String, value: Float, range: ClosedFloatingPointRange<Float>, text: String, onChange: (Float) -> Unit) {
    Row(verticalAlignment = Alignment.CenterVertically) {
        Text(label, fontSize = 13.sp, color = Color(0xFFC9CAD1))
        Slider(value, onChange, valueRange = range, colors = arSliderColors(), modifier = Modifier.weight(1f).padding(horizontal = 12.dp))
        Text(text, fontSize = 13.sp, color = Color(0xFFC9CAD1), textAlign = TextAlign.End, modifier = Modifier.widthIn(min = 44.dp))
    }
}

/** Громкость динамика или усиление микрофона; применяется на лету. */
@Composable
fun AudioSlider(mic: Boolean) {
    val v by (if (mic) Omni.sound.micGainFlow else Omni.sound.volumeFlow).collectAsState()
    if (mic) LabeledSlider("Усиление", v, -20f..30f, "${if (v.roundToInt() > 0) "+" else ""}${v.roundToInt()} дБ") { Omni.sound.micGainDb = it }
    else LabeledSlider("Громкость", v, 0f..1f, "${(v * 100).roundToInt()}%") { Omni.sound.volume = it }
}

/** Настройки одной функции и кнопка «Выключить». */
@Composable
fun FnSheet(f: Fn, onSettings: () -> Unit, onClose: () -> Unit) = SheetFrame(onClose) {
    val ctx = LocalContext.current
    val off = { onClose(); Omni.set(f, false) }
    val more = Opt("Все настройки") { onSettings() }
    when (f) {
        Fn.SPK, Fn.MIC -> {
            val mic = f == Fn.MIC
            val mode = if (mic) "mic" else "speaker"
            val u by (if (mic) AppState.mic else AppState.speaker).collectAsState()
            val stats = if (u.status == Status.STREAMING && u.bufferMs >= 0 && !mic) " · буфер ${u.bufferMs} мс" else ""
            SheetHead(f.icon, f.title, audioText(u, mic).first + stats, "Выключить", true, off)
            AudioSlider(mic)
            Options(listOfNotNull(
                if (u.status == Status.ERROR) Opt("Повторить") { Omni.retry(f) }
                else if (u.status == Status.IDLE) null // ещё не подключено — выключать нечего
                else Opt("Без звука", u.muted) { AudioService.send(ctx, mode, AudioService.ACTION_TOGGLE_MUTE) },
                more,
            ))
        }
        Fn.CAM -> {
            val info by Streamer.info.collectAsState()
            val st by CamRemote.state.collectAsState()
            val kbps by CamRemote.kbps.collectAsState()
            var res by remember { mutableIntStateOf(Omni.cam.resolution) }
            SheetHead(f.icon, f.title, when {
                info.running -> "в эфире · ${minOf(info.width, info.height)}p, ${info.fps} к/с" +
                    (if (kbps > 0) String.format(Locale.ROOT, ", %.1f Мбит/с", kbps / 1000f) else "") + (if (info.hot) " · перегрев" else "")
                info.standby -> "на паузе: камеру на ПК никто не открыл"
                st is CamRemote.State.Connected -> "запускается"
                else -> "подключается"
            }, "Выключить", true, off)
            fun quality(p: Int) = Opt("${p}p", res == p) { res = p; Omni.cam.resolution = p; Streamer.reconfigure() }
            Options(listOfNotNull(quality(720), quality(1080), if (info.hasTorch) Opt("Фонарик", info.torch) { Streamer.setTorch(!info.torch) } else null, more))
        }
        Fn.INPUT -> {
            val m = Omni.mouse
            val st by MouseRemote.state.collectAsState()
            var speed by remember { mutableFloatStateOf(m.sensitivity) }
            var natural by remember { mutableStateOf(m.naturalScroll) }
            var taps by remember { mutableStateOf(m.tapToClick) }
            SheetHead(f.icon, f.title, if (st is MouseRemote.State.Connected) "подключены" else "подключаются", "Выключить", true, off)
            LabeledSlider("Курсор", speed, 0.3f..3f, "${(speed * 100).roundToInt()}%") { speed = it; m.sensitivity = it }
            Options(listOf(
                Opt("Клик касанием", taps) { taps = !taps; m.tapToClick = taps },
                Opt("Естественная прокрутка", natural) { natural = !natural; m.naturalScroll = natural },
                more,
            ))
        }
    }
}

/** Компьютер: связь, смена, наборы. */
@Composable
fun PcSheet(pc: Pc?, link: OmniLink.State, hidden: Set<Fn>, onPcs: () -> Unit, onPreset: (Preset) -> Unit, onHideDock: () -> Unit, onSettings: () -> Unit, onClose: () -> Unit) =
    SheetFrame(onClose) {
        val rtt by OmniLink.rttMs.collectAsState()
        SheetHead(R.drawable.ic_pc, pc?.name ?: "Компьютер", pcText(pc, link, rtt), "Сменить", false, onPcs)
        Options(
            PRESETS.filter { p -> p.fns.none { it in hidden } }.map { p -> Opt(p.name) { onPreset(p) } } +
                listOf(Opt("Спрятать панель", onClick = onHideDock), Opt("Настройки", onClick = onSettings), Opt("Выключить всё") { onClose(); Omni.allOff() }),
        )
    }
