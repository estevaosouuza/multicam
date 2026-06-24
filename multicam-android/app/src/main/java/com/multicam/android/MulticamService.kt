package com.multicam.android

import android.annotation.SuppressLint
import android.app.NotificationChannel
import android.app.NotificationManager
import android.app.PendingIntent
import android.content.Context
import android.content.Intent
import android.content.pm.ServiceInfo
import android.hardware.camera2.CameraCaptureSession
import android.hardware.camera2.CameraCharacteristics
import android.hardware.camera2.CameraDevice
import android.hardware.camera2.CameraManager
import android.hardware.camera2.CaptureRequest
import android.media.MediaCodec
import android.media.MediaCodecInfo
import android.media.MediaFormat
import android.os.Binder
import android.os.BatteryManager
import android.os.Build
import android.os.Handler
import android.os.IBinder
import android.os.Looper
import android.util.Log
import android.view.Surface
import androidx.core.app.NotificationCompat
import androidx.lifecycle.LifecycleService
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.Job
import kotlinx.coroutines.delay
import kotlinx.coroutines.isActive
import kotlinx.coroutines.launch
import kotlinx.coroutines.suspendCancellableCoroutine
import org.json.JSONObject
import kotlin.coroutines.resume
import kotlin.coroutines.resumeWithException
import android.graphics.Rect
import java.net.DatagramPacket
import java.net.DatagramSocket
import java.net.InetAddress
import java.net.InetSocketAddress
import java.nio.charset.StandardCharsets
import java.util.UUID

class MulticamService : LifecycleService() {

    // ─── Local Binder (for Activity to access service methods) ───────────────
    inner class LocalBinder : Binder() {
        fun getService(): MulticamService = this@MulticamService
    }
    private val binder = LocalBinder()

    override fun onBind(intent: Intent): IBinder {
        super.onBind(intent)
        return binder
    }

    companion object {
        const val TAG = "MulticamService"
        const val DISCOVERY_PORT = 54321
        const val CHANNEL_ID = "multicam_service"
        const val ACTION_TALLY = "com.multicam.android.TALLY_UPDATE"
        const val ACTION_STATUS = "com.multicam.android.STATUS_UPDATE"
        const val ACTION_PREVIEW = "com.multicam.android.PREVIEW_UPDATE"
        const val EXTRA_TALLY_STATE = "tally_state"
        const val EXTRA_STATUS = "status"
        const val EXTRA_IP = "device_ip"
        const val EXTRA_PREVIEW_STATUS = "preview_status"
        const val EXTRA_PREVIEW_DETAIL = "preview_detail"
        const val EXTRA_SENSOR_ORIENTATION = "sensor_orientation"
        const val EXTRA_ENC_W = "enc_w"
        const val EXTRA_ENC_H = "enc_h"

        const val ACTION_CAMERA_PARAMS = "com.multicam.android.CAMERA_PARAMS"
        const val EXTRA_MAX_ZOOM = "max_zoom"
        const val EXTRA_EXP_MIN = "exp_min"
        const val EXTRA_EXP_MAX = "exp_max"
    }

    private val scope = CoroutineScope(Dispatchers.IO + Job())

    private var wakeLock: android.os.PowerManager.WakeLock? = null

    private lateinit var deviceId: String
    private lateinit var deviceName: String

    @Volatile private var running = false
    @Volatile private var serverAddress: InetAddress? = null
    @Volatile private var localIp: String = ""

    @Volatile private var previewEncoderRunning = false
    @Volatile private var previewServerIp: String? = null
    @Volatile private var previewServerPort: Int = 0

    @Volatile private var programEncoderRunning = false
    @Volatile private var programServerIp: String? = null
    @Volatile private var programServerPort: Int = 0

    @Volatile private var currentTallyState = "inactive"

    @Volatile private var rtpSeqPreview: Int = 0
    @Volatile private var rtpSeqProgram: Int = 0
    @Volatile private var packetsSentPreview: Long = 0L
    @Volatile private var packetsSentProgram: Long = 0L

    // Exposed so force_idr command can request a sync frame without restarting the encoder
    @Volatile private var previewCodec: MediaCodec? = null

    @Volatile private var previewStatus = "idle"
    @Volatile private var previewError = ""

    // ─── Preview display surface (from Activity's TextureView) ───────────────
    @Volatile private var pendingPreviewTexture: android.graphics.SurfaceTexture? = null
    @Volatile private var previewDisplaySurface: Surface? = null
    @Volatile private var needsSessionRebuild = false
    @Volatile var encWidthForTexture = 0
    @Volatile var encHeightForTexture = 0
    @Volatile var lastSensorOrientation = 90

    // ─── Camera controls (ISP-level, sem overhead de encoding) ───────────────
    @Volatile var userZoom = 1.0f
    @Volatile var userExposureCompensation = 0
    @Volatile var userRotation = 0      // 0, 90, 180, 270 — só afeta TextureView local
    @Volatile var userMirror = false    // só afeta TextureView local
    @Volatile var userWbMode = 1        // 1=AUTO, 2=INCANDESCENT, 3=FLUORESCENT, 5=DAYLIGHT, 6=CLOUDY
    @Volatile var userFocusLocked = false  // false=CONTINUOUS_VIDEO, true=OFF (manual)

    // ─── Sessão ativa para atualizações em tempo real (zoom, exposição) ──────
    @Volatile private var activeCaptureSession: CameraCaptureSession? = null
    @Volatile private var activeCaptureBuilder: CaptureRequest.Builder? = null
    @Volatile private var activeCameraId: String? = null
    @Volatile private var activeCameraManager: CameraManager? = null

    // ─── Camera selection ─────────────────────────────────────────────────────
    @Volatile var currentCameraFacing = android.hardware.camera2.CameraCharacteristics.LENS_FACING_BACK

    private data class PreviewParams(
        val serverIp: String, val port: Int,
        val resolution: String, val fps: Int, val bitrate: Int
    )
    @Volatile private var lastPreviewParams: PreviewParams? = null

    fun switchCamera() {
        currentCameraFacing = if (currentCameraFacing == android.hardware.camera2.CameraCharacteristics.LENS_FACING_BACK)
            android.hardware.camera2.CameraCharacteristics.LENS_FACING_FRONT
        else
            android.hardware.camera2.CameraCharacteristics.LENS_FACING_BACK
        val params = lastPreviewParams ?: return
        scope.launch {
            stopPreviewStream()
            delay(400)
            startPreviewStream(params.serverIp, params.port, params.resolution, params.fps, params.bitrate)
        }
    }

    fun setPreviewTexture(texture: android.graphics.SurfaceTexture?) {
        synchronized(this) {
            if (texture == null) {
                previewDisplaySurface?.release()
                previewDisplaySurface = null
                pendingPreviewTexture = null
            } else if (encWidthForTexture > 0) {
                previewDisplaySurface?.release()
                texture.setDefaultBufferSize(encWidthForTexture, encHeightForTexture)
                previewDisplaySurface = Surface(texture)
                pendingPreviewTexture = null
            } else {
                pendingPreviewTexture = texture
                previewDisplaySurface?.release()
                previewDisplaySurface = null
            }
            needsSessionRebuild = true
        }
    }

    private fun applyPendingTexture(encW: Int, encH: Int) {
        val tex = pendingPreviewTexture ?: return
        pendingPreviewTexture = null
        previewDisplaySurface?.release()
        tex.setDefaultBufferSize(encW, encH)
        previewDisplaySurface = Surface(tex)
    }

    override fun onCreate() {
        super.onCreate()
        deviceId = getOrCreateDeviceId()
        deviceName = Build.MODEL ?: "android"

        // API 29+ (minSdk) requires foreground service type for camera access in background.
        // MIUI enforces this even on API 29-33; without it camera is killed in background.
        startForeground(1, buildNotification("Iniciando..."), ServiceInfo.FOREGROUND_SERVICE_TYPE_CAMERA)

        val pm = getSystemService(Context.POWER_SERVICE) as android.os.PowerManager
        wakeLock = pm.newWakeLock(android.os.PowerManager.PARTIAL_WAKE_LOCK, "multicam:streaming")
        wakeLock?.acquire()

        running = true
        startNetworking()
        Log.i(TAG, "MulticamService started — deviceId=$deviceId")
    }

    override fun onDestroy() {
        super.onDestroy()
        running = false
        previewEncoderRunning = false
        programEncoderRunning = false
        wakeLock?.release()
        wakeLock = null
        Log.i(TAG, "MulticamService destroyed")
    }

    private fun getOrCreateDeviceId(): String {
        val prefs = getSharedPreferences("multicam", Context.MODE_PRIVATE)
        return prefs.getString("device_id", null) ?: UUID.randomUUID().toString().also { id ->
            prefs.edit().putString("device_id", id).apply()
        }
    }

    // ─── Networking ──────────────────────────────────────────────────────────

    private fun startNetworking() {
        scope.launch {
            val socket = DatagramSocket(null)
            socket.reuseAddress = true
            socket.bind(InetSocketAddress(DISCOVERY_PORT))
            socket.broadcast = true

            val ip = getLocalIp()
            localIp = ip
            updateNotification("Ativo — $ip")
            broadcast(ACTION_STATUS, EXTRA_STATUS to "Ativo", EXTRA_IP to ip)

            launch {
                while (isActive && running) {
                    sendAnnounce(socket, ip)
                    delay(3000)
                }
            }

            val buf = ByteArray(65535)
            while (isActive && running) {
                try {
                    val packet = DatagramPacket(buf, buf.size)
                    socket.receive(packet)
                    val msg = String(packet.data, packet.offset, packet.length, StandardCharsets.UTF_8)
                    handleUdpMessage(socket, packet, msg)
                } catch (ex: Exception) {
                    if (running) Log.w(TAG, "UDP receive error: ${ex.message}")
                }
            }
            socket.close()
        }
    }

    private fun handleUdpMessage(socket: DatagramSocket, packet: DatagramPacket, msg: String) {
        try {
            val jo = JSONObject(msg)
            val type = jo.optString("type")
            val senderIp = packet.address.hostAddress ?: return

            when (type) {
                "probe" -> {
                    val resp = JSONObject().apply {
                        put("type", "probe_response")
                        put("device_id", deviceId)
                        put("name", deviceName)
                        put("timestamp", System.currentTimeMillis())
                    }.toString()
                    socket.send(DatagramPacket(resp.toByteArray(), resp.length, packet.address, packet.port))
                }

                "time_request" -> {
                    val nonce = jo.optString("nonce")
                    val t1 = System.currentTimeMillis()
                    val resp = JSONObject().apply {
                        put("type", "time_response")
                        put("nonce", nonce)
                        put("t1", t1)
                        put("t2", System.currentTimeMillis())
                    }.toString()
                    socket.send(DatagramPacket(resp.toByteArray(), resp.length, packet.address, packet.port))
                    serverAddress = packet.address
                }

                "request_preview" -> {
                    val port = jo.optInt("port", 5100)
                    val resolution = jo.optString("resolution", "360p")
                    val fps = jo.optInt("fps", 15)
                    val bitrate = jo.optInt("bitrate", 300_000)
                    Log.i(TAG, "request_preview → $senderIp:$port res=$resolution fps=$fps")
                    serverAddress = packet.address
                    previewServerIp = senderIp
                    previewServerPort = port
                    if (!previewEncoderRunning) {
                        scope.launch {
                            // Local retry loop: handles transient camera interruptions (thermal, privacy)
                            for (attempt in 0..4) {
                                if (!running) break
                                startPreviewStream(senderIp, port, resolution, fps, bitrate)
                                if (!running || previewStatus == "stopped") break
                                Log.w(TAG, "preview ended status=$previewStatus, local retry ${attempt+1}/5 in 2s")
                                delay(2000L)
                            }
                        }
                    }
                }

                "request_stream" -> {
                    val port = jo.optInt("port", 5004)
                    val resolution = jo.optString("resolution", "720p")
                    val fps = jo.optInt("fps", 30)
                    val bitrate = jo.optInt("bitrate", 2_000_000)
                    Log.i(TAG, "request_stream → $senderIp:$port res=$resolution fps=$fps")
                    serverAddress = packet.address
                    programServerIp = senderIp
                    programServerPort = port
                    scope.launch {
                        stopPreviewStream()
                        delay(300)
                        startProgramStream(senderIp, port, resolution, fps, bitrate)
                    }
                }

                "stop_stream" -> {
                    scope.launch {
                        stopProgramStream()
                        delay(300)
                        val pIp = previewServerIp
                        if (pIp != null && previewServerPort > 0) {
                            startPreviewStream(pIp, previewServerPort, "360p", 15, 300_000)
                        }
                    }
                }

                "stop_preview" -> stopPreviewStream()

                "tally" -> {
                    val state = jo.optString("state", "inactive")
                    currentTallyState = state
                    updateNotification("Tally: $state")
                    broadcast(ACTION_TALLY, EXTRA_TALLY_STATE to state)
                    Log.i(TAG, "tally=$state")
                }

                "force_idr" -> {
                    try {
                        val bundle = android.os.Bundle()
                        bundle.putInt(MediaCodec.PARAMETER_KEY_REQUEST_SYNC_FRAME, 0)
                        previewCodec?.setParameters(bundle)
                        Log.i(TAG, "force_idr applied")
                    } catch (ex: Exception) {
                        Log.w(TAG, "force_idr failed: ${ex.message}")
                    }
                }

                "set_bitrate" -> {
                    val bitrate = jo.optInt("bitrate", 8_000_000)
                    try {
                        val bundle = android.os.Bundle()
                        bundle.putInt(MediaCodec.PARAMETER_KEY_VIDEO_BITRATE, bitrate)
                        previewCodec?.setParameters(bundle)
                        Log.i(TAG, "set_bitrate=$bitrate")
                    } catch (ex: Exception) {
                        Log.w(TAG, "set_bitrate failed: ${ex.message}")
                    }
                }

                "set_wb" -> {
                    val mode = jo.optInt("mode", 1)
                    setWhiteBalance(mode)
                    Log.i(TAG, "set_wb mode=$mode")
                }

                "set_focus" -> {
                    val locked = jo.optBoolean("locked", false)
                    setFocusLock(locked)
                    Log.i(TAG, "set_focus locked=$locked")
                }

                "discover" -> {
                    // Server initiated discovery (bypass router broadcast filtering)
                    sendAnnounce(socket, localIp, packet.address)
                    Log.i(TAG, "discover from $senderIp — unicast announce sent")
                }

                "command" -> Log.i(TAG, "command: ${jo.optString("action")}")

                else -> Log.v(TAG, "unknown type=$type from $senderIp")
            }
        } catch (ex: Exception) {
            Log.w(TAG, "message parse error: ${ex.message}")
        }
    }

    private fun sendAnnounce(socket: DatagramSocket, ip: String, dest: InetAddress? = null) {
        try {
            val jo = JSONObject().apply {
                put("type", "announce")
                put("device_id", deviceId)
                put("name", deviceName)
                put("ip", ip)
                put("battery", getBatteryLevel())
                put("temperature", 0.0)
                put("wifi_rssi", getWifiRssi())
                put("resolutions", org.json.JSONArray(listOf("360p", "720p", "1080p")))
                put("fps", org.json.JSONArray(listOf(15, 30, 60)))
                put("codecs", org.json.JSONArray(listOf("h264")))
                put("preview_status", previewStatus)
                if (previewError.isNotEmpty()) put("preview_error", previewError)
                put("rotation", userRotation)
                put("mirror", userMirror)
                put("timestamp", System.currentTimeMillis())
            }
            val data = jo.toString().toByteArray(StandardCharsets.UTF_8)
            val target = dest ?: InetAddress.getByName("255.255.255.255")
            socket.send(DatagramPacket(data, data.size, target, DISCOVERY_PORT))
        } catch (ex: Exception) {
            Log.w(TAG, "announce error: ${ex.message}")
        }
    }

    private fun sendStatusUpdate(serverIp: String, status: String, error: String = "") {
        try {
            val jo = JSONObject().apply {
                put("type", "status_update")
                put("device_id", deviceId)
                put("preview_status", status)
                if (error.isNotEmpty()) put("preview_error", error)
            }
            val data = jo.toString().toByteArray()
            DatagramSocket().use { sock ->
                sock.send(DatagramPacket(data, data.size, InetAddress.getByName(serverIp), DISCOVERY_PORT))
            }
            Log.d(TAG, "status_update → $serverIp: $status")
        } catch (ex: Exception) {
            Log.w(TAG, "sendStatusUpdate failed: ${ex.message}")
        }
    }

    // ─── Camera2 helpers ─────────────────────────────────────────────────────

    private fun getBackCameraId(cameraManager: CameraManager): String? {
        val ids = cameraManager.cameraIdList.filter { id ->
            try { cameraManager.getCameraCharacteristics(id)
                .get(CameraCharacteristics.LENS_FACING) == CameraCharacteristics.LENS_FACING_BACK
            } catch (_: Exception) { false }
        }
        // Prefer non-legacy cameras; on multi-camera phones (Redmi) the main sensor may not be first
        return ids.firstOrNull { id ->
            try {
                val lvl = cameraManager.getCameraCharacteristics(id)
                    .get(CameraCharacteristics.INFO_SUPPORTED_HARDWARE_LEVEL)
                lvl != CameraCharacteristics.INFO_SUPPORTED_HARDWARE_LEVEL_LEGACY
            } catch (_: Exception) { false }
        } ?: ids.firstOrNull()
    }

    private fun getFrontCameraId(cameraManager: CameraManager): String? {
        val ids = cameraManager.cameraIdList.filter { id ->
            try { cameraManager.getCameraCharacteristics(id)
                .get(CameraCharacteristics.LENS_FACING) == CameraCharacteristics.LENS_FACING_FRONT
            } catch (_: Exception) { false }
        }
        return ids.firstOrNull { id ->
            try {
                val lvl = cameraManager.getCameraCharacteristics(id)
                    .get(CameraCharacteristics.INFO_SUPPORTED_HARDWARE_LEVEL)
                lvl != CameraCharacteristics.INFO_SUPPORTED_HARDWARE_LEVEL_LEGACY
            } catch (_: Exception) { false }
        } ?: ids.firstOrNull()
    }

    // Seleciona a resolução suportada mais próxima da desejada
    private fun getBestSize(cameraManager: CameraManager, cameraId: String, reqW: Int, reqH: Int): Pair<Int, Int> {
        return try {
            val map = cameraManager.getCameraCharacteristics(cameraId)
                .get(CameraCharacteristics.SCALER_STREAM_CONFIGURATION_MAP) ?: return reqW to reqH
            val sizes = map.getOutputSizes(android.graphics.SurfaceTexture::class.java)
                ?: return reqW to reqH
            Log.i(TAG, "Camera output sizes: ${sizes.take(10).joinToString()}")
            val best = sizes.minByOrNull { Math.abs(it.width.toLong() * it.height - reqW.toLong() * reqH) }
            best?.let { it.width to it.height } ?: (reqW to reqH)
        } catch (e: Exception) {
            Log.w(TAG, "getBestSize failed: ${e.message}")
            reqW to reqH
        }
    }

    @SuppressLint("MissingPermission")
    private suspend fun openCameraDevice(cameraManager: CameraManager, cameraId: String): CameraDevice =
        suspendCancellableCoroutine { cont ->
            cameraManager.openCamera(cameraId, object : CameraDevice.StateCallback() {
                override fun onOpened(camera: CameraDevice) {
                    if (cont.isActive) cont.resume(camera)
                }
                override fun onDisconnected(camera: CameraDevice) {
                    camera.close()
                    if (cont.isActive) cont.resumeWithException(Exception("Camera disconnected"))
                }
                override fun onError(camera: CameraDevice, error: Int) {
                    camera.close()
                    if (cont.isActive) cont.resumeWithException(Exception("Camera device error $error"))
                }
            }, Handler(Looper.getMainLooper()))
        }

    private suspend fun createCaptureSession(camera: CameraDevice, surfaces: List<Surface>): CameraCaptureSession =
        suspendCancellableCoroutine { cont ->
            camera.createCaptureSession(surfaces, object : CameraCaptureSession.StateCallback() {
                override fun onConfigured(session: CameraCaptureSession) {
                    if (cont.isActive) cont.resume(session)
                }
                override fun onConfigureFailed(session: CameraCaptureSession) {
                    if (cont.isActive) cont.resumeWithException(Exception("Capture session configure failed"))
                }
            }, Handler(Looper.getMainLooper()))
        }

    // ─── Preview stream (Camera2 + MediaCodec, contínuo, baixa qualidade) ────

    private suspend fun startPreviewStream(serverIp: String, port: Int, resolution: String, fps: Int, bitrate: Int) {
        if (previewEncoderRunning) return
        previewEncoderRunning = true
        lastPreviewParams = PreviewParams(serverIp, port, resolution, fps, bitrate)
        previewStatus = "starting"
        previewError = ""
        sendStatusUpdate(serverIp, "starting")
        Log.i(TAG, "startPreviewStream → $serverIp:$port res=$resolution fps=$fps facing=$currentCameraFacing")

        var codec: MediaCodec? = null
        var camera: CameraDevice? = null
        var session: CameraCaptureSession? = null
        var udpSocket: DatagramSocket? = null

        try {
            val cameraManager = getSystemService(Context.CAMERA_SERVICE) as CameraManager
            val cameraId = when (currentCameraFacing) {
                android.hardware.camera2.CameraCharacteristics.LENS_FACING_FRONT ->
                    getFrontCameraId(cameraManager) ?: getBackCameraId(cameraManager)
                else -> getBackCameraId(cameraManager)
            } ?: cameraManager.cameraIdList.firstOrNull()
              ?: throw Exception("Nenhuma câmera encontrada")

            val (reqW, reqH) = resolutionToPair(resolution)
            val cameraPreferred = getBestSize(cameraManager, cameraId, reqW, reqH)
            // Try camera-preferred size then standard fallbacks — some devices reject non-standard sizes
            val sizeCandidates = listOf(cameraPreferred, 640 to 480, 480 to 360, 320 to 240).distinct()
            var encW = reqW
            var encH = reqH
            for ((w, h) in sizeCandidates) {
                val c = setupEncoder(w, h, fps, bitrate)
                if (c != null) { codec = c; encW = w; encH = h; break }
            }
            if (codec == null) throw Exception("setupEncoder falhou para todas as resoluções")
            Log.i(TAG, "Encoder size: ${encW}x${encH} (requested ${reqW}x${reqH})")
            sendStatusUpdate(serverIp, "size_${encW}x${encH}")

            synchronized(this) {
                encWidthForTexture = encW
                encHeightForTexture = encH
                applyPendingTexture(encW, encH)
            }
            val encoderSurface = codec.createInputSurface()
            codec.start()
            previewCodec = codec
            sendStatusUpdate(serverIp, "encoder_ready")

            camera = openCameraDevice(cameraManager, cameraId)
            val characteristics = try { cameraManager.getCameraCharacteristics(cameraId) } catch (_: Exception) { null }
            val sensorOrientation = characteristics?.get(CameraCharacteristics.SENSOR_ORIENTATION) ?: 90
            lastSensorOrientation = sensorOrientation
            sendStatusUpdate(serverIp, "camera_opened")

            // Expõe limites reais de zoom e exposição para os sliders da UI
            val aeRange = characteristics?.get(CameraCharacteristics.CONTROL_AE_COMPENSATION_RANGE)
            val expMin = aeRange?.lower ?: -4
            val expMax = aeRange?.upper ?: 4
            val maxZoom = if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.R) {
                characteristics?.get(CameraCharacteristics.CONTROL_ZOOM_RATIO_RANGE)?.upper?.toFloat() ?: 8f
            } else {
                (characteristics?.get(CameraCharacteristics.SCALER_AVAILABLE_MAX_DIGITAL_ZOOM) ?: 4f).toFloat()
            }
            broadcast(ACTION_CAMERA_PARAMS,
                EXTRA_MAX_ZOOM to maxZoom.toString(),
                EXTRA_EXP_MIN to expMin.toString(),
                EXTRA_EXP_MAX to expMax.toString()
            )

            // ── Snapshot pattern: currentDisplaySurf é capturado no momento
            // da criação da sessão e repassado para buildRequest, garantindo
            // que a requisição só adiciona superfícies que estão na sessão.
            var currentDisplaySurf: Surface? = previewDisplaySurface
            needsSessionRebuild = false   // já capturamos o estado atual

            fun buildSurfaces(disp: Surface?) =
                mutableListOf(encoderSurface).also { if (disp != null) it.add(disp) }

            fun buildRequestBuilder(disp: Surface?): CaptureRequest.Builder =
                camera.createCaptureRequest(CameraDevice.TEMPLATE_RECORD).apply {
                    addTarget(encoderSurface)
                    if (disp != null) addTarget(disp)
                    applyZoomAndExposure(this, cameraManager, cameraId)
                }

            session = createCaptureSession(camera, buildSurfaces(currentDisplaySurf))
            var captureBuilder = buildRequestBuilder(currentDisplaySurf)
            activeCaptureSession = session
            activeCaptureBuilder = captureBuilder
            activeCameraId = cameraId
            activeCameraManager = cameraManager
            session.setRepeatingRequest(captureBuilder.build(), null, Handler(Looper.getMainLooper()))

            previewStatus = "camera_streaming"
            sendStatusUpdate(serverIp, "camera_streaming")
            broadcast(ACTION_PREVIEW,
                EXTRA_PREVIEW_STATUS to "camera_streaming",
                EXTRA_PREVIEW_DETAIL to "${encW}x${encH}",
                EXTRA_SENSOR_ORIENTATION to sensorOrientation.toString(),
                EXTRA_ENC_W to encW.toString(),
                EXTRA_ENC_H to encH.toString()
            )

            udpSocket = DatagramSocket()
            val serverAddr = InetAddress.getByName(serverIp)
            val bufInfo = MediaCodec.BufferInfo()
            val ssrc = (Math.random() * Int.MAX_VALUE).toInt()
            var loopIter = 0L

            while (previewEncoderRunning && running) {
                // Só reconstrói a sessão se a superfície de exibição mudou
                if (needsSessionRebuild) {
                    needsSessionRebuild = false
                    synchronized(this) { applyPendingTexture(encW, encH) }
                    val newDisplaySurf = previewDisplaySurface
                    if (newDisplaySurf !== currentDisplaySurf) {
                        currentDisplaySurf = newDisplaySurf
                        try { session?.stopRepeating(); session?.close() } catch (_: Exception) {}
                        session = createCaptureSession(camera, buildSurfaces(currentDisplaySurf))
                        captureBuilder = buildRequestBuilder(currentDisplaySurf)
                        activeCaptureSession = session
                        activeCaptureBuilder = captureBuilder
                        session.setRepeatingRequest(captureBuilder.build(), null, Handler(Looper.getMainLooper()))
                        Log.i(TAG, "session rebuilt — displaySurf=${currentDisplaySurf != null}")
                    }
                }

                val outIdx = codec.dequeueOutputBuffer(bufInfo, 10_000)
                loopIter++
                if (outIdx >= 0) {
                    val outBuf = codec.getOutputBuffer(outIdx)
                    if (outBuf != null && bufInfo.size > 0) {
                        val nal = ByteArray(bufInfo.size)
                        outBuf.get(nal)
                        val nalUnits = if (hasAnnexBStartCode(nal)) annexBToNalUnits(nal) else listOf(nal)
                        for (nalUnit in nalUnits) {
                            if (nalUnit.isEmpty()) continue
                            rtpSeqPreview = sendRtpFragmented(udpSocket, nalUnit, serverAddr, port, ssrc, rtpSeqPreview)
                            packetsSentPreview++
                        }
                        if (packetsSentPreview == 1L) {
                            previewStatus = "streaming"
                            sendStatusUpdate(serverIp, "streaming")
                            broadcast(ACTION_PREVIEW, EXTRA_PREVIEW_STATUS to "streaming", EXTRA_PREVIEW_DETAIL to "${encW}x${encH} · ${fps}fps")
                        }
                    }
                    codec.releaseOutputBuffer(outIdx, false)
                } else if (outIdx == MediaCodec.INFO_OUTPUT_FORMAT_CHANGED) {
                    Log.i(TAG, "preview: format changed at iter $loopIter")
                }
                if (packetsSentPreview == 0L && loopIter == 300L) {
                    sendStatusUpdate(serverIp, "no_frames_300iters")
                    Log.w(TAG, "preview: 300 iters, 0 frames — cameraId=$cameraId displaySurf=${currentDisplaySurf != null}")
                }
            }

            previewStatus = "stopped"
            Log.i(TAG, "preview stopped — sent=$packetsSentPreview packets")
        } catch (ex: Exception) {
            previewStatus = "error"
            previewError = ex.javaClass.simpleName + ": " + (ex.message ?: "unknown")
            sendStatusUpdate(serverIp, "error", previewError)
            Log.e(TAG, "preview stream error: ${ex.message}", ex)
        } finally {
            activeCaptureSession = null
            activeCaptureBuilder = null
            activeCameraId = null
            activeCameraManager = null
            previewEncoderRunning = false
            previewCodec = null
            synchronized(this) { encWidthForTexture = 0; encHeightForTexture = 0 }
            try { session?.stopRepeating() } catch (_: Exception) {}
            try { session?.close() } catch (_: Exception) {}
            try { camera?.close() } catch (_: Exception) {}
            try { codec?.stop() } catch (_: Exception) {}
            try { codec?.release() } catch (_: Exception) {}
            try { udpSocket?.close() } catch (_: Exception) {}
        }
    }

    private fun stopPreviewStream() {
        previewEncoderRunning = false
        Log.i(TAG, "stopPreviewStream requested")
    }

    // ─── Program stream (Camera2 + MediaCodec, alta qualidade, sob demanda) ──

    private suspend fun startProgramStream(serverIp: String, port: Int, resolution: String, fps: Int, bitrate: Int) {
        if (programEncoderRunning) return
        programEncoderRunning = true
        Log.i(TAG, "startProgramStream → $serverIp:$port res=$resolution fps=$fps bitrate=$bitrate")

        var codec: MediaCodec? = null
        var camera: CameraDevice? = null
        var session: CameraCaptureSession? = null
        var udpSocket: DatagramSocket? = null
        var telemetrySocket: DatagramSocket? = null

        try {
            val cameraManager = getSystemService(Context.CAMERA_SERVICE) as CameraManager
            val cameraId = getBackCameraId(cameraManager)
                ?: throw Exception("Câmera traseira não encontrada")

            val (reqW, reqH) = resolutionToPair(resolution)
            val (encW, encH) = getBestSize(cameraManager, cameraId, reqW, reqH)
            Log.i(TAG, "Program encoder size: ${encW}x${encH}")

            codec = setupEncoder(encW, encH, fps, bitrate)
                ?: throw Exception("setupEncoder falhou")
            val surface = codec.createInputSurface()
            codec.start()

            camera = openCameraDevice(cameraManager, cameraId)
            session = createCaptureSession(camera, listOf(surface))
            val request = camera.createCaptureRequest(CameraDevice.TEMPLATE_RECORD).apply {
                addTarget(surface)
            }.build()
            session.setRepeatingRequest(request, null, Handler(Looper.getMainLooper()))

            udpSocket = DatagramSocket()
            telemetrySocket = DatagramSocket()
            val serverAddr = InetAddress.getByName(serverIp)
            val bufInfo = MediaCodec.BufferInfo()
            val ssrc = (Math.random() * Int.MAX_VALUE).toInt()

            while (programEncoderRunning && running) {
                val outIdx = codec.dequeueOutputBuffer(bufInfo, 10_000)
                if (outIdx >= 0) {
                    val outBuf = codec.getOutputBuffer(outIdx)
                    if (outBuf != null && bufInfo.size > 0) {
                        val nal = ByteArray(bufInfo.size)
                        outBuf.get(nal)
                        val nalUnits = if (hasAnnexBStartCode(nal)) annexBToNalUnits(nal) else listOf(nal)
                        for (nalUnit in nalUnits) {
                            if (nalUnit.isEmpty()) continue
                            rtpSeqProgram = sendRtpFragmented(udpSocket, nalUnit, serverAddr, port, ssrc, rtpSeqProgram)
                            packetsSentProgram++
                        }
                        sendTelemetry(telemetrySocket, serverAddr, rtpSeqProgram, packetsSentProgram)
                    }
                    codec.releaseOutputBuffer(outIdx, false)
                }
            }

            Log.i(TAG, "program stopped — sent=$packetsSentProgram")
        } catch (ex: Exception) {
            Log.e(TAG, "program stream error: ${ex.message}", ex)
        } finally {
            programEncoderRunning = false
            try { session?.stopRepeating() } catch (_: Exception) {}
            try { session?.close() } catch (_: Exception) {}
            try { camera?.close() } catch (_: Exception) {}
            try { codec?.stop() } catch (_: Exception) {}
            try { codec?.release() } catch (_: Exception) {}
            try { udpSocket?.close() } catch (_: Exception) {}
            try { telemetrySocket?.close() } catch (_: Exception) {}
        }
    }

    private fun stopProgramStream() {
        programEncoderRunning = false
        Log.i(TAG, "stopProgramStream requested")
    }

    // ─── RTP / Encoder helpers ────────────────────────────────────────────────

    private fun setupEncoder(width: Int, height: Int, fps: Int, bitrate: Int): MediaCodec? {
        return try {
            val format = MediaFormat.createVideoFormat("video/avc", width, height).apply {
                setInteger(MediaFormat.KEY_BIT_RATE, bitrate)
                setInteger(MediaFormat.KEY_FRAME_RATE, fps)
                setInteger(MediaFormat.KEY_I_FRAME_INTERVAL, 1)
                setInteger(MediaFormat.KEY_COLOR_FORMAT, MediaCodecInfo.CodecCapabilities.COLOR_FormatSurface)
                // Inline SPS+PPS before every IDR — decoders joining mid-stream (FFmpeg relay) can decode without seeing stream start
                if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.S) {
                    setInteger(MediaFormat.KEY_PREPEND_HEADER_TO_SYNC_FRAMES, 1)
                }
                try { setInteger("prepend-sps-pps-to-idr-frames", 1) } catch (_: Exception) {}
            }
            val c = MediaCodec.createEncoderByType("video/avc")
            try {
                c.configure(format, null, null, MediaCodec.CONFIGURE_FLAG_ENCODE)
                c
            } catch (ex: Exception) {
                Log.w(TAG, "encoder configure failed at ${width}x${height}: ${ex.message}")
                try { c.release() } catch (_: Exception) {}
                null
            }
        } catch (ex: Exception) {
            Log.e(TAG, "encoder create failed: ${ex.message}")
            null
        }
    }

    private fun sendRtp(socket: DatagramSocket, nal: ByteArray, addr: InetAddress, port: Int, ssrc: Int, seq: Int) {
        val ts = (System.currentTimeMillis() * 90000 / 1000).toInt()
        val rtp = ByteArray(12 + nal.size)
        rtp[0] = 0x80.toByte()
        rtp[1] = (96 or 0x80).toByte()
        rtp[2] = ((seq shr 8) and 0xFF).toByte()
        rtp[3] = (seq and 0xFF).toByte()
        rtp[4] = ((ts shr 24) and 0xFF).toByte()
        rtp[5] = ((ts shr 16) and 0xFF).toByte()
        rtp[6] = ((ts shr 8) and 0xFF).toByte()
        rtp[7] = (ts and 0xFF).toByte()
        rtp[8] = ((ssrc shr 24) and 0xFF).toByte()
        rtp[9] = ((ssrc shr 16) and 0xFF).toByte()
        rtp[10] = ((ssrc shr 8) and 0xFF).toByte()
        rtp[11] = (ssrc and 0xFF).toByte()
        System.arraycopy(nal, 0, rtp, 12, nal.size)
        socket.send(DatagramPacket(rtp, rtp.size, addr, port))
    }

    // Returns the next sequence number to use (caller must assign back)
    private fun sendRtpFragmented(socket: DatagramSocket, nal: ByteArray, addr: InetAddress, port: Int, ssrc: Int, seq: Int): Int {
        val mtu = 1200
        if (nal.size <= mtu - 12) { sendRtp(socket, nal, addr, port, ssrc, seq); return (seq + 1) and 0xFFFF }
        val nalHeader = nal[0]
        val nalType = nalHeader.toInt() and 0x1F
        val fuIndicator = ((nalHeader.toInt() and 0xE0) or 28).toByte()
        var offset = 1; var localSeq = seq
        val ts = (System.currentTimeMillis() * 90000 / 1000).toInt()
        while (offset < nal.size) {
            val chunkSize = minOf(mtu - 14, nal.size - offset)
            val isLast = (offset + chunkSize) >= nal.size
            val fuHeader = when {
                offset == 1 -> ((1 shl 7) or (nalType and 0x1F)).toByte()
                isLast -> ((1 shl 6) or (nalType and 0x1F)).toByte()
                else -> (nalType and 0x1F).toByte()
            }
            val rtp = ByteArray(14 + chunkSize)
            rtp[0] = 0x80.toByte(); rtp[1] = if (isLast) (96 or 0x80).toByte() else 96.toByte()
            rtp[2] = ((localSeq shr 8) and 0xFF).toByte(); rtp[3] = (localSeq and 0xFF).toByte()
            rtp[4] = ((ts shr 24) and 0xFF).toByte(); rtp[5] = ((ts shr 16) and 0xFF).toByte()
            rtp[6] = ((ts shr 8) and 0xFF).toByte(); rtp[7] = (ts and 0xFF).toByte()
            rtp[8] = ((ssrc shr 24) and 0xFF).toByte(); rtp[9] = ((ssrc shr 16) and 0xFF).toByte()
            rtp[10] = ((ssrc shr 8) and 0xFF).toByte(); rtp[11] = (ssrc and 0xFF).toByte()
            rtp[12] = fuIndicator; rtp[13] = fuHeader
            System.arraycopy(nal, offset, rtp, 14, chunkSize)
            socket.send(DatagramPacket(rtp, rtp.size, addr, port))
            localSeq = (localSeq + 1) and 0xFFFF; offset += chunkSize
        }
        return localSeq
    }

    private fun hasAnnexBStartCode(data: ByteArray): Boolean =
        data.size >= 3 && data[0] == 0.toByte() && data[1] == 0.toByte() &&
        (data[2] == 1.toByte() || (data.size >= 4 && data[2] == 0.toByte() && data[3] == 1.toByte()))

    // Splits an Annex-B buffer containing multiple NAL units (e.g. SPS+PPS+IDR) into individual raw NALs
    private fun annexBToNalUnits(data: ByteArray): List<ByteArray> {
        val result = mutableListOf<ByteArray>()
        var i = 0
        while (i < data.size) {
            val startLen = when {
                i + 3 < data.size && data[i] == 0.toByte() && data[i+1] == 0.toByte() && data[i+2] == 0.toByte() && data[i+3] == 1.toByte() -> 4
                i + 2 < data.size && data[i] == 0.toByte() && data[i+1] == 0.toByte() && data[i+2] == 1.toByte() -> 3
                else -> { i++; continue }
            }
            val nalStart = i + startLen
            if (nalStart >= data.size) break
            var nalEnd = data.size
            var j = nalStart + 1
            while (j + 2 < data.size) {
                if (data[j] == 0.toByte() && data[j+1] == 0.toByte() &&
                    (data[j+2] == 1.toByte() || (j + 3 < data.size && data[j+2] == 0.toByte() && data[j+3] == 1.toByte()))) {
                    nalEnd = j; break
                }
                j++
            }
            result.add(data.copyOfRange(nalStart, nalEnd))
            i = nalEnd
        }
        return if (result.isEmpty()) listOf(data) else result
    }

    private fun sendTelemetry(socket: DatagramSocket, addr: InetAddress, seq: Int, packetsSent: Long) {
        try {
            val jo = JSONObject().apply {
                put("type", "rtp_telemetry")
                put("device_id", deviceId)
                put("seq", seq)
                put("rtp_ts", System.currentTimeMillis() * 90000 / 1000)
                put("send_ts", System.currentTimeMillis())
                put("packets_sent", packetsSent)
            }
            val data = jo.toString().toByteArray()
            socket.send(DatagramPacket(data, data.size, addr, DISCOVERY_PORT))
        } catch (_: Exception) {}
    }

    // ─── Device info helpers ─────────────────────────────────────────────────

    private fun getBatteryLevel(): Int {
        val bm = getSystemService(Context.BATTERY_SERVICE) as BatteryManager
        return bm.getIntProperty(BatteryManager.BATTERY_PROPERTY_CAPACITY)
    }

    private fun getWifiRssi(): Int {
        @Suppress("DEPRECATION")
        val wm = applicationContext.getSystemService(Context.WIFI_SERVICE) as android.net.wifi.WifiManager
        @Suppress("DEPRECATION")
        return wm.connectionInfo?.rssi ?: 0
    }

    private fun getLocalIp(): String {
        @Suppress("DEPRECATION")
        val wm = applicationContext.getSystemService(Context.WIFI_SERVICE) as android.net.wifi.WifiManager
        @Suppress("DEPRECATION")
        val ipInt = wm.connectionInfo?.ipAddress ?: 0
        return intToIp(ipInt)
    }

    private fun intToIp(ip: Int): String =
        "${ip and 0xFF}.${(ip shr 8) and 0xFF}.${(ip shr 16) and 0xFF}.${(ip shr 24) and 0xFF}"

    private fun resolutionToPair(resolution: String): Pair<Int, Int> = when (resolution) {
        "1080p" -> 1920 to 1080
        "720p"  -> 1280 to 720
        "480p"  -> 640 to 480
        else    -> 480 to 360
    }

    // ─── Notification / broadcast ─────────────────────────────────────────────

    private fun updateNotification(text: String) {
        val nm = getSystemService(Context.NOTIFICATION_SERVICE) as NotificationManager
        nm.notify(1, buildNotification(text))
    }

    private fun buildNotification(text: String): android.app.Notification {
        val nm = getSystemService(Context.NOTIFICATION_SERVICE) as NotificationManager
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.O) {
            nm.createNotificationChannel(NotificationChannel(CHANNEL_ID, "MultiCam Service", NotificationManager.IMPORTANCE_LOW))
        }
        val pi = PendingIntent.getActivity(this, 0, Intent(this, MainActivity::class.java), PendingIntent.FLAG_IMMUTABLE)
        return NotificationCompat.Builder(this, CHANNEL_ID)
            .setContentTitle("MultiCam Studio")
            .setContentText(text)
            .setSmallIcon(android.R.drawable.ic_menu_camera)
            .setContentIntent(pi)
            .build()
    }

    private fun broadcast(action: String, vararg extras: Pair<String, String>) {
        val intent = Intent(action).setPackage(packageName)
        extras.forEach { (k, v) -> intent.putExtra(k, v) }
        sendBroadcast(intent)
    }

    // ─── Camera controls (ISP-level, zero overhead de encoding) ─────────────

    private fun applyZoomAndExposure(builder: CaptureRequest.Builder, cameraManager: CameraManager, cameraId: String) {
        if (userZoom > 1.0f) {
            try {
                if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.R) {
                    builder.set(CaptureRequest.CONTROL_ZOOM_RATIO, userZoom)
                } else {
                    val chars = cameraManager.getCameraCharacteristics(cameraId)
                    val sensorRect = chars.get(CameraCharacteristics.SENSOR_INFO_ACTIVE_ARRAY_SIZE)
                    if (sensorRect != null) {
                        val cropW = (sensorRect.width() / userZoom).toInt().coerceAtLeast(1)
                        val cropH = (sensorRect.height() / userZoom).toInt().coerceAtLeast(1)
                        val cropX = (sensorRect.width() - cropW) / 2
                        val cropY = (sensorRect.height() - cropH) / 2
                        builder.set(CaptureRequest.SCALER_CROP_REGION, Rect(cropX, cropY, cropX + cropW, cropY + cropH))
                    }
                }
            } catch (e: Exception) { Log.w(TAG, "applyZoom: ${e.message}") }
        }
        if (userExposureCompensation != 0) {
            try { builder.set(CaptureRequest.CONTROL_AE_EXPOSURE_COMPENSATION, userExposureCompensation) }
            catch (e: Exception) { Log.w(TAG, "applyExposure: ${e.message}") }
        }
        try {
            builder.set(CaptureRequest.CONTROL_AWB_MODE, userWbMode)
        } catch (e: Exception) { Log.w(TAG, "applyWB: ${e.message}") }
        try {
            val afMode = if (userFocusLocked) CaptureRequest.CONTROL_AF_MODE_OFF
                         else CaptureRequest.CONTROL_AF_MODE_CONTINUOUS_VIDEO
            builder.set(CaptureRequest.CONTROL_AF_MODE, afMode)
        } catch (e: Exception) { Log.w(TAG, "applyFocus: ${e.message}") }
    }

    fun applyLiveCapture() {
        val builder = activeCaptureBuilder ?: return
        val session = activeCaptureSession ?: return
        val camId = activeCameraId ?: return
        val camManager = activeCameraManager ?: return
        applyZoomAndExposure(builder, camManager, camId)
        try { session.setRepeatingRequest(builder.build(), null, Handler(Looper.getMainLooper())) }
        catch (e: Exception) { Log.w(TAG, "applyLiveCapture: ${e.message}") }
    }

    fun setZoom(zoom: Float) {
        userZoom = zoom.coerceIn(1.0f, 20.0f)
        scope.launch { applyLiveCapture() }
    }

    fun setExposureCompensation(steps: Int) {
        userExposureCompensation = steps
        scope.launch { applyLiveCapture() }
    }

    fun setWhiteBalance(mode: Int) {
        userWbMode = mode
        scope.launch { applyLiveCapture() }
    }

    fun setFocusLock(locked: Boolean) {
        userFocusLocked = locked
        scope.launch { applyLiveCapture() }
    }

    fun applyRotation(degrees: Int) {
        userRotation = degrees
        if (encWidthForTexture > 0) {
            broadcast(ACTION_PREVIEW,
                EXTRA_PREVIEW_STATUS to "rotation_update",
                EXTRA_PREVIEW_DETAIL to degrees.toString(),
                EXTRA_SENSOR_ORIENTATION to lastSensorOrientation.toString(),
                EXTRA_ENC_W to encWidthForTexture.toString(),
                EXTRA_ENC_H to encHeightForTexture.toString()
            )
        }
    }

    fun applyMirror(mirror: Boolean) {
        userMirror = mirror
        if (encWidthForTexture > 0) {
            broadcast(ACTION_PREVIEW,
                EXTRA_PREVIEW_STATUS to "mirror_update",
                EXTRA_PREVIEW_DETAIL to mirror.toString(),
                EXTRA_SENSOR_ORIENTATION to lastSensorOrientation.toString(),
                EXTRA_ENC_W to encWidthForTexture.toString(),
                EXTRA_ENC_H to encHeightForTexture.toString()
            )
        }
    }

    fun setResolutionFps(resolution: String, fps: Int) {
        val params = lastPreviewParams ?: return
        scope.launch {
            stopPreviewStream()
            delay(500)
            startPreviewStream(params.serverIp, params.port, resolution, fps, params.bitrate)
        }
    }

    private fun sendUdpToServer(jo: JSONObject) {
        val srvAddr = serverAddress ?: return
        try {
            val data = jo.toString().toByteArray(StandardCharsets.UTF_8)
            DatagramSocket().use { sock ->
                sock.send(DatagramPacket(data, data.size, srvAddr, DISCOVERY_PORT))
            }
        } catch (ex: Exception) {
            Log.w(TAG, "sendUdpToServer: ${ex.message}")
        }
    }

    fun requestGoLive() {
        scope.launch {
            sendUdpToServer(JSONObject().apply {
                put("type", "request_program")
                put("device_id", deviceId)
            })
        }
    }

    fun requestReleaseLive() {
        scope.launch {
            sendUdpToServer(JSONObject().apply {
                put("type", "release_program")
                put("device_id", deviceId)
            })
        }
    }
}
