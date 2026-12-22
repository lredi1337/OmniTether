package com.soundtether.app.net

import java.nio.ByteBuffer
import java.nio.ByteOrder

/** Кадры и пакеты протокола SoundTether внутри каналов «spk» и «mic» (protocol/SOUND.md). */
object Proto {
    const val MAGIC: Byte = 0xA7.toByte()
    const val HEADER_SIZE = 16

    const val TYPE_AUDIO: Byte = 1
    const val TYPE_UDP_HELLO: Byte = 2

    const val CODEC_PCM: Byte = 0
    const val CODEC_OPUS: Byte = 1

    const val FRAME_JSON = 1
    const val FRAME_AUDIO = 2

    const val SAMPLE_RATE = 48000

    fun writeHeader(b: ByteArray, type: Byte, codec: Byte, channels: Int, session: Int, seq: Int, ts: Int) {
        val bb = ByteBuffer.wrap(b).order(ByteOrder.BIG_ENDIAN)
        bb.put(0, MAGIC); bb.put(1, type); bb.put(2, codec); bb.put(3, channels.toByte())
        bb.putInt(4, session); bb.putInt(8, seq); bb.putInt(12, ts)
    }

    /** Возвращает заголовок или null, если пакет не наш. */
    fun parseHeader(b: ByteArray, off: Int, len: Int): Header? {
        if (len < HEADER_SIZE || b[off] != MAGIC) return null
        val bb = ByteBuffer.wrap(b, off, len).order(ByteOrder.BIG_ENDIAN)
        return Header(
            type = b[off + 1], codec = b[off + 2], channels = b[off + 3].toInt(),
            session = bb.getInt(off + 4), seq = bb.getInt(off + 8), ts = bb.getInt(off + 12),
        )
    }

    fun codecName(c: Byte) = if (c == CODEC_PCM) "pcm" else "opus"
}

data class Header(val type: Byte, val codec: Byte, val channels: Int, val session: Int, val seq: Int, val ts: Int)

/** Параметры потока (сообщение start). */
data class StreamParams(
    val mode: String,          // "speaker" | "mic"
    val codec: Byte,
    val bitrate: Int,
    val frameMs: Int,
    val channels: Int,
    val transport: String,     // "udp" | "tcp"
) {
    val isSpeaker get() = mode == "speaker"
    val isTcp get() = transport == "tcp"
    val frameSamples get() = Proto.SAMPLE_RATE * frameMs / 1000
}
