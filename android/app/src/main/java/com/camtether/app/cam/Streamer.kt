package com.camtether.app.cam

import android.Manifest
import android.annotation.SuppressLint
import android.content.Context
import android.content.pm.PackageManager
import android.graphics.SurfaceTexture
import android.hardware.camera2.CameraAccessException
import android.hardware.camera2.CameraCaptureSession
import android.hardware.camera2.CameraCharacteristics
import android.hardware.camera2.CameraDevice
import android.hardware.camera2.CameraManager
import android.hardware.camera2.CaptureRequest
import android.media.MediaCodec
import android.media.MediaCodecInfo
import android.media.MediaFormat
import android.net.wifi.WifiManager
import android.os.Build
import android.os.Bundle
import android.os.PowerManager
import android.os.Handler
import android.os.HandlerThread
import android.os.SystemClock
import android.util.Log
import android.util.Range
import android.util.Size
import android.view.Surface
import com.camtether.app.Settings
import com.camtether.app.net.Remote
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.StateFlow
import org.json.JSONArray
import org.json.JSONObject
import kotlin.math.abs

/**
 * Камера телефона → H.264 → компьютер.
 * Camera2 отдаёт кадры сразу в два места: в превью на экране и во входную поверхность аппаратного
 * кодировщика MediaCodec. Готовые кадры уходят в [Remote.sendVideo]. Всё управление — в одном потоке.
 *
 * Кодировщик получает кадры так, как их видит матрица (обычно «лёжа»), поэтому поворот не делаем сами,
 * а сообщаем ПК (`rot`): он поворачивает картинку при выводе в виртуальную камеру — бесплатно и без задержки.
 */
object Streamer {

    data class Info(
        val running: Boolean = false,
        val error: String? = null,
        val facing: String = "back",
        val cams: List<String> = emptyList(),
        val hasTorch: Boolean = false,
        val torch: Boolean = false,
        val width: Int = 0,
        val height: Int = 0,
        val fps: Int = 0,
        val bitrate: Int = 0,
        /** Сколько градусов по часовой повернуть кадр кодировщика, чтобы он стал прямым. */
        val rot: Int = 0,
        /** Соотношение сторон превью на экране (ширина/высота, когда телефон стоит вертикально). */
        val previewAspect: Float = 9f / 16f,
        val zoom: Float = 1f,
        val maxZoom: Float = 1f,
        /** Пауза: на ПК камеру сейчас никто не открыл — камера телефона выключена. */
        val standby: Boolean = false,
        /** Битрейт сейчас (подстраивается под сеть и нагрев), бит/с. */
        val currentBitrate: Int = 0,
        /** Телефон перегрет — качество снижено. */
        val hot: Boolean = false,
    )

    private const val TAG = "CamTether"

    private val _info = MutableStateFlow(Info())
    val info: StateFlow<Info> = _info

    private val thread = HandlerThread("CamTether-cam").apply { start() }
    private val handler = Handler(thread.looper)

    // всё ниже — только в потоке handler
    private lateinit var settings: Settings
    private lateinit var cm: CameraManager
    private var wanted = false
    private var preview: SurfaceTexture? = null
    private var gen = 0
    private var device: CameraDevice? = null
    private var session: CameraCaptureSession? = null
    private var codec: MediaCodec? = null
    private var codecSurface: Surface? = null
    private var previewSurface: Surface? = null
    private var sensorOrientation = 90
    private var deviceOrientation = 0
    private var fpsRange: Range<Int>? = null
    private var stabMode = CaptureRequest.CONTROL_VIDEO_STABILIZATION_MODE_OFF
    private var lastKeyReq = 0L
    private var retries = 0
    private var csd: ByteArray? = null
    private var activeArray: android.graphics.Rect? = null
    /** ПК хочет видео (кто-то открыл камеру или окно с превью). До первого ответа ПК — да. */
    private var demand = true

    // адаптивный битрейт: начинаем с цели, при перегрузке сети — вниз, когда сеть свободна — обратно вверх
    private var targetBitrate = 0
    private var curBitrate = 0
    private var calmSeconds = 0
    private var thermalCap = 1.0
    private var wifiLock: WifiManager.WifiLock? = null
    private val abrTick = object : Runnable {
        override fun run() {
            adaptBitrate()
            handler.postDelayed(this, 1000)
        }
    }

    fun init(settings: Settings) {
        handler.post {
            // объект живёт дольше активности (её пересоздают при каждом входе в приложение): подстройку битрейта
            // и слежение за нагревом запускаем один раз, иначе их копии множились бы
            if (!::settings.isInitialized) {
                this.settings = settings
                cm = settings.context.getSystemService(Context.CAMERA_SERVICE) as CameraManager
                _info.value = _info.value.copy(facing = settings.facing, cams = listCams())
                handler.post(abrTick)
                watchThermal()
            }
        }
        Remote.onKeyframeNeeded = { requestKeyframe() }
        Remote.onDemand = { on -> setDemand(on) }
        Remote.onCommand = { m ->
            when (m.optString("t")) {
                "cam" -> switchCamera(m.optString("facing"))
                "torch" -> setTorch(m.optBoolean("on"))
            }
        }
    }

    /** Начать трансляцию (экран камеры открыт и приложение на переднем плане). */
    fun start() = handler.post { wanted = true; demand = Remote.demand; retries = 0; restart() }

    /** ПК включает или ставит на паузу камеру (её никто не смотрит — бережём батарею и не греем телефон). */
    private fun setDemand(on: Boolean) = handler.post {
        if (demand == on) return@post
        demand = on
        if (!wanted) return@post
        if (on) { retries = 0; restart() }
        else {
            closeAll()
            _info.value = _info.value.copy(running = false, standby = true, error = null, torch = false)
            publishStream()
        }
    }

    /** Остановить и освободить камеру. */
    fun stop() = handler.post {
        wanted = false
        closeAll()
        _info.value = _info.value.copy(running = false, error = null, standby = false)
        publishStream()
    }

    /** Поверхность превью появилась/исчезла (TextureView). */
    fun setPreview(st: SurfaceTexture?) = handler.post {
        if (preview === st) return@post
        preview = st
        if (wanted) restart()
    }

    /** Настройки изменились — перезапустить с новым размером/частотой/битрейтом. */
    fun reconfigure() = handler.post { if (wanted) restart() }

    fun switchCamera(facing: String? = null) = handler.post {
        val cur = _info.value.facing
        val next = facing?.takeIf { it == "front" || it == "back" } ?: if (cur == "front") "back" else "front"
        if (next == cur || next !in listCams()) return@post
        settings.facing = next
        _info.value = _info.value.copy(facing = next, torch = false)
        if (wanted) restart()
    }

    fun setTorch(on: Boolean) = handler.post {
        if (!_info.value.hasTorch) return@post
        _info.value = _info.value.copy(torch = on)
        repeat()
        publishStream()
    }

    fun setZoom(z: Float) = handler.post {
        val i = _info.value
        val nz = z.coerceIn(1f, i.maxZoom)
        if (abs(nz - i.zoom) < 0.01f) return@post
        _info.value = i.copy(zoom = nz)
        repeat()
    }

    /** Ориентация телефона в градусах (0, 90, 180, 270) — от датчика, а не от поворота экрана: автоповорот может быть выключен. */
    fun setDeviceOrientation(deg: Int) = handler.post {
        if (deg == deviceOrientation) return@post
        deviceOrientation = deg
        val rot = computeRot()
        if (rot != _info.value.rot) {
            _info.value = _info.value.copy(rot = rot)
            publishStream()
        }
    }

    fun requestKeyframe() = handler.post {
        val c = codec ?: return@post
        val now = SystemClock.elapsedRealtime()
        if (now - lastKeyReq < 250) return@post
        lastKeyReq = now
        try { c.setParameters(Bundle().apply { putInt(MediaCodec.PARAMETER_KEY_REQUEST_SYNC_FRAME, 0) }) } catch (_: Exception) {}
    }

    // ───────── запуск ─────────

    private fun listCams(): List<String> = try {
        val l = mutableListOf<String>()
        for (id in cm.cameraIdList) {
            when (cm.getCameraCharacteristics(id).get(CameraCharacteristics.LENS_FACING)) {
                CameraCharacteristics.LENS_FACING_BACK -> if ("back" !in l) l += "back"
                CameraCharacteristics.LENS_FACING_FRONT -> if ("front" !in l) l += "front"
            }
        }
        listOf("back", "front").filter { it in l }
    } catch (_: Exception) { emptyList() }

    private fun computeRot(): Int =
        if (_info.value.facing == "front") (sensorOrientation - deviceOrientation + 360) % 360
        else (sensorOrientation + deviceOrientation) % 360

    private fun fail(msg: String, retry: Boolean) {
        Log.w(TAG, msg)
        closeAll()
        _info.value = _info.value.copy(running = false, error = msg)
        publishStream()
        if (retry && wanted) {
            // камеру держит другое приложение — пробуем, пока не освободится, но всё реже
            val wait = if (retries++ < 20) 1500L else 5000L
            val g = gen
            handler.postDelayed({ if (wanted && g == gen) restart() }, wait)
        }
    }

    @SuppressLint("MissingPermission")
    private fun restart() {
        closeAll()
        if (!demand) { _info.value = _info.value.copy(running = false, standby = true); publishStream(); return }
        _info.value = _info.value.copy(standby = false)
        val my = ++gen
        if (settings.context.checkSelfPermission(Manifest.permission.CAMERA) != PackageManager.PERMISSION_GRANTED) {
            _info.value = _info.value.copy(running = false, error = "Нет доступа к камере")
            publishStream()
            return
        }
        val cams = listCams()
        if (cams.isEmpty()) { fail("Камера не найдена", false); return }
        var facing = _info.value.facing
        if (facing !in cams) facing = cams[0]
        val lens = if (facing == "front") CameraCharacteristics.LENS_FACING_FRONT else CameraCharacteristics.LENS_FACING_BACK
        val id = try {
            cm.cameraIdList.firstOrNull { cm.getCameraCharacteristics(it).get(CameraCharacteristics.LENS_FACING) == lens }
        } catch (e: Exception) { null } ?: run { fail("Камера недоступна", true); return }

        val ch = cm.getCameraCharacteristics(id)
        val map = ch.get(CameraCharacteristics.SCALER_STREAM_CONFIGURATION_MAP) ?: run { fail("Камера недоступна", true); return }
        sensorOrientation = ch.get(CameraCharacteristics.SENSOR_ORIENTATION) ?: 90
        activeArray = ch.get(CameraCharacteristics.SENSOR_INFO_ACTIVE_ARRAY_SIZE)
        val maxZoom = (ch.get(CameraCharacteristics.SCALER_AVAILABLE_MAX_DIGITAL_ZOOM) ?: 1f).coerceAtMost(8f)
        val hasTorch = ch.get(CameraCharacteristics.FLASH_INFO_AVAILABLE) == true

        // размер: ближайший к выбранной высоте, по возможности 16:9 (как у веб-камеры)
        val sizes = (map.getOutputSizes(MediaCodec::class.java) ?: emptyArray())
            .filter { s -> map.getOutputSizes(SurfaceTexture::class.java)?.any { it == s } != false }
            .filter { it.width <= 1920 && it.height <= 1088 && it.width % 2 == 0 && it.height % 2 == 0 && it.width >= it.height }
        val avc = encoderCaps()
        val targetH = settings.resolution
        val size = sizes
            .filter { avc?.videoCapabilities?.isSizeSupported(it.width, it.height) != false }
            .minByOrNull { abs(it.height - targetH) * 4f + abs(it.width.toFloat() / it.height - 16f / 9f) * 1000f }
            ?: run { fail("Камера не поддерживает нужный размер кадра", false); return }

        // частота: точный диапазон [f, f], иначе ближайший с верхней границей f; 60 к/с — если камера тянет
        var fps = settings.fps
        val minDur = map.getOutputMinFrameDuration(MediaCodec::class.java, size)
        // с запасом: 60 к/с камера часто объявляет как 59,9
        if (minDur > 0 && 1e9 / minDur < fps - 1) fps = 30
        val ranges = ch.get(CameraCharacteristics.CONTROL_AE_AVAILABLE_TARGET_FPS_RANGES) ?: emptyArray()
        var range = ranges.filter { it.upper == fps }.maxByOrNull { it.lower }
        if (range == null && fps > 30) { fps = 30; range = ranges.filter { it.upper == 30 }.maxByOrNull { it.lower } }
        if (range == null) range = ranges.filter { it.upper <= fps }.maxByOrNull { it.upper * 1000 + it.lower }
        if (range != null) fps = range.upper
        fpsRange = range

        val stabModes = ch.get(CameraCharacteristics.CONTROL_AVAILABLE_VIDEO_STABILIZATION_MODES) ?: intArrayOf()
        stabMode = if (settings.stabilization && CaptureRequest.CONTROL_VIDEO_STABILIZATION_MODE_ON in stabModes)
            CaptureRequest.CONTROL_VIDEO_STABILIZATION_MODE_ON else CaptureRequest.CONTROL_VIDEO_STABILIZATION_MODE_OFF

        val bitrate = settings.bitrate(size.width, size.height, fps)
        // после перезапуска (смена камеры, пауза) начинаем с того, что сеть уже вытягивала
        targetBitrate = bitrate
        curBitrate = if (curBitrate in 1 until bitrate) maxOf(curBitrate, bitrate / 2) else bitrate
        curBitrate = minOf(curBitrate, (bitrate * thermalCap).toInt())
        calmSeconds = 0
        val prev = _info.value
        _info.value = prev.copy(
            facing = facing, cams = cams, hasTorch = hasTorch, torch = prev.torch && hasTorch && prev.facing == facing,
            width = size.width, height = size.height, fps = fps, bitrate = bitrate, error = null,
            previewAspect = if (sensorOrientation % 180 == 90) size.height.toFloat() / size.width else size.width.toFloat() / size.height,
            zoom = prev.zoom.coerceIn(1f, maxZoom), maxZoom = maxZoom,
        )
        _info.value = _info.value.copy(rot = computeRot())

        // кодировщик
        try { startEncoder(my, size, fps, curBitrate, true) } catch (e: Exception) {
            // некоторые кодировщики не принимают профиль High или режим низкой задержки — пробуем попроще
            Log.w(TAG, "encoder (tuned): ${e.message}")
            try { closeCodec(); startEncoder(my, size, fps, curBitrate, false) } catch (e2: Exception) {
                fail("Не удалось запустить кодировщик H.264: ${e2.message}", false); return
            }
        }
        _info.value = _info.value.copy(currentBitrate = curBitrate)
        acquireWifi()
        preview?.let {
            it.setDefaultBufferSize(size.width, size.height)
            previewSurface = Surface(it)
        }

        try {
            cm.openCamera(id, object : CameraDevice.StateCallback() {
                override fun onOpened(cd: CameraDevice) {
                    if (my != gen) { cd.close(); return }
                    device = cd
                    createSession(my, cd)
                }
                override fun onDisconnected(cd: CameraDevice) {
                    cd.close()
                    if (my == gen) fail("Камеру забрало другое приложение", true)
                }
                override fun onError(cd: CameraDevice, error: Int) {
                    cd.close()
                    if (my == gen) fail(cameraError(error), error != ERROR_CAMERA_DISABLED)
                }
            }, handler)
        } catch (e: CameraAccessException) {
            fail("Камера недоступна: ${e.message}", true)
        } catch (e: SecurityException) {
            fail("Нет доступа к камере", false)
        }
    }

    private fun cameraError(e: Int) = when (e) {
        CameraDevice.StateCallback.ERROR_CAMERA_IN_USE, CameraDevice.StateCallback.ERROR_MAX_CAMERAS_IN_USE -> "Камера занята другим приложением"
        CameraDevice.StateCallback.ERROR_CAMERA_DISABLED -> "Камера отключена политикой устройства"
        else -> "Ошибка камеры ($e)"
    }

    private var avcCaps: MediaCodecInfo.CodecCapabilities? = null

    /** Возможности того кодировщика, который Android выберет сам, а не первого в списке: их может быть несколько. */
    private fun encoderCaps(): MediaCodecInfo.CodecCapabilities? = avcCaps ?: try {
        val c = MediaCodec.createEncoderByType(MediaFormat.MIMETYPE_VIDEO_AVC)
        try { c.codecInfo.getCapabilitiesForType(MediaFormat.MIMETYPE_VIDEO_AVC) } finally { c.release() }
    } catch (e: Exception) {
        Log.w(TAG, "encoder caps: ${e.message}")
        null
    }.also { avcCaps = it }

    private fun startEncoder(my: Int, size: Size, fps: Int, bitrate: Int, tuned: Boolean) {
        val f = MediaFormat.createVideoFormat(MediaFormat.MIMETYPE_VIDEO_AVC, size.width, size.height).apply {
            setInteger(MediaFormat.KEY_COLOR_FORMAT, MediaCodecInfo.CodecCapabilities.COLOR_FormatSurface)
            setInteger(MediaFormat.KEY_BIT_RATE, bitrate)
            setInteger(MediaFormat.KEY_FRAME_RATE, fps)
            setInteger(MediaFormat.KEY_I_FRAME_INTERVAL, 2)
            setInteger(MediaFormat.KEY_PRIORITY, 0) // реальное время
            // неподвижная картинка: всё равно отдавать кадры, чтобы ПК не решил, что телефон пропал
            setLong(MediaFormat.KEY_REPEAT_PREVIOUS_FRAME_AFTER, 1_000_000L / fps * 3)
            val caps = encoderCaps()
            if (caps?.encoderCapabilities?.isBitrateModeSupported(MediaCodecInfo.EncoderCapabilities.BITRATE_MODE_CBR) == true)
                setInteger(MediaFormat.KEY_BITRATE_MODE, MediaCodecInfo.EncoderCapabilities.BITRATE_MODE_CBR)
            if (tuned) {
                // High — заметно чище картинка при том же битрейте; B-кадров нет: они добавляют задержку
                val high = MediaCodecInfo.CodecProfileLevel.AVCProfileHigh
                val pl = caps?.profileLevels?.filter { it.profile == high }?.maxByOrNull { it.level }
                if (pl != null) {
                    setInteger(MediaFormat.KEY_PROFILE, high)
                    setInteger(MediaFormat.KEY_LEVEL, minOf(pl.level, MediaCodecInfo.CodecProfileLevel.AVCLevel42))
                }
                if (Build.VERSION.SDK_INT >= 29) setInteger(MediaFormat.KEY_MAX_B_FRAMES, 0)
                if (Build.VERSION.SDK_INT >= 30) setInteger(MediaFormat.KEY_LATENCY, 1)
            }
        }
        val c = MediaCodec.createEncoderByType(MediaFormat.MIMETYPE_VIDEO_AVC)
        csd = null
        c.setCallback(object : MediaCodec.Callback() {
            override fun onInputBufferAvailable(codec: MediaCodec, index: Int) {}
            override fun onOutputFormatChanged(codec: MediaCodec, format: MediaFormat) {
                // SPS/PPS могут прийти и здесь (csd-0, csd-1)
                val sps = format.getByteBuffer("csd-0")
                val pps = format.getByteBuffer("csd-1")
                if (sps != null && csd == null) csd = bytes(sps) + (pps?.let { bytes(it) } ?: ByteArray(0))
            }
            override fun onError(codec: MediaCodec, e: MediaCodec.CodecException) {
                if (my == gen) fail("Ошибка кодировщика: ${e.diagnosticInfo}", true)
            }
            override fun onOutputBufferAvailable(codec: MediaCodec, index: Int, info: MediaCodec.BufferInfo) {
                if (my != gen) return
                try {
                    val buf = codec.getOutputBuffer(index)
                    if (buf != null && info.size > 0) {
                        buf.position(info.offset); buf.limit(info.offset + info.size)
                        val data = ByteArray(info.size).also { buf.get(it) }
                        if (info.flags and MediaCodec.BUFFER_FLAG_CODEC_CONFIG != 0) csd = data
                        else {
                            val key = info.flags and MediaCodec.BUFFER_FLAG_KEY_FRAME != 0
                            val c = csd
                            val au = if (key && c != null && !startsWithSps(data)) c + data else data
                            Remote.sendVideo(au, key, info.presentationTimeUs)
                        }
                    }
                    codec.releaseOutputBuffer(index, false)
                } catch (_: IllegalStateException) {}
            }
        }, handler)
        codec = c // до configure: если он не удастся, closeCodec освободит и этот кодировщик
        c.configure(f, null, null, MediaCodec.CONFIGURE_FLAG_ENCODE)
        codecSurface = c.createInputSurface()
        c.start()
    }

    private fun bytes(b: java.nio.ByteBuffer): ByteArray { val d = b.duplicate(); d.rewind(); return ByteArray(d.remaining()).also { d.get(it) } }

    /** Кадр уже начинается с SPS (тип NAL 7)? */
    private fun startsWithSps(d: ByteArray): Boolean {
        var i = 0
        while (i < d.size && i < 4 && d[i] == 0.toByte()) i++
        return i in 2..3 && i < d.size - 1 && d[i] == 1.toByte() && (d[i + 1].toInt() and 0x1F) == 7
    }

    @Suppress("DEPRECATION") // createCaptureSession(List): новый вариант только с API 28
    private fun createSession(my: Int, cd: CameraDevice) {
        val targets = listOfNotNull(previewSurface, codecSurface)
        try {
            cd.createCaptureSession(targets, object : CameraCaptureSession.StateCallback() {
                override fun onConfigured(s: CameraCaptureSession) {
                    if (my != gen) { s.close(); return }
                    session = s
                    retries = 0
                    repeat()
                    _info.value = _info.value.copy(running = true, error = null)
                    publishStream()
                    requestKeyframe()
                }
                override fun onConfigureFailed(s: CameraCaptureSession) {
                    if (my == gen) fail("Камера не смогла начать съёмку", true)
                }
            }, handler)
        } catch (e: Exception) {
            fail("Камера не смогла начать съёмку: ${e.message}", true)
        }
    }

    /** Повторяющийся запрос с текущими параметрами (фонарик, зум). */
    private fun repeat() {
        val s = session ?: return
        val cd = device ?: return
        try {
            val r = cd.createCaptureRequest(CameraDevice.TEMPLATE_RECORD).apply {
                previewSurface?.let { addTarget(it) }
                codecSurface?.let { addTarget(it) }
                fpsRange?.let { set(CaptureRequest.CONTROL_AE_TARGET_FPS_RANGE, it) }
                set(CaptureRequest.CONTROL_MODE, CaptureRequest.CONTROL_MODE_AUTO)
                set(CaptureRequest.CONTROL_AF_MODE, CaptureRequest.CONTROL_AF_MODE_CONTINUOUS_VIDEO)
                set(CaptureRequest.CONTROL_VIDEO_STABILIZATION_MODE, stabMode)
                set(CaptureRequest.FLASH_MODE, if (_info.value.torch) CaptureRequest.FLASH_MODE_TORCH else CaptureRequest.FLASH_MODE_OFF)
                val z = _info.value.zoom
                val a = activeArray
                if (a != null && z > 1.01f) {
                    val w = (a.width() / z).toInt(); val h = (a.height() / z).toInt()
                    val l = a.left + (a.width() - w) / 2; val t = a.top + (a.height() - h) / 2
                    set(CaptureRequest.SCALER_CROP_REGION, android.graphics.Rect(l, t, l + w, t + h))
                }
            }.build()
            s.setRepeatingRequest(r, null, handler)
        } catch (e: Exception) {
            Log.w(TAG, "repeat: ${e.message}")
        }
    }

    private fun closeCodec() {
        codec?.let { c ->
            try { c.stop() } catch (_: Exception) {}
            try { c.release() } catch (_: Exception) {}
        }
        codec = null
        try { codecSurface?.release() } catch (_: Exception) {}
        codecSurface = null
    }

    // ───────── сеть и нагрев ─────────

    /**
     * Раз в секунду: если очередь отправки росла — снижаем битрейт (кадры не копятся, задержка не растёт),
     * если 4 с подряд всё спокойно — поднимаем на 10 % обратно к выбранному качеству.
     */
    private fun adaptBitrate() {
        val c = codec ?: run { Remote.takeCongestion(); return }
        if (targetBitrate <= 0) return
        val level = Remote.takeCongestion()
        val cap = (targetBitrate * thermalCap).toInt()
        val floor = maxOf(300_000, targetBitrate / 6)
        var next = curBitrate
        when (level) {
            2 -> { next = (curBitrate * 0.6).toInt(); calmSeconds = 0 }
            1 -> { next = (curBitrate * 0.85).toInt(); calmSeconds = 0 }
            else -> if (++calmSeconds >= 4 && curBitrate < cap) { next = (curBitrate * 1.1).toInt(); calmSeconds = 2 }
        }
        next = next.coerceIn(floor, maxOf(floor, cap))
        if (abs(next - curBitrate) < curBitrate / 25) return
        curBitrate = next
        try { c.setParameters(Bundle().apply { putInt(MediaCodec.PARAMETER_KEY_VIDEO_BITRATE, next) }) } catch (_: Exception) {}
        _info.value = _info.value.copy(currentBitrate = next)
    }

    /** Перегрев: Android сообщает о нагреве — снижаем битрейт, пока телефон не остынет. */
    private fun watchThermal() {
        if (Build.VERSION.SDK_INT < 29) return
        val pm = settings.context.getSystemService(Context.POWER_SERVICE) as PowerManager
        val apply = { status: Int ->
            handler.post {
                thermalCap = when {
                    status >= PowerManager.THERMAL_STATUS_CRITICAL -> 0.35
                    status >= PowerManager.THERMAL_STATUS_SEVERE -> 0.55
                    status >= PowerManager.THERMAL_STATUS_MODERATE -> 0.8
                    else -> 1.0
                }
                _info.value = _info.value.copy(hot = status >= PowerManager.THERMAL_STATUS_SEVERE)
                if (curBitrate > targetBitrate * thermalCap) calmSeconds = 0
            }
        }
        apply(pm.currentThermalStatus)
        pm.addThermalStatusListener(handler::post) { apply(it) }
    }

    /** Wi-Fi без энергосбережения: иначе телефон «засыпает» между пакетами и видео идёт рывками. */
    @Suppress("DEPRECATION")
    private fun acquireWifi() {
        if (wifiLock?.isHeld == true) return
        try {
            val wm = settings.context.getSystemService(Context.WIFI_SERVICE) as WifiManager
            val mode = if (Build.VERSION.SDK_INT >= 29) WifiManager.WIFI_MODE_FULL_LOW_LATENCY else WifiManager.WIFI_MODE_FULL_HIGH_PERF
            wifiLock = wm.createWifiLock(mode, "CamTether:video").apply { setReferenceCounted(false); acquire() }
        } catch (e: Exception) { Log.w(TAG, "wifi lock: ${e.message}") }
    }

    private fun releaseWifi() {
        try { wifiLock?.takeIf { it.isHeld }?.release() } catch (_: Exception) {}
    }

    private fun closeAll() {
        gen++
        releaseWifi()
        try { session?.close() } catch (_: Exception) {}
        try { device?.close() } catch (_: Exception) {}
        session = null; device = null
        closeCodec()
        try { previewSurface?.release() } catch (_: Exception) {}
        previewSurface = null
    }

    /** Сообщить ПК, что и как снимаем. */
    private fun publishStream() {
        val i = _info.value
        Remote.setStream(
            JSONObject().put("t", "stream").put("on", i.running || i.standby)
                .put("w", i.width).put("h", i.height).put("fps", i.fps).put("rot", i.rot).put("mirror", false)
                .put("cam", i.facing).put("cams", JSONArray(i.cams))
                .put("hasTorch", i.hasTorch).put("torch", i.torch).put("bitrate", i.bitrate)
                .put("standby", i.standby)
                .apply { if (!i.running && !i.standby && i.error != null) put("err", i.error) },
        )
    }
}
