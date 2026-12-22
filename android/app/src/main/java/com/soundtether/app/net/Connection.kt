package com.soundtether.app.net

import android.os.SystemClock
import com.omnitether.app.link.LinkChannel
import org.json.JSONObject
import java.io.DataInputStream
import java.io.IOException
import java.util.concurrent.LinkedBlockingQueue
import java.util.concurrent.TimeUnit
import java.util.concurrent.atomic.AtomicBoolean

/**
 * Канал звука («spk» или «mic»): кадры [kind u8][len u16][payload] внутри зашифрованного канала.
 * Чтение — в своём потоке, запись — через очередь в отдельном потоке.
 */
class Connection(
    val channel: LinkChannel,
    private val listener: Listener,
) {
    interface Listener {
        fun onJson(msg: JSONObject)
        fun onAudioFrame(data: ByteArray, len: Int)
        fun onClosed(reason: String)
    }

    private class Frame(val kind: Int, val data: ByteArray)

    private val queue = LinkedBlockingQueue<Frame>(512)
    private val closed = AtomicBoolean(false)
    private var reader: Thread? = null
    private var writer: Thread? = null

    @Volatile var lastRxMs = SystemClock.elapsedRealtime(); private set

    fun start() {
        lastRxMs = SystemClock.elapsedRealtime()
        reader = Thread({ readLoop(DataInputStream(channel.input)) }, "SoundTether-tcp-read").also { it.start() }
        writer = Thread({ writeLoop() }, "SoundTether-tcp-write").also { it.start() }
    }

    private fun readLoop(input: DataInputStream) {
        val buf = ByteArray(65536)
        var reason = "closed"
        try {
            while (!closed.get()) {
                val kind = input.readUnsignedByte()
                val len = input.readUnsignedShort()
                input.readFully(buf, 0, len)
                lastRxMs = SystemClock.elapsedRealtime()
                when (kind) {
                    Proto.FRAME_JSON -> {
                        val msg = try { JSONObject(String(buf, 0, len, Charsets.UTF_8)) } catch (e: Exception) { null }
                        if (msg != null) listener.onJson(msg)
                    }
                    Proto.FRAME_AUDIO -> listener.onAudioFrame(buf, len)
                }
            }
        } catch (e: IOException) {
            reason = e.message ?: "io error"
        } catch (e: Exception) {
            reason = e.toString()
        }
        close(reason)
    }

    private fun writeLoop() {
        try {
            while (!closed.get()) {
                val f = queue.poll(500, TimeUnit.MILLISECONDS) ?: continue
                channel.sendFrame(f.kind, f.data)
            }
        } catch (e: Exception) {
            close(e.message ?: "write error")
        }
    }

    fun sendJson(o: JSONObject) {
        if (closed.get()) return
        val b = o.toString().toByteArray(Charsets.UTF_8)
        queue.offer(Frame(Proto.FRAME_JSON, b))
    }

    fun sendAudio(data: ByteArray, len: Int) {
        if (closed.get()) return
        // если очередь забита (плохая связь), старый звук не нужен
        val f = Frame(Proto.FRAME_AUDIO, data.copyOf(len))
        if (!queue.offer(f)) { queue.poll(); queue.offer(f) }
    }

    val isClosed get() = closed.get()

    fun close(reason: String = "closed") {
        if (!closed.compareAndSet(false, true)) return
        channel.close()
        writer?.interrupt()
        listener.onClosed(reason)
    }

    /** Вежливое закрытие: отправить bye и закрыть. */
    fun bye() {
        if (closed.get()) return
        sendJson(JSONObject().put("t", "bye"))
        Thread.sleep(80)
        close("bye")
    }
}
