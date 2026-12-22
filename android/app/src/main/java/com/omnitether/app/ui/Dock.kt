package com.omnitether.app.ui

import androidx.compose.foundation.background
import androidx.compose.foundation.border
import androidx.compose.foundation.clickable
import androidx.compose.foundation.gestures.detectDragGestures
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.BoxScope
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.Spacer
import androidx.compose.foundation.layout.fillMaxHeight
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.height
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.layout.width
import androidx.compose.foundation.shape.CircleShape
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.material3.Icon
import androidx.compose.material3.Text
import androidx.compose.runtime.Composable
import androidx.compose.runtime.getValue
import androidx.compose.runtime.rememberUpdatedState
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.alpha
import androidx.compose.ui.draw.clip
import androidx.compose.ui.draw.rotate
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.input.pointer.pointerInput
import androidx.compose.ui.res.painterResource
import androidx.compose.ui.semantics.contentDescription
import androidx.compose.ui.semantics.semantics
import androidx.compose.ui.semantics.stateDescription
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.unit.dp
import androidx.compose.ui.unit.sp
import com.camtether.app.ui.Ar
import com.omnitether.app.Fn
import com.omnitether.app.R

/** Толщина панели: высота внизу экрана или ширина справа, когда телефон лежит набок. */
val DOCK_SIZE = 62.dp

/** Кнопка в правой части панели — своя у тачпада и у камеры. icon = null — вместо значка надпись. */
class DockTool(val title: String, val icon: Int?, val active: Boolean = false, val label: String = "", val enabled: Boolean = true, val onClick: () -> Unit)

/**
 * Единственная панель рабочего экрана: компьютер, функции и кнопки того, что сейчас на экране.
 * [marks] — цвет черты под включённой функцией: красная — работает, жёлтая — подключается или ошибка.
 */
@Composable
fun BoxScope.Dock(
    land: Boolean, fns: List<Fn>, on: Set<Fn>, front: Fn?, marks: Map<Fn, Color>, pcDot: Color, bg: Color, iconRot: Float,
    tools: List<DockTool>, onPc: () -> Unit, onTap: (Fn) -> Unit, onHide: () -> Unit,
) {
    val hide by rememberUpdatedState(onHide)
    // смахнуть к краю экрана — спрятать
    val swipe = Modifier.pointerInput(land) {
        var sum = 0f
        detectDragGestures(onDragStart = { sum = 0f }, onDragEnd = { if (sum > 24.dp.toPx()) hide() }) { _, d -> sum += if (land) d.x else d.y }
    }
    val pc: @Composable () -> Unit = {
        Box(
            Modifier.size(44.dp).clip(RoundedCornerShape(14.dp)).clickable(onClickLabel = "Компьютер и наборы", onClick = onPc)
                .semantics { contentDescription = "Компьютер" },
            contentAlignment = Alignment.Center,
        ) {
            Icon(painterResource(R.drawable.ic_pc), null, tint = Color(0xFFC9CAD1), modifier = Modifier.size(22.dp).rotate(iconRot))
            Box(Modifier.align(Alignment.TopEnd).padding(top = 8.dp, end = 6.dp).size(11.dp).clip(CircleShape).background(pcDot).border(2.dp, bg, CircleShape))
        }
    }
    val group = Modifier.clip(RoundedCornerShape(19.dp)).background(Color(0xFF1B1C20)).padding(3.dp)
    if (land) Column(
        swipe.align(Alignment.CenterEnd).fillMaxHeight().width(DOCK_SIZE).padding(vertical = 6.dp),
        horizontalAlignment = Alignment.CenterHorizontally, verticalArrangement = Arrangement.SpaceBetween,
    ) {
        pc()
        Column(group.weight(1f, fill = false), verticalArrangement = Arrangement.spacedBy(2.dp)) {
            fns.forEach { FnKey(it, it in on, it == front, marks[it], iconRot, Modifier.weight(1f, fill = false).height(44.dp).width(46.dp)) { onTap(it) } }
        }
        Column { tools.forEach { ToolKey(it, iconRot) }; repeat(2 - tools.size) { Spacer(Modifier.size(44.dp)) } }
    } else Row(
        swipe.align(Alignment.BottomCenter).fillMaxWidth().height(DOCK_SIZE).padding(horizontal = 8.dp),
        verticalAlignment = Alignment.CenterVertically, horizontalArrangement = Arrangement.SpaceBetween,
    ) {
        pc()
        Row(group.weight(1f, fill = false), horizontalArrangement = Arrangement.spacedBy(2.dp)) {
            fns.forEach { FnKey(it, it in on, it == front, marks[it], iconRot, Modifier.weight(1f, fill = false).width(46.dp).height(44.dp)) { onTap(it) } }
        }
        Row { tools.forEach { ToolKey(it, iconRot) }; repeat(2 - tools.size) { Spacer(Modifier.size(44.dp)) } }
    }
}

@Composable
private fun FnKey(f: Fn, on: Boolean, front: Boolean, mark: Color?, rot: Float, modifier: Modifier, onClick: () -> Unit) {
    Box(
        modifier.clip(RoundedCornerShape(16.dp)).background(if (front) Color(0xFFC62828) else Color.Transparent)
            .clickable(onClickLabel = when { !on -> "Включить"; front || f.background -> "Настройки и выключение"; else -> "Показать" }, onClick = onClick)
            .semantics { contentDescription = f.title; stateDescription = if (on) "включено" else "выключено" },
        contentAlignment = Alignment.Center,
    ) {
        Icon(
            painterResource(f.icon), null, modifier = Modifier.size(23.dp).rotate(rot),
            tint = when { front -> Color.White; on -> Color(0xFFFF8A84); else -> Color(0xFF85868F) },
        )
        // на красной кнопке черту видно только, когда что-то не так
        if (on && mark != null && (!front || mark == Ar.Yellow))
            Box(Modifier.align(Alignment.BottomCenter).padding(bottom = 4.dp).size(12.dp, 3.dp).clip(CircleShape).background(mark))
    }
}

@Composable
private fun ToolKey(t: DockTool, rot: Float) {
    Box(
        Modifier.size(44.dp).clip(RoundedCornerShape(14.dp)).background(if (t.active) Color(0xFF3A3B42) else Color.Transparent)
            .alpha(if (t.enabled) 1f else 0.35f).clickable(enabled = t.enabled, onClick = t.onClick).semantics { contentDescription = t.title },
        contentAlignment = Alignment.Center,
    ) {
        if (t.icon != null) Icon(painterResource(t.icon), null, tint = Ar.Text, modifier = Modifier.size(22.dp).rotate(rot))
        else Text(t.label, color = Ar.Text, fontSize = 16.sp, fontWeight = FontWeight.SemiBold, maxLines = 1)
    }
}

/** Спрятанная панель: метка с точками (красная — функция включена). Касание возвращает панель. */
@Composable
fun BoxScope.DockHandle(fns: List<Fn>, on: Set<Fn>, onShow: () -> Unit) {
    Box(
        Modifier.align(Alignment.BottomCenter).size(120.dp, 44.dp).clickable(
            interactionSource = null, indication = null, onClickLabel = "Показать панель", onClick = onShow,
        ).semantics { contentDescription = "Панель" },
        contentAlignment = Alignment.Center,
    ) {
        Row(
            Modifier.clip(RoundedCornerShape(12.dp)).background(Color(0xEB202126)).padding(horizontal = 14.dp, vertical = 7.dp),
            horizontalArrangement = Arrangement.spacedBy(6.dp),
        ) {
            fns.forEach { Box(Modifier.size(7.dp).clip(CircleShape).background(if (it in on) Ar.RedHi else Color(0xFF5B5C64))) }
        }
    }
}
