package com.omnitether.app.ui

import androidx.compose.foundation.background
import androidx.compose.foundation.border
import androidx.compose.foundation.clickable
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.Spacer
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.height
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.layout.systemBarsPadding
import androidx.compose.foundation.lazy.LazyColumn
import androidx.compose.foundation.lazy.items
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.foundation.text.KeyboardOptions
import androidx.compose.material.icons.Icons
import androidx.compose.material.icons.automirrored.filled.ArrowBack
import androidx.compose.material.icons.filled.Close
import androidx.compose.material3.AlertDialog
import androidx.compose.material3.Button
import androidx.compose.material3.ButtonDefaults
import androidx.compose.material3.CircularProgressIndicator
import androidx.compose.material3.Icon
import androidx.compose.material3.IconButton
import androidx.compose.material3.OutlinedTextField
import androidx.compose.material3.Text
import androidx.compose.material3.TextButton
import androidx.compose.runtime.Composable
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.runtime.collectAsState
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.saveable.rememberSaveable
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.clip
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.platform.LocalContext
import androidx.compose.ui.res.painterResource
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.text.input.KeyboardType
import androidx.compose.ui.unit.dp
import androidx.compose.ui.unit.sp
import com.camtether.app.ui.Ar
import com.omnitether.app.Omni
import com.omnitether.app.R
import com.omnitether.app.link.LocalNet
import com.omnitether.app.link.OmniLink
import com.omnitether.app.link.Pc
import com.omnitether.app.link.Tether
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.delay
import kotlinx.coroutines.withContext

/** Выбор компьютера: найденные в сети и сохранённые. */
@Composable
fun PcScreen(onBack: () -> Unit) {
    val current by Omni.pc.collectAsState()
    var found by remember { mutableStateOf<List<Pc>?>(null) }
    var saved by remember { mutableStateOf(Omni.saved) }
    var showAdd by remember { mutableStateOf(false) }
    var removing by remember { mutableStateOf<Pc?>(null) }
    val ctx = LocalContext.current
    var tether by remember { mutableStateOf<Tether.State?>(null) }
    var wantCable by rememberSaveable { mutableStateOf(false) } // нажали «Включить USB-модем»: компьютер на том конце выберем сами

    // ищем, пока экран открыт
    LaunchedEffect(Unit) {
        while (true) {
            tether = withContext(Dispatchers.IO) { Tether.state(ctx) }
            val list = Omni.scan()
            found = list
            val wired = list.filter { it.via == Tether.VIA }
            if (wantCable && wired.size == 1) {
                wantCable = false
                Omni.select(wired[0])
                onBack()
                return@LaunchedEffect
            }
            delay(if (wantCable) 1000 else 4000)
        }
    }

    val foundHosts = found.orEmpty().map { it.host }.toSet()
    val foundIds = found.orEmpty().map { it.id }.filter { it.isNotEmpty() }.toSet()
    val others = saved.filter { it.host !in foundHosts && it.id !in foundIds }

    Column(Modifier.fillMaxSize().background(Ar.Bg).systemBarsPadding()) {
        Row(Modifier.fillMaxWidth().padding(horizontal = 4.dp, vertical = 6.dp), verticalAlignment = Alignment.CenterVertically) {
            IconButton(onClick = onBack) { Icon(Icons.AutoMirrored.Filled.ArrowBack, "Назад") }
            Text("Компьютеры", fontSize = 20.sp, fontWeight = FontWeight.SemiBold, modifier = Modifier.weight(1f))
            TextButton(onClick = { showAdd = true }) { Text("Добавить", color = Ar.RedHi) }
        }
        LazyColumn(Modifier.fillMaxSize().padding(horizontal = 16.dp), verticalArrangement = Arrangement.spacedBy(10.dp)) {
            item {
                Row(verticalAlignment = Alignment.CenterVertically, modifier = Modifier.padding(top = 4.dp)) {
                    Text("В СЕТИ", fontSize = 12.sp, color = Ar.Dim, letterSpacing = 0.7.sp, modifier = Modifier.weight(1f))
                    CircularProgressIndicator(Modifier.size(14.dp), color = Ar.Dim, strokeWidth = 2.dp)
                }
            }
            if (found?.isEmpty() == true) item {
                InfoCard(
                    "Пока никого не нашли",
                    "Запустите OmniTether на компьютере. Телефон и компьютер должны быть в одной сети Wi-Fi " +
                        "или соединены кабелем. Быстрее всего — нажать на компьютере «QR-код для телефона» " +
                        "и навести на него камеру телефона.",
                )
            }
            items(found.orEmpty(), key = { "f" + it.host }) { p ->
                PcRow(p, selected = current?.host == p.host, onRemove = null) { Omni.select(p); onBack() }
            }
            val t = tether
            if (t != null && found.orEmpty().none { it.via == Tether.VIA }) item { CableCard(t) { wantCable = true; Tether.openSettings(ctx) } }
            if (others.isNotEmpty()) {
                item { Text("СОХРАНЁННЫЕ", fontSize = 12.sp, color = Ar.Dim, letterSpacing = 0.7.sp, modifier = Modifier.padding(top = 8.dp)) }
                items(others, key = { "s" + it.host }) { p ->
                    PcRow(p, selected = current?.host == p.host, onRemove = { removing = p }) { Omni.select(p); onBack() }
                }
            }
            item { Spacer(Modifier.height(16.dp)) }
        }
    }

    removing?.let { p ->
        AlertDialog(
            onDismissRequest = { removing = null },
            title = { Text("Забыть «${p.name}»?") },
            text = { Text("Чтобы подключиться к нему снова, придётся ещё раз сверить код или отсканировать QR-код.") },
            confirmButton = { TextButton(onClick = { removing = null; Omni.forget(p); saved = Omni.saved }) { Text("Забыть", color = Ar.RedHi) } },
            dismissButton = { TextButton(onClick = { removing = null }) { Text("Отмена") } },
        )
    }
    if (showAdd) AddPcDialog(onDismiss = { showAdd = false }) { host ->
        showAdd = false
        Omni.select(Pc(host, host, via = "вручную"))
        onBack()
    }
}

/** Подключение по кабелю через USB-модем. */
@Composable
private fun CableCard(state: Tether.State, onOpen: () -> Unit) {
    Column(Modifier.fillMaxWidth().clip(RoundedCornerShape(16.dp)).background(Ar.Card).border(1.dp, Ar.Line, RoundedCornerShape(16.dp)).padding(16.dp)) {
        Row(verticalAlignment = Alignment.CenterVertically) {
            Icon(painterResource(R.drawable.ic_cable), null, tint = Ar.RedHi, modifier = Modifier.size(22.dp))
            Text("По кабелю", fontSize = 15.sp, fontWeight = FontWeight.SemiBold, modifier = Modifier.padding(start = 10.dp))
        }
        Text(
            when (state) {
                Tether.State.NO_CABLE -> "Соедините телефон с компьютером кабелем, нажмите кнопку и включите «USB-модем». Режим разработчика не нужен."
                Tether.State.OFF -> "Кабель подключён. Нажмите кнопку, включите «USB-модем» и вернитесь сюда: компьютер найдётся сам."
                Tether.State.ON -> "USB-модем включён, ищем компьютер… Проверьте, что на нём запущен OmniTether. Если он не находится, нажмите в нём «Брандмауэр»."
            },
            color = Color(0xFFC9CAD1), fontSize = 13.sp, lineHeight = 19.sp, modifier = Modifier.padding(top = 8.dp),
        )
        Text(
            "Пока модем включён, компьютер может выходить в интернет через телефон. Если телефон не в Wi-Fi, это мобильный трафик.",
            color = Ar.Dim, fontSize = 12.5.sp, lineHeight = 17.sp, modifier = Modifier.padding(top = 8.dp),
        )
        Button(
            onClick = onOpen, shape = RoundedCornerShape(13.dp), modifier = Modifier.fillMaxWidth().padding(top = 12.dp).height(46.dp),
            colors = ButtonDefaults.buttonColors(containerColor = if (state == Tether.State.ON) Color(0xFF3A3B42) else Ar.Red, contentColor = Color.White),
        ) { Text(if (state == Tether.State.ON) "Настройки USB-модема" else "Включить USB-модем", fontSize = 14.sp) }
    }
}

@Composable
private fun PcRow(p: Pc, selected: Boolean, onRemove: (() -> Unit)?, onClick: () -> Unit) {
    Row(
        Modifier.fillMaxWidth().clip(RoundedCornerShape(14.dp)).background(if (selected) Ar.RedSoft else Ar.Card)
            .border(1.dp, if (selected) Ar.RedDeep else Ar.Line, RoundedCornerShape(14.dp)).clickable(onClick = onClick)
            .padding(start = 14.dp, end = 6.dp, top = 12.dp, bottom = 12.dp),
        verticalAlignment = Alignment.CenterVertically,
    ) {
        Icon(painterResource(if (p.via.startsWith("USB")) R.drawable.ic_cable else R.drawable.ic_pc), null, tint = Ar.Dim, modifier = Modifier.size(22.dp))
        Column(Modifier.weight(1f).padding(start = 12.dp)) {
            Text(p.name, fontSize = 15.sp, fontWeight = FontWeight.SemiBold, maxLines = 1)
            Text(
                listOfNotNull(p.via, p.host.takeIf { it != p.name }, if (OmniLink.isPaired(p)) "сопряжён" else "новый").joinToString(" · "),
                fontSize = 12.5.sp, color = Ar.Dim, maxLines = 2,
            )
        }
        if (onRemove != null) IconButton(onClick = onRemove) { Icon(Icons.Filled.Close, "Забыть", tint = Ar.Dim) }
        else Spacer(Modifier.size(12.dp))
    }
}

@Composable
private fun AddPcDialog(onDismiss: () -> Unit, onAdd: (String) -> Unit) {
    var host by remember { mutableStateOf("") }
    val ok = LocalNet.isLocalIpv4(host.trim())
    AlertDialog(
        onDismissRequest = onDismiss,
        title = { Text("Компьютер по адресу") },
        text = {
            Column {
                Text("IP-адрес компьютера в вашей сети — он показан в OmniTether на компьютере, слева вверху.", color = Ar.Dim, fontSize = 13.sp)
                Spacer(Modifier.height(10.dp))
                OutlinedTextField(
                    host, { host = it }, singleLine = true, placeholder = { Text("192.168.1.5") },
                    keyboardOptions = KeyboardOptions(keyboardType = KeyboardType.Uri),
                    isError = host.isNotBlank() && !ok,
                )
                if (host.isNotBlank() && !ok) Text("Нужен адрес в локальной сети, например 192.168.1.5", color = Color(0xFFF04B46), fontSize = 12.sp)
            }
        },
        confirmButton = { TextButton(onClick = { onAdd(host.trim()) }, enabled = ok) { Text("Добавить") } },
        dismissButton = { TextButton(onClick = onDismiss) { Text("Отмена") } },
    )
}
