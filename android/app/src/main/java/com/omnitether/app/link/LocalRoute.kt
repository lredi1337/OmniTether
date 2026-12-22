package com.omnitether.app.link

import android.content.Context
import android.net.ConnectivityManager
import android.net.Network
import android.net.NetworkCapabilities
import java.net.Inet4Address
import java.net.InetSocketAddress
import java.net.Socket
import java.net.SocketTimeoutException

/**
 * Путь до компьютера по локальной сети. С включённым VPN Android отправляет всё в туннель, и компьютер «не отвечает»,
 * хотя он рядом, — поэтому соединения привязываем к той сети Wi-Fi или Ethernet, в которой находится его адрес.
 * Кабель (127.0.0.1) и раздача через USB-модем среди сетей не числятся: там привязки нет, всё идёт обычным путём.
 */
internal object LocalRoute {

    @Suppress("DEPRECATION")
    fun networks(ctx: Context): List<Network> = try {
        val cm = ctx.getSystemService(Context.CONNECTIVITY_SERVICE) as ConnectivityManager
        cm.allNetworks.filter { n ->
            val c = cm.getNetworkCapabilities(n) ?: return@filter false
            !c.hasTransport(NetworkCapabilities.TRANSPORT_VPN) &&
                (c.hasTransport(NetworkCapabilities.TRANSPORT_WIFI) || c.hasTransport(NetworkCapabilities.TRANSPORT_ETHERNET))
        }
    } catch (_: Exception) { emptyList() }

    /** Сеть, в подсети которой находится адрес. */
    fun network(ctx: Context, host: String): Network? = try {
        val cm = ctx.getSystemService(Context.CONNECTIVITY_SERVICE) as ConnectivityManager
        networks(ctx).firstOrNull { n ->
            cm.getLinkProperties(n)?.linkAddresses.orEmpty().any { la ->
                (la.address as? Inet4Address)?.hostAddress?.let { sameSubnet(it, host, la.prefixLength) } == true
            }
        }
    } catch (_: Exception) { null }

    fun vpn(ctx: Context): Boolean = try {
        val cm = ctx.getSystemService(Context.CONNECTIVITY_SERVICE) as ConnectivityManager
        cm.getNetworkCapabilities(cm.activeNetwork)?.hasTransport(NetworkCapabilities.TRANSPORT_VPN) == true
    } catch (_: Exception) { false }

    /** Соединиться с компьютером: сначала через его сеть, а если система этого не позволила — обычным путём. */
    fun dial(ctx: Context, host: String, port: Int, timeoutMs: Int): Socket {
        val net = network(ctx, host)
        if (net != null) {
            val s = Socket()
            try { net.bindSocket(s); return s.connectTo(host, port, timeoutMs) }
            catch (e: SocketTimeoutException) { close(s); throw e }
            catch (_: Exception) { close(s) }
        }
        val s = Socket()
        try { return s.connectTo(host, port, timeoutMs) } catch (e: Exception) { close(s); throw e }
    }

    private fun Socket.connectTo(host: String, port: Int, timeoutMs: Int): Socket {
        tcpNoDelay = true
        keepAlive = true
        connect(InetSocketAddress(host, port), timeoutMs)
        return this
    }

    private fun close(s: Socket) { try { s.close() } catch (_: Exception) {} }

    fun sameSubnet(a: String, b: String, prefix: Int): Boolean {
        val x = ip(a) ?: return false
        val y = ip(b) ?: return false
        val mask = if (prefix <= 0) 0 else -1 shl (32 - prefix)
        return (x and mask) == (y and mask)
    }

    private fun ip(s: String): Int? {
        val p = s.split('.').map { it.toIntOrNull()?.takeIf { v -> v in 0..255 } ?: return null }
        return if (p.size == 4) p.fold(0) { acc, v -> (acc shl 8) or v } else null
    }
}
