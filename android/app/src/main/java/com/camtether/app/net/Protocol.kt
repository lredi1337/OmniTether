package com.camtether.app.net

/** Кадры протокола CamTether внутри канала «cam» (protocol/CAM.md). Шифрует и проверяет телефон общий канал. */
object Proto {
    const val FRAME_JSON = 1
    const val FRAME_VIDEO = 4

    /** Заголовок части видеокадра: frameNo u32, flags u8, ptsUs u64. */
    const val VIDEO_HEADER = 13
    const val VIDEO_KEY = 1
    const val VIDEO_FIRST = 2
    const val VIDEO_LAST = 4
    /** Данных в одной части: вместе с заголовками она помещается в одну запись шифрования канала. */
    const val VIDEO_CHUNK = com.omnitether.app.link.LinkProto.MAX_DATA - 3 - VIDEO_HEADER
}
