package com.omnitether.app

import android.Manifest
import android.annotation.SuppressLint
import android.content.Intent
import android.content.pm.PackageManager
import android.graphics.Color
import android.net.Uri
import android.os.Build
import android.os.Bundle
import android.provider.Settings
import android.view.KeyEvent
import android.view.WindowManager
import android.widget.Toast
import androidx.activity.ComponentActivity
import androidx.activity.SystemBarStyle
import androidx.activity.compose.BackHandler
import androidx.activity.compose.setContent
import androidx.activity.enableEdgeToEdge
import androidx.activity.result.contract.ActivityResultContracts
import androidx.compose.foundation.background
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.displayCutoutPadding
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.material3.AlertDialog
import androidx.compose.material3.Text
import androidx.compose.material3.TextButton
import androidx.compose.runtime.DisposableEffect
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.runtime.collectAsState
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.saveable.rememberSaveable
import androidx.compose.runtime.setValue
import androidx.compose.ui.Modifier
import androidx.core.content.ContextCompat
import com.camtether.app.cam.Streamer
import com.camtether.app.ui.Ar
import com.camtether.app.ui.CamTetherTheme
import com.omnitether.app.link.LinkProto
import com.omnitether.app.link.LocalNet
import com.omnitether.app.link.Pc
import com.omnitether.app.ui.CameraKeeper
import com.omnitether.app.ui.OmniScreen
import com.omnitether.app.ui.OmniSettingsScreen
import com.omnitether.app.ui.PcScreen
import com.camtether.app.ui.SettingsScreen as CamSettingsScreen
import com.mousetether.app.net.Remote as MouseRemote
import com.mousetether.app.ui.SettingsScreen as MouseSettingsScreen
import com.soundtether.app.ui.SettingsScreen as SoundSettingsScreen

class MainActivity : ComponentActivity() {

    private companion object {
        val ACCESS = mapOf(Fn.MIC to Manifest.permission.RECORD_AUDIO, Fn.CAM to Manifest.permission.CAMERA)
    }

    /** Ссылка omnitether:// из QR-кода, которую нужно подтвердить. */
    private val pendingLink = mutableStateOf<Pc?>(null)
    private val rejectedLink = mutableStateOf<String?>(null)
    private var mainVisible = false

    private val deniedAccess = mutableStateOf<Set<Fn>>(emptySet())
    private var asking = emptySet<Fn>()

    private val access = registerForActivityResult(ActivityResultContracts.RequestMultiplePermissions()) { res ->
        asking = emptySet()
        ACCESS.filter { it.value in res }.forEach { (fn, perm) ->
            when {
                res[perm] == true -> Omni.set(fn, true)
                // больше система не спросит — остаётся открыть настройки
                !shouldShowRequestPermissionRationale(perm) -> deniedAccess.value += fn
                fn == Fn.MIC -> Toast.makeText(this, R.string.err_mic_permission, Toast.LENGTH_LONG).show()
            }
        }
    }
    private val askAccess: (Set<Fn>) -> Unit = { fns ->
        if (asking.isEmpty()) { asking = fns; access.launch(fns.mapNotNull { ACCESS[it] }.toTypedArray()) }
    }
    private val notifPermission = registerForActivityResult(ActivityResultContracts.RequestPermission()) { }

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        // интерфейс всегда тёмный: светлые значки строки состояния и в светлой теме телефона
        enableEdgeToEdge(SystemBarStyle.dark(Color.TRANSPARENT), SystemBarStyle.dark(Color.TRANSPARENT))
        val fresh = Omni.init(this)
        Omni.askAccess = askAccess
        if (fresh) savedInstanceState?.getStringArrayList("on")?.let { Omni.restore(it, savedInstanceState.getString("front")) }
        val fromHistory = intent.flags and Intent.FLAG_ACTIVITY_LAUNCHED_FROM_HISTORY != 0
        if (savedInstanceState == null && !fromHistory) handleIntent(intent)

        if (savedInstanceState == null && Build.VERSION.SDK_INT >= 33 &&
            ContextCompat.checkSelfPermission(this, Manifest.permission.POST_NOTIFICATIONS) != PackageManager.PERMISSION_GRANTED
        ) notifPermission.launch(Manifest.permission.POST_NOTIFICATIONS)

        val version = try { packageManager.getPackageInfo(packageName, 0).versionName ?: "" } catch (_: Exception) { "" }

        setContent {
            CamTetherTheme {
                var screen by rememberSaveable { mutableStateOf("main") }
                val on by Omni.on.collectAsState()
                // компьютер включил функцию — показываем её, даже если открыты настройки
                val shown by Omni.shown.collectAsState()
                var seen by rememberSaveable { mutableStateOf(shown) }
                LaunchedEffect(shown) { if (shown != seen) { seen = shown; screen = "main" } }
                var from by rememberSaveable { mutableStateOf("settings") } // откуда открыли настройки функции
                val back = { screen = if (screen.startsWith("set_")) from else "main" }
                BackHandler(enabled = screen != "main") { if (screen == "set_cam") Streamer.reconfigure(); back() }

                CameraKeeper() // камера работает и с открытыми настройками или списком компьютеров

                // экран не гаснет, пока на нём камера или тачпад
                DisposableEffect(on, screen) {
                    mainVisible = screen == "main"
                    val keep = Fn.CAM in on || (screen == "main" && Fn.INPUT in on && Omni.mouse.keepScreenOn)
                    if (keep) window.addFlags(WindowManager.LayoutParams.FLAG_KEEP_SCREEN_ON)
                    else window.clearFlags(WindowManager.LayoutParams.FLAG_KEEP_SCREEN_ON)
                    onDispose { }
                }

                // набок вырез камеры оказывается сбоку: настройки от него отодвигаем, рабочий экран делает это сам
                Box(Modifier.fillMaxSize().background(Ar.Bg).then(if (screen == "main") Modifier else Modifier.displayCutoutPadding())) { when (screen) {
                    "pcs" -> PcScreen(onBack = { screen = "main" })
                    "settings" -> OmniSettingsScreen(version, onBack = { screen = "main" }, onOpen = { from = "settings"; screen = "set_$it" })
                    "set_sound" -> SoundSettingsScreen(Omni.sound, onBack = back)
                    "set_cam" -> CamSettingsScreen(Omni.cam, onBack = { Streamer.reconfigure(); back() })
                    "set_mouse" -> MouseSettingsScreen(Omni.mouse, onBack = back)
                    else -> OmniScreen(
                        onToggle = Omni::toggle,
                        onOpenPcs = { screen = "pcs" },
                        onOpenSettings = { screen = "settings" },
                        onOpenFnSettings = { f -> from = "main"; screen = when (f) { Fn.CAM -> "set_cam"; Fn.INPUT -> "set_mouse"; else -> "set_sound" } },
                    )
                } }

                deniedAccess.value.takeIf { it.isNotEmpty() }?.let { fns ->
                    AlertDialog(
                        onDismissRequest = { deniedAccess.value = emptySet() },
                        title = { Text("Нет доступа") },
                        text = { Text("Откройте настройки приложения, раздел «Разрешения», и разрешите: " + fns.joinToString(", ") { it.title.lowercase() } + ".") },
                        confirmButton = {
                            TextButton(onClick = {
                                deniedAccess.value = emptySet()
                                startActivity(Intent(Settings.ACTION_APPLICATION_DETAILS_SETTINGS, Uri.fromParts("package", packageName, null)))
                            }) { Text("Открыть настройки") }
                        },
                        dismissButton = { TextButton(onClick = { deniedAccess.value = emptySet() }) { Text("Отмена") } },
                    )
                }
                pendingLink.value?.let { p ->
                    AlertDialog(
                        onDismissRequest = { pendingLink.value = null },
                        title = { Text("Подключиться к компьютеру?") },
                        text = {
                            Text(
                                "${p.host}\n\nПодключайтесь, только если сейчас сами отсканировали QR-код в OmniTether на своём " +
                                    "компьютере: он будет слышать микрофон, видеть камеру и получать нажатия — то, что вы включите. " +
                                    "Включать функции сможет и сам компьютер, пока OmniTether открыт на экране (это можно запретить в настройках).",
                            )
                        },
                        confirmButton = { TextButton(onClick = { pendingLink.value = null; Omni.select(p); screen = "main" }) { Text("Подключиться") } },
                        dismissButton = { TextButton(onClick = { pendingLink.value = null }) { Text("Отмена") } },
                    )
                }
                rejectedLink.value?.let { host ->
                    AlertDialog(
                        onDismissRequest = { rejectedLink.value = null },
                        title = { Text("Ссылка не открыта") },
                        text = {
                            Text(
                                "$host — не адрес в локальной сети. OmniTether подключается только к компьютерам в вашей сети " +
                                    "Wi-Fi или по USB. Отсканируйте QR-код в OmniTether на своём компьютере.",
                            )
                        },
                        confirmButton = { TextButton(onClick = { rejectedLink.value = null }) { Text("OK") } },
                    )
                }
            }
        }
    }

    override fun onSaveInstanceState(outState: Bundle) {
        super.onSaveInstanceState(outState)
        outState.putStringArrayList("on", ArrayList(Omni.on.value.map { it.name }))
        outState.putString("front", Omni.front.value?.name)
    }

    override fun onStart() {
        super.onStart()
        Omni.setForeground(true)
    }

    override fun onStop() {
        super.onStop()
        Omni.setForeground(false)
    }

    override fun onDestroy() {
        if (Omni.askAccess === askAccess) Omni.askAccess = null
        super.onDestroy()
    }

    override fun onNewIntent(intent: Intent) {
        super.onNewIntent(intent)
        handleIntent(intent)
    }

    /** omnitether://адрес:порт/?k=ключ — из QR-кода OmniTether на ПК. */
    private fun handleIntent(intent: Intent?) {
        val uri = intent?.data ?: return
        if (uri.scheme != "omnitether") return
        val host = uri.host?.takeIf { it.isNotBlank() } ?: return
        // Ссылку может открыть любой сайт или чужой QR-код — только адреса локальной сети и всегда с вопросом.
        if (!LocalNet.isLocalIpv4(host)) { pendingLink.value = null; rejectedLink.value = host; return }
        rejectedLink.value = null
        val known = Omni.saved.find { it.host == host }
        pendingLink.value = Pc(
            name = known?.name ?: host, host = host, port = uri.port.takeIf { it in 1..65535 } ?: LinkProto.PORT,
            id = known?.id ?: "", pairKey = uri.getQueryParameter("k")?.takeIf { it.isNotBlank() },
        )
    }

    /** Кнопки громкости телефона управляют громкостью ПК, пока на экране тачпад или клавиатура (и не играет динамик). */
    @SuppressLint("RestrictedApi") // ложное срабатывание lint на ComponentActivity.dispatchKeyEvent
    override fun dispatchKeyEvent(event: KeyEvent): Boolean {
        val code = event.keyCode
        val on = Omni.on.value
        if (mainVisible && Fn.INPUT in on && Fn.SPK !in on && Omni.mouse.volumeKeys && MouseRemote.isConnected &&
            (code == KeyEvent.KEYCODE_VOLUME_UP || code == KeyEvent.KEYCODE_VOLUME_DOWN)
        ) {
            if (event.action == KeyEvent.ACTION_DOWN) MouseRemote.key(if (code == KeyEvent.KEYCODE_VOLUME_UP) "volup" else "voldown")
            return true
        }
        return super.dispatchKeyEvent(event)
    }
}
