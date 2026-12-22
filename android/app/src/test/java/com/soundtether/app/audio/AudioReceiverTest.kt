package com.soundtether.app.audio

import com.soundtether.app.net.Proto
import org.junit.Assert.assertEquals
import org.junit.Assert.assertTrue
import org.junit.Test
import kotlin.math.abs
import kotlin.math.sin

class AudioReceiverTest {
    private val frame = 480 // 10 мс
    private val packet = ByteArray(frame * 2)

    @Test fun backlogAfterGapIsDropped() {
        val r = AudioReceiver(Proto.CODEC_PCM, 1, frame, 40)
        val out = FloatArray(frame * 2)
        var seq = 0
        repeat(8) { r.put(seq++, packet, 0, packet.size) }
        repeat(300) { r.put(seq++, packet, 0, packet.size); r.read(out, frame, Proto.SAMPLE_RATE, 2) }
        repeat(30) { r.read(out, frame, Proto.SAMPLE_RATE, 2) } // сеть замолчала
        repeat(30) { r.put(seq++, packet, 0, packet.size) }     // и отдала всё разом: 300 мс
        repeat(5) { r.put(seq++, packet, 0, packet.size); r.read(out, frame, Proto.SAMPLE_RATE, 2) }
        assertTrue("задержка ${r.bufferedMs} мс", r.bufferedMs <= 70)
        assertEquals(1.0, r.ratio, 0.003)
    }

    @Test fun lostFrameHasNoClick() {
        val c = PcmCodec(1)
        val wave = ShortArray(frame) { (sin(it * 0.05) * 26000).toInt().toShort() }
        val bytes = ByteArray(frame * 2)
        c.encode(wave, frame, bytes, 0)
        val out = ShortArray(MAX_FRAME_SAMPLES)
        c.decode(bytes, 0, bytes.size, out)
        val end = out[frame - 1]
        c.conceal(out, frame)
        assertTrue(abs(out[0] - end) < 2000)
        assertTrue(abs(out[frame - 1].toInt()) < 300)
        c.decode(bytes, 0, bytes.size, out)
        assertEquals(wave[200], out[200])
    }
}
