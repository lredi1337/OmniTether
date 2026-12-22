package com.soundtether.app.ui

import androidx.compose.foundation.Canvas
import androidx.compose.foundation.background
import androidx.compose.foundation.border
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.ColumnScope
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.height
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.material3.Icon
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.SliderDefaults
import androidx.compose.material3.SwitchDefaults
import androidx.compose.material3.Text
import androidx.compose.material3.Typography
import androidx.compose.material3.darkColorScheme
import androidx.compose.runtime.Composable
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.clip
import androidx.compose.ui.geometry.CornerRadius
import androidx.compose.ui.geometry.Offset
import androidx.compose.ui.geometry.Size
import androidx.compose.ui.graphics.Brush
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.res.painterResource
import androidx.compose.ui.text.TextStyle
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.unit.Dp
import androidx.compose.ui.unit.dp
import androidx.compose.ui.unit.sp

// Палитра общая с программой для ПК
object Ar {
    val Bg = Color(0xFF0E0F11)
    val Card = Color(0xFF17181C)
    val Card2 = Color(0xFF202126)
    val Line = Color(0xFF2A2B31)
    val Text = Color(0xFFECECEF)
    val Dim = Color(0xFF8E8F98)
    val Red = Color(0xFFE53935)
    val RedHi = Color(0xFFF04B46)
    val RedDeep = Color(0xFF8E1B1B)
    val Green = Color(0xFF2ECC71)
    val Yellow = Color(0xFFF1C40F)
    val Blue = Color(0xFF4DA3FF)
}

val Red = Ar.Red

private val DarkColors = darkColorScheme(
    primary = Ar.Red,
    onPrimary = Color.White,
    primaryContainer = Ar.RedDeep,
    onPrimaryContainer = Color.White,
    secondary = Ar.RedHi,
    secondaryContainer = Color(0xFF3A1A1C),
    onSecondaryContainer = Ar.Text,
    background = Ar.Bg,
    onBackground = Ar.Text,
    surface = Ar.Card,
    onSurface = Ar.Text,
    surfaceVariant = Ar.Card2,
    onSurfaceVariant = Ar.Dim,
    surfaceContainerHigh = Ar.Card2,
    surfaceContainerHighest = Ar.Card2,
    outline = Ar.Line,
    outlineVariant = Ar.Line,
)

private val Type = Typography().let { t ->
    t.copy(
        headlineSmall = t.headlineSmall.copy(fontWeight = FontWeight.Bold, letterSpacing = (-0.3).sp),
        titleMedium = t.titleMedium.copy(fontWeight = FontWeight.SemiBold),
        bodySmall = t.bodySmall.copy(color = Ar.Dim, lineHeight = 17.sp),
    )
}

@Composable
fun SoundTetherTheme(content: @Composable () -> Unit) {
    MaterialTheme(colorScheme = DarkColors, typography = Type, content = content)
}

@Composable
fun arSwitchColors() = SwitchDefaults.colors(
    checkedThumbColor = Color.White, checkedTrackColor = Ar.Red, checkedBorderColor = Ar.Red,
    uncheckedThumbColor = Color(0xFFB9BAC2), uncheckedTrackColor = Ar.Card2, uncheckedBorderColor = Ar.Line,
)

@Composable
fun arSliderColors() = SliderDefaults.colors(
    thumbColor = Color.White, activeTrackColor = Ar.Red, inactiveTrackColor = Ar.Line,
    activeTickColor = Color.Transparent, inactiveTickColor = Color.Transparent,
)

/** Карточка в стиле приложения. */
@Composable
fun ArCard(
    modifier: Modifier = Modifier,
    color: Color = Ar.Card,
    border: Color = Ar.Line,
    padding: Dp = 18.dp,
    content: @Composable ColumnScope.() -> Unit,
) {
    Column(
        modifier
            .fillMaxWidth()
            .clip(RoundedCornerShape(18.dp))
            .background(color)
            .border(1.dp, border, RoundedCornerShape(18.dp))
            .padding(padding),
        content = content,
    )
}

/** Подпись раздела: мелкие заглавные буквы. */
@Composable
fun SectionLabel(text: String, modifier: Modifier = Modifier) {
    Text(
        text.uppercase(), modifier = modifier.padding(start = 4.dp),
        style = TextStyle(fontSize = 11.5.sp, fontWeight = FontWeight.SemiBold, letterSpacing = 1.2.sp, color = Ar.Dim),
    )
}

/** Иконка на цветной подложке со скруглёнными углами. */
@Composable
fun IconBadge(icon: Int, tint: Color, size: Dp = 44.dp, iconSize: Dp = 22.dp, solid: Boolean = false) {
    Box(
        Modifier.size(size).clip(RoundedCornerShape(size * 0.3f))
            .background(if (solid) tint else Ar.Card2),
        contentAlignment = Alignment.Center,
    ) {
        Icon(painterResource(icon), null, tint = if (solid) Color.White else tint, modifier = Modifier.size(iconSize))
    }
}

/** Небольшая плашка-метка. */
@Composable
fun Chip(text: String, color: Color) {
    Text(
        text.uppercase(),
        modifier = Modifier.clip(RoundedCornerShape(6.dp)).border(1.dp, color, RoundedCornerShape(6.dp)).padding(horizontal = 6.dp, vertical = 1.dp),
        style = TextStyle(fontSize = 10.5.sp, fontWeight = FontWeight.Bold, letterSpacing = 0.6.sp, color = color),
    )
}


/** Индикатор уровня из сегментов, dBFS -60..0. */
@Composable
fun LevelMeter(db: Float, modifier: Modifier = Modifier) {
    val frac = ((db + 60f) / 60f).coerceIn(0f, 1f)
    Canvas(modifier.fillMaxWidth().height(10.dp)) {
        val segs = 32
        val gap = 3.dp.toPx()
        val w = (size.width - gap * (segs - 1)) / segs
        val lit = Math.round(frac * segs)
        val r = CornerRadius(2.dp.toPx())
        for (i in 0 until segs) {
            val x = i * (w + gap)
            // сплошные зоны: зелёная, жёлтая (от -23 dB), красная (от -10 dB)
            val zone = when { i < segs * 0.62f -> Ar.Green; i < segs * 0.84f -> Ar.Yellow; else -> Ar.Red }
            drawRoundRect(if (i < lit) zone else Ar.Line, Offset(x, 0f), Size(w, size.height), r)
        }
    }
}
