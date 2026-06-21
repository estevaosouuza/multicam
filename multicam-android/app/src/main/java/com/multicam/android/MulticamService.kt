package com.multicam.android

import android.app.NotificationChannel
import android.app.NotificationManager
import android.app.PendingIntent
import android.content.Context
import android.content.Intent
import android.content.IntentFilter
import android.media.MediaCodec
import android.media.MediaCodecInfo
import android.media.MediaFormat
import android.os.BatteryManager
import android.os.Build
import android.util.Log
import androidx.camera.core.CameraSelector
import androidx.camera.core.Preview
import androidx.camera.lifecycle.ProcessCameraProvider
import androidx.core.app.NotificationCompat
import androidx.lifecycle.LifecycleService
import androidx.core.content.ContextCompat
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.Job
import kotlinx.coroutines.delay
import kotlinx.coroutines.isActive
import kotlinx.coroutines.launch
import kotlinx.coroutines.suspendCancellableCoroutine
import kotlinx.coroutines.withContext
import org.json.JSONObject
import kotlin.coroutines.resume
import kotlin.coroutines.resumeWithException
import java.net.DatagramPacket
import java.net.DatagramSocket
import java.net.InetAddress
import java.net.InetSocketAddress
import java.nio.charset.StandardCharsets
import java.util.UUID

class MulticamService : LifecycleService() {

    companion object {
        const val TAG = "MulticamService"
        const val DISCOVERY_PORT = 54321
        const val CHANNEL_ID = "multicam_service"
        const val ACTION_TALLY = "com.multicam.android.TALLY_UPDATE"
        const val ACTION_STATUS = "com.multicam.android.STATUS_UPDATE"
        const val EXTRA_TALLY_STATE = "tally_state"
        const val EXTRA_STATUS = "status"
    }

    private val scope = CoroutineScope(Dispatchers.IO + Job())

    private val deviceId: String = UUID.randomUUID().toString()
    private var deviceName: String = Build.MODEL ?: "android"

    @Volatile private var running = false
    @Volatile private var serverAddress: InetAddress? = null
    @Volatile private var serverPort = DISCOVERY_PORT

    // Encoder state
    @Volatile private var previewEncoderRunning = false
    @Volatile private var previewServerIp: String? = null
    @Volatile private var previewServerPort: Int = 0

    @Volatile private var programEncoderRunning = false
    @Volatile private var programServerIp: String? = null
    @Volatile private var programServerPort: Int = 0

    // Tally
    @Volatile private var currentTallyState = "inactive"

    // RTP counters
    @Volatile private var rtpSeqPreview: Int = 0
    @Volatile private var rtpSeqProgram: Int = 0
    @Volatile private var packetsSentPreview: Long = 0L
    @Volatile private var packetsSentProgram: Long = 0L

    @Volatile private var activeCameraProvider: ProcessCameraProvider? = null

    override fun onCreate() {
        super.onCreate()
        startForeground(1, buildNotification("Iniciando..."))
        running = true
        startNetworking()
        Log.i(TAG, "MulticamService started — deviceId=$deviceId")
    }

    override fun onDestroy() {
        super.onDestroy()
        running = false
        previewEncoderRunning = false
        programEncoderRunning = false
        Log.i(TAG, "MulticamService destroyed")
    }

    // ─── Networking ──────────────────────────────────────────────────────────

    private fun startNetworking() {
        scope.launch {
            val socket = DatagramSocket(null)
            socket.reuseAddress = true
            socket.bind(InetSocketAddress(DISCOVERY_PORT))
            socket.broadcast = true

            val ip = getLocalIp()
            updateNotification("Ativo — $ip")
            broadcast(ACTION_STATUS, EXTRA_STATUS to "Ativo ($ip)")

            // Announce loop
            launch {
                while (isActive && running) {
                    sendAnnounce(socket, ip)
                    delay(3000)
                }
            }

            // Listen loop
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
                    scope.launch { startPreviewStream(senderIp, port, resolution, fps, bitrate) }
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
                    Log.i(TAG, "stop_stream received")
                    scope.launch {
                        stopProgramStream()
                        delay(300)
                        // Restart preview after program ends
                        val pIp = previewServerIp
                        if (pIp != null && previewServerPort > 0) {
                            startPreviewStream(pIp, previewServerPort, "360p", 15, 300_000)
                        }
                    }
                }

                "stop_preview" -> {
                    Log.i(TAG, "stop_preview received")
                    stopPreviewStream()
                }

                "tally" -> {
                    val state = jo.optString("state", "inactive")
                    currentTallyState = state
                    updateNotification("Tally: $state")
                    broadcast(ACTION_TALLY, EXTRA_TALLY_STATE to state)
                    Log.i(TAG, "tally=$state")
                }

                "command" -> {
                    val action = jo.optString("action")
                    val executeAt = jo.optLong("execute_at", 0L)
                    Log.i(TAG, "command action=$action executeAt=$executeAt")
                    // TODO: schedule execution at executeAt using clock offset
                }

                else -> Log.v(TAG, "unknown type=$type from $senderIp")
            }
        } catch (ex: Exception) {
            Log.w(TAG, "message parse error: ${ex.message}")
        }
    }

    private fun sendAnnounce(socket: DatagramSocket, ip: String) {
        try {
            val battery = getBatteryLevel()
            val rssi = getWifiRssi()
            val jo = JSONObject().apply {
                put("type", "announce")
                put("device_id", deviceId)
                put("name", deviceName)
                put("ip", ip)
                put("battery", battery)
                put("temperature", 0.0)
                put("wifi_rssi", rssi)
                put("resolutions", org.json.JSONArray(listOf("360p", "720p", "1080p")))
                put("fps", org.json.JSONArray(listOf(15, 30, 60)))
                put("codecs", org.json.JSONArray(listOf("h264")))
                put("timestamp", System.currentTimeMillis())
            }
            val data = jo.toString().toByteArray(StandardCharsets.UTF_8)
            socket.send(DatagramPacket(data, data.size, InetAddress.getByName("255.255.255.255"), DISCOVERY_PORT))
        } catch (ex: Exception) {
            Log.w(TAG, "announce error: ${ex.message}")
        }
    }

    // ─── Preview stream (continuous, low quality) ────────────────────────────

    private suspend fun startPreviewStream(serverIp: String, port: Int, resolution: String, fps: Int, bitrate: Int) {
        if (previewEncoderRunning) return
        previewEncoderRunning = true
        Log.i(TAG, "startPreviewStream → $serverIp:$port res=$resolution fps=$fps bitrate=$bitrate")

        try {
            val (width, height) = resolutionToPair(resolution)
            val codec = setupEncoder(width, height, fps, bitrate) ?: run {
                previewEncoderRunning = false
                return
            }

            val surface = codec.createInputSurface()
            codec.start()

            // getCameraProvider usa ListenableFuture no executor principal — sem bloquear main thread
            val cameraProvider = getCameraProvider()
            activeCameraProvider = cameraProvider
            val previewUseCase = Preview.Builder().build()
            previewUseCase.setSurfaceProvider { req ->
                req.provideSurface(surface, Runnable::run, androidx.core.util.Consumer { })
            }
            // bindToLifecycle OBRIGATÓRIO na main thread
            withContext(Dispatchers.Main) {
                cameraProvider.unbindAll()
                cameraProvider.bindToLifecycle(this@MulticamService, CameraSelector.DEFAULT_BACK_CAMERA, previewUseCase)
            }

            val udpSocket = DatagramSocket()
            val serverAddr = InetAddress.getByName(serverIp)
            val bufInfo = MediaCodec.BufferInfo()
            val ssrc = (Math.random() * Int.MAX_VALUE).toInt()

            while (previewEncoderRunning && running) {
                val outIdx = codec.dequeueOutputBuffer(bufInfo, 10_000)
                if (outIdx >= 0) {
                    val outBuf = codec.getOutputBuffer(outIdx)
                    if (outBuf != null && bufInfo.size > 0) {
                        val nal = ByteArray(bufInfo.size)
                        outBuf.get(nal)
                        sendRtp(udpSocket, nal, serverAddr, port, ssrc, rtpSeqPreview, fps)
                        rtpSeqPreview = (rtpSeqPreview + 1) and 0xFFFF
                        packetsSentPreview++
                    }
                    codec.releaseOutputBuffer(outIdx, false)
                } else if (outIdx == MediaCodec.INFO_OUTPUT_FORMAT_CHANGED) {
                    Log.d(TAG, "preview encoder format changed")
                }
            }

            withContext(Dispatchers.Main) { cameraProvider.unbindAll() }
            codec.stop()
            codec.release()
            udpSocket.close()
            Log.i(TAG, "preview stream stopped")
        } catch (ex: Exception) {
            Log.e(TAG, "preview stream error: ${ex.message}", ex)
        } finally {
            previewEncoderRunning = false
        }
    }

    private fun stopPreviewStream() {
        previewEncoderRunning = false
        Log.i(TAG, "stopPreviewStream requested")
    }

    // ─── Program stream (high quality, on demand) ────────────────────────────

    private suspend fun startProgramStream(serverIp: String, port: Int, resolution: String, fps: Int, bitrate: Int) {
        if (programEncoderRunning) return
        programEncoderRunning = true
        Log.i(TAG, "startProgramStream → $serverIp:$port res=$resolution fps=$fps bitrate=$bitrate")

        try {
            val (width, height) = resolutionToPair(resolution)
            val codec = setupEncoder(width, height, fps, bitrate) ?: run {
                programEncoderRunning = false
                return
            }

            val surface = codec.createInputSurface()
            codec.start()

            val cameraProvider = getCameraProvider()
            activeCameraProvider = cameraProvider
            val previewUseCase = Preview.Builder().build()
            previewUseCase.setSurfaceProvider { req ->
                req.provideSurface(surface, Runnable::run, androidx.core.util.Consumer { })
            }
            withContext(Dispatchers.Main) {
                cameraProvider.unbindAll()
                cameraProvider.bindToLifecycle(this@MulticamService, CameraSelector.DEFAULT_BACK_CAMERA, previewUseCase)
            }

            val udpSocket = DatagramSocket()
            val serverAddr = InetAddress.getByName(serverIp)
            val bufInfo = MediaCodec.BufferInfo()
            val ssrc = (Math.random() * Int.MAX_VALUE).toInt()
            val telemetrySocket = DatagramSocket()

            while (programEncoderRunning && running) {
                val outIdx = codec.dequeueOutputBuffer(bufInfo, 10_000)
                if (outIdx >= 0) {
                    val outBuf = codec.getOutputBuffer(outIdx)
                    if (outBuf != null && bufInfo.size > 0) {
                        val nal = ByteArray(bufInfo.size)
                        outBuf.get(nal)
                        sendRtpFragmented(udpSocket, nal, serverAddr, port, ssrc, rtpSeqProgram, fps)
                        rtpSeqProgram = (rtpSeqProgram + 1) and 0xFFFF
                        packetsSentProgram++
                        sendTelemetry(telemetrySocket, serverAddr, rtpSeqProgram, packetsSentProgram)
                    }
                    codec.releaseOutputBuffer(outIdx, false)
                }
            }

            withContext(Dispatchers.Main) { cameraProvider.unbindAll() }
            codec.stop()
            codec.release()
            udpSocket.close()
            telemetrySocket.close()
            Log.i(TAG, "program stream stopped")
        } catch (ex: Exception) {
            Log.e(TAG, "program stream error: ${ex.message}", ex)
        } finally {
            programEncoderRunning = false
        }
    }

    private fun stopProgramStream() {
        programEncoderRunning = false
        Log.i(TAG, "stopProgramStream requested")
    }

    // ─── Camera provider (converte ListenableFuture em suspend) ─────────────

    private suspend fun getCameraProvider(): ProcessCameraProvider =
        suspendCancellableCoroutine { cont ->
            val future = ProcessCameraProvider.getInstance(this@MulticamService)
            future.addListener({
                try { cont.resume(future.get()) }
                catch (ex: Exception) { cont.resumeWithException(ex) }
            }, ContextCompat.getMainExecutor(this@MulticamService))
        }

    // ─── RTP helpers ─────────────────────────────────────────────────────────

    private fun setupEncoder(width: Int, height: Int, fps: Int, bitrate: Int): MediaCodec? {
        return try {
            val format = MediaFormat.createVideoFormat("video/avc", width, height).apply {
                setInteger(MediaFormat.KEY_BIT_RATE, bitrate)
                setInteger(MediaFormat.KEY_FRAME_RATE, fps)
                setInteger(MediaFormat.KEY_I_FRAME_INTERVAL, 2)
                setInteger(MediaFormat.KEY_COLOR_FORMAT, MediaCodecInfo.CodecCapabilities.COLOR_FormatSurface)
            }
            val codec = MediaCodec.createEncoderByType("video/avc")
            codec.configure(format, null, null, MediaCodec.CONFIGURE_FLAG_ENCODE)
            codec
        } catch (ex: Exception) {
            Log.e(TAG, "encoder setup failed: ${ex.message}")
            null
        }
    }

    private fun sendRtp(socket: DatagramSocket, nal: ByteArray, addr: InetAddress, port: Int, ssrc: Int, seq: Int, fps: Int) {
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

    private fun sendRtpFragmented(socket: DatagramSocket, nal: ByteArray, addr: InetAddress, port: Int, ssrc: Int, seq: Int, fps: Int) {
        val mtu = 1200
        val maxPayload = mtu - 14 // 12 RTP + 2 FU-A
        if (nal.size <= mtu - 12) {
            sendRtp(socket, nal, addr, port, ssrc, seq, fps)
            return
        }
        val nalHeader = nal[0]
        val nalType = nalHeader.toInt() and 0x1F
        val fuIndicator = ((nalHeader.toInt() and 0xE0) or 28).toByte()
        var offset = 1
        var localSeq = seq
        val ts = (System.currentTimeMillis() * 90000 / 1000).toInt()
        while (offset < nal.size) {
            val chunkSize = minOf(maxPayload, nal.size - offset)
            val isLast = (offset + chunkSize) >= nal.size
            val isFirst = offset == 1
            val fuHeader = when {
                isFirst -> ((1 shl 7) or (nalType and 0x1F)).toByte()
                isLast -> ((1 shl 6) or (nalType and 0x1F)).toByte()
                else -> (nalType and 0x1F).toByte()
            }
            val rtp = ByteArray(12 + 1 + 1 + chunkSize)
            rtp[0] = 0x80.toByte()
            rtp[1] = if (isLast) (96 or 0x80).toByte() else 96.toByte()
            rtp[2] = ((localSeq shr 8) and 0xFF).toByte()
            rtp[3] = (localSeq and 0xFF).toByte()
            rtp[4] = ((ts shr 24) and 0xFF).toByte()
            rtp[5] = ((ts shr 16) and 0xFF).toByte()
            rtp[6] = ((ts shr 8) and 0xFF).toByte()
            rtp[7] = (ts and 0xFF).toByte()
            rtp[8] = ((ssrc shr 24) and 0xFF).toByte()
            rtp[9] = ((ssrc shr 16) and 0xFF).toByte()
            rtp[10] = ((ssrc shr 8) and 0xFF).toByte()
            rtp[11] = (ssrc and 0xFF).toByte()
            rtp[12] = fuIndicator
            rtp[13] = fuHeader
            System.arraycopy(nal, offset, rtp, 14, chunkSize)
            socket.send(DatagramPacket(rtp, rtp.size, addr, port))
            localSeq = (localSeq + 1) and 0xFFFF
            offset += chunkSize
        }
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
        "720p" -> 1280 to 720
        "480p" -> 640 to 480
        else -> 480 to 360  // 360p default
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
        val intent = Intent(action)
        extras.forEach { (k, v) -> intent.putExtra(k, v) }
        sendBroadcast(intent)
    }
}
