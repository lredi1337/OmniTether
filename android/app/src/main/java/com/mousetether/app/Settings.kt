package com.mousetether.app

import android.content.Context
import androidx.core.content.edit

/** Настройки приложения (SharedPreferences). */
class Settings(context: Context) {
    private val sp = context.applicationContext.getSharedPreferences("mousetether", Context.MODE_PRIVATE)

    var activePc: String = ""
    private val profile get() = if (activePc.isBlank()) "" else "pc:$activePc:"
    var tapTwo: String
        get() = sp.getString("two", "right") ?: "right"
        set(v) = sp.edit { putString("two", v) }
    var tapThree: String
        get() = sp.getString("three", "middle") ?: "middle"
        set(v) = sp.edit { putString("three", v) }
    var slidesSwipe: Boolean
        get() = sp.getBoolean("slidesSwipe", false)
        set(v) = sp.edit { putBoolean("slidesSwipe", v) }
    var strength: Float
        get() = sp.getFloat("strength", 0f)
        set(v) = sp.edit { putFloat("strength", v) }
    var shortcuts: String
        get() = sp.getString("shortcuts", "C V Z A") ?: ""
        set(v) = sp.edit { putString("shortcuts", v) }

    /** Скорость курсора, множитель 0.3…3. */
    var sensitivity: Float
        get() = sp.getFloat(profile + "sens", sp.getFloat("sens", 1f))
        set(v) = sp.edit { putFloat(profile + "sens", v.coerceIn(0.3f, 3f)) }
    /** Ускорение: 0 — линейно, 1 — сильно. */
    var acceleration: Float
        get() = sp.getFloat(profile + "accel", sp.getFloat("accel", 0.6f))
        set(v) = sp.edit { putFloat(profile + "accel", v.coerceIn(0f, 1f)) }
    var scrollSpeed: Float
        get() = sp.getFloat(profile + "scroll", sp.getFloat("scroll", 1f))
        set(v) = sp.edit { putFloat(profile + "scroll", v.coerceIn(0.3f, 3f)) }
    /** «Естественная» прокрутка, как на тачпаде: пальцы тянут содержимое. */
    var naturalScroll: Boolean
        get() = sp.getBoolean("natural", true)
        set(v) = sp.edit { putBoolean("natural", v) }
    var tapToClick: Boolean
        get() = sp.getBoolean("tap", true)
        set(v) = sp.edit { putBoolean("tap", v) }
    var haptics: Boolean
        get() = sp.getBoolean("haptics", true)
        set(v) = sp.edit { putBoolean("haptics", v) }
    /** Кнопки громкости телефона меняют громкость ПК. */
    var volumeKeys: Boolean
        get() = sp.getBoolean("volKeys", true)
        set(v) = sp.edit { putBoolean("volKeys", v) }
    var keepScreenOn: Boolean
        get() = sp.getBoolean("screenOn", true)
        set(v) = sp.edit { putBoolean("screenOn", v) }
}
