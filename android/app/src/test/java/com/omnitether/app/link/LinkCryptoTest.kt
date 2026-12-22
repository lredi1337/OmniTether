package com.omnitether.app.link

import org.junit.Assert.assertArrayEquals
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Test

/** Совместимость с ПК: те же векторы проверяет pc/OmniTether.Tests. Расхождение — телефон и ПК не договорятся. */
class LinkCryptoTest {
    private fun hex(b: ByteArray) = b.joinToString("") { "%02x".format(it) }
    private val seqKey = ByteArray(32) { it.toByte() }
    private val dh = ByteArray(32) { (it + 1).toByte() }
    private val epk = ByteArray(65) { (it * 3).toByte() }
    private val nc = ByteArray(32) { (200 - it).toByte() }
    private val th = Handshake.transcript("{\"t\":\"hello\"}".toByteArray(), "{\"t\":\"challenge\"}".toByteArray(), epk, nc)

    @Test fun handshakeKeys() {
        val pair = Handshake.derive(dh, Handshake.MODE_PAIR, "0123456789abcdef01234567", th)
        assertEquals("3234db05f1ed8d1614e2d68c14ccc1047bb464c451431ca0f71f193a0b41a6fc", hex(pair.c2s))
        assertEquals("d8f52b8a34e6825e31f7dd28222c41339ba861b66c367a5e7f019decfbdb1009", hex(pair.chan))
        assertEquals("a8b6b85580af655f61e595768dc21e5a2c13b151bebb0cadfd75b3198f4a9da6", hex(pair.proof))
        assertEquals("405 734", pair.sas)
        val new = Handshake.derive(dh, Handshake.MODE_NEW, null, th)
        assertEquals("b2a9d26c6281ff551791d47849b30310134e7d6a972782cab4a00c6f9fabd88f", hex(new.c2s))
        assertEquals("696 567", new.sas)
    }

    @Test fun channelKeys() {
        val k = Handshake.deriveChannel(seqKey, "spk", ByteArray(16) { it.toByte() }, ByteArray(16) { (100 + it).toByte() })
        assertEquals("bcec8f82a76ff581d99d177f4861a7c0a17951c459ddefc16c6000ea4d23c3d1", hex(k.c2s))
        assertEquals("6d8a39fa21895eb721d2c5fdd6ffe7557b4ff0ad37f1dfec25bcb9d79fcc77ba", hex(k.s2c))
        assertEquals("97e69f9a9350e99c98c5dc2dfb6bcd9c3a50b5e70437c7ac7e53a3b574f99478", hex(k.udpC2s))
        assertEquals("0e817f210eee8becb30eb9acf2b631765be3f2be2ff84e696a65283dd7251625", hex(k.udpS2c))
        assertEquals("6408203dd6627b6fbd9eadc56447042a24d1b5c3c0b03c58722102a671262f68", hex(Handshake.mac(seqKey, "attach", "sid", "spk", "AAAA")))
    }

    @Test fun frames() {
        val frame = FrameCipher(seqKey).seal(LinkProto.INNER_STREAM, "xbcx".toByteArray(), 1, 2, "a".toByteArray())
        assertEquals("0300140bddd7bdc0fc7c1675373bade760c7160af7c28b", hex(frame))
        val body = frame.copyOfRange(3, frame.size)
        assertArrayEquals(byteArrayOf(5) + "abc".toByteArray(), FrameCipher(seqKey).open(frame.copyOf(3), body, body.size))
        body[4] = (body[4].toInt() xor 1).toByte()
        assertNull(FrameCipher(seqKey).open(frame.copyOf(3), body, body.size))
    }

    @Test fun datagramsRejectReplayAndTampering() {
        val tx = DatagramCipher(seqKey, 7)
        val rx = DatagramCipher(seqKey, 7)
        val first = tx.seal("abc".toByteArray())!!
        assertEquals("d7000000070000000174b4dc96ce21895a801f8c1a6b5ffa85d93f5f", hex(first))
        val more = List(100) { tx.seal(byteArrayOf(it.toByte()))!! }
        assertArrayEquals(byteArrayOf(1), rx.open(more[1], more[1].size))       // 3-я пришла раньше
        assertArrayEquals("abc".toByteArray(), rx.open(first, first.size))      // опоздавшая в окне
        assertNull(rx.open(first, first.size))                                  // повтор
        val bad = more[5].copyOf().also { it[10] = (it[10].toInt() xor 1).toByte() }
        assertNull(rx.open(bad, bad.size))
        assertArrayEquals(byteArrayOf(5), rx.open(more[5], more[5].size))       // подделка окно не сдвинула
        assertArrayEquals(byteArrayOf(99), rx.open(more[99], more[99].size))
        assertNull(rx.open(more[10], more[10].size))                            // слишком старая
        assertNull(DatagramCipher(seqKey, 8).open(more[99], more[99].size))     // чужой канал
    }

    @Test fun localNet() {
        for (ok in listOf("192.168.1.5", "10.0.0.1", "172.16.0.1", "172.31.255.254", "169.254.10.20"))
            assertTrue(ok, LocalNet.isLocalIpv4(ok))
        for (bad in listOf("8.8.8.8", "172.32.0.1", "172.15.0.1", "100.64.0.1", "127.0.0.1", "evil.com",
                "192.168.1.5.evil.com", "192.168.1", "192.168.01.5", "192.168.1.256", "", "1e100.net", "::1", "0x0a.0.0.1"))
            assertFalse(bad, LocalNet.isLocalIpv4(bad))
    }
}
