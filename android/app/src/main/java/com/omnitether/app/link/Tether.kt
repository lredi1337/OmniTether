package com.omnitether.app.link

import android.content.ComponentName
import android.content.Context
import android.content.Intent
import android.content.IntentFilter
import android.provider.Settings
import androidx.core.content.ContextCompat

/** Подключение по кабелю через USB-модем: отладка и режим разработчика не нужны. */
object Tether {
    const val VIA = "USB-модем"

    enum class State { NO_CABLE, OFF, ON }

    /** Не в потоке интерфейса: перебирает сетевые интерфейсы. */
    fun state(ctx: Context): State = when {
        Discovery.tetherSubnets().isNotEmpty() -> State.ON
        cable(ctx) -> State.OFF
        else -> State.NO_CABLE
    }

    /** Телефон соединён с компьютером, а не с зарядкой. Система хранит последнее сообщение о кабеле. */
    private fun cable(ctx: Context): Boolean = try {
        ContextCompat.registerReceiver(ctx.applicationContext, null, IntentFilter("android.hardware.usb.action.USB_STATE"), ContextCompat.RECEIVER_NOT_EXPORTED)
            ?.getBooleanExtra("connected", false) == true
    } catch (_: Exception) { false }

    /** Сами включить модем приложения не могут — открываем его настройки (у разных производителей экран называется по-разному). */
    fun openSettings(ctx: Context) {
        val screens = listOf(
            Intent("android.settings.TETHER_SETTINGS"),
            Intent().setComponent(ComponentName("com.android.settings", "com.android.settings.TetherSettings")),
            Intent().setComponent(ComponentName("com.android.settings", "com.android.settings.Settings\$TetherSettingsActivity")),
            Intent(Settings.ACTION_WIRELESS_SETTINGS),
            Intent(Settings.ACTION_SETTINGS),
        )
        for (i in screens) try { ctx.startActivity(i.addFlags(Intent.FLAG_ACTIVITY_NEW_TASK)); return } catch (_: Exception) {}
    }
}
