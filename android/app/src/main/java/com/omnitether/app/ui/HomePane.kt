package com.omnitether.app.ui

import androidx.compose.foundation.BorderStroke
import androidx.compose.foundation.background
import androidx.compose.foundation.border
import androidx.compose.foundation.clickable
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.BoxWithConstraints
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.IntrinsicSize
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.Spacer
import androidx.compose.foundation.layout.fillMaxHeight
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.height
import androidx.compose.foundation.layout.heightIn
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.layout.width
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.shape.CircleShape
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.foundation.verticalScroll
import androidx.compose.material.icons.Icons
import androidx.compose.material.icons.filled.Settings
import androidx.compose.material3.Button
import androidx.compose.material3.ButtonDefaults
import androidx.compose.material3.Icon
import androidx.compose.material3.IconButton
import androidx.compose.material3.OutlinedButton
import androidx.compose.material3.Text
import androidx.compose.runtime.Composable
import androidx.compose.runtime.collectAsState
import androidx.compose.runtime.getValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.clip
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.res.painterResource
import androidx.compose.ui.text.SpanStyle
import androidx.compose.ui.text.buildAnnotatedString
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.ui.text.withStyle
import androidx.compose.ui.unit.Dp
import androidx.compose.ui.unit.dp
import androidx.compose.ui.unit.sp
import com.camtether.app.ui.Ar
import com.omnitether.app.Fn
import com.omnitether.app.Omni
import com.omnitether.app.PRESETS
import com.omnitether.app.Preset
import com.omnitether.app.link.OmniLink
import com.omnitether.app.link.Pc

/** Главный экран, пока ничего не включено: компьютер, крупные плитки функций и наборы. */
@Composable
fun HomePane(
    land: Boolean, pc: Pc?, link: OmniLink.State, hidden: Set<Fn>,
    onTap: (Fn) -> Unit, onPreset: (Preset) -> Unit, onPcs: () -> Unit, onSettings: () -> Unit,
) {
    val fns = Fn.entries.filter { it !in hidden }
    val presets = PRESETS.filter { p -> p.fns.none { it in hidden } }
    val top: @Composable () -> Unit = {
        Row(verticalAlignment = Alignment.CenterVertically) {
            Text(buildAnnotatedString {
                append("Omni")
                withStyle(SpanStyle(color = Ar.RedHi)) { append("Tether") }
            }, fontSize = 22.sp, fontWeight = FontWeight.Bold, modifier = Modifier.weight(1f).padding(start = 4.dp))
            IconButton(onClick = onSettings, modifier = Modifier.clip(CircleShape).background(Ar.Card)) {
                Icon(Icons.Filled.Settings, "Настройки", tint = Color(0xFFC9CAD1))
            }
        }
        PcCard(pc, link, onPcs)
        if (link is OmniLink.State.Failed) LinkFailCard(link.message, onPcs)
    }
    BoxWithConstraints(Modifier.fillMaxSize().padding(horizontal = 16.dp)) {
        val full = maxHeight
        when {
            land -> Row(Modifier.fillMaxSize().padding(vertical = 12.dp), horizontalArrangement = Arrangement.spacedBy(14.dp)) {
                Column(Modifier.width(300.dp).fillMaxHeight().verticalScroll(rememberScrollState()), verticalArrangement = Arrangement.spacedBy(12.dp)) {
                    top()
                    if (pc != null) Presets(presets, short = true, onPreset)
                }
                Column(Modifier.weight(1f).fillMaxHeight().verticalScroll(rememberScrollState()), verticalArrangement = Arrangement.spacedBy(10.dp)) {
                    if (pc == null) NoPc(onPcs)
                    else Tiles(fns, (full - 34.dp) / 2, onTap)
                }
            }
            else -> Column(Modifier.fillMaxSize().verticalScroll(rememberScrollState()).padding(top = 8.dp, bottom = 16.dp), verticalArrangement = Arrangement.spacedBy(14.dp)) {
                top()
                if (pc == null) NoPc(onPcs) else {
                    // плитки растягиваются на всё, что осталось от шапки и наборов
                    val rows = (presets.size + 1) / 2
                    val rest = full - 198.dp - 70.dp * rows
                    Column(verticalArrangement = Arrangement.spacedBy(10.dp)) {
                        Tiles(fns, ((rest - 10.dp) / 2).coerceIn(120.dp, 220.dp), onTap)
                    }
                    if (presets.isNotEmpty()) {
                        Text("Наборы в одно касание", fontSize = 13.sp, color = Ar.Dim, modifier = Modifier.padding(start = 4.dp))
                        Presets(presets, short = false, onPreset)
                    }
                }
            }
        }
    }
}

@Composable
private fun Tiles(fns: List<Fn>, minHeight: Dp, onTap: (Fn) -> Unit) {
    fns.chunked(2).forEach { row ->
        Row(Modifier.height(IntrinsicSize.Max), horizontalArrangement = Arrangement.spacedBy(10.dp)) {
            row.forEach { f ->
                Column(
                    Modifier.weight(1f).fillMaxHeight().heightIn(min = minHeight).clip(RoundedCornerShape(22.dp)).background(Ar.Card)
                        .border(1.dp, Ar.Line, RoundedCornerShape(22.dp)).clickable(onClickLabel = "Включить") { onTap(f) }.padding(16.dp),
                    verticalArrangement = Arrangement.SpaceBetween,
                ) {
                    Icon(painterResource(f.icon), null, tint = Ar.RedHi, modifier = Modifier.size(32.dp))
                    Column(Modifier.padding(top = 12.dp)) {
                        Text(f.title, fontSize = 16.sp, lineHeight = 19.sp, fontWeight = FontWeight.SemiBold)
                        Text(f.sub, fontSize = 12.5.sp, lineHeight = 16.sp, color = Color(0xFF9A9BA3), modifier = Modifier.padding(top = 4.dp))
                    }
                }
            }
        }
    }
}

@Composable
private fun Presets(list: List<Preset>, short: Boolean, onPreset: (Preset) -> Unit) {
    Column(verticalArrangement = Arrangement.spacedBy(8.dp)) {
        list.chunked(2).forEach { row ->
            Row(horizontalArrangement = Arrangement.spacedBy(8.dp)) {
                row.forEach { p ->
                    Column(
                        Modifier.weight(1f).heightIn(min = if (short) 50.dp else 62.dp).clip(RoundedCornerShape(16.dp))
                            .border(1.dp, Ar.Line, RoundedCornerShape(16.dp)).clickable { onPreset(p) }.padding(horizontal = 14.dp, vertical = 8.dp),
                        verticalArrangement = Arrangement.Center,
                    ) {
                        Text(p.name, fontSize = 14.sp, fontWeight = FontWeight.SemiBold)
                        if (!short) Text(p.desc, fontSize = 12.sp, color = Color(0xFF9A9BA3))
                    }
                }
                if (row.size == 1) Spacer(Modifier.weight(1f))
            }
        }
    }
}

@Composable
private fun NoPc(onPcs: () -> Unit) {
    InfoCard(
        "Подключите компьютер",
        "1. Установите OmniTether на компьютер и запустите.\n" +
            "2. Подключите телефон к той же сети Wi-Fi или к компьютеру кабелем.\n" +
            "3. На компьютере нажмите «QR-код для телефона» и наведите камеру телефона — или выберите компьютер в списке.",
    )
    Button(
        onClick = onPcs, shape = RoundedCornerShape(14.dp), modifier = Modifier.fillMaxWidth().height(50.dp),
        colors = ButtonDefaults.buttonColors(containerColor = Ar.Red, contentColor = Color.White),
    ) { Text("Найти компьютер", fontSize = 15.sp) }
    OutlinedButton(
        onClick = onPcs, shape = RoundedCornerShape(14.dp), modifier = Modifier.fillMaxWidth().height(50.dp),
        border = BorderStroke(1.dp, Color(0xFF3A3B42)), colors = ButtonDefaults.outlinedButtonColors(contentColor = Ar.Text),
    ) { Text("Подключить по кабелю", fontSize = 15.sp) }
}

/** Связь с компьютером: цвет точки. */
fun pcDot(link: OmniLink.State) = when (link) {
    is OmniLink.State.Connected -> Ar.Green
    is OmniLink.State.Connecting, is OmniLink.State.Pending -> Ar.Yellow
    is OmniLink.State.Failed -> Ar.Red
    is OmniLink.State.Idle -> Color(0xFF5A5B63)
}

/** Связь с компьютером словами. */
fun pcText(pc: Pc?, link: OmniLink.State, rtt: Int): String = when {
    pc == null -> "не выбран"
    link is OmniLink.State.Connected -> listOfNotNull(pc.via, rtt.takeIf { it >= 0 }?.let { "$it мс" }).joinToString(" · ")
    link is OmniLink.State.Connecting -> if (link.attempt == 0) "подключаемся…" else "не отвечает, пробуем снова…"
    link is OmniLink.State.Pending -> "подтвердите код"
    link is OmniLink.State.Failed -> "не подключён"
    !OmniLink.isPaired(pc) -> "новый · " + pc.via
    else -> pc.via
}

@Composable
private fun PcCard(pc: Pc?, link: OmniLink.State, onPcs: () -> Unit) {
    val rtt by OmniLink.rttMs.collectAsState()
    Row(
        Modifier.fillMaxWidth().heightIn(min = 52.dp).clip(RoundedCornerShape(16.dp)).background(Ar.Card)
            .border(1.dp, Ar.Line, RoundedCornerShape(16.dp)).clickable(onClick = onPcs).padding(horizontal = 14.dp, vertical = 9.dp),
        verticalAlignment = Alignment.CenterVertically,
    ) {
        Box(Modifier.size(9.dp).clip(CircleShape).background(pcDot(link)))
        Column(Modifier.weight(1f).padding(horizontal = 12.dp)) {
            Text(pc?.name ?: "Компьютер", fontSize = 15.sp, fontWeight = FontWeight.SemiBold, maxLines = 1, overflow = TextOverflow.Ellipsis)
            Text(pcText(pc, link, rtt), fontSize = 12.5.sp, color = Color(0xFF9A9BA3), maxLines = 1, overflow = TextOverflow.Ellipsis)
        }
        // нашли сами, но ещё не сопряжён: подключиться можно, не включая функцию
        if (pc != null && link is OmniLink.State.Idle && !OmniLink.isPaired(pc)) Box(
            Modifier.heightIn(min = 40.dp).clip(RoundedCornerShape(12.dp)).background(Ar.Red).clickable { Omni.reconnect() }.padding(horizontal = 14.dp),
            contentAlignment = Alignment.Center,
        ) { Text("Подключить", color = Color.White, fontSize = 13.sp) }
        else Text(if (pc == null) "Найти" else "Сменить", color = Color(0xFFC9CAD1), fontSize = 13.sp)
    }
}
