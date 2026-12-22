package com.omnitether.app.ui

import androidx.compose.foundation.background
import androidx.compose.foundation.border
import androidx.compose.foundation.clickable
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.layout.systemBarsPadding
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.foundation.verticalScroll
import androidx.compose.material.icons.Icons
import androidx.compose.material.icons.automirrored.filled.ArrowBack
import androidx.compose.material.icons.automirrored.filled.KeyboardArrowRight
import androidx.compose.material3.Icon
import androidx.compose.material3.IconButton
import androidx.compose.material3.Switch
import androidx.compose.material3.Text
import androidx.compose.runtime.Composable
import androidx.compose.runtime.collectAsState
import androidx.compose.runtime.getValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.clip
import androidx.compose.ui.res.painterResource
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.unit.dp
import androidx.compose.ui.unit.sp
import com.camtether.app.ui.Ar
import com.camtether.app.ui.arSwitchColors
import com.omnitether.app.Fn
import com.omnitether.app.Omni
import com.omnitether.app.R

/** Настройки OmniTether: какие функции показывать и настройки каждой функции (как в прежних приложениях). */
@Composable
fun OmniSettingsScreen(version: String, onBack: () -> Unit, onOpen: (String) -> Unit) {
    val hidden by Omni.hidden.collectAsState()
    val allow by Omni.allowRemote.collectAsState()
    Column(Modifier.fillMaxSize().background(Ar.Bg).systemBarsPadding()) {
        Row(Modifier.fillMaxWidth().padding(horizontal = 4.dp, vertical = 6.dp), verticalAlignment = Alignment.CenterVertically) {
            IconButton(onClick = onBack) { Icon(Icons.AutoMirrored.Filled.ArrowBack, "Назад") }
            Text("Настройки", fontSize = 20.sp, fontWeight = FontWeight.SemiBold)
        }
        Column(
            Modifier.fillMaxSize().verticalScroll(rememberScrollState()).padding(horizontal = 16.dp),
            verticalArrangement = Arrangement.spacedBy(10.dp),
        ) {
            Text("ФУНКЦИИ", fontSize = 12.sp, color = Ar.Dim, letterSpacing = 0.7.sp, modifier = Modifier.padding(top = 4.dp))
            Column(Modifier.fillMaxWidth().clip(RoundedCornerShape(16.dp)).background(Ar.Card).border(1.dp, Ar.Line, RoundedCornerShape(16.dp)).padding(vertical = 6.dp)) {
                Text(
                    "Скрытая функция пропадает с главного экрана, из панели и из наборов. Нужна только камера — оставьте одну её.",
                    color = Ar.Dim, fontSize = 12.5.sp, lineHeight = 17.sp, modifier = Modifier.padding(horizontal = 16.dp, vertical = 8.dp),
                )
                Fn.entries.forEach { f ->
                    val shown = f !in hidden
                    val can = !shown || hidden.size < Fn.entries.size - 1 // хотя бы одна функция остаётся
                    Row(
                        Modifier.fillMaxWidth().clickable(enabled = can) { Omni.setHidden(f, shown) }
                            .padding(horizontal = 16.dp, vertical = 6.dp),
                        verticalAlignment = Alignment.CenterVertically,
                    ) {
                        Icon(painterResource(f.icon), null, tint = if (shown) Ar.RedHi else Ar.Dim, modifier = Modifier.size(20.dp))
                        Text(f.title, fontSize = 15.sp, modifier = Modifier.weight(1f).padding(start = 12.dp))
                        Switch(
                            checked = shown, colors = arSwitchColors(), enabled = can,
                            onCheckedChange = { Omni.setHidden(f, !it) },
                        )
                    }
                }
            }

            Text("КОМПЬЮТЕР", fontSize = 12.sp, color = Ar.Dim, letterSpacing = 0.7.sp, modifier = Modifier.padding(top = 8.dp))
            Row(
                Modifier.fillMaxWidth().clip(RoundedCornerShape(16.dp)).background(Ar.Card).border(1.dp, Ar.Line, RoundedCornerShape(16.dp))
                    .clickable { Omni.setAllowRemote(!allow) }.padding(horizontal = 16.dp, vertical = 12.dp),
                verticalAlignment = Alignment.CenterVertically,
            ) {
                Column(Modifier.weight(1f).padding(end = 12.dp)) {
                    Text("Компьютер может включать функции", fontSize = 15.sp)
                    Text(
                        "Кнопка «Включить» в OmniTether на ПК — только пока приложение открыто на экране телефона. Выключить компьютер может всегда.",
                        color = Ar.Dim, fontSize = 12.5.sp, lineHeight = 17.sp, modifier = Modifier.padding(top = 3.dp),
                    )
                }
                Switch(checked = allow, colors = arSwitchColors(), onCheckedChange = { Omni.setAllowRemote(it) })
            }

            Text("НАСТРОЙКИ ФУНКЦИЙ", fontSize = 12.sp, color = Ar.Dim, letterSpacing = 0.7.sp, modifier = Modifier.padding(top = 8.dp))
            NavRow(R.drawable.ic_speaker, "Звук", "Кодек, буфер, микрофон, подавление эха") { onOpen("sound") }
            NavRow(R.drawable.ic_videocam, "Камера", "Разрешение, частота кадров, качество") { onOpen("cam") }
            NavRow(R.drawable.ic_mouse, "Мышь и клавиатура", "Чувствительность, жесты, вибрация, кнопки громкости") { onOpen("mouse") }

            Text(
                "OmniTether $version · телефон ⇄ компьютер",
                color = Ar.Dim, fontSize = 12.sp, modifier = Modifier.padding(top = 12.dp, bottom = 20.dp),
            )
        }
    }
}

@Composable
private fun NavRow(icon: Int, title: String, sub: String, onClick: () -> Unit) {
    Row(
        Modifier.fillMaxWidth().clip(RoundedCornerShape(14.dp)).background(Ar.Card).border(1.dp, Ar.Line, RoundedCornerShape(14.dp))
            .clickable(onClick = onClick).padding(horizontal = 16.dp, vertical = 13.dp),
        verticalAlignment = Alignment.CenterVertically,
    ) {
        Icon(painterResource(icon), null, tint = Ar.RedHi, modifier = Modifier.size(22.dp))
        Column(Modifier.weight(1f).padding(start = 12.dp)) {
            Text(title, fontSize = 15.sp, fontWeight = FontWeight.SemiBold)
            Text(sub, fontSize = 12.5.sp, color = Ar.Dim)
        }
        Icon(Icons.AutoMirrored.Filled.KeyboardArrowRight, null, tint = Ar.Dim)
    }
}
