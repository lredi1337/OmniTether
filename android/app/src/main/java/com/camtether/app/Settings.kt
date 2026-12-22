package com.camtether.app

import android.content.Context

/** Настройки приложения (SharedPreferences). */
class Settings(context: Context) {
    val context: Context = context.applicationContext
    private val sp = this.context.getSharedPreferences("camtether", Context.MODE_PRIVATE)

    /** Высота кадра: 480, 720 или 1080 (ширина — 16:9 или ближайшая, что умеет камера). */
    var resolution: Int
        get() = sp.getInt("res", 720).takeIf { it in RESOLUTIONS } ?: 720
        set(v) = sp.edit().putInt("res", v).apply()
    var fps: Int
        get() = sp.getInt("fps", 30).takeIf { it in FPS } ?: 30
        set(v) = sp.edit().putInt("fps", v).apply()
    /** Качество: 0 — экономно, 1 — обычное, 2 — высокое (множитель битрейта). */
    var quality: Int
        get() = sp.getInt("quality", 1).coerceIn(0, 2)
        set(v) = sp.edit().putInt("quality", v.coerceIn(0, 2)).apply()
    /** "back" или "front". */
    var facing: String
        get() = sp.getString("facing", "back").takeIf { it == "front" } ?: "back"
        set(v) = sp.edit().putString("facing", v).apply()
    /** Стабилизация изображения (если камера умеет): чуть больше задержка, зато без дрожи в руке. */
    var stabilization: Boolean
        get() = sp.getBoolean("stab", false)
        set(v) = sp.edit().putBoolean("stab", v).apply()

    /** Битрейт для размера и частоты кадров, бит/с. */
    fun bitrate(w: Int, h: Int, fps: Int): Int {
        val base = w.toLong() * h * fps * 0.11 // ≈ 3 Мбит/с для 720p30
        val k = when (quality) { 0 -> 0.55; 2 -> 1.8; else -> 1.0 }
        return (base * k).toInt().coerceIn(500_000, 25_000_000)
    }

    companion object {
        val RESOLUTIONS = listOf(480, 720, 1080)
        val FPS = listOf(24, 30, 60)
    }
}
