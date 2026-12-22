package com.camtether.app.ui

import android.Manifest

import android.content.Context
import android.content.pm.PackageManager
import android.graphics.Matrix
import android.graphics.SurfaceTexture
import android.hardware.display.DisplayManager
import android.os.Handler
import android.os.Looper
import android.view.Surface
import android.view.TextureView

import androidx.compose.foundation.background
import androidx.compose.foundation.gestures.detectTransformGestures
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.Spacer
import androidx.compose.foundation.layout.aspectRatio
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.height
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.widthIn
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.material3.Button
import androidx.compose.material3.ButtonDefaults
import androidx.compose.material3.CircularProgressIndicator
import androidx.compose.material3.Text
import androidx.compose.runtime.Composable
import androidx.compose.runtime.DisposableEffect

import androidx.compose.runtime.collectAsState
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableIntStateOf
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember

import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.clip
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.input.pointer.pointerInput
import androidx.compose.ui.platform.LocalContext
import androidx.compose.ui.platform.LocalView
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.text.style.TextAlign
import androidx.compose.ui.unit.dp
import androidx.compose.ui.unit.sp
import androidx.compose.ui.viewinterop.AndroidView
import androidx.lifecycle.compose.LifecycleResumeEffect
import com.camtether.app.cam.Streamer
import com.camtether.app.net.Remote
import java.util.Locale

/** Как повёрнут экран приложения: 0…3, по 90° (Surface.ROTATION_*). */
@Composable
fun rememberDisplayRotation(): Int {
    val view = LocalView.current
    var rot by remember { mutableIntStateOf(view.display?.rotation ?: Surface.ROTATION_0) }
    // поворот с одного бока сразу на другой не меняет размеров экрана — узнаём о нём только отсюда
    DisposableEffect(view) {
        val dm = view.context.getSystemService(Context.DISPLAY_SERVICE) as DisplayManager
        val l = object : DisplayManager.DisplayListener {
            override fun onDisplayAdded(id: Int) {}
            override fun onDisplayRemoved(id: Int) {}
            override fun onDisplayChanged(id: Int) { view.display?.let { rot = it.rotation } }
        }
        dm.registerDisplayListener(l, Handler(Looper.getMainLooper()))
        onDispose { dm.unregisterDisplayListener(l) }
    }
    return rot
}

/**
 * Кадр с камеры целиком, сведения и ошибки. Кнопки — в общей панели OmniTether, самой камерой тоже управляет она:
 * камера работает и пока на экране тачпад.
 */
@Composable
fun CameraScreen(onAskAccess: () -> Unit) {
    val ctx = LocalContext.current
    val state by Remote.state.collectAsState()
    val info by Streamer.info.collectAsState()
    val pcFps by Remote.pcFps.collectAsState()
    val rotation = rememberDisplayRotation()
    var granted by remember { mutableStateOf(ctx.checkSelfPermission(Manifest.permission.CAMERA) == PackageManager.PERMISSION_GRANTED) }
    // доступ могли дать в окне запроса или в настройках телефона
    LifecycleResumeEffect(Unit) {
        granted = ctx.checkSelfPermission(Manifest.permission.CAMERA) == PackageManager.PERMISSION_GRANTED
        onPauseOrDispose { }
    }

    Box(Modifier.fillMaxSize().background(Color.Black), contentAlignment = Alignment.Center) {
        if (granted) {
            val portrait = info.previewAspect.coerceIn(0.3f, 3f)
            Box(
                Modifier.fillMaxSize().pointerInput(Unit) {
                    detectTransformGestures { _, _, zoom, _ -> if (zoom != 1f) Streamer.setZoom(Streamer.info.value.zoom * zoom) }
                },
                contentAlignment = Alignment.Center,
            ) {
                Box(Modifier.aspectRatio(if (rotation % 2 == 0) portrait else 1f / portrait)) {
                    AndroidView(
                        factory = { c ->
                            TextureView(c).apply {
                                surfaceTextureListener = object : TextureView.SurfaceTextureListener {
                                    override fun onSurfaceTextureAvailable(st: SurfaceTexture, w: Int, h: Int) { Streamer.setPreview(st) }
                                    override fun onSurfaceTextureSizeChanged(st: SurfaceTexture, w: Int, h: Int) {}
                                    override fun onSurfaceTextureDestroyed(st: SurfaceTexture): Boolean { Streamer.setPreview(null); return true }
                                    override fun onSurfaceTextureUpdated(st: SurfaceTexture) {}
                                }
                                addOnLayoutChangeListener { _, _, _, _, _, _, _, _, _ -> turn(tag as? Int ?: 0) }
                            }
                        },
                        update = { it.tag = rotation; it.turn(rotation) },
                        modifier = Modifier.fillMaxSize(),
                    )
                    if (info.running) Chips(info, pcFps)
                }
            }
        }

        // разрешение, пауза и ошибки
        Column(Modifier.padding(24.dp).widthIn(max = 420.dp), horizontalAlignment = Alignment.CenterHorizontally) {
            if (!granted) {
                Text("Нужен доступ к камере", fontWeight = FontWeight.SemiBold, fontSize = 18.sp)
                Spacer(Modifier.height(6.dp))
                Text("Без него телефон не сможет передавать видео на компьютер.", color = Ar.Dim, textAlign = TextAlign.Center)
                Spacer(Modifier.height(14.dp))
                Button(onClick = onAskAccess, colors = ButtonDefaults.buttonColors(containerColor = Ar.Red)) { Text("Разрешить") }
            } else if (info.standby) {
                Column(
                    Modifier.clip(RoundedCornerShape(18.dp)).background(Color(0xCC17181C)).padding(18.dp),
                    horizontalAlignment = Alignment.CenterHorizontally,
                ) {
                    Text("Камера на паузе", fontWeight = FontWeight.SemiBold, fontSize = 17.sp)
                    Spacer(Modifier.height(6.dp))
                    Text("На компьютере её сейчас не открыла ни одна программа. Как только откроете камеру «CamTether» " +
                        "в Zoom, Discord, OBS или браузере — видео включится само.",
                        color = Ar.Dim, textAlign = TextAlign.Center, fontSize = 13.5.sp, lineHeight = 19.sp)
                }
            } else if (info.error != null) {
                Text(info.error ?: "", fontWeight = FontWeight.SemiBold, textAlign = TextAlign.Center,
                    modifier = Modifier.clip(RoundedCornerShape(12.dp)).background(Color(0xCC2A1A1B)).padding(14.dp))
            } else if (!info.running && state is Remote.State.Connected) {
                CircularProgressIndicator(color = Ar.Red)
            }
        }
    }
}

/**
 * TextureView показывает кадр прямо, только пока телефон стоит вертикально: когда экран повернулся,
 * кадр нужно повернуть обратно и вернуть ему пропорции.
 */
private fun TextureView.turn(rotation: Int) {
    val w = width.toFloat(); val h = height.toFloat()
    if (w == 0f || h == 0f) return
    val m = Matrix()
    if (rotation % 2 == 1) m.postScale(h / w, w / h, w / 2, h / 2)
    m.postRotate(-90f * rotation, w / 2, h / 2)
    setTransform(m)
}

@Composable
private fun Chips(info: Streamer.Info, pcFps: Float) {
    Row(Modifier.fillMaxWidth().padding(10.dp), horizontalArrangement = Arrangement.SpaceBetween) {
        Text("В эфире", fontSize = 12.sp, fontWeight = FontWeight.SemiBold, color = Color.White,
            modifier = Modifier.clip(RoundedCornerShape(9.dp)).background(Color(0xFFC62828)).padding(horizontal = 10.dp, vertical = 5.dp))
        val parts = mutableListOf("${minOf(info.width, info.height)}p")
        parts += if (pcFps >= 0) String.format(Locale.ROOT, "%.0f к/с", pcFps) else "${info.fps} к/с"
        if (info.zoom > 1.05f) parts += String.format(Locale.ROOT, "×%.1f", info.zoom)
        if (info.hot) parts += "перегрев"
        Text(parts.joinToString(" · "), fontSize = 12.sp, color = Color(0xFFECECEF),
            modifier = Modifier.clip(RoundedCornerShape(9.dp)).background(Color(0xB8000000)).padding(horizontal = 10.dp, vertical = 5.dp))
    }
}
