package com.soundtether.app.ui

import androidx.compose.foundation.background
import androidx.compose.foundation.border
import androidx.compose.foundation.clickable
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.height
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.ui.draw.clip
import androidx.compose.ui.graphics.Color
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.Spacer
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.navigationBarsPadding
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.statusBarsPadding
import androidx.compose.foundation.layout.width
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.text.KeyboardOptions
import androidx.compose.foundation.verticalScroll
import androidx.compose.material.icons.Icons
import androidx.compose.material.icons.automirrored.filled.ArrowBack
import androidx.compose.material3.Card
import androidx.compose.material3.CardDefaults
import androidx.compose.material3.FilterChip
import androidx.compose.material3.Icon
import androidx.compose.material3.IconButton
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.OutlinedTextField
import androidx.compose.material3.Slider
import androidx.compose.material3.Surface
import androidx.compose.material3.Switch
import androidx.compose.material3.Text
import androidx.compose.runtime.Composable
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableFloatStateOf
import androidx.compose.runtime.mutableIntStateOf
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.res.stringResource
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.text.input.KeyboardType
import androidx.compose.ui.unit.dp
import androidx.compose.ui.unit.sp
import com.omnitether.app.R
import com.soundtether.app.Settings
import kotlin.math.roundToInt

private val bitrates = listOf(64, 96, 128, 160, 192, 256, 320)

@Composable
fun SettingsScreen(s: Settings, onBack: () -> Unit) {
    Surface(Modifier.fillMaxSize(), color = Ar.Bg) {
        Column(
            Modifier.fillMaxSize().statusBarsPadding().navigationBarsPadding().verticalScroll(rememberScrollState())
                .padding(horizontal = 18.dp, vertical = 10.dp),
            verticalArrangement = Arrangement.spacedBy(12.dp),
        ) {
            Row(Modifier.padding(vertical = 6.dp), verticalAlignment = Alignment.CenterVertically) {
                Box(
                    Modifier.size(42.dp).clip(RoundedCornerShape(13.dp)).background(Ar.Card).border(1.dp, Ar.Line, RoundedCornerShape(13.dp))
                        .clickable(onClick = onBack),
                    contentAlignment = Alignment.Center,
                ) { Icon(Icons.AutoMirrored.Filled.ArrowBack, stringResource(R.string.back), tint = Ar.Text, modifier = Modifier.size(21.dp)) }
                Spacer(Modifier.width(14.dp))
                Text(stringResource(R.string.settings), fontSize = 22.sp, fontWeight = FontWeight.Bold)
            }
            Text(stringResource(R.string.settings_apply_hint), style = MaterialTheme.typography.bodySmall, modifier = Modifier.padding(horizontal = 4.dp))

            Section(stringResource(R.string.sec_quality)) {
                var codec by remember { mutableStateOf(s.codec) }
                Chips(stringResource(R.string.codec), listOf("opus" to "Opus", "pcm" to stringResource(R.string.codec_pcm)), codec) { codec = it; s.codec = it }
                if (codec == "opus") {
                    var br by remember { mutableIntStateOf(bitrates.indexOfFirst { it >= s.bitrateKbps }.coerceAtLeast(0)) }
                    Text(stringResource(R.string.bitrate) + ": ${bitrates[br]} " + stringResource(R.string.kbps))
                    Slider(value = br.toFloat(), onValueChange = { br = it.roundToInt(); s.bitrateKbps = bitrates[br] },
                        valueRange = 0f..(bitrates.size - 1).toFloat(), steps = bitrates.size - 2, colors = arSliderColors())
                }
                var frame by remember { mutableIntStateOf(s.frameMs) }
                Chips(stringResource(R.string.frame_size), listOf(5, 10, 20).map { it.toString() to "$it " + stringResource(R.string.unit_ms) }, frame.toString()) {
                    frame = it.toInt(); s.frameMs = frame
                }
                var transport by remember { mutableStateOf(s.transport) }
                Chips(stringResource(R.string.transport), listOf("auto" to stringResource(R.string.auto), "udp" to "UDP", "tcp" to "TCP"), transport) {
                    transport = it; s.transport = it
                }
                Hint(stringResource(R.string.transport_hint))
            }

            Section(stringResource(R.string.sec_speaker)) {
                var buf by remember { mutableFloatStateOf(s.bufferMs.toFloat()) }
                Text(stringResource(R.string.buffer) + ": ${buf.roundToInt()} " + stringResource(R.string.unit_ms))
                Slider(value = buf, onValueChange = { buf = it; s.bufferMs = (it / 10).roundToInt() * 10 }, valueRange = 20f..300f, colors = arSliderColors())
                Row {
                    Text(stringResource(R.string.buffer_min), style = MaterialTheme.typography.bodySmall, modifier = Modifier.weight(1f))
                    Text(stringResource(R.string.buffer_stable), style = MaterialTheme.typography.bodySmall)
                }
                var stereo by remember { mutableStateOf(s.speakerStereo) }
                SwitchRow(stringResource(R.string.stereo), stereo) { stereo = it; s.speakerStereo = it }
                var vol by remember { mutableFloatStateOf(s.volume) }
                Text(stringResource(R.string.volume) + ": ${(vol * 100).roundToInt()}%")
                Slider(value = vol, onValueChange = { vol = it; s.volume = it }, colors = arSliderColors())
                var noisy by remember { mutableStateOf(s.muteOnHeadphonesUnplug) }
                SwitchRow(stringResource(R.string.mute_on_unplug), noisy) { noisy = it; s.muteOnHeadphonesUnplug = it }
            }

            Section(stringResource(R.string.sec_mic)) {
                var src by remember { mutableStateOf(s.micSource) }
                Chips(stringResource(R.string.mic_source), listOf("mic" to "MIC", "voice" to "VOICE_COMM", "unprocessed" to "UNPROCESSED"), src) {
                    src = it; s.micSource = it
                }
                Hint(stringResource(R.string.mic_source_hint))
                var ns by remember { mutableStateOf(s.noiseSuppressor) }
                SwitchRow(stringResource(R.string.ns), ns) { ns = it; s.noiseSuppressor = it }
                var aec by remember { mutableStateOf(s.echoCanceler) }
                SwitchRow(stringResource(R.string.aec), aec) { aec = it; s.echoCanceler = it }
                var agc by remember { mutableStateOf(s.autoGain) }
                SwitchRow(stringResource(R.string.agc), agc) { agc = it; s.autoGain = it }
                var stereo by remember { mutableStateOf(s.micStereo) }
                SwitchRow(stringResource(R.string.stereo), stereo) { stereo = it; s.micStereo = it }
                var gain by remember { mutableFloatStateOf(s.micGainDb) }
                Text(stringResource(R.string.gain) + ": ${if (gain > 0) "+" else ""}${gain.roundToInt()} " + stringResource(R.string.unit_db))
                Slider(value = gain, onValueChange = { gain = it.roundToInt().toFloat(); s.micGainDb = gain }, valueRange = -20f..30f, colors = arSliderColors())
            }

            Section(stringResource(R.string.sec_connection)) {
                var rec by remember { mutableStateOf(s.autoReconnect) }
                SwitchRow(stringResource(R.string.auto_reconnect), rec) { rec = it; s.autoReconnect = it }
            }
            Spacer(Modifier.padding(8.dp))
        }
    }
}

@Composable
private fun Section(title: String, content: @Composable () -> Unit) {
    SectionLabel(title, Modifier.padding(top = 8.dp))
    ArCard {
        Column(verticalArrangement = Arrangement.spacedBy(8.dp)) { content() }
    }
}

/** Сегментный переключатель вариантов. */
@Composable
private fun Chips(label: String, options: List<Pair<String, String>>, selected: String, onSelect: (String) -> Unit) {
    Text(label, fontSize = 14.sp)
    Row(
        Modifier.fillMaxWidth().clip(RoundedCornerShape(14.dp)).background(Ar.Bg).border(1.dp, Ar.Line, RoundedCornerShape(14.dp)).padding(4.dp),
        horizontalArrangement = Arrangement.spacedBy(4.dp),
    ) {
        options.forEach { (key, text) ->
            val on = key == selected
            Box(
                Modifier.weight(1f).height(38.dp).clip(RoundedCornerShape(11.dp)).background(if (on) Ar.Red else Color.Transparent)
                    .clickable { onSelect(key) },
                contentAlignment = Alignment.Center,
            ) {
                Text(text, fontSize = 12.5.sp, fontWeight = if (on) FontWeight.Bold else FontWeight.Medium, color = if (on) Color.White else Ar.Dim, maxLines = 1)
            }
        }
    }
}

@Composable
private fun SwitchRow(text: String, checked: Boolean, onChange: (Boolean) -> Unit) {
    Row(Modifier.fillMaxWidth().clickable { onChange(!checked) }.padding(vertical = 2.dp), verticalAlignment = Alignment.CenterVertically) {
        Text(text, modifier = Modifier.weight(1f), fontSize = 14.sp)
        Spacer(Modifier.width(8.dp))
        Switch(checked = checked, onCheckedChange = onChange, colors = arSwitchColors())
    }
}

@Composable
private fun Hint(text: String) {
    Text(text, style = MaterialTheme.typography.bodySmall)
}
