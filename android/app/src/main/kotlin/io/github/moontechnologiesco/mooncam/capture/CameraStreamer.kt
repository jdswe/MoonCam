package io.github.moontechnologiesco.mooncam.capture

import android.annotation.SuppressLint
import android.content.Context
import android.hardware.camera2.CameraAccessException
import android.hardware.camera2.CameraCaptureSession
import android.hardware.camera2.CameraCharacteristics
import android.hardware.camera2.CameraDevice
import android.hardware.camera2.CameraManager
import android.hardware.camera2.CaptureRequest
import android.hardware.camera2.params.OutputConfiguration
import android.hardware.camera2.params.SessionConfiguration
import android.media.MediaCodec
import android.media.MediaCodecInfo
import android.media.MediaCodecList
import android.media.MediaFormat
import android.os.Bundle
import android.os.Handler
import android.os.HandlerThread
import android.os.SystemClock
import android.util.Log
import android.util.Range
import android.util.Size
import android.view.Surface
import io.github.moontechnologiesco.mooncam.protocol.Frame
import io.github.moontechnologiesco.mooncam.protocol.FrameFlags
import io.github.moontechnologiesco.mooncam.protocol.FrameType
import io.github.moontechnologiesco.mooncam.protocol.FrameWriter
import io.github.moontechnologiesco.mooncam.protocol.VideoCodec
import io.github.moontechnologiesco.mooncam.protocol.VideoConfig
import java.io.IOException
import java.util.concurrent.ArrayBlockingQueue
import java.util.concurrent.Executor
import kotlin.math.abs

/** What the desktop asked for. The streamer picks the closest size the camera really supports. */
data class StreamRequest(val cameraId: String, val width: Int, val height: Int, val fps: Int, val bitrateBps: Int)

/** Problems the streamer reports to the connection (and from there to the user). */
interface StreamerListener {
    fun onCameraBusy()
    fun onCameraResumed()
    fun onSendFailed(error: IOException)

    /** The phone got hotter or cooler and the picture was adapted; at CRITICAL the camera rests. */
    fun onHeatChanged(level: HeatLevel)
}

/**
 * Camera2 → MediaCodec (H.264, hardware) → MoonLink.
 *
 * The camera renders straight into the encoder's input surface, so frames never touch the CPU. Encoded units
 * go to a small send queue drained by its own thread: if the network falls behind, the queue is emptied and
 * a key frame requested — old video is worse than missing video (docs/architecture.md §6). The bitrate follows
 * the network ([BitrateController]) and the phone's temperature limits size, frame rate and bitrate ([ThermalPolicy]).
 */
class CameraStreamer(
    private val context: Context,
    private val catalog: CameraCatalog,
    private val writer: FrameWriter,
    private val listener: StreamerListener,
) {
    private val cameraManager = context.getSystemService(CameraManager::class.java)
    private val thread = HandlerThread("mooncam-camera").apply { start() }
    private val handler = Handler(thread.looper)
    private val executor = Executor { handler.post(it) }
    private val queue = ArrayBlockingQueue<Frame>(QUEUE_CAPACITY)
    private var sender: Thread? = null
    private var encoder: MediaCodec? = null
    private var inputSurface: Surface? = null
    private var camera: CameraDevice? = null
    private var session: CameraCaptureSession? = null
    private var wanted: StreamRequest? = null // what the computer asked for
    private var current: StreamRequest? = null // what is running: wanted, limited by the phone's temperature
    private val thermal = ThermalMonitor(context, handler, ::onHeatChanged)
    private var bitrate: BitrateController? = null
    @Volatile private var waitingForKeyFrame = true

    // Light and image adjustments from the computer; they survive camera switches during the session.
    private var torch = false
    private var brightness = 0
    private var focus: Int? = null // null = continuous autofocus
    private var repeatingFps = 30

    // Background effects: a small second stream feeds the person segmenter while the computer asks for masks.
    private var background = false
    private var segmenter: PersonSegmenter? = null
    private var maskReader: android.media.ImageReader? = null

    // Every start/stop begins a new generation. Camera2 delivers callbacks asynchronously, so a callback from
    // an older generation (e.g. "session configured" after we already switched cameras) must be ignored.
    private var generation = 0

    // True only when another app took the camera from us; our own close() must not trigger a reopen.
    private var cameraTaken = false

    private val availability = object : CameraManager.AvailabilityCallback() {
        override fun onCameraAvailable(cameraId: String) {
            val request = current ?: return
            if (cameraTaken && catalog.resolve(request.cameraId)?.first == cameraId) {
                listener.onCameraResumed()
                begin(request)
            }
        }
    }

    init {
        cameraManager.registerAvailabilityCallback(availability, handler)
    }

    fun start(request: StreamRequest) = handler.post {
        wanted = request
        thermal.start()
        if (thermal.level != HeatLevel.COOL) listener.onHeatChanged(thermal.level)
        applyWanted()
    }

    private fun onHeatChanged(level: HeatLevel) {
        Log.i(TAG, "Heat level: $level")
        segmenter?.maxFps = ThermalPolicy.maskFps(level)
        listener.onHeatChanged(level)
        applyWanted()
    }

    /** Runs what the computer asked for as far as the phone's temperature allows, or rests the camera. */
    private fun applyWanted() {
        val request = ThermalPolicy.limit(wanted ?: return, thermal.level)
        if (request == null) {
            generation++
            current = null
            closeCapture()
            return
        }
        val running = current
        val device = camera
        val captureSession = session
        if (running != null && device != null && captureSession != null && encoder != null &&
            running.copy(fps = request.fps, bitrateBps = request.bitrateBps) == request && request.fps <= running.fps) {
            // Same picture, less work: no need to restart the camera.
            current = request
            repeatingFps = minOf(repeatingFps, request.fps)
            bitrate = BitrateController(request.bitrateBps, SystemClock::elapsedRealtime)
            setBitrate(request.bitrateBps)
            applyRepeating(device, captureSession)
            return
        }
        begin(request)
    }

    private fun begin(request: StreamRequest) {
        if (request == current && camera != null) return // already streaming exactly this
        closeCapture()
        val gen = ++generation
        current = request
        cameraTaken = false
        val (logicalId, physicalId) = catalog.resolve(request.cameraId) ?: return
        val size = closestSize(catalog.characteristics(physicalId ?: logicalId), request)
        val supported = supportedByEncoder(size, request)
        if (!startEncoder(size, supported)) {
            listener.onCameraBusy() // the encoder is unavailable (another app may hold it)
            retryLater(gen)
            return
        }
        openCamera(gen, logicalId, physicalId, supported.fps)
    }

    /** The encoder failed: start again shortly, unless something else was asked meanwhile. */
    private fun retryLater(gen: Int) {
        handler.postDelayed({
            if (gen != generation) return@postDelayed
            listener.onCameraResumed()
            applyWanted()
        }, RETRY_MS)
    }

    fun stop() = handler.post {
        thermal.stop()
        wanted = null
        generation++
        current = null
        closeCapture()
    }

    /** Flashlight and exposure; applied to the running camera at once, and to every camera opened later. */
    fun adjust(torch: Boolean?, brightness: Int?, focus: Int?, autoFocus: Boolean?) = handler.post {
        torch?.let { this.torch = it }
        brightness?.let { this.brightness = it.coerceIn(-100, 100) }
        if (autoFocus == true) this.focus = null else focus?.let { this.focus = it.coerceIn(0, 100) }
        val device = camera
        val captureSession = session
        if (device != null && captureSession != null) applyRepeating(device, captureSession)
    }

    /** Starts or stops sending person masks. The camera restarts once so the small stream can join or leave. */
    fun setBackground(on: Boolean) = handler.post {
        if (on == background) return@post
        background = on
        closeMaskReader()
        if (!on) {
            segmenter?.release()
            segmenter = null
        }
        val request = current ?: return@post
        current = null // force a real restart with the new outputs
        begin(request)
    }

    fun requestKeyFrame() = handler.post {
        setEncoderParameter(MediaCodec.PARAMETER_KEY_REQUEST_SYNC_FRAME, 0)
    }

    private fun setBitrate(bitsPerSecond: Int) = setEncoderParameter(MediaCodec.PARAMETER_KEY_VIDEO_BITRATE, bitsPerSecond)

    private fun setEncoderParameter(key: String, value: Int) {
        try {
            encoder?.setParameters(Bundle().apply { putInt(key, value) })
        } catch (e: IllegalStateException) {
            Log.w(TAG, "The encoder ignored $key", e) // it is failing; its error callback restarts it
        }
    }

    fun release() {
        stop()
        handler.post {
            segmenter?.release()
            segmenter = null
            cameraManager.unregisterAvailabilityCallback(availability)
            thread.quitSafely()
        }
    }

    /**
     * Phones advertise what their encoder can do. Asking for more (e.g. 1080p at 60 fps with a very high bitrate
     * on a mid-range chip) makes configure() fail, so the request is clamped to the nearest supported values.
     */
    private fun supportedByEncoder(size: Size, request: StreamRequest): StreamRequest {
        val capabilities = MediaCodecList(MediaCodecList.REGULAR_CODECS).codecInfos
            .firstOrNull { it.isEncoder && MediaFormat.MIMETYPE_VIDEO_AVC in it.supportedTypes }
            ?.getCapabilitiesForType(MediaFormat.MIMETYPE_VIDEO_AVC)?.videoCapabilities ?: return request
        val fps = listOf(request.fps, 30, 24).firstOrNull { capabilities.areSizeAndRateSupported(size.width, size.height, it.toDouble()) }
            ?: request.fps
        val bitrate = request.bitrateBps.coerceIn(capabilities.bitrateRange.lower, capabilities.bitrateRange.upper)
        return request.copy(fps = fps, bitrateBps = bitrate)
    }

    /** Returns false when the encoder cannot be created or configured; the streamer then reports "busy". */
    private fun startEncoder(size: Size, request: StreamRequest): Boolean = try {
        configureEncoder(size, request)
        true
    } catch (e: MediaCodec.CodecException) {
        false
    } catch (e: IllegalArgumentException) {
        false
    } catch (e: IllegalStateException) {
        false
    } catch (e: IOException) {
        false
    }

    private fun configureEncoder(size: Size, request: StreamRequest) {
        val format = MediaFormat.createVideoFormat(MediaFormat.MIMETYPE_VIDEO_AVC, size.width, size.height).apply {
            setInteger(MediaFormat.KEY_COLOR_FORMAT, MediaCodecInfo.CodecCapabilities.COLOR_FormatSurface)
            setInteger(MediaFormat.KEY_BIT_RATE, request.bitrateBps)
            setInteger(MediaFormat.KEY_FRAME_RATE, request.fps)
            setInteger(MediaFormat.KEY_I_FRAME_INTERVAL, 2) // the computer asks for one when it needs it sooner
            setInteger(MediaFormat.KEY_MAX_B_FRAMES, 0) // B-frames add a frame of delay
            setInteger(MediaFormat.KEY_PRIORITY, 0) // realtime
            setInteger(MediaFormat.KEY_LATENCY, 1)
            setLong(MediaFormat.KEY_REPEAT_PREVIOUS_FRAME_AFTER, 100_000L) // keep frames flowing on still scenes
        }
        val codec = MediaCodec.createEncoderByType(MediaFormat.MIMETYPE_VIDEO_AVC)
        try {
            codec.setCallback(EncoderCallback(size, request.fps), handler)
            codec.configure(format, null, null, MediaCodec.CONFIGURE_FLAG_ENCODE)
            inputSurface = codec.createInputSurface()
            codec.start()
        } catch (e: RuntimeException) {
            codec.release() // never leak a hardware encoder
            inputSurface?.release()
            inputSurface = null
            throw e
        }
        encoder = codec
        bitrate = BitrateController(request.bitrateBps, SystemClock::elapsedRealtime)
        waitingForKeyFrame = true
        startSender()
    }

    @SuppressLint("MissingPermission") // the activity obtains CAMERA before starting the service
    private fun openCamera(gen: Int, logicalId: String, physicalId: String?, fps: Int) {
        val callback = object : CameraDevice.StateCallback() {
            override fun onOpened(device: CameraDevice) {
                if (gen != generation) {
                    device.close() // we already moved on to another camera
                    return
                }
                camera = device
                createSession(gen, device, physicalId, fps)
            }

            override fun onDisconnected(device: CameraDevice) = cameraLost(gen, device)

            override fun onError(device: CameraDevice, error: Int) = cameraLost(gen, device)
        }
        try {
            cameraManager.openCamera(logicalId, callback, handler)
        } catch (e: CameraAccessException) {
            markTaken()
        }
    }

    /** The camera stopped working for us. If it is the current one, another app took it: wait until it is free. */
    private fun cameraLost(gen: Int, device: CameraDevice) {
        device.close()
        if (gen != generation) return
        camera = null
        markTaken()
    }

    private fun markTaken() {
        cameraTaken = true
        listener.onCameraBusy()
    }

    private fun createSession(gen: Int, device: CameraDevice, physicalId: String?, fps: Int) {
        val surface = inputSurface ?: return
        val outputs = mutableListOf(OutputConfiguration(surface).apply { physicalId?.let(::setPhysicalCameraId) })
        if (background) {
            val reader = openMaskReader(physicalId ?: device.id)
            if (reader != null) outputs += OutputConfiguration(reader.surface).apply { physicalId?.let(::setPhysicalCameraId) }
        }
        val config = SessionConfiguration(SessionConfiguration.SESSION_REGULAR, outputs, executor,
            object : CameraCaptureSession.StateCallback() {
                override fun onConfigured(captureSession: CameraCaptureSession) {
                    if (gen != generation || camera !== device) {
                        captureSession.close() // stale: the camera was switched or closed meanwhile
                        return
                    }
                    session = captureSession
                    repeatingFps = fps
                    if (!applyRepeating(device, captureSession)) cameraLost(gen, device)
                }

                override fun onConfigureFailed(captureSession: CameraCaptureSession) = cameraLost(gen, device)
            })
        try {
            device.createCaptureSession(config)
        } catch (e: IllegalStateException) {
            cameraLost(gen, device)
        } catch (e: CameraAccessException) {
            cameraLost(gen, device)
        }
    }

    /** (Re)builds the repeating request with the current frame rate, flashlight and exposure. */
    private fun applyRepeating(device: CameraDevice, captureSession: CameraCaptureSession): Boolean {
        val surface = inputSurface ?: return false
        return try {
            val c = catalog.characteristics(device.id)
            val request = device.createCaptureRequest(CameraDevice.TEMPLATE_RECORD).apply {
                addTarget(surface)
                maskReader?.let { addTarget(it.surface) }
                bestFpsRange(device.id, repeatingFps)?.let { set(CaptureRequest.CONTROL_AE_TARGET_FPS_RANGE, it) }
                set(CaptureRequest.CONTROL_AE_MODE, CaptureRequest.CONTROL_AE_MODE_ON)
                val hasFlash = c.get(CameraCharacteristics.FLASH_INFO_AVAILABLE) == true
                set(CaptureRequest.FLASH_MODE,
                    if (torch && hasFlash) CaptureRequest.FLASH_MODE_TORCH else CaptureRequest.FLASH_MODE_OFF)
                val closest = c.get(CameraCharacteristics.LENS_INFO_MINIMUM_FOCUS_DISTANCE) ?: 0f
                val manual = focus
                if (manual != null && closest > 0f) {
                    set(CaptureRequest.CONTROL_AF_MODE, CaptureRequest.CONTROL_AF_MODE_OFF)
                    set(CaptureRequest.LENS_FOCUS_DISTANCE, closest * manual / 100f) // diopters: 0 = infinity
                } else {
                    set(CaptureRequest.CONTROL_AF_MODE, CaptureRequest.CONTROL_AF_MODE_CONTINUOUS_VIDEO)
                }
                c.get(CameraCharacteristics.CONTROL_AE_COMPENSATION_RANGE)?.let { range ->
                    val steps = if (brightness >= 0) brightness * range.upper / 100 else -brightness * range.lower / 100
                    set(CaptureRequest.CONTROL_AE_EXPOSURE_COMPENSATION, steps.coerceIn(range.lower, range.upper))
                }
            }
            captureSession.setRepeatingRequest(request.build(), null, handler)
            true
        } catch (e: IllegalStateException) {
            false
        } catch (e: CameraAccessException) {
            false
        }
    }

    private fun bestFpsRange(cameraId: String, fps: Int): Range<Int>? =
        catalog.characteristics(cameraId).get(CameraCharacteristics.CONTROL_AE_AVAILABLE_TARGET_FPS_RANGES).orEmpty()
            .filter { it.upper <= fps }
            .maxWithOrNull(compareBy<Range<Int>> { it.upper }.thenBy { it.lower }) // fixed ranges avoid dark-scene slowdowns

    private fun closestSize(c: CameraCharacteristics, request: StreamRequest): Size {
        val wanted = request.width * request.height
        return CameraCatalog.encoderSizes(c)
            .filter { it.width * 9 == it.height * 16 }
            .minByOrNull { abs(it.width * it.height - wanted) }
            ?: Size(request.width, request.height)
    }

    /** Masks skip the video queue: a late mask is simply replaced by the next one. FrameWriter is thread-safe. */
    private fun sendMask(frame: Frame) {
        try {
            writer.write(frame)
        } catch (e: IOException) {
            listener.onSendFailed(e)
        }
    }

    private fun send(frame: Frame, essential: Boolean) {
        if (!essential) {
            if (waitingForKeyFrame && !frame.isKeyFrame) return
            waitingForKeyFrame = false
        }
        if (queue.offer(frame)) {
            if (queue.size <= 1) bitrate?.onFlowing()?.let(::setBitrate)
            return
        }
        // The network is behind: send less, drop the backlog and resynchronise on the next key frame.
        bitrate?.onCongested()?.let(::setBitrate)
        queue.clear()
        if (essential) queue.offer(frame)
        waitingForKeyFrame = true
        requestKeyFrame()
    }

    private fun startSender() {
        if (sender?.isAlive == true) return
        sender = Thread({
            try {
                while (!Thread.currentThread().isInterrupted) writer.write(queue.take())
            } catch (_: InterruptedException) {
                // stopped
            } catch (e: IOException) {
                listener.onSendFailed(e)
            }
        }, "mooncam-sender").apply { start() }
    }

    /** The smallest 16:9 YUV stream of at least 256x144, for the segmenter; null if segmentation cannot start. */
    private fun openMaskReader(cameraId: String): android.media.ImageReader? {
        val sizes = catalog.characteristics(cameraId).get(CameraCharacteristics.SCALER_STREAM_CONFIGURATION_MAP)
            ?.getOutputSizes(android.graphics.ImageFormat.YUV_420_888).orEmpty()
        val size = sizes.filter { it.width * 9 == it.height * 16 && it.width >= PersonSegmenter.WIDTH }
            .minByOrNull { it.width } ?: sizes.filter { it.width >= PersonSegmenter.WIDTH }.minByOrNull { it.width * it.height }
            ?: return null
        val seg = segmenter ?: runCatching { PersonSegmenter(context) { frame -> sendMask(frame) } }
            .onFailure { Log.w(TAG, "Segmenter unavailable", it) }
            .getOrNull()?.also {
                it.maxFps = ThermalPolicy.maskFps(thermal.level)
                segmenter = it
            } ?: return null
        return seg.createReader(size.width, size.height).also { maskReader = it }
    }

    /** Closed on the segmenter's own thread: it may be reading a picture from it right now. */
    private fun closeMaskReader() {
        val reader = maskReader ?: return
        maskReader = null
        segmenter?.closeReader(reader) ?: reader.close()
    }

    private fun closeCapture() {
        session?.close()
        session = null
        camera?.close()
        camera = null
        closeMaskReader()
        encoder?.let {
            runCatching { it.stop() }
            it.release()
        }
        encoder = null
        inputSurface?.release()
        inputSurface = null
        sender?.interrupt()
        sender = null
        queue.clear()
    }

    private inner class EncoderCallback(private val size: Size, private val fps: Int) : MediaCodec.Callback() {
        override fun onInputBufferAvailable(codec: MediaCodec, index: Int) = Unit // input comes from the surface

        override fun onOutputBufferAvailable(codec: MediaCodec, index: Int, info: MediaCodec.BufferInfo) {
            if (codec !== encoder) return // a late callback from an encoder that was already released
            val buffer = codec.getOutputBuffer(index)
            val data = ByteArray(info.size)
            buffer?.apply {
                position(info.offset)
                limit(info.offset + info.size)
                get(data)
            }
            codec.releaseOutputBuffer(index, false)
            if (info.size == 0) return

            if (info.flags and MediaCodec.BUFFER_FLAG_CODEC_CONFIG != 0) {
                send(VideoConfig(VideoCodec.H264, size.width, size.height, fps, data).toFrame(), essential = true)
            } else {
                val key = info.flags and MediaCodec.BUFFER_FLAG_KEY_FRAME != 0
                send(Frame(FrameType.VIDEO_FRAME, data, if (key) FrameFlags.KEY_FRAME else FrameFlags.NONE, info.presentationTimeUs), essential = false)
            }
        }

        override fun onError(codec: MediaCodec, e: MediaCodec.CodecException) {
            if (codec !== encoder) return
            Log.w(TAG, "The encoder failed; restarting it", e)
            val gen = ++generation
            closeCapture()
            listener.onCameraBusy()
            retryLater(gen)
        }

        override fun onOutputFormatChanged(codec: MediaCodec, format: MediaFormat) = Unit
    }

    private companion object {
        const val TAG = "MoonCamStreamer"
        const val QUEUE_CAPACITY = 6
        const val RETRY_MS = 1_500L
    }
}
