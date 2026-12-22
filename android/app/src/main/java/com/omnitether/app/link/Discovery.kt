package com.omnitether.app.link

import android.content.Context
import android.net.ConnectivityManager
import android.net.wifi.WifiManager
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.isActive
import kotlinx.coroutines.withContext
import org.json.JSONObject
import java.io.DataInputStream
import java.net.DatagramPacket
import java.net.DatagramSocket
import java.net.Inet4Address
import java.net.InetAddress
import java.net.InetSocketAddress
import java.net.NetworkInterface
import java.net.Socket
import java.net.SocketTimeoutException

/**
 * Компьютер с OmniTether. id — постоянный идентификатор ПК (известен после поиска или подключения),
 * pairKey — одноразовый ключ сопряжения из QR-кода, только в памяти.
 */
data class Pc(
    val name: String,
    val host: String,
    val port: Int = LinkProto.PORT,
    val id: String = "",
    val via: String = "Wi-Fi",
    val pairKey: String? = null,
)

/** Адреса локальной сети: к ним можно подключаться по ссылке omnitether:// и сопрягаться ключом из QR-кода. */
object LocalNet {
    /**
     * Только IPv4 цифрами (без DNS) из частных диапазонов: 10/8, 172.16/12, 192.168/16, 169.254/16 —
     * Wi-Fi, USB-модем, прямое соединение. Программа на ПК кладёт в QR-код только такие адреса.
     */
    fun isLocalIpv4(host: String): Boolean {
        val parts = host.split('.')
        if (parts.size != 4) return false
        val b = parts.map { p ->
            if (p.isEmpty() || p.length > 3 || !p.all { it in '0'..'9' } || (p.length > 1 && p[0] == '0')) return false
            p.toInt().takeIf { it <= 255 } ?: return false
        }
        return b[0] == 10 ||
            (b[0] == 172 && b[1] in 16..31) ||
            (b[0] == 192 && b[1] == 168) ||
            (b[0] == 169 && b[1] == 254)
    }
}

/** Поиск компьютеров UDP-broadcast'ом и по USB (см. PROTOCOL.md, раздел 1). */
object Discovery {

    /** По USB (adb reverse) широковещания нет: спрашиваем компьютер напрямую. */
    private fun usb(): Pc? = try {
        Socket().use { s ->
            s.connect(InetSocketAddress("127.0.0.1", LinkProto.PORT), 300)
            s.soTimeout = 800
            s.getOutputStream().write(LinkProto.frame(LinkProto.FRAME_JSON, "{\"t\":\"who\"}".toByteArray()))
            val input = DataInputStream(s.getInputStream())
            input.readUnsignedByte()
            val o = JSONObject(String(ByteArray(input.readUnsignedShort()).also(input::readFully), Charsets.UTF_8))
            if (o.optString("t") != "server") null
            else Pc(o.optString("name", "USB"), "127.0.0.1", LinkProto.PORT, o.optString("id"), "USB-отладка")
        }
    } catch (_: Exception) { null }

    suspend fun scan(context: Context, listenMs: Int = 1200): List<Pc> = withContext(Dispatchers.IO) {
        val found = LinkedHashMap<String, Pc>()
        usb()?.let { found[it.host] = it }
        val wifi = context.applicationContext.getSystemService(Context.WIFI_SERVICE) as WifiManager
        val lock = wifi.createMulticastLock("omnitether-discovery").apply { setReferenceCounted(false) }
        try {
            lock.acquire()
            // общий сокет — для кабеля, и по одному на каждую сеть Wi-Fi/Ethernet, чтобы поиск работал и с включённым VPN
            val socks = mutableListOf(DatagramSocket())
            try {
                for (n in LocalRoute.networks(context)) {
                    val s = DatagramSocket()
                    try { n.bindSocket(s); socks += s } catch (_: Exception) { s.close() }
                }
                val req = LinkProto.DISCOVER_REQUEST.toByteArray(Charsets.US_ASCII)
                val to = broadcastAddresses(context)
                // USB-модем: broadcast в rndis/ncm доходит не везде — опрашиваем каждый адрес подсети
                val tether = tetherSubnets()
                for (s in socks) {
                    s.broadcast = true
                    s.soTimeout = 200 / socks.size
                    for (addr in to) try { s.send(DatagramPacket(req, req.size, addr, LinkProto.PORT)) } catch (_: Exception) {}
                }
                for (t in tether) for (host in t.hosts()) {
                    try { socks[0].send(DatagramPacket(req, req.size, host, LinkProto.PORT)) } catch (_: Exception) {}
                }
                val buf = ByteArray(2048)
                val deadline = System.currentTimeMillis() + listenMs
                var turn = 0
                while (isActive && System.currentTimeMillis() < deadline) {
                    val p = DatagramPacket(buf, buf.size)
                    try { socks[turn++ % socks.size].receive(p) } catch (_: SocketTimeoutException) { continue }
                    try {
                        val o = JSONObject(String(p.data, 0, p.length, Charsets.UTF_8))
                        if (o.optString("t") != "server") continue
                        val host = p.address.hostAddress ?: continue
                        found[host] = Pc(
                            name = o.optString("name", host), host = host,
                            port = o.optInt("port").takeIf { it in 1..65535 } ?: LinkProto.PORT, id = o.optString("id"),
                            via = if (tether.any { it.contains(p.address) }) Tether.VIA else "Wi-Fi",
                        )
                    } catch (_: Exception) {}
                }
            } finally { socks.forEach { it.close() } }
        } catch (_: Exception) {
        } finally {
            try { lock.release() } catch (_: Exception) {}
        }
        // один ПК может найтись несколькими путями: первым — самый быстрый (модем, отладка, Wi-Fi)
        found.values.sortedBy { when { it.via == Tether.VIA -> 0; it.host == "127.0.0.1" -> 1; else -> 2 } }
    }

    class Subnet(private val ip: Int, private val prefix: Int) {
        private val mask = if (prefix == 0) 0 else -1 shl (32 - prefix)
        fun contains(a: InetAddress): Boolean {
            val b = (a as? Inet4Address)?.address ?: return false
            return (toInt(b) and mask) == (ip and mask)
        }
        fun hosts(): List<InetAddress> {
            if (prefix < 24) return listOf(toAddr(ip or mask.inv()))
            val net = ip and mask
            val n = mask.inv()
            return (1 until n).map { net or it }.filter { it != ip }.map(::toAddr) + toAddr(net or n)
        }
    }

    private fun toInt(b: ByteArray) = b.fold(0) { acc, x -> (acc shl 8) or (x.toInt() and 0xFF) }
    private fun toAddr(v: Int) = InetAddress.getByAddress(byteArrayOf((v ushr 24).toByte(), (v ushr 16).toByte(), (v ushr 8).toByte(), v.toByte()))

    private val TETHER_PREFIXES = listOf("rndis", "ncm", "usb", "eth")

    fun tetherSubnets(): List<Subnet> {
        val out = mutableListOf<Subnet>()
        try {
            for (ni in NetworkInterface.getNetworkInterfaces()?.toList().orEmpty()) {
                val name = ni.name ?: continue
                if (!ni.isUp || ni.isLoopback || TETHER_PREFIXES.none { name.startsWith(it) }) continue
                for (ia in ni.interfaceAddresses) {
                    val a = ia.address as? Inet4Address ?: continue
                    out.add(Subnet(toInt(a.address), ia.networkPrefixLength.toInt()))
                }
            }
        } catch (_: Exception) {}
        return out
    }

    private fun broadcastAddresses(context: Context): List<InetAddress> {
        val list = mutableListOf<InetAddress>(InetAddress.getByName("255.255.255.255"))
        try {
            val cm = context.getSystemService(Context.CONNECTIVITY_SERVICE) as ConnectivityManager
            @Suppress("DEPRECATION")
            for (net in cm.allNetworks) {
                val lp = cm.getLinkProperties(net) ?: continue
                for (la in lp.linkAddresses) {
                    val a = la.address as? Inet4Address ?: continue
                    if (a.isLoopbackAddress) continue
                    val prefix = la.prefixLength
                    val ip = toInt(a.address)
                    val mask = if (prefix == 0) 0 else -1 shl (32 - prefix)
                    list.add(toAddr(ip or mask.inv()))
                }
            }
        } catch (_: Exception) {}
        try {
            for (ni in NetworkInterface.getNetworkInterfaces()?.toList().orEmpty()) {
                if (!ni.isUp || ni.isLoopback) continue
                for (ia in ni.interfaceAddresses) ia.broadcast?.let { list.add(it) }
            }
        } catch (_: Exception) {}
        return list.distinct()
    }
}
