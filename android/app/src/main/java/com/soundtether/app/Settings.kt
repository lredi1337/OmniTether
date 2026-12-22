package com.soundtether.app

import android.content.Context
import kotlinx.coroutines.flow.MutableStateFlow

/** Настройки приложения (SharedPreferences). */
class Settings(context: Context) {
    private val sp = context.applicationContext.getSharedPreferences("soundtether", Context.MODE_PRIVATE)

    var codec: String
        get() = sp.getString("codec", "opus") ?: "opus"
        set(v) = sp.edit().putString("codec", v).apply()
    var bitrateKbps: Int
        get() = sp.getInt("bitrate", 128)
        set(v) = sp.edit().putInt("bitrate", v.coerceIn(64, 320)).apply()
    var frameMs: Int
        get() = sp.getInt("frameMs", 10)
        set(v) = sp.edit().putInt("frameMs", v).apply()
    /** Целевой размер буфера приёма, мс (20 — минимальная задержка … 300 — стабильно; допустимо 10…300). */
    var bufferMs: Int
        get() = sp.getInt("bufferMs", 40)
        set(v) = sp.edit().putInt("bufferMs", v.coerceIn(10, 300)).apply()
    var speakerStereo: Boolean
        get() = sp.getBoolean("speakerStereo", true)
        set(v) = sp.edit().putBoolean("speakerStereo", v).apply()
    var micStereo: Boolean
        get() = sp.getBoolean("micStereo", false)
        set(v) = sp.edit().putBoolean("micStereo", v).apply()
    /** Громкость динамика 0..1 (программная). */
    var volume: Float
        get() = sp.getFloat("volume", 1f)
        set(v) { sp.edit().putFloat("volume", v.coerceIn(0f, 1f)).apply(); volumeFlow.value = volume }
    /** То же для ползунков: их на экране бывает несколько, и показывать они должны одно. */
    val volumeFlow = MutableStateFlow(volume)
    /** Источник микрофона: mic | voice | unprocessed. */
    var micSource: String
        get() = sp.getString("micSource", "mic") ?: "mic"
        set(v) = sp.edit().putString("micSource", v).apply()
    var noiseSuppressor: Boolean
        get() = sp.getBoolean("ns", false)
        set(v) = sp.edit().putBoolean("ns", v).apply()
    var echoCanceler: Boolean
        get() = sp.getBoolean("aec", false)
        set(v) = sp.edit().putBoolean("aec", v).apply()
    var autoGain: Boolean
        get() = sp.getBoolean("agc", false)
        set(v) = sp.edit().putBoolean("agc", v).apply()
    var micGainDb: Float
        get() = sp.getFloat("micGainDb", 0f)
        set(v) { sp.edit().putFloat("micGainDb", v.coerceIn(-20f, 30f)).apply(); micGainFlow.value = micGainDb }
    val micGainFlow = MutableStateFlow(micGainDb)
    /** Транспорт звука: auto | udp | tcp. auto — TCP для 127.0.0.1 (USB), иначе UDP. */
    var transport: String
        get() = sp.getString("transport", "auto") ?: "auto"
        set(v) = sp.edit().putString("transport", v).apply()
    var autoReconnect: Boolean
        get() = sp.getBoolean("autoReconnect", true)
        set(v) = sp.edit().putBoolean("autoReconnect", v).apply()
    var muteOnHeadphonesUnplug: Boolean
        get() = sp.getBoolean("muteOnNoisy", true)
        set(v) = sp.edit().putBoolean("muteOnNoisy", v).apply()

    fun resolveTransport(host: String): String = when (transport) {
        "udp" -> "udp"
        "tcp" -> "tcp"
        else -> if (host == "127.0.0.1" || host == "localhost") "tcp" else "udp"
    }
}
