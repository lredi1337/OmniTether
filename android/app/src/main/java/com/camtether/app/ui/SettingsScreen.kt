package com.camtether.app.ui

import androidx.compose.foundation.background
import androidx.compose.foundation.border
import androidx.compose.foundation.clickable
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.ui.draw.clip
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.text.style.TextAlign
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.Spacer
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.height
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.systemBarsPadding
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.text.KeyboardOptions
import androidx.compose.foundation.verticalScroll
import androidx.compose.material.icons.Icons
import androidx.compose.material.icons.automirrored.filled.ArrowBack
import androidx.compose.material3.Icon
import androidx.compose.material3.IconButton
import androidx.compose.material3.OutlinedTextField
import androidx.compose.material3.Switch
import androidx.compose.material3.Text
import androidx.compose.runtime.Composable
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.text.input.KeyboardType
import androidx.compose.ui.unit.dp
import androidx.compose.ui.unit.sp
import com.camtether.app.Settings

@Composable
fun SettingsScreen(settings: Settings, onBack: () -> Unit) {
    Column(Modifier.fillMaxSize().background(Ar.Bg).systemBarsPadding()) {
        Row(Modifier.fillMaxWidth().padding(8.dp), verticalAlignment = Alignment.CenterVertically) {
            IconButton(onClick = onBack) { Icon(Icons.AutoMirrored.Filled.ArrowBack, "Назад") }
            Text("Настройки", fontSize = 22.sp, fontWeight = FontWeight.Bold)
        }
        Column(
            Modifier.verticalScroll(rememberScrollState()).padding(horizontal = 18.dp).padding(bottom = 24.dp),
            verticalArrangement = Arrangement.spacedBy(14.dp),
        ) {
            SectionLabel("Видео")
            ArCard {
                Text("Разрешение")
                ChoiceRow(Settings.RESOLUTIONS, settings.resolution, { "${it}p" }) { settings.resolution = it }
                Text("Частота кадров", modifier = Modifier.padding(top = 10.dp))
                ChoiceRow(Settings.FPS, settings.fps, { "$it к/с" }) { settings.fps = it }
                Text("60 к/с умеют не все камеры — тогда будет 30.", color = Ar.Dim, fontSize = 12.5.sp, modifier = Modifier.padding(top = 4.dp))
                Text("Качество", modifier = Modifier.padding(top = 10.dp))
                ChoiceRow(listOf(0, 1, 2), settings.quality, { when (it) { 0 -> "Экономно"; 2 -> "Высокое"; else -> "Обычное" } }) { settings.quality = it }
                Text("Чем выше — тем чётче картинка, но нужен быстрый Wi-Fi. Если видео подтормаживает — снизьте разрешение или качество.",
                    color = Ar.Dim, fontSize = 12.5.sp, lineHeight = 17.sp, modifier = Modifier.padding(top = 6.dp))
                Spacer(Modifier.height(6.dp))
                SwitchRow("Стабилизация", "Убирает дрожь в руке, если камера это умеет. Немного обрезает кадр", settings.stabilization) { settings.stabilization = it }
            }
            SectionLabel("Как пользоваться")
            ArCard {
                listOf(
                    "На компьютере" to "в Zoom, Discord, OBS, Telegram или браузере выберите камеру «CamTether».",
                    "Поворот" to "картинка сама поворачивается вместе с телефоном. Для веб-камеры держите телефон горизонтально.",
                    "Зум" to "сведите или разведите два пальца на превью.",
                    "Тёмный экран" to "кнопка с луной гасит экран, камера продолжает работать. Коснитесь, чтобы вернуть.",
                    "Сворачивать нельзя" to "Android не даёт снимать камерой свёрнутому приложению — держите OmniTether открытым.",
                ).forEach { (k, v) ->
                    Text(k, fontWeight = FontWeight.SemiBold, modifier = Modifier.padding(top = 6.dp))
                    Text(v, color = Ar.Dim, fontSize = 13.sp, lineHeight = 18.sp)
                }
            }
        }
    }
}

@Composable
private fun <T> ChoiceRow(options: List<T>, initial: T, label: (T) -> String, onChange: (T) -> Unit) {
    var v by remember { mutableStateOf(initial) }
    Row(Modifier.fillMaxWidth().padding(top = 6.dp), horizontalArrangement = Arrangement.spacedBy(8.dp)) {
        options.forEach { o ->
            val sel = o == v
            Text(
                label(o), textAlign = TextAlign.Center, fontSize = 14.sp,
                fontWeight = if (sel) FontWeight.SemiBold else FontWeight.Normal,
                color = if (sel) Color.White else Ar.Text,
                modifier = Modifier.weight(1f).clip(RoundedCornerShape(10.dp))
                    .background(if (sel) Ar.Red else Ar.Card2)
                    .border(1.dp, if (sel) Ar.Red else Ar.Line, RoundedCornerShape(10.dp))
                    .clickable { v = o; onChange(o) }.padding(vertical = 10.dp),
            )
        }
    }
}

@Composable
private fun SwitchRow(title: String, sub: String, initial: Boolean, onChange: (Boolean) -> Unit) {
    var v by remember { mutableStateOf(initial) }
    Row(Modifier.fillMaxWidth().padding(vertical = 6.dp), verticalAlignment = Alignment.CenterVertically) {
        Column(Modifier.weight(1f).padding(end = 12.dp)) {
            Text(title)
            Text(sub, color = Ar.Dim, fontSize = 12.5.sp, lineHeight = 17.sp)
        }
        Switch(v, { v = it; onChange(it) }, colors = arSwitchColors())
    }
}
