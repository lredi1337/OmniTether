package com.soundtether.app.audio

import com.soundtether.app.net.Proto
import kotlin.math.abs
import kotlin.math.log10
import kotlin.math.max
import kotlin.math.min
import kotlin.math.pow

/**
 * Джиттер-буфер закодированных кадров по seq. put() — сетевой поток, pull() — аудиопоток.
 */
class JitterBuffer {
    companion object { const val MAX_PAYLOAD = 4096 }
    enum class Pull { PACKET, LOST, EMPTY }

    private val slots = 512
    private val mask = slots - 1
    private val data = Array(slots) { ByteArray(1500) }
    private val lens = IntArray(slots)
    private val seqs = IntArray(slots)
    private val full = BooleanArray(slots)
    private var started = false
    private var next = 0
    private var maxSeq = 0
    private var count = 0

    @Volatile var received = 0L; private set
    @Volatile var lost = 0L; private set
    @Volatile var late = 0L; private set

    @Synchronized fun put(seq: Int, src: ByteArray, off: Int, len: Int) {
        if (len < 0 || len > MAX_PAYLOAD) return // крупнее кадра не бывает: мусор, иначе pull упадёт
        received++
        if (!started) { started = true; next = seq; maxSeq = seq }
        val d = seq - next
        if (d < 0) {
            if (d < -1000) reset(seq) else { late++; return }
        } else if (d >= slots) reset(seq)
        val s = seq and mask
        if (full[s] && seqs[s] == seq) return
        if (data[s].size < len) data[s] = ByteArray(len)
        System.arraycopy(src, off, data[s], 0, len)
        lens[s] = len
        seqs[s] = seq
        if (!full[s]) count++
        full[s] = true
        if (count == 1 || seq - maxSeq > 0) maxSeq = seq
    }

    private fun reset(seq: Int) {
        full.fill(false); count = 0; next = seq; maxSeq = seq
    }

    @Synchronized fun clear() { full.fill(false); count = 0; started = false }

    val pendingFrames: Int @Synchronized get() = if (count == 0) 0 else maxSeq - next + 1

    /** Результат и длина данных в out (через lenOut[0]). */
    @Synchronized fun pull(out: ByteArray, lenOut: IntArray): Pull {
        if (!started || count == 0) return Pull.EMPTY
        val s = next and mask
        if (full[s] && seqs[s] == next) {
            val l = lens[s]
            System.arraycopy(data[s], 0, out, 0, l)
            lenOut[0] = l
            full[s] = false
            count--
            next++
            return Pull.PACKET
        }
        next++
        lost++
        return Pull.LOST
    }
}

/**
 * Приём: джиттер-буфер → декодер → FIFO → адаптивный ресемплер (компенсация дрейфа часов).
 * Алгоритм совпадает с серверным (PROTOCOL.md, раздел 5).
 */
class AudioReceiver(codec: Byte, private val ch: Int, frameSamples: Int, targetMs: Int) {
    val jitter = JitterBuffer()
    private val dec = createDecoder(codec, ch)
    private val pkt = ByteArray(JitterBuffer.MAX_PAYLOAD)
    private val lenOut = IntArray(1)
    private val decBuf = ShortArray(MAX_FRAME_SAMPLES * ch)

    private val fifoCap = Proto.SAMPLE_RATE * 2
    private val fifo = FloatArray(fifoCap * ch)
    private var fifoRead = 0
    private var fifoCount = 0

    private var lastFrameSamples = frameSamples
    private var playing = false
    private var plcRun = 0
    private var frac = 0.0
    @Volatile var ratio = 1.0; private set
    private var integ = 0.0
    private var ema = 0.0
    private var emaInit = false
    private var sinceAdjust = 0L
    private var fade = 1f
    private var peakHold = 0f

    @Volatile var targetMs = targetMs.coerceIn(10, 500)
    @Volatile private var gain = 1f
    @Volatile var levelDb = -100f; private set
    @Volatile var underruns = 0L; private set

    fun setGainDb(db: Float) { gain = 10f.pow(db / 20f) }
    fun setGainLinear(g: Float) { gain = g }

    fun put(seq: Int, src: ByteArray, off: Int, len: Int) = jitter.put(seq, src, off, len)

    val fillFrames: Int get() = jitter.pendingFrames * lastFrameSamples + fifoCount
    val bufferedMs: Int get() = fillFrames * 1000 / Proto.SAMPLE_RATE

    private val targetFrames get() = max(targetMs * Proto.SAMPLE_RATE / 1000, lastFrameSamples * 2)

    /** Заполняет dst (interleaved float, outCh каналов, outRate Гц) ровно outFrames кадрами. */
    fun read(dst: FloatArray, outFrames: Int, outRate: Int, outCh: Int) {
        java.util.Arrays.fill(dst, 0, outFrames * outCh, 0f)
        val target = targetFrames
        if (!playing) {
            if (fillFrames >= target) {
                playing = true; frac = 0.0; fade = 0f
                // после провала в сети пакеты приходят пачкой: начинаем с целевой задержки, а не со всего накопленного
                if (fillFrames > target + lastFrameSamples) shrink(target)
                resetDrift()
            } else { updateLevel(0f); return }
        }
        // выбрасываем лишнее сразу: подстройка скорости (±0,5 %) съедала бы его минутами
        if (fillFrames > target * 3 + lastFrameSamples * 2) shrink(target)

        val step = Proto.SAMPLE_RATE.toDouble() / outRate * ratio
        val g = gain
        var peak = 0f
        var i = 0
        while (i < outFrames) {
            while (fifoCount < 2) if (!refill()) break
            if (fifoCount < 2) break
            val a = fifoRead * ch
            val b = ((fifoRead + 1) % fifoCap) * ch
            val t = frac.toFloat()
            var l = fifo[a] + (fifo[b] - fifo[a]) * t
            var r = if (ch == 2) fifo[a + 1] + (fifo[b + 1] - fifo[a + 1]) * t else l
            if (fade < 1f) { fade = min(1f, fade + 1f / 240f); l *= fade; r *= fade }
            l = (l * g).coerceIn(-1f, 1f); r = (r * g).coerceIn(-1f, 1f)
            val p = max(abs(l), abs(r)); if (p > peak) peak = p
            val o = i * outCh
            if (outCh == 1) dst[o] = (l + r) * 0.5f else { dst[o] = l; dst[o + 1] = r }
            frac += step
            while (frac >= 1.0 && fifoCount > 0) { pop(1); frac -= 1.0 }
            i++
        }
        if (i < outFrames) { playing = false; underruns++; resetDrift() }
        updateLevel(peak)
        adjustDrift(outFrames, outRate, target)
    }

    private fun adjustDrift(outFrames: Int, outRate: Int, target: Int) {
        val fill = fillFrames.toDouble()
        if (!emaInit) { ema = fill; emaInit = true } else ema += 0.05 * (fill - ema)
        sinceAdjust += outFrames
        if (sinceAdjust < outRate / 10) return
        val dt = sinceAdjust.toDouble() / outRate
        sinceAdjust = 0
        val err = (ema - target) / target
        val raw = 0.003 * err + 0.0003 * integ
        // копим поправку, только пока регулятор не упёрся в предел: иначе после лага он ещё долго тянул бы в одну сторону
        if (abs(raw) < MAX_ADJUST) integ = (integ + err * dt).coerceIn(-5.0, 5.0)
        ratio = 1.0 + raw.coerceIn(-MAX_ADJUST, MAX_ADJUST)
    }

    private fun resetDrift() { emaInit = false; integ = 0.0; ratio = 1.0; sinceAdjust = 0 }

    private companion object { const val MAX_ADJUST = 0.005 }

    private fun refill(): Boolean {
        val n: Int = when (jitter.pull(pkt, lenOut)) {
            JitterBuffer.Pull.PACKET -> {
                val k = try { dec.decode(pkt, 0, lenOut[0], decBuf) } catch (e: Exception) { dec.conceal(decBuf, lastFrameSamples) }
                if (k > 0) lastFrameSamples = k
                plcRun = 0
                k
            }
            JitterBuffer.Pull.LOST -> safeConceal()
            JitterBuffer.Pull.EMPTY -> {
                if (plcRun >= 2) return false
                plcRun++
                safeConceal()
            }
        }
        if (n <= 0) return false
        push(n)
        return true
    }

    private fun safeConceal(): Int = try { dec.conceal(decBuf, lastFrameSamples) } catch (e: Exception) { 0 }

    private fun push(frames: Int) {
        if (fifoCount + frames > fifoCap) pop(fifoCount + frames - fifoCap)
        var w = (fifoRead + fifoCount) % fifoCap
        val k = 1f / 32768f
        for (f in 0 until frames) {
            val d = w * ch; val s = f * ch
            fifo[d] = decBuf[s] * k
            if (ch == 2) fifo[d + 1] = decBuf[s + 1] * k
            w = (w + 1) % fifoCap
        }
        fifoCount += frames
    }

    private fun pop(frames: Int) {
        val n = min(frames, fifoCount)
        fifoRead = (fifoRead + n) % fifoCap
        fifoCount -= n
    }

    private fun shrink(toFrames: Int) {
        var excess = fillFrames - toFrames
        val fromFifo = min(excess, max(0, fifoCount - 2))
        pop(fromFifo)
        excess -= fromFifo
        while (excess > 0 && jitter.pendingFrames > 0) {
            val n = when (jitter.pull(pkt, lenOut)) {
                JitterBuffer.Pull.PACKET -> try { dec.decode(pkt, 0, lenOut[0], decBuf).also { if (it > 0) lastFrameSamples = it } } catch (e: Exception) { lastFrameSamples }
                else -> { safeConceal(); lastFrameSamples }
            }
            excess -= max(n, 1)
        }
        resetDrift()
    }

    private fun updateLevel(peak: Float) {
        peakHold = max(peak, peakHold * 0.85f)
        levelDb = if (peakHold > 1e-5f) 20f * log10(peakHold) else -100f
    }
}
