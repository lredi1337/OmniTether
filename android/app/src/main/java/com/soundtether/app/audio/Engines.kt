package com.soundtether.app.audio

import android.annotation.SuppressLint
import android.content.Context
import android.media.AudioAttributes
import android.media.AudioFormat
import android.media.AudioManager
import android.media.AudioRecord
import android.media.AudioTrack
import android.media.MediaRecorder
import android.media.audiofx.AcousticEchoCanceler
import android.media.audiofx.AudioEffect
import android.media.audiofx.AutomaticGainControl
import android.media.audiofx.NoiseSuppressor
import android.os.Process
import android.util.Log
import com.omnitether.app.link.LinkChannel
import com.soundtether.app.Settings
import com.soundtether.app.net.Connection
import com.soundtether.app.net.Proto
import com.soundtether.app.net.StreamParams
import kotlin.math.abs
import kotlin.math.log10
import kotlin.math.max
import kotlin.math.pow

private const val TAG = "SoundTether"

interface Engine {
    fun start()
    fun stop()
    /** Аудиопакет, пришедший по TCP (транспорт tcp). */
    fun onTcpAudio(data: ByteArray, len: Int) {}
    val levelDb: Float
    val bufferMs: Int
    val lost: Long
    var muted: Boolean
}

/** ПК → телефон: приём, джиттер-буфер, воспроизведение через AudioTrack в режиме низкой задержки. */
class SpeakerEngine(
    private val context: Context,
    private val p: StreamParams,
    private val session: Int,
    private val channel: LinkChannel,
    settings: Settings,
) : Engine {
    val receiver = AudioReceiver(p.codec, p.channels, p.frameSamples, settings.bufferMs)
    @Volatile var error: String? = null; private set
    @Volatile private var running = false
    private val threads = mutableListOf<Thread>()
    @Volatile override var muted = false
    /** Внешнее приглушение (звонок, фокус) — не путать с кнопкой Mute. */
    @Volatile var ducked = false
    @Volatile var volume = settings.volume

    private val baseMs = settings.bufferMs
    /** Экран погашен: Wi-Fi телефона отдаёт пакеты реже и пачками — держим больший запас. */
    var screenOff = false
        set(v) { if (field != v) { field = v; receiver.targetMs = if (v) maxOf(baseMs, 100) else baseMs } }

    override val levelDb get() = receiver.levelDb
    override val bufferMs get() = receiver.bufferedMs
    override val lost get() = receiver.jitter.lost

    override fun start() = synchronized(threads) {
        running = true
        if (!p.isTcp) {
            threads += Thread({ udpReceiveLoop() }, "SoundTether-udp-rx")
            threads += Thread({ helloLoop() }, "SoundTether-udp-hello")
        }
        threads += Thread({ playbackLoop() }, "SoundTether-playback")
        threads.forEach { it.start() }
    }

    /** Раз в секунду напоминаем о себе: так ПК узнаёт, куда слать звук, и держится адрес в роутере. */
    private fun helloLoop() {
        val pkt = ByteArray(Proto.HEADER_SIZE)
        Proto.writeHeader(pkt, Proto.TYPE_UDP_HELLO, p.codec, p.channels, session, 0, 0)
        while (running) {
            try { channel.sendDatagram(pkt) } catch (_: Exception) {}
            try { Thread.sleep(1000) } catch (_: InterruptedException) { break }
        }
    }

    private fun udpReceiveLoop() {
        Process.setThreadPriority(Process.THREAD_PRIORITY_URGENT_AUDIO)
        while (running) {
            try {
                val d = channel.receiveDatagram() ?: continue
                handlePacket(d, d.size)
            } catch (e: Exception) {
                if (running) Log.w(TAG, "udp rx: $e")
                if (channel.isClosed) break
                try { Thread.sleep(50) } catch (_: InterruptedException) { break } // порт ПК временно недоступен
            }
        }
    }

    override fun onTcpAudio(data: ByteArray, len: Int) = handlePacket(data, len)

    private fun handlePacket(buf: ByteArray, len: Int) {
        val h = Proto.parseHeader(buf, 0, len) ?: return
        if (h.type != Proto.TYPE_AUDIO || h.session != session) return
        receiver.put(h.seq, buf, Proto.HEADER_SIZE, len - Proto.HEADER_SIZE)
    }

    private fun createTrack(): Pair<AudioTrack, Int> {
        val am = context.getSystemService(Context.AUDIO_SERVICE) as AudioManager
        val burst = am.getProperty(AudioManager.PROPERTY_OUTPUT_FRAMES_PER_BUFFER)?.toIntOrNull()?.takeIf { it in 32..4096 } ?: 240
        val attrs = AudioAttributes.Builder()
            .setUsage(AudioAttributes.USAGE_MEDIA)
            .setContentType(AudioAttributes.CONTENT_TYPE_MUSIC)
            .build()
        val fmt = AudioFormat.Builder()
            .setSampleRate(Proto.SAMPLE_RATE)
            .setEncoding(AudioFormat.ENCODING_PCM_FLOAT)
            .setChannelMask(AudioFormat.CHANNEL_OUT_STEREO)
            .build()
        val minBuf = AudioTrack.getMinBufferSize(Proto.SAMPLE_RATE, AudioFormat.CHANNEL_OUT_STEREO, AudioFormat.ENCODING_PCM_FLOAT)
        val track = AudioTrack.Builder()
            .setAudioAttributes(attrs)
            .setAudioFormat(fmt)
            .setBufferSizeInBytes(max(minBuf, burst * 2 * 4 * 2))
            .setTransferMode(AudioTrack.MODE_STREAM)
            .setPerformanceMode(AudioTrack.PERFORMANCE_MODE_LOW_LATENCY)
            .build()
        track.play()
        return track to burst
    }

    private fun playbackLoop() {
        Process.setThreadPriority(Process.THREAD_PRIORITY_URGENT_AUDIO)
        var track: AudioTrack? = null
        try {
            var (t, burst) = createTrack()
            track = t
            var chunk = burst.coerceIn(96, 960)
            var buf = FloatArray(chunk * 2)
            while (running) {
                receiver.read(buf, chunk, Proto.SAMPLE_RATE, 2)
                val g = if (muted || ducked) 0f else volume.toDouble().pow(2.0).toFloat()
                if (g != 1f) for (i in 0 until chunk * 2) buf[i] *= g
                val r = t.write(buf, 0, chunk * 2, AudioTrack.WRITE_BLOCKING)
                if (r < 0) {
                    // устройство вывода сменилось/умерло (наушники, Bluetooth) — пересоздаём
                    Log.w(TAG, "AudioTrack write=$r, recreating")
                    try { t.release() } catch (_: Exception) {}
                    Thread.sleep(50)
                    val created = createTrack()
                    t = created.first; track = t
                    chunk = created.second.coerceIn(96, 960)
                    buf = FloatArray(chunk * 2)
                }
            }
        } catch (e: Exception) {
            Log.e(TAG, "playback", e)
            // сервис увидит ошибку и переподключится, а не будет молча «играть» тишину
            if (running) error = e.message ?: e.toString()
        } finally {
            try { track?.pause(); track?.flush(); track?.release() } catch (_: Exception) {}
        }
    }

    override fun stop() {
        running = false
        // останавливают и сессия, и onDestroy сервиса — иногда одновременно из разных потоков
        val stopping = synchronized(threads) { threads.toList().also { threads.clear() } }
        stopping.forEach { it.interrupt(); try { it.join(1000) } catch (_: Exception) {} }
    }
}

/** Телефон → ПК: запись AudioRecord, эффекты, кодирование и отправка. */
class MicEngine(
    private val context: Context,
    private val p: StreamParams,
    private val session: Int,
    private val conn: Connection,
    private val settings: Settings,
) : Engine {
    @Volatile private var running = false
    private var thread: Thread? = null
    @Volatile override var muted = false
    @Volatile override var levelDb = -100f; private set
    override val bufferMs get() = -1
    override val lost get() = 0L
    @Volatile var gainDb = settings.micGainDb
    @Volatile var error: String? = null; private set
    private var peakHold = 0f

    override fun start() {
        running = true
        thread = Thread({ recordLoop() }, "SoundTether-mic").also { it.start() }
    }

    private fun sourceId(): Int = when (settings.micSource) {
        "voice" -> MediaRecorder.AudioSource.VOICE_COMMUNICATION
        "unprocessed" -> {
            val am = context.getSystemService(Context.AUDIO_SERVICE) as AudioManager
            if (am.getProperty(AudioManager.PROPERTY_SUPPORT_AUDIO_SOURCE_UNPROCESSED) == "true")
                MediaRecorder.AudioSource.UNPROCESSED else MediaRecorder.AudioSource.VOICE_RECOGNITION
        }
        else -> MediaRecorder.AudioSource.MIC
    }

    @SuppressLint("MissingPermission")
    private fun recordLoop() {
        Process.setThreadPriority(Process.THREAD_PRIORITY_URGENT_AUDIO)
        val ch = p.channels
        val chMask = if (ch == 2) AudioFormat.CHANNEL_IN_STEREO else AudioFormat.CHANNEL_IN_MONO
        val n = p.frameSamples
        val minBuf = AudioRecord.getMinBufferSize(Proto.SAMPLE_RATE, chMask, AudioFormat.ENCODING_PCM_16BIT)
        var rec: AudioRecord? = null
        val effects = mutableListOf<AudioEffect>()
        try {
            rec = AudioRecord(sourceId(), Proto.SAMPLE_RATE, chMask, AudioFormat.ENCODING_PCM_16BIT, max(minBuf, n * ch * 2 * 4))
            if (rec.state != AudioRecord.STATE_INITIALIZED) { error = "AudioRecord init failed"; return }
            val sid = rec.audioSessionId
            if (NoiseSuppressor.isAvailable()) NoiseSuppressor.create(sid)?.let { it.enabled = settings.noiseSuppressor; effects += it }
            if (AcousticEchoCanceler.isAvailable()) AcousticEchoCanceler.create(sid)?.let { it.enabled = settings.echoCanceler; effects += it }
            if (AutomaticGainControl.isAvailable()) AutomaticGainControl.create(sid)?.let { it.enabled = settings.autoGain; effects += it }

            val enc = createEncoder(p.codec, ch, p.bitrate, music = false)
            val pcm = ShortArray(n * ch)
            val pkt = ByteArray(Proto.HEADER_SIZE + n * ch * 2 + 64)
            var seq = 0
            var ts = 0
            rec.startRecording()
            while (running) {
                var got = 0
                while (got < pcm.size && running) {
                    val r = rec.read(pcm, got, pcm.size - got, AudioRecord.READ_BLOCKING)
                    if (r < 0) throw IllegalStateException("AudioRecord.read=$r")
                    got += r
                }
                if (!running) break

                val g = 10f.pow(gainDb / 20f)
                var peak = 0
                if (muted) java.util.Arrays.fill(pcm, 0)
                else for (i in pcm.indices) {
                    val v = (pcm[i] * g).toInt().coerceIn(-32768, 32767)
                    pcm[i] = v.toShort()
                    val a = abs(v); if (a > peak) peak = a
                }
                val pk = peak / 32768f
                peakHold = max(pk, peakHold * 0.85f)
                levelDb = if (peakHold > 1e-5f) 20f * log10(peakHold) else -100f

                val len = try { enc.encode(pcm, n, pkt, Proto.HEADER_SIZE) } catch (e: Exception) { 0 }
                if (len <= 0) continue
                Proto.writeHeader(pkt, Proto.TYPE_AUDIO, enc.codecId, ch, session, seq, ts)
                seq++; ts += n
                val total = Proto.HEADER_SIZE + len
                if (p.isTcp) conn.sendAudio(pkt, total)
                else try { conn.channel.sendDatagram(pkt, 0, total) } catch (_: Exception) {}
            }
        } catch (e: Exception) {
            Log.e(TAG, "mic", e)
            error = e.message ?: e.toString()
        } finally {
            effects.forEach { try { it.release() } catch (_: Exception) {} }
            try { rec?.stop() } catch (_: Exception) {}
            try { rec?.release() } catch (_: Exception) {}
        }
    }

    override fun stop() {
        running = false
        thread?.let { it.interrupt(); try { it.join(1000) } catch (_: Exception) {} }
        thread = null
    }
}
