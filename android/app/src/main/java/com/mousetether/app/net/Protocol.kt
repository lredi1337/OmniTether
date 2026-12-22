package com.mousetether.app.net

import java.nio.ByteBuffer

/** Кадры протокола MouseTether внутри канала «input» (protocol/INPUT.md). Шифрует и проверяет телефон общий канал. */
object Proto {
    const val TYPE_MOVE: Byte = 1
    const val TYPE_SCROLL: Byte = 2

    const val FRAME_JSON = 1
    const val FRAME_PACKET = 2

    /** Движение или прокрутка: [type][f32 a][f32 b]. */
    fun motion(type: Byte, a: Float, b: Float): ByteArray = ByteBuffer.allocate(9).put(type).putFloat(a).putFloat(b).array()
}
