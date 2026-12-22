package com.omnitether.app.link

import java.math.BigInteger
import java.nio.ByteBuffer
import java.security.KeyFactory
import java.security.KeyPairGenerator
import java.security.MessageDigest
import java.security.SecureRandom
import java.security.interfaces.ECPublicKey
import java.security.spec.ECGenParameterSpec
import java.security.spec.ECPoint
import java.security.spec.ECPublicKeySpec
import java.util.Base64
import java.util.Locale
import javax.crypto.AEADBadTagException
import javax.crypto.Cipher
import javax.crypto.KeyAgreement
import javax.crypto.Mac
import javax.crypto.spec.GCMParameterSpec
import javax.crypto.spec.SecretKeySpec

/** Константы протокола OmniLink (protocol/PROTOCOL.md). */
object LinkProto {
    const val VERSION = 1
    const val PORT = 59140
    const val DISCOVER_REQUEST = "OMNITETHER_DISCOVER 1"

    const val FRAME_JSON = 1
    const val FRAME_SEALED = 3
    /** Внутри зашифрованного кадра: байты потока канала. */
    const val INNER_STREAM = 5
    const val TAG_LEN = 16
    /** Данных в одном зашифрованном кадре: длина u16 минус вид и тег. */
    const val MAX_DATA = 65535 - 1 - TAG_LEN

    const val DATAGRAM_MAGIC: Byte = 0xD7.toByte()
    const val DATAGRAM_HEADER = 9

    /**
     * Можно ли верить сообщению компьютера. keyed — ключи уже согласованы: с этого момента всё, кроме error, приходит
     * только зашифрованным, иначе «добро пожаловать» мог бы прислать любой в той же сети.
     */
    fun accepts(type: String, keyed: Boolean, sealed: Boolean): Boolean =
        if (keyed) sealed || type == "error" else type == "challenge" || type == "error"

    fun b64(b: ByteArray): String = Base64.getEncoder().encodeToString(b)
    fun fromB64(s: String?, len: Int): ByteArray? =
        try { s?.let { Base64.getDecoder().decode(it) }?.takeIf { it.size == len } } catch (_: IllegalArgumentException) { null }

    fun frame(kind: Int, data: ByteArray): ByteArray {
        val f = ByteArray(3 + data.size)
        f[0] = kind.toByte(); f[1] = (data.size shr 8).toByte(); f[2] = data.size.toByte()
        System.arraycopy(data, 0, f, 3, data.size)
        return f
    }
}

/** Ключи управляющего соединения. chan — секрет сессии, из него выводятся ключи каналов; sas — код сверки. */
class LinkKeys(val c2s: ByteArray, val s2c: ByteArray, val chan: ByteArray, val proof: ByteArray, val sas: String)

/** Ключи одного канала: поток TCP и датаграммы UDP, в каждую сторону свой. */
class ChannelKeys(val c2s: ByteArray, val s2c: ByteArray, val udpC2s: ByteArray, val udpS2c: ByteArray)

/** Рукопожатие: ECDH P-256 + HKDF-SHA256. Токен и ключ из QR по сети не передаются. */
object Handshake {
    const val NONCE_LEN = 32
    const val CHANNEL_NONCE_LEN = 16
    const val PUB_LEN = 65
    const val MODE_TOKEN = "token"
    const val MODE_PAIR = "pair"
    const val MODE_NEW = "new"

    private val rnd = SecureRandom()
    fun random(n: Int) = ByteArray(n).also { rnd.nextBytes(it) }

    fun commit(epk: ByteArray, nc: ByteArray): ByteArray = MessageDigest.getInstance("SHA-256").run { update(epk); digest(nc) }

    fun transcript(hello: ByteArray, challenge: ByteArray, epk: ByteArray, nc: ByteArray): ByteArray {
        val md = MessageDigest.getInstance("SHA-256")
        md.update(ByteBuffer.allocate(4).putInt(hello.size).array()); md.update(hello)
        md.update(ByteBuffer.allocate(4).putInt(challenge.size).array()); md.update(challenge)
        md.update(epk)
        return md.digest(nc)
    }

    private fun hmac(key: ByteArray, data: ByteArray): ByteArray =
        Mac.getInstance("HmacSHA256").run { init(SecretKeySpec(key, "HmacSHA256")); doFinal(data) }

    private fun expand(prk: ByteArray, info: String, n: Int) = hmac(prk, info.toByteArray(Charsets.US_ASCII) + byteArrayOf(1)).copyOf(n)

    /** HKDF: extract(salt = хеш рукопожатия, ikm = dh ‖ psk), expand(info = "OmniTether v1 <mode> <label>"). */
    fun derive(dh: ByteArray, mode: String, psk: String?, th: ByteArray): LinkKeys {
        val prk = hmac(th, dh + (psk?.toByteArray(Charsets.UTF_8) ?: ByteArray(0)))
        fun exp(label: String, n: Int) = expand(prk, "OmniTether v1 $mode $label", n)
        val sasNum = (ByteBuffer.wrap(exp("sas", 4)).int.toLong() and 0xFFFFFFFFL) % 1_000_000
        val sas = String.format(Locale.ROOT, "%06d", sasNum).let { it.substring(0, 3) + " " + it.substring(3) }
        return LinkKeys(exp("c2s", 32), exp("s2c", 32), exp("chan", 32), hmac(exp("proof", 32), th), sas)
    }

    /** Подпись открытия канала: доказывает знание секрета сессии. */
    fun mac(chan: ByteArray, vararg parts: String): ByteArray = hmac(chan, parts.joinToString("\n").toByteArray(Charsets.UTF_8))

    fun deriveChannel(chan: ByteArray, channel: String, nc: ByteArray, ns: ByteArray): ChannelKeys {
        val prk = hmac(nc + ns, chan)
        fun exp(label: String) = expand(prk, "OmniTether v1 ch $channel $label", 32)
        return ChannelKeys(exp("c2s"), exp("s2c"), exp("uc2s"), exp("us2c"))
    }
}

/** Временный ключ ECDH P-256, новый на каждое соединение. */
class EcdhKey {
    private val kp = KeyPairGenerator.getInstance("EC").apply { initialize(ECGenParameterSpec("secp256r1")) }.generateKeyPair()

    val public: ByteArray = (kp.public as ECPublicKey).w.let { byteArrayOf(4) + fixed32(it.affineX) + fixed32(it.affineY) }

    /** Общий секрет (координата X). Исключение, если ключ сервера негодный. */
    fun agree(peer: ByteArray): ByteArray {
        require(peer.size == Handshake.PUB_LEN && peer[0] == 4.toByte()) { "bad point" }
        val point = ECPoint(BigInteger(1, peer.copyOfRange(1, 33)), BigInteger(1, peer.copyOfRange(33, 65)))
        val pub = KeyFactory.getInstance("EC").generatePublic(ECPublicKeySpec(point, (kp.public as ECPublicKey).params))
        return KeyAgreement.getInstance("ECDH").run { init(kp.private); doPhase(pub, true); generateSecret() }
    }

    private fun fixed32(v: BigInteger): ByteArray {
        val b = v.toByteArray()
        return when {
            b.size == 32 -> b
            b.size > 32 -> b.copyOfRange(b.size - 32, b.size)
            else -> ByteArray(32 - b.size) + b
        }
    }
}

/** AES-256-GCM для TCP-кадров одного направления; nonce — счётчик кадров, AAD — 3 байта заголовка. Не потокобезопасен. */
class FrameCipher(key: ByteArray) {
    private val key = SecretKeySpec(key, "AES")
    private val cipher = Cipher.getInstance("AES/GCM/NoPadding")
    private var counter = 0L

    private fun nonce(c: Long) = ByteBuffer.allocate(12).putInt(0).putLong(c).array()

    /** Готовый кадр kind=3 с innerKind и данными внутри: prefix ‖ data[off, off+n). */
    fun seal(innerKind: Int, data: ByteArray, off: Int = 0, n: Int = data.size, prefix: ByteArray? = null): ByteArray {
        val pre = prefix?.size ?: 0
        require(pre + n <= LinkProto.MAX_DATA) { "frame too big" }
        val len = 1 + pre + n + LinkProto.TAG_LEN
        val out = ByteArray(3 + len)
        out[0] = LinkProto.FRAME_SEALED.toByte(); out[1] = (len shr 8).toByte(); out[2] = len.toByte()
        cipher.init(Cipher.ENCRYPT_MODE, key, GCMParameterSpec(128, nonce(counter++)))
        cipher.updateAAD(out, 0, 3)
        var o = 3
        o += cipher.update(byteArrayOf(innerKind.toByte()), 0, 1, out, o)
        if (prefix != null) o += cipher.update(prefix, 0, pre, out, o)
        cipher.doFinal(data, off, n, out, o)
        return out
    }

    /** Открытый текст (первый байт — innerKind) или null, если кадр подделан. */
    fun open(head: ByteArray, payload: ByteArray, len: Int): ByteArray? {
        if (len < 1 + LinkProto.TAG_LEN) return null
        val pt = try {
            cipher.init(Cipher.DECRYPT_MODE, key, GCMParameterSpec(128, nonce(counter)))
            cipher.updateAAD(head)
            cipher.doFinal(payload, 0, len)
        } catch (_: AEADBadTagException) { return null }
        counter++
        return pt
    }
}

/**
 * Датаграммы одного направления: [0xD7][cid u32][seq u32][AES-GCM(данные)][тег], nonce = 8 нулей ‖ seq.
 * Приёмник отбрасывает подделки и повторы (окно на 64 номера).
 */
class DatagramCipher(key: ByteArray, private val cid: Int) {
    private val key = SecretKeySpec(key, "AES")
    private val cipher = Cipher.getInstance("AES/GCM/NoPadding")
    private var seq = 0L
    private var last = 0L
    private var window = 0L

    private fun nonce(s: Long) = ByteBuffer.allocate(12).putLong(0).putInt(s.toInt()).array()

    /** null — номера кончились: канал нужно открыть заново (nonce не повторяем). */
    @Synchronized fun seal(data: ByteArray, off: Int = 0, n: Int = data.size): ByteArray? {
        if (seq >= 0xFFFFFFFFL) return null
        val s = ++seq
        val d = ByteArray(LinkProto.DATAGRAM_HEADER + n + LinkProto.TAG_LEN)
        ByteBuffer.wrap(d).put(LinkProto.DATAGRAM_MAGIC).putInt(cid).putInt(s.toInt())
        cipher.init(Cipher.ENCRYPT_MODE, key, GCMParameterSpec(128, nonce(s)))
        cipher.updateAAD(d, 0, LinkProto.DATAGRAM_HEADER)
        cipher.doFinal(data, off, n, d, LinkProto.DATAGRAM_HEADER)
        return d
    }

    @Synchronized fun open(d: ByteArray, len: Int): ByteArray? {
        if (len < LinkProto.DATAGRAM_HEADER + LinkProto.TAG_LEN || d[0] != LinkProto.DATAGRAM_MAGIC) return null
        val bb = ByteBuffer.wrap(d)
        if (bb.getInt(1) != cid) return null
        val s = bb.getInt(5).toLong() and 0xFFFFFFFFL
        if (s == 0L) return null
        // старые и повторные отбрасываем до расшифровки, окно двигаем — только после проверки подлинности
        if (s <= last && (last - s >= 64 || ((window ushr (last - s).toInt()) and 1L) != 0L)) return null
        val pt = try {
            cipher.init(Cipher.DECRYPT_MODE, key, GCMParameterSpec(128, nonce(s)))
            cipher.updateAAD(d, 0, LinkProto.DATAGRAM_HEADER)
            cipher.doFinal(d, LinkProto.DATAGRAM_HEADER, len - LinkProto.DATAGRAM_HEADER)
        } catch (_: AEADBadTagException) { return null }
        if (s > last) {
            val shift = s - last
            window = if (shift >= 64) 1L else (window shl shift.toInt()) or 1L
            last = s
        } else window = window or (1L shl (last - s).toInt())
        return pt
    }
}
