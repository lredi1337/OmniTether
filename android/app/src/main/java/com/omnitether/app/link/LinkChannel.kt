package com.omnitether.app.link

import android.net.Network
import java.io.BufferedInputStream
import java.io.DataInputStream
import java.io.IOException
import java.io.InputStream
import java.net.DatagramPacket
import java.net.DatagramSocket
import java.net.InetAddress
import java.net.Socket
import java.net.SocketTimeoutException
import java.util.concurrent.atomic.AtomicBoolean

/** Канал не открылся. fatal — повторять без действия пользователя бесполезно. */
class ChannelException(message: String, val fatal: Boolean = false) : IOException(message)

/**
 * Канал одной функции: зашифрованный поток поверх своего TCP-соединения и датаграммы.
 * Внутри идут обычные кадры протокола модуля: [kind u8][len u16][данные].
 */
class LinkChannel internal constructor(
    val pc: Pc,
    private val socket: Socket,
    cid: Int,
    keys: ChannelKeys,
    net: Network? = null,
    private val onClose: (LinkChannel) -> Unit,
) {
    /** По кабелю (127.0.0.1) UDP не работает. */
    val usb = pc.host == "127.0.0.1"
    val input: InputStream = SealedInput(DataInputStream(BufferedInputStream(socket.getInputStream(), 65536)), FrameCipher(keys.s2c))
    private val out = socket.getOutputStream()
    private val tx = FrameCipher(keys.c2s)
    private val closed = AtomicBoolean(false)

    private val udpTx = DatagramCipher(keys.udpC2s, cid)
    private val udpRx = DatagramCipher(keys.udpS2c, cid)
    private val udp: DatagramSocket? = if (usb) null else try {
        DatagramSocket().apply {
            // мимо VPN: иначе датаграммы до компьютера не доходят
            if (net != null) try { net.bindSocket(this) } catch (_: Exception) {}
            receiveBufferSize = 1 shl 18; sendBufferSize = 1 shl 18; soTimeout = 500
            connect(InetAddress.getByName(pc.host), pc.port)
        }
    } catch (_: Exception) { null }
    private val rxBuf = ByteArray(65536)

    val hasUdp get() = udp != null

    /** Кадр модуля: [kind][len][head][data]. Одной записью шифрования, если помещается. */
    fun sendFrame(kind: Int, data: ByteArray, off: Int = 0, n: Int = data.size, head: ByteArray? = null) {
        val h = head?.size ?: 0
        val len = h + n
        if (len > 65535) return
        val pre = ByteArray(3 + h)
        pre[0] = kind.toByte(); pre[1] = (len shr 8).toByte(); pre[2] = len.toByte()
        if (head != null) System.arraycopy(head, 0, pre, 3, h)
        synchronized(tx) {
            val first = minOf(n, LinkProto.MAX_DATA - pre.size)
            out.write(tx.seal(LinkProto.INNER_STREAM, data, off, first, pre))
            if (first < n) out.write(tx.seal(LinkProto.INNER_STREAM, data, off + first, n - first))
            out.flush()
        }
    }

    fun sendDatagram(data: ByteArray, off: Int = 0, n: Int = data.size) {
        val u = udp ?: throw IOException("no udp")
        val d = udpTx.seal(data, off, n) ?: run { close(); return }
        u.send(DatagramPacket(d, d.size))
    }

    /** Ждёт датаграмму до 0,5 с. null — её не было или она поддельная. Вызывать из одного потока. */
    fun receiveDatagram(): ByteArray? {
        val u = udp ?: throw IOException("no udp")
        val p = DatagramPacket(rxBuf, rxBuf.size)
        try { u.receive(p) } catch (_: SocketTimeoutException) { return null }
        return udpRx.open(rxBuf, p.length)
    }

    val isClosed get() = closed.get()

    fun close() {
        if (!closed.compareAndSet(false, true)) return
        try { socket.close() } catch (_: Exception) {}
        try { udp?.close() } catch (_: Exception) {}
        onClose(this)
    }

    /** Расшифровывает кадры kind 3 и отдаёт их содержимое сплошным потоком. */
    private class SealedInput(private val src: DataInputStream, private val rx: FrameCipher) : InputStream() {
        private val buf = ByteArray(65536)
        private var cur = ByteArray(0)
        private var pos = 0

        private fun fill(): Boolean {
            while (pos >= cur.size) {
                val kind = src.read()
                if (kind < 0) return false
                val len = src.readUnsignedShort()
                src.readFully(buf, 0, len)
                val head = byteArrayOf(kind.toByte(), (len shr 8).toByte(), len.toByte())
                val pt = if (kind == LinkProto.FRAME_SEALED) rx.open(head, buf, len) else null
                cur = pt ?: throw IOException("кадр не прошёл проверку подлинности")
                pos = if (pt[0].toInt() == LinkProto.INNER_STREAM) 1 else pt.size
            }
            return true
        }

        override fun read(): Int = if (fill()) cur[pos++].toInt() and 0xFF else -1

        override fun read(b: ByteArray, off: Int, len: Int): Int {
            if (len == 0) return 0
            if (!fill()) return -1
            val n = minOf(len, cur.size - pos)
            System.arraycopy(cur, pos, b, off, n)
            pos += n
            return n
        }

        override fun available() = cur.size - pos
    }
}
