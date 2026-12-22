package com.omnitether.app.ui

import androidx.compose.foundation.Canvas
import androidx.compose.foundation.background
import androidx.compose.foundation.border
import androidx.compose.foundation.clickable
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.BoxWithConstraints
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.height
import androidx.compose.foundation.layout.heightIn
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.foundation.verticalScroll
import androidx.compose.material3.Icon
import androidx.compose.material3.Text
import androidx.compose.runtime.Composable
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.runtime.collectAsState
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateListOf
import androidx.compose.runtime.remember
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.clip
import androidx.compose.ui.geometry.CornerRadius
import androidx.compose.ui.geometry.Offset
import androidx.compose.ui.geometry.Size
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.platform.LocalContext
import androidx.compose.ui.res.painterResource
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.text.style.TextAlign
import androidx.compose.ui.unit.coerceAtLeast
import androidx.compose.ui.unit.coerceIn
import androidx.compose.ui.unit.dp
import androidx.compose.ui.unit.sp
import com.camtether.app.ui.Ar
import com.omnitether.app.Fn
import com.omnitether.app.Omni
import com.soundtether.app.AppState
import com.soundtether.app.AudioService
import com.soundtether.app.Status
import com.soundtether.app.UiState
import kotlinx.coroutines.delay
import kotlinx.coroutines.flow.StateFlow

/** Состояние звука словами и цвет этих слов. */
fun audioText(u: UiState, mic: Boolean): Pair<String, Color> = when (u.status) {
    Status.IDLE -> "ждёт подключения" to Ar.Dim // видно, только пока функция включена
    Status.CONNECTING -> (u.message ?: "подключение…") to Ar.Yellow
    Status.RECONNECTING -> "переподключение…" to Ar.Yellow
    Status.STREAMING -> when {
        u.muted -> "без звука" to Ar.Dim
        u.ducked -> "приглушён: звонок или другой звук" to Ar.Yellow
        mic -> "передаёт" to Color(0xFF7FD08A)
        else -> "играет" to Color(0xFF7FD08A)
    }
    Status.ERROR -> (u.message ?: "ошибка") to Ar.RedHi
}

/** Звук на весь экран — когда камера и тачпад выключены. */
@Composable
fun AudioPane(land: Boolean) {
    val on by Omni.on.collectAsState()
    val cards = listOf(Fn.SPK, Fn.MIC).filter { it in on }
    BoxWithConstraints(Modifier.fillMaxSize().padding(horizontal = 12.dp, vertical = 8.dp)) {
        val full = maxHeight
        Column(Modifier.fillMaxSize().verticalScroll(rememberScrollState()), verticalArrangement = Arrangement.spacedBy(10.dp)) {
            if (land) Row(horizontalArrangement = Arrangement.spacedBy(10.dp)) {
                cards.forEach { AudioCard(it, Modifier.weight(1f).heightIn(min = full.coerceAtLeast(200.dp))) }
            } else {
                val h = (full - 40.dp) / cards.size.coerceAtLeast(1) - 10.dp
                cards.forEach { AudioCard(it, Modifier.fillMaxWidth().heightIn(min = h.coerceIn(230.dp, 380.dp))) }
                Text("Экран можно погасить, звук продолжит работать", color = Ar.Dim, fontSize = 13.sp, textAlign = TextAlign.Center, modifier = Modifier.fillMaxWidth())
            }
        }
    }
}

@Composable
private fun AudioCard(f: Fn, modifier: Modifier) {
    val ctx = LocalContext.current
    val mic = f == Fn.MIC
    val flow = if (mic) AppState.mic else AppState.speaker
    val u by flow.collectAsState()
    val (text, color) = audioText(u, mic)
    Column(modifier.clip(RoundedCornerShape(24.dp)).background(Ar.Card).padding(horizontal = 18.dp, vertical = 16.dp), verticalArrangement = Arrangement.SpaceBetween) {
        Row(verticalAlignment = Alignment.CenterVertically) {
            Icon(painterResource(f.icon), null, tint = Ar.RedHi, modifier = Modifier.size(26.dp))
            Text(f.title, fontSize = 19.sp, fontWeight = FontWeight.SemiBold, modifier = Modifier.padding(horizontal = 12.dp))
            Text(text, color = color, fontSize = 13.sp, lineHeight = 17.sp, textAlign = TextAlign.End, modifier = Modifier.weight(1f))
        }
        Wave(flow, Modifier.fillMaxWidth().padding(vertical = 12.dp).height(72.dp))
        Column {
            AudioSlider(mic)
            Row(verticalAlignment = Alignment.CenterVertically) {
                Text(
                    if (u.status != Status.STREAMING) "" else listOfNotNull(
                        u.rttMs.takeIf { it >= 0 }?.let { "Пинг $it мс" }, u.bufferMs.takeIf { it >= 0 }?.let { "буфер $it мс" }, "потери ${u.lost}",
                    ).joinToString(" · "),
                    fontSize = 12.sp, lineHeight = 16.sp, color = Ar.Dim, modifier = Modifier.weight(1f).padding(end = 10.dp),
                )
                val label = when { u.status == Status.ERROR -> "Повторить"; u.muted -> "Включить звук"; else -> "Без звука" }
                if (u.status != Status.IDLE) Box(
                    Modifier.heightIn(min = 44.dp).clip(RoundedCornerShape(13.dp)).background(Ar.Card2).border(1.dp, Ar.Line, RoundedCornerShape(13.dp))
                        .clickable { if (u.status == Status.ERROR) Omni.retry(f) else AudioService.send(ctx, if (mic) "mic" else "speaker", AudioService.ACTION_TOGGLE_MUTE) }
                        .padding(horizontal = 14.dp),
                    contentAlignment = Alignment.Center,
                ) { Text(label, fontSize = 13.sp) }
            }
        }
    }
}

/** Громкость за последние секунды: каждый столбик — один замер, новые справа. */
@Composable
private fun Wave(flow: StateFlow<UiState>, modifier: Modifier) {
    val n = 32
    val levels = remember(flow) { mutableStateListOf<Float>().apply { repeat(n) { add(0f) } } }
    LaunchedEffect(flow) {
        while (true) {
            val u = flow.value
            // −60 дБ … 0 дБ
            val v = if (u.status != Status.STREAMING || u.muted) 0f else ((u.levelDb + 60f) / 60f).coerceIn(0f, 1f)
            levels.removeAt(0); levels.add(v)
            delay(250) // с такой частотой сервис измеряет уровень
        }
    }
    Canvas(modifier) {
        val step = size.width / n
        val w = step * 0.6f
        levels.forEachIndexed { i, v ->
            val h = (size.height * v).coerceAtLeast(w)
            drawRoundRect(if (v > 0f) Ar.RedHi else Color(0xFF34353C), Offset(i * step + (step - w) / 2, (size.height - h) / 2), Size(w, h), CornerRadius(w / 2))
        }
    }
}
