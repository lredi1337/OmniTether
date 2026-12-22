package com.mousetether.app.ui

import androidx.compose.foundation.background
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
import androidx.compose.material3.Slider
import androidx.compose.material3.Switch
import androidx.compose.material3.Text
import androidx.compose.runtime.Composable
import androidx.compose.runtime.collectAsState
import com.mousetether.app.net.Remote
import com.mousetether.app.tapAction
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableFloatStateOf
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.text.input.KeyboardType
import androidx.compose.ui.unit.dp
import androidx.compose.ui.unit.sp
import com.mousetether.app.Settings
import kotlin.math.roundToInt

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
            var tapClick by remember { mutableStateOf(settings.tapToClick) }
            var tapTwo by remember { mutableStateOf(settings.tapTwo) }
            var tapThree by remember { mutableStateOf(settings.tapThree) }
            val connection by Remote.state.collectAsState()
            val pc = connection as? Remote.State.Connected
            val context = androidx.compose.ui.platform.LocalContext.current
            val profile = remember(pc?.pc?.id) {
                Settings(context).apply { activePc = pc?.pc?.id.orEmpty() }
            }
            androidx.compose.runtime.key(profile) {
                SectionLabel(if (pc == null) "Курсор · по умолчанию" else "Курсор · " + pc.pc.name)
                ArCard {
                    SliderRow("Скорость", profile.sensitivity, 0.3f..3f, { "×" + "%.1f".format(it) }) { profile.sensitivity = it }
                    SliderRow("Ускорение", profile.acceleration, 0f..1f, { if (it < 0.05f) "нет" else "${(it * 100).roundToInt()}%" }) { profile.acceleration = it }
                    SwitchRow("Касание — клик", "Иначе клик только при удержании", tapClick) { tapClick = it; settings.tapToClick = it }
                }
                SectionLabel("Прокрутка")
                ArCard {
                    SliderRow("Скорость прокрутки", profile.scrollSpeed, 0.3f..3f, { "×" + "%.1f".format(it) }) { profile.scrollSpeed = it }
                    SwitchRow("Естественная прокрутка", "Пальцы двигают страницу, как на телефоне и тачпаде", settings.naturalScroll) { settings.naturalScroll = it }
                }
            }
            SectionLabel("Управление")
            ArCard {
                TapChoice("Касание двумя пальцами", tapTwo) { tapTwo = it; settings.tapTwo = it }
                TapChoice("Касание тремя пальцами", tapThree) { tapThree = it; settings.tapThree = it }
                SwitchRow("Слайды", "Три пальца по горизонтали переключают слайды вместо окон", settings.slidesSwipe) { settings.slidesSwipe = it }
                var keys by remember { mutableStateOf(settings.shortcuts) }
                OutlinedTextField(keys, {
                    keys = it.uppercase().filter { c -> c in 'A'..'Z' || c == ' ' }.take(24)
                    settings.shortcuts = keys
                }, label = { Text("Сочетания Ctrl на панели Fn") },
                    supportingText = { Text("Латинские буквы в нужном порядке, например C V Z A") },
                    singleLine = true, modifier = Modifier.fillMaxWidth())
            }
            SectionLabel("Прочее")
            ArCard {
                SwitchRow("Вибрация", "Отклик на клики и перетаскивание", settings.haptics) { settings.haptics = it }
                SliderRow("Сила отклика", settings.strength, 0f..1f, { if (it < .05f) "системная" else "${(it*100).roundToInt()}%" }) { settings.strength = it }
                SwitchRow("Кнопки громкости → ПК", "Кнопки громкости телефона меняют громкость компьютера", settings.volumeKeys) { settings.volumeKeys = it }
                SwitchRow("Не гасить экран", "Пока открыт тачпад", settings.keepScreenOn) { settings.keepScreenOn = it }
            }
            SectionLabel("Жесты")
            ArCard {
                listOf(
                    "1 палец" to (if (tapClick) "курсор; касание — левый клик" else "курсор"),
                    "Удержать и вести" to "перетаскивание, выделение текста",
                    "2 пальца" to ("прокрутка с инерцией" + (tapAction(tapTwo, tapClick)?.let { "; касание — $it" } ?: "")),
                    "3 пальца" to ("влево/вправо — окна или слайды; вверх — все окна; вниз — рабочий стол" +
                        (tapAction(tapThree, tapClick)?.let { "; касание — $it" } ?: "")),
                    "Ctrl, Alt, Shift, Win" to "касание — для одной клавиши; удержание — зажать, пока не коснётесь снова",
                ).forEach { (k, v) ->
                    Text(k, fontWeight = FontWeight.SemiBold, modifier = Modifier.padding(top = 6.dp))
                    Text(v, color = Ar.Dim, fontSize = 13.sp, lineHeight = 18.sp)
                }
            }
        }
    }
}

@Composable
private fun SliderRow(title: String, initial: Float, range: ClosedFloatingPointRange<Float>, label: (Float) -> String, onChange: (Float) -> Unit) {
    var v by remember { mutableFloatStateOf(initial) }
    Row(Modifier.fillMaxWidth().padding(top = 4.dp)) {
        Text(title, Modifier.weight(1f))
        Text(label(v), color = Ar.Dim)
    }
    Slider(v, { v = it; onChange(it) }, valueRange = range, colors = arSliderColors())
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

@Composable
private fun TapChoice(title: String, initial: String, save: (String) -> Unit) {
    val options = linkedMapOf("left" to "Левый клик", "right" to "Правый клик", "middle" to "Средний клик", "off" to "Выключено")
    var selected by remember { mutableStateOf(initial) }
    Row(verticalAlignment = Alignment.CenterVertically) {
        Text(title, Modifier.weight(1f))
        androidx.compose.material3.TextButton(onClick = {
            val keys = options.keys.toList()
            selected = keys[(keys.indexOf(selected) + 1) % keys.size]
            save(selected)
        }) { Text(options[selected].orEmpty()) }
    }
}
