package io.github.moontechnologiesco.mooncam.link

import android.content.Context
import android.net.wifi.WifiManager
import android.os.Build
import android.provider.Settings
import android.util.Log
import io.github.moontechnologiesco.mooncam.R
import io.github.moontechnologiesco.mooncam.StreamingState
import io.github.moontechnologiesco.mooncam.StreamingStatus
import io.github.moontechnologiesco.mooncam.capture.AudioStreamer
import io.github.moontechnologiesco.mooncam.capture.CameraCatalog
import io.github.moontechnologiesco.mooncam.capture.CameraStreamer
import io.github.moontechnologiesco.mooncam.capture.HeatLevel
import io.github.moontechnologiesco.mooncam.capture.PersonSegmenter
import io.github.moontechnologiesco.mooncam.capture.StreamRequest
import io.github.moontechnologiesco.mooncam.capture.StreamerListener
import io.github.moontechnologiesco.mooncam.protocol.CapabilitiesMessage
import io.github.moontechnologiesco.mooncam.protocol.ControlMessage
import io.github.moontechnologiesco.mooncam.protocol.ControlOps
import io.github.moontechnologiesco.mooncam.protocol.FrameReader
import io.github.moontechnologiesco.mooncam.protocol.FrameType
import io.github.moontechnologiesco.mooncam.protocol.FrameWriter
import io.github.moontechnologiesco.mooncam.protocol.Heartbeat
import io.github.moontechnologiesco.mooncam.protocol.HelloMessage
import io.github.moontechnologiesco.mooncam.protocol.Messages
import io.github.moontechnologiesco.mooncam.protocol.Pairing
import io.github.moontechnologiesco.mooncam.protocol.ProtocolException
import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.currentCoroutineContext
import kotlinx.coroutines.delay
import kotlinx.coroutines.ensureActive
import kotlinx.coroutines.job
import kotlinx.coroutines.withContext
import java.io.BufferedInputStream
import java.io.BufferedOutputStream
import java.io.EOFException
import java.io.IOException
import java.net.Socket
import java.util.Base64

/** The desktop refused this phone (wrong or expired token, not paired, pairing cancelled). Retrying would not help. */
class RejectedException(reason: String) : Exception(reason)

/** The desktop said goodbye on purpose (Disconnect, unpair, MoonCam closing): the phone stops instead of reconnecting. */
class DisconnectedException(val computer: String, val unpaired: Boolean) : Exception("Disconnected by $computer")

/**
 * One phone-to-desktop link, over the adb tunnel or over Wi-Fi: handshake, pairing when the computer is new,
 * capabilities, then commands from the desktop while the camera streams. Reconnects with exponential back-off
 * until cancelled or refused; a pairing attempt is never retried on its own, so the code is never shown twice.
 */
class LinkSession(private val context: Context, target: LinkTarget) {
    private val paired = PairedComputers.get(context)

    @Volatile private var target = target

    /** Set while a pairing code is on screen, so [confirmPairing] can answer from another thread. */
    @Volatile private var pairingWriter: FrameWriter? = null

    /** Set while linked, so [unpair] can speak from another thread. */
    @Volatile private var linkWriter: FrameWriter? = null

    /** Held only while video streams over Wi-Fi; a resting camera lets Wi-Fi save power. */
    private val wifiLock: WifiManager.WifiLock? = if (target is LinkTarget.WiFi) lowLatencyWifiLock() else null

    /** The paired computer this link pins, if it is a Wi-Fi link. */
    val wifiFingerprint: String? get() = (target as? LinkTarget.WiFi)?.desktopFingerprintHex

    suspend fun runWithReconnect() {
        var backoffMs = INITIAL_BACKOFF_MS
        try {
            while (true) {
                currentCoroutineContext().ensureActive()
                StreamingStatus.update(StreamingState.Connecting)
                try {
                    runOnce { backoffMs = INITIAL_BACKOFF_MS } // a successful handshake resets the back-off
                } catch (e: CancellationException) {
                    throw e
                } catch (e: RejectedException) {
                    Log.i(TAG, "Refused by the computer: ${e.message}")
                    StreamingStatus.update(StreamingState.Rejected(e.message.orEmpty()))
                    return
                } catch (e: DisconnectedException) {
                    Log.i(TAG, "${e.computer} ended the connection${if (e.unpaired) " and unpaired this phone" else ""}")
                    StreamingStatus.update(StreamingState.Disconnected(e.computer, e.unpaired))
                    return
                } catch (e: IdentityChangedException) {
                    Log.w(TAG, "The computer's certificate changed", e)
                    StreamingStatus.update(StreamingState.Failed(context.getString(R.string.identity_changed, e.computer)))
                    return
                } catch (e: Exception) {
                    if (e !is IOException && e !is ProtocolException) throw e
                    Log.w(TAG, "Link to ${describe(target)} failed", e)
                    if ((target as? LinkTarget.WiFi)?.isPairing == true) {
                        StreamingStatus.update(StreamingState.Failed(context.getString(R.string.pairing_interrupted)))
                        return
                    }
                    // otherwise fall through to reconnect
                }
                StreamingStatus.update(StreamingState.Reconnecting)
                delay(backoffMs)
                backoffMs = (backoffMs * 2).coerceAtMost(MAX_BACKOFF_MS)
            }
        } finally {
            if (wifiLock?.isHeld == true) wifiLock.release()
            StreamingStatus.linkedOverWifi(null)
        }
    }

    /** The person unpaired this computer here: tell it, so it forgets this phone too, then it says goodbye. */
    fun unpair() {
        try {
            linkWriter?.write(Messages.control(ControlMessage(ControlOps.UNPAIR)))
        } catch (_: IOException) {
            // The connection is gone; the computer still lists the phone until it is unpaired there too.
        }
    }

    /** The person saw the same code on both screens. Blocking: call it from a background thread. */
    fun confirmPairing() {
        val writer = pairingWriter ?: return
        val showing = StreamingStatus.state.value as? StreamingState.Pairing ?: return
        try {
            writer.write(Messages.control(ControlMessage(ControlOps.PAIR_CONFIRM)))
            StreamingStatus.update(showing.copy(confirmed = true))
        } catch (_: IOException) {
            // The connection is gone; the read loop reports it.
        }
    }

    private suspend fun runOnce(onConnected: () -> Unit) = withContext(Dispatchers.IO) {
        val target = currentTarget()
        val raw = Socket()
        // Blocking connects and reads ignore coroutine cancellation; closing the socket unblocks them.
        val closer = currentCoroutineContext().job.invokeOnCompletion { raw.close() }
        try {
            raw.tcpNoDelay = true
            Connector.open(target, raw).use { connection -> talk(target, connection, onConnected) }
        } finally {
            closer.dispose()
            raw.close()
        }
    }

    private fun talk(target: LinkTarget, connection: Connection, onConnected: () -> Unit) {
        val socket = connection.socket
        socket.soTimeout = READ_TIMEOUT_MS // the desktop pings every second
        socket.sendBufferSize = SEND_BUFFER // a deep buffer would hide a slow network behind growing delay
        val reader = FrameReader(BufferedInputStream(socket.getInputStream()))
        val writer = FrameWriter(BufferedOutputStream(socket.getOutputStream(), OUTPUT_BUFFER))

        writer.writePreamble()
        reader.readPreamble()
        writer.write(Messages.hello(hello(target)))
        val welcome = Messages.readWelcome(reader.read() ?: throw EOFException("No WELCOME."))
        if (!welcome.accepted) throw RejectedException(welcome.reason ?: "rejected")
        onConnected()
        if (welcome.pairing == true) {
            val wifi = (target as? LinkTarget.WiFi)?.takeIf { it.isPairing }
                ?: throw ProtocolException("The computer asked to pair on a connection that cannot pair.")
            pair(wifi, connection.desktopFingerprint!!, welcome.serverName, reader, writer)
        } else if ((target as? LinkTarget.WiFi)?.isPairing == true) {
            // Older computers let a phone they remember in without codes, but then this phone never learns whom to trust.
            throw RejectedException(context.getString(R.string.pairing_remembered))
        }
        StreamingStatus.update(StreamingState.Connected(welcome.serverName))
        val pinned = (this.target as? LinkTarget.WiFi)?.desktopFingerprintHex
        StreamingStatus.linkedOverWifi(pinned)

        val catalog = CameraCatalog(context)
        writer.write(Messages.capabilities(CapabilitiesMessage(catalog.list(),
            segmentation = PersonSegmenter.isAvailable(context).takeIf { it })))
        val streamer = CameraStreamer(context, catalog, writer, Listener(context, welcome.serverName, socket, writer))
        // Microphone: sent on the same connection. Without the permission the camera still streams.
        val audio = AudioStreamer(context, { frame -> writer.write(frame) }, { socket.close() })
        audio.start()
        linkWriter = writer
        var unpaired = false
        try {
            while (true) {
                val frame = reader.read() ?: break
                when (frame.type) {
                    FrameType.PING -> writer.write(Heartbeat.pong(frame))
                    FrameType.CONTROL -> {
                        val message = Messages.readControl(frame)
                        if (message.op == ControlOps.UNPAIR && pinned != null) {
                            paired.remove(pinned) // the computer no longer trusts this phone: forget it here too
                            unpaired = true
                        } else {
                            handle(message, streamer, audio, welcome.serverName)
                        }
                    }
                    FrameType.BYE -> throw DisconnectedException(welcome.serverName, unpaired || Messages.readBye(frame).reason == "unpaired")
                    else -> Unit // nothing else is meant for the phone; ignore politely
                }
            }
        } finally {
            linkWriter = null
            audio.stop()
            streamer.release()
            if (wifiLock?.isHeld == true) wifiLock.release()
        }
    }

    /**
     * Commit → nonce → reveal (docs/security.md §Pairing), then shows the code and waits until the desktop says
     * both people confirmed it. The phone's confirmation is sent by [confirmPairing] while this keeps reading.
     */
    private fun pair(target: LinkTarget.WiFi, desktopFingerprint: ByteArray, computer: String, reader: FrameReader, writer: FrameWriter) {
        val nonce = Pairing.newNonce()
        writer.write(Messages.control(ControlMessage(ControlOps.PAIR_COMMIT, data = encode(Pairing.commit(nonce)))))
        val desktopNonce = decode(awaitControl(reader, writer, ControlOps.PAIR_NONCE).data)
        writer.write(Messages.control(ControlMessage(ControlOps.PAIR_REVEAL, data = encode(nonce))))

        val code = Pairing.code(PhoneIdentity.fingerprint, desktopFingerprint, nonce, desktopNonce)
        pairingWriter = writer
        StreamingStatus.update(StreamingState.Pairing(computer, code))
        try {
            awaitControl(reader, writer, ControlOps.PAIRED)
        } finally {
            pairingWriter = null
        }

        val fingerprint = desktopFingerprint.toHex()
        paired.save(PairedComputer(computer, fingerprint, target.host, target.port))
        this.target = target.copy(computer = computer, desktopFingerprintHex = fingerprint) // reconnects pin it
    }

    /** Reads until the wanted control message, answering pings. A BYE means the desktop ended it on purpose. */
    private fun awaitControl(reader: FrameReader, writer: FrameWriter, op: String): ControlMessage {
        while (true) {
            val frame = reader.read() ?: throw EOFException("The computer closed the connection.")
            when (frame.type) {
                FrameType.PING -> writer.write(Heartbeat.pong(frame))
                FrameType.CONTROL -> Messages.readControl(frame).takeIf { it.op == op }?.let { return it }
                FrameType.BYE -> throw RejectedException(Messages.readBye(frame).reason)
                else -> Unit
            }
        }
    }

    /** A paired computer may have a new address since the link started: use the latest one discovery saw. */
    private fun currentTarget(): LinkTarget = when (val t = target) {
        is LinkTarget.WiFi -> t.desktopFingerprintHex?.let(paired::find)?.let { t.copy(host = it.host, port = it.port) } ?: t
        is LinkTarget.Usb -> t
    }

    private fun handle(message: ControlMessage, streamer: CameraStreamer, audio: AudioStreamer, computer: String) {
        when (message.op) {
            ControlOps.START -> {
                StreamingStatus.update(StreamingState.Streaming(computer)) // first: the streamer may correct it
                streamer.start(
                    StreamRequest(
                        cameraId = message.camera ?: "0",
                        width = message.width ?: 1280,
                        height = message.height ?: 720,
                        fps = (message.fps ?: 30).coerceIn(5, 60),
                        bitrateBps = (message.bitrateBps ?: 3_000_000).coerceIn(250_000, 40_000_000),
                    ),
                )
                if (wifiLock?.isHeld == false) wifiLock.acquire()
            }
            ControlOps.STOP -> {
                // Nobody is watching on the computer: the camera and encoder close, the phone cools down.
                streamer.stop()
                if (wifiLock?.isHeld == true) wifiLock.release()
                StreamingStatus.update(StreamingState.Connected(computer))
            }
            ControlOps.KEY_FRAME -> streamer.requestKeyFrame()
            ControlOps.ADJUST -> {
                streamer.adjust(message.torch, message.brightness, message.focus, message.autoFocus)
                message.background?.let(streamer::setBackground)
                // A computer that cannot use the sound says so: the microphone and the network rest.
                message.microphone?.let { if (it) audio.start() else audio.stop() }
            }
        }
    }

    private fun hello(target: LinkTarget): HelloMessage {
        val name = Settings.Global.getString(context.contentResolver, Settings.Global.DEVICE_NAME) ?: Build.MODEL
        val version = context.packageManager.getPackageInfo(context.packageName, 0).versionName ?: "0"
        val token = (target as? LinkTarget.Usb)?.token.orEmpty()
        val pairing = (target as? LinkTarget.WiFi)?.isPairing?.takeIf { it }
        return HelloMessage(name, Build.MANUFACTURER, Build.MODEL, Build.VERSION.RELEASE, version, token, pairing)
    }

    private fun describe(target: LinkTarget) = when (target) {
        is LinkTarget.Usb -> "USB tunnel"
        is LinkTarget.WiFi -> "${target.computer} over Wi-Fi${if (target.isPairing) " (pairing)" else ""}"
    }

    /** Keeps Wi-Fi out of power saving while streaming; otherwise frames arrive in bursts. */
    private fun lowLatencyWifiLock(): WifiManager.WifiLock? =
        context.getSystemService(WifiManager::class.java)
            ?.createWifiLock(WifiManager.WIFI_MODE_FULL_LOW_LATENCY, "MoonCam:stream")
            ?.apply { setReferenceCounted(false) }

    private class Listener(
        private val context: Context,
        private val computer: String,
        private val socket: Socket,
        private val writer: FrameWriter,
    ) : StreamerListener {
        private var level = HeatLevel.COOL

        /** Says on both screens why the picture changed. */
        override fun onHeatChanged(level: HeatLevel) {
            if (level == HeatLevel.CRITICAL) StreamingStatus.update(StreamingState.Cooling(computer))
            else if (StreamingStatus.state.value is StreamingState.Cooling) StreamingStatus.update(StreamingState.Streaming(computer))
            if (level == this.level) return
            this.level = level
            val text = when (level) {
                HeatLevel.COOL -> R.string.heat_cool
                HeatLevel.WARM -> R.string.heat_warm
                HeatLevel.HOT -> R.string.heat_hot
                HeatLevel.CRITICAL -> R.string.heat_critical
            }
            try {
                writer.write(Messages.control(ControlMessage(ControlOps.STATUS, message = context.getString(text))))
            } catch (e: IOException) {
                onSendFailed(e)
            }
        }

        override fun onCameraBusy() = StreamingStatus.update(StreamingState.CameraBusy)
        override fun onCameraResumed() = StreamingStatus.update(StreamingState.Streaming(computer))
        override fun onSendFailed(error: IOException) = socket.close() // the read loop ends and we reconnect
    }

    private companion object {
        const val TAG = "MoonCam"
        const val READ_TIMEOUT_MS = 5_000
        const val OUTPUT_BUFFER = 64 * 1024 // most frames leave as one write: fewer packets, less radio and CPU
        const val SEND_BUFFER = 256 * 1024
        const val INITIAL_BACKOFF_MS = 500L
        const val MAX_BACKOFF_MS = 8_000L

        fun encode(bytes: ByteArray): String = Base64.getEncoder().encodeToString(bytes)

        fun decode(base64: String?): ByteArray {
            val bytes = try {
                Base64.getDecoder().decode(base64.orEmpty())
            } catch (e: IllegalArgumentException) {
                throw ProtocolException("Pairing data is not valid base64.", e)
            }
            if (bytes.size != Pairing.NONCE_SIZE) throw ProtocolException("The computer's pairing nonce has the wrong size.")
            return bytes
        }
    }
}
