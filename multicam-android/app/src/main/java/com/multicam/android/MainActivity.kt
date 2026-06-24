package com.multicam.android

import android.Manifest
import android.content.BroadcastReceiver
import android.content.ComponentName
import android.content.Context
import android.content.Intent
import android.content.IntentFilter
import android.content.ServiceConnection
import android.content.pm.PackageManager
import android.graphics.Matrix
import android.graphics.RectF
import android.graphics.SurfaceTexture
import android.os.BatteryManager
import android.os.Build
import android.os.Bundle
import android.os.Handler
import android.os.IBinder
import android.os.Looper
import android.view.Surface
import android.view.TextureView
import android.view.View
import android.view.WindowManager
import android.widget.LinearLayout
import android.widget.SeekBar
import android.widget.TextView
import androidx.appcompat.app.AppCompatActivity
import androidx.core.app.ActivityCompat
import androidx.core.content.ContextCompat
import androidx.core.content.ContextCompat.RECEIVER_NOT_EXPORTED
import com.google.android.material.button.MaterialButton

class MainActivity : AppCompatActivity() {

    private lateinit var textureView: TextureView
    private lateinit var tvStatus: TextView
    private lateinit var tvDeviceName: TextView
    private lateinit var tvTally: TextView
    private lateinit var tvTallyState: TextView
    private lateinit var tvStreamStatus: TextView
    private lateinit var tvStreamDetail: TextView
    private lateinit var tvBattery: TextView
    private lateinit var tvRssi: TextView
    private lateinit var viewTallyOverlay: View
    private lateinit var viewStatusDot: View
    private lateinit var viewStreamDot: View
    private lateinit var layoutTallyBanner: LinearLayout
    private lateinit var btnStart: MaterialButton
    private lateinit var btnStop: MaterialButton
    private lateinit var btnFlipCamera: MaterialButton
    private lateinit var btnGoLive: MaterialButton
    private lateinit var seekbarZoom: SeekBar
    private lateinit var tvZoomLabel: TextView
    private lateinit var btnExpMinus: MaterialButton
    private lateinit var btnExpPlus: MaterialButton
    private lateinit var tvExpLabel: TextView
    private lateinit var btnScreenOn: MaterialButton
    private lateinit var btnMirror: MaterialButton
    private lateinit var btnRotation: MaterialButton
    private lateinit var btnResolution: MaterialButton
    private lateinit var btnWhiteBalance: MaterialButton
    private lateinit var btnFocus: MaterialButton

    private val handler = Handler(Looper.getMainLooper())
    private val statsRunnable = object : Runnable {
        override fun run() {
            if (isServiceRunning) updateHardwareStats()
            handler.postDelayed(this, 3000)
        }
    }
    private var isServiceRunning = false

    // Camera capability limits (updated when camera opens)
    private var maxZoom = 5.0f
    private var expMin = -4
    private var expMax = 4

    // UI state
    private var screenOnEnabled = false
    private var mirrorEnabled = false
    private val resolutionPresets = listOf("360p/15", "720p/30", "1080p/30", "1080p/60")
    private var resolutionIndex = 2  // default 1080p/30

    // ─── Service binding ──────────────────────────────────────────────────────
    private var multicamService: MulticamService? = null
    private var isBound = false
    private val serviceConn = object : ServiceConnection {
        override fun onServiceConnected(name: ComponentName, binder: IBinder) {
            multicamService = (binder as MulticamService.LocalBinder).getService()
            isBound = true
            if (textureView.isAvailable) {
                multicamService?.setPreviewTexture(textureView.surfaceTexture)
                val svc = multicamService ?: return
                if (svc.encWidthForTexture > 0 && svc.encHeightForTexture > 0)
                    configureTransform(svc.encWidthForTexture, svc.encHeightForTexture, svc.lastSensorOrientation)
            }
        }
        override fun onServiceDisconnected(name: ComponentName) {
            multicamService = null
            isBound = false
        }
    }

    // ─── Broadcast receivers ──────────────────────────────────────────────────
    private val tallyReceiver = object : BroadcastReceiver() {
        override fun onReceive(context: Context?, intent: Intent?) {
            val state = intent?.getStringExtra(MulticamService.EXTRA_TALLY_STATE) ?: "inactive"
            applyTallyState(state)
        }
    }

    private val statusReceiver = object : BroadcastReceiver() {
        override fun onReceive(context: Context?, intent: Intent?) {
            val status = intent?.getStringExtra(MulticamService.EXTRA_STATUS) ?: ""
            val ip = intent?.getStringExtra(MulticamService.EXTRA_IP) ?: ""
            tvStatus.text = if (ip.isNotEmpty()) "$status · $ip" else status
            isServiceRunning = status.startsWith("Ativo")
            viewStatusDot.backgroundTintList = ContextCompat.getColorStateList(
                this@MainActivity,
                if (isServiceRunning) R.color.color_accent else R.color.color_inactive
            )
        }
    }

    private val previewReceiver = object : BroadcastReceiver() {
        override fun onReceive(context: Context?, intent: Intent?) {
            val status = intent?.getStringExtra(MulticamService.EXTRA_PREVIEW_STATUS) ?: ""
            val detail = intent?.getStringExtra(MulticamService.EXTRA_PREVIEW_DETAIL) ?: ""
            val encW = intent?.getStringExtra(MulticamService.EXTRA_ENC_W)?.toIntOrNull() ?: 0
            val encH = intent?.getStringExtra(MulticamService.EXTRA_ENC_H)?.toIntOrNull() ?: 0
            val sensorOri = intent?.getStringExtra(MulticamService.EXTRA_SENSOR_ORIENTATION)?.toIntOrNull() ?: 90

            when (status) {
                "camera_streaming" -> {
                    if (encW > 0 && encH > 0)
                        textureView.post { configureTransform(encW, encH, sensorOri) }
                    updateStreamStatus(status, detail)
                }
                "rotation_update", "mirror_update" -> {
                    if (encW > 0 && encH > 0)
                        textureView.post { configureTransform(encW, encH, sensorOri) }
                }
                else -> updateStreamStatus(status, detail)
            }
        }
    }

    private val cameraParamsReceiver = object : BroadcastReceiver() {
        override fun onReceive(context: Context?, intent: Intent?) {
            val newMaxZoom = intent?.getStringExtra(MulticamService.EXTRA_MAX_ZOOM)?.toFloatOrNull() ?: maxZoom
            val newExpMin = intent?.getStringExtra(MulticamService.EXTRA_EXP_MIN)?.toIntOrNull() ?: expMin
            val newExpMax = intent?.getStringExtra(MulticamService.EXTRA_EXP_MAX)?.toIntOrNull() ?: expMax
            maxZoom = newMaxZoom
            expMin = newExpMin
            expMax = newExpMax
            // Reset sliders to current values within new bounds
            val svc = multicamService
            if (svc != null) {
                val clampedExp = svc.userExposureCompensation.coerceIn(expMin, expMax)
                if (clampedExp != svc.userExposureCompensation) svc.setExposureCompensation(clampedExp)
                tvExpLabel.text = formatEv(svc.userExposureCompensation)
            }
        }
    }

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        setContentView(R.layout.activity_main)

        textureView      = findViewById(R.id.textureView)
        tvStatus         = findViewById(R.id.tv_status)
        tvDeviceName     = findViewById(R.id.tv_device_name)
        tvTally          = findViewById(R.id.tv_tally)
        tvTallyState     = findViewById(R.id.tv_tally_state)
        tvStreamStatus   = findViewById(R.id.tv_stream_status)
        tvStreamDetail   = findViewById(R.id.tv_stream_detail)
        tvBattery        = findViewById(R.id.tv_battery)
        tvRssi           = findViewById(R.id.tv_rssi)
        viewTallyOverlay = findViewById(R.id.view_tally_overlay)
        viewStatusDot    = findViewById(R.id.view_status_dot)
        viewStreamDot    = findViewById(R.id.view_stream_dot)
        layoutTallyBanner = findViewById(R.id.layout_tally_banner)
        btnStart         = findViewById(R.id.btn_start)
        btnStop          = findViewById(R.id.btn_stop)
        btnFlipCamera    = findViewById(R.id.btn_flip_camera)
        btnGoLive        = findViewById(R.id.btn_go_live)
        seekbarZoom      = findViewById(R.id.seekbar_zoom)
        tvZoomLabel      = findViewById(R.id.tv_zoom_label)
        btnExpMinus      = findViewById(R.id.btn_exp_minus)
        btnExpPlus       = findViewById(R.id.btn_exp_plus)
        tvExpLabel       = findViewById(R.id.tv_exp_label)
        btnScreenOn      = findViewById(R.id.btn_screen_on)
        btnMirror        = findViewById(R.id.btn_mirror)
        btnRotation      = findViewById(R.id.btn_rotation)
        btnResolution    = findViewById(R.id.btn_resolution)
        btnWhiteBalance  = findViewById(R.id.btn_wb)
        btnFocus         = findViewById(R.id.btn_focus)

        tvDeviceName.text = Build.MODEL ?: "Câmera"

        textureView.surfaceTextureListener = object : TextureView.SurfaceTextureListener {
            override fun onSurfaceTextureAvailable(surface: SurfaceTexture, width: Int, height: Int) {
                multicamService?.setPreviewTexture(surface)
                val svc = multicamService ?: return
                if (svc.encWidthForTexture > 0 && svc.encHeightForTexture > 0)
                    configureTransform(svc.encWidthForTexture, svc.encHeightForTexture, svc.lastSensorOrientation)
            }
            override fun onSurfaceTextureSizeChanged(surface: SurfaceTexture, width: Int, height: Int) {
                val svc = multicamService ?: return
                if (svc.encWidthForTexture > 0 && svc.encHeightForTexture > 0)
                    configureTransform(svc.encWidthForTexture, svc.encHeightForTexture, svc.lastSensorOrientation)
            }
            override fun onSurfaceTextureDestroyed(surface: SurfaceTexture): Boolean {
                multicamService?.setPreviewTexture(null)
                return true
            }
            override fun onSurfaceTextureUpdated(surface: SurfaceTexture) {}
        }

        // ── Main controls ──
        btnStart.setOnClickListener { requestPermissionsIfNeeded() }

        btnStop.setOnClickListener {
            stopService(Intent(this, MulticamService::class.java))
            tvStatus.text = "Serviço parado"
            tvStreamStatus.text = "—"
            tvStreamDetail.text = ""
            isServiceRunning = false
            applyTallyState("inactive")
            viewStatusDot.backgroundTintList = ContextCompat.getColorStateList(this, R.color.color_inactive)
            viewStreamDot.backgroundTintList = ContextCompat.getColorStateList(this, R.color.color_inactive)
        }

        btnFlipCamera.setOnClickListener {
            multicamService?.switchCamera()
            val isFront = multicamService?.currentCameraFacing ==
                android.hardware.camera2.CameraCharacteristics.LENS_FACING_FRONT
            tvStatus.text = if (isFront) "Câmera frontal" else "Câmera traseira"
        }

        btnGoLive.setOnClickListener {
            val svc = multicamService ?: return@setOnClickListener
            if (tvTallyState.text == "program") {
                svc.requestReleaseLive()
            } else {
                svc.requestGoLive()
            }
        }

        // ── Zoom slider ──
        seekbarZoom.setOnSeekBarChangeListener(object : SeekBar.OnSeekBarChangeListener {
            override fun onProgressChanged(seekBar: SeekBar, progress: Int, fromUser: Boolean) {
                val zoom = 1.0f + (progress / 100.0f) * (maxZoom - 1.0f)
                tvZoomLabel.text = String.format("%.1fx", zoom)
                if (fromUser) multicamService?.setZoom(zoom)
            }
            override fun onStartTrackingTouch(seekBar: SeekBar) {}
            override fun onStopTrackingTouch(seekBar: SeekBar) {}
        })

        // ── Exposure buttons ──
        btnExpMinus.setOnClickListener {
            val svc = multicamService ?: return@setOnClickListener
            val newVal = (svc.userExposureCompensation - 1).coerceAtLeast(expMin)
            svc.setExposureCompensation(newVal)
            tvExpLabel.text = formatEv(newVal)
        }
        btnExpPlus.setOnClickListener {
            val svc = multicamService ?: return@setOnClickListener
            val newVal = (svc.userExposureCompensation + 1).coerceAtMost(expMax)
            svc.setExposureCompensation(newVal)
            tvExpLabel.text = formatEv(newVal)
        }

        // ── Screen on toggle ──
        btnScreenOn.setOnClickListener {
            screenOnEnabled = !screenOnEnabled
            applyScreenOn(screenOnEnabled)
        }

        // ── Mirror toggle ──
        btnMirror.setOnClickListener {
            mirrorEnabled = !mirrorEnabled
            multicamService?.applyMirror(mirrorEnabled)
            applyButtonActive(btnMirror, mirrorEnabled, "Espelhar")
            // Retrigger transform imediatamente via serviço (vai fazer broadcast rotation_update/mirror_update)
            val svc = multicamService ?: return@setOnClickListener
            if (svc.encWidthForTexture > 0)
                textureView.post { configureTransform(svc.encWidthForTexture, svc.encHeightForTexture, svc.lastSensorOrientation) }
        }

        // ── Rotation cycle: 0° → 90° → 180° → 270° ──
        btnRotation.setOnClickListener {
            val svc = multicamService ?: return@setOnClickListener
            val next = (svc.userRotation + 90) % 360
            svc.applyRotation(next)
            btnRotation.text = "${next}°"
        }

        // ── Resolution cycle ──
        btnResolution.setOnClickListener {
            if (!isServiceRunning) return@setOnClickListener
            resolutionIndex = (resolutionIndex + 1) % resolutionPresets.size
            val preset = resolutionPresets[resolutionIndex]
            btnResolution.text = preset.replace("/", "·")
            val (res, fps) = parsePreset(preset)
            multicamService?.setResolutionFps(res, fps)
            tvStatus.text = "Alterando para $preset..."
        }

        // ── White Balance cycle ──
        val wbModes = listOf(1 to "BB Auto", 2 to "Incand.", 3 to "Fluo.", 5 to "Dia", 6 to "Nublado")
        var wbIndex = 0
        btnWhiteBalance.setOnClickListener {
            wbIndex = (wbIndex + 1) % wbModes.size
            val (mode, label) = wbModes[wbIndex]
            btnWhiteBalance.text = label
            applyButtonActive(btnWhiteBalance, wbIndex != 0, label)
            multicamService?.setWhiteBalance(mode)
        }

        // ── Focus lock toggle ──
        btnFocus.setOnClickListener {
            val svc = multicamService ?: return@setOnClickListener
            val locked = !svc.userFocusLocked
            svc.setFocusLock(locked)
            applyButtonActive(btnFocus, locked, if (locked) "AF Lock" else "AF Auto")
        }
    }

    override fun onStart() {
        super.onStart()
        val bound = bindService(Intent(this, MulticamService::class.java), serviceConn, 0)
        if (bound) isBound = true
    }

    override fun onStop() {
        super.onStop()
        if (isBound) {
            multicamService?.setPreviewTexture(null)
            unbindService(serviceConn)
            multicamService = null
            isBound = false
        }
    }

    override fun onResume() {
        super.onResume()
        ContextCompat.registerReceiver(this, tallyReceiver, IntentFilter(MulticamService.ACTION_TALLY), RECEIVER_NOT_EXPORTED)
        ContextCompat.registerReceiver(this, statusReceiver, IntentFilter(MulticamService.ACTION_STATUS), RECEIVER_NOT_EXPORTED)
        ContextCompat.registerReceiver(this, previewReceiver, IntentFilter(MulticamService.ACTION_PREVIEW), RECEIVER_NOT_EXPORTED)
        ContextCompat.registerReceiver(this, cameraParamsReceiver, IntentFilter(MulticamService.ACTION_CAMERA_PARAMS), RECEIVER_NOT_EXPORTED)
        handler.post(statsRunnable)
    }

    override fun onPause() {
        super.onPause()
        unregisterReceiver(tallyReceiver)
        unregisterReceiver(statusReceiver)
        unregisterReceiver(previewReceiver)
        unregisterReceiver(cameraParamsReceiver)
        handler.removeCallbacks(statsRunnable)
    }

    private fun applyTallyState(state: String) {
        tvTallyState.text = state
        when (state) {
            "program" -> {
                viewTallyOverlay.setBackgroundColor(0xBBCC0000.toInt())
                layoutTallyBanner.visibility = View.VISIBLE
                tvTally.text = "● AO VIVO"
                btnGoLive.text = "SAIR DO AR"
                btnGoLive.backgroundTintList = ContextCompat.getColorStateList(this, R.color.color_inactive)
                btnGoLive.setTextColor(ContextCompat.getColor(this, R.color.text_primary))
            }
            "preview" -> {
                viewTallyOverlay.setBackgroundColor(0x8800AA44.toInt())
                layoutTallyBanner.visibility = View.VISIBLE
                tvTally.text = "● PREVIEW"
                btnGoLive.text = "IR AO VIVO"
                btnGoLive.backgroundTintList = ContextCompat.getColorStateList(this, R.color.color_danger)
                btnGoLive.setTextColor(ContextCompat.getColor(this, android.R.color.white))
            }
            else -> {
                viewTallyOverlay.setBackgroundColor(0x00000000)
                layoutTallyBanner.visibility = View.GONE
                btnGoLive.text = "IR AO VIVO"
                btnGoLive.backgroundTintList = ContextCompat.getColorStateList(this, R.color.color_danger)
                btnGoLive.setTextColor(ContextCompat.getColor(this, android.R.color.white))
            }
        }
    }

    private fun updateStreamStatus(status: String, detail: String) {
        tvStreamStatus.text = when (status) {
            "streaming"         -> "Transmitindo"
            "starting"          -> "Iniciando..."
            "camera_streaming"  -> "Câmera ativa"
            "encoder_ready"     -> "Encoder pronto"
            "stopped"           -> "Parado"
            "idle"              -> "—"
            else -> if (status.startsWith("error")) "Erro: $detail" else status
        }
        tvStreamDetail.text = detail
        val streaming = status == "streaming"
        viewStreamDot.backgroundTintList = ContextCompat.getColorStateList(
            this,
            if (streaming) R.color.color_streaming else R.color.color_inactive
        )
    }

    private fun updateHardwareStats() {
        val bm = getSystemService(Context.BATTERY_SERVICE) as BatteryManager
        val battery = bm.getIntProperty(BatteryManager.BATTERY_PROPERTY_CAPACITY)
        tvBattery.text = "$battery%"

        @Suppress("DEPRECATION")
        val wm = applicationContext.getSystemService(Context.WIFI_SERVICE) as android.net.wifi.WifiManager
        @Suppress("DEPRECATION")
        val rssi = wm.connectionInfo?.rssi ?: 0
        tvRssi.text = "${rssi}dBm"
    }

    private fun configureTransform(encW: Int, encH: Int, sensorOrientation: Int) {
        @Suppress("DEPRECATION")
        val displayRotation = (getSystemService(Context.WINDOW_SERVICE) as android.view.WindowManager)
            .defaultDisplay.rotation
        val vw = textureView.width.takeIf { it > 0 } ?: return
        val vh = textureView.height.takeIf { it > 0 } ?: return

        val matrix = Matrix()
        val cx = vw / 2f
        val cy = vh / 2f

        if (displayRotation == Surface.ROTATION_90 || displayRotation == Surface.ROTATION_270) {
            val bufRect = RectF(0f, 0f, encH.toFloat(), encW.toFloat())
            val viewRect = RectF(0f, 0f, vw.toFloat(), vh.toFloat())
            bufRect.offset(cx - bufRect.centerX(), cy - bufRect.centerY())
            matrix.setRectToRect(viewRect, bufRect, Matrix.ScaleToFit.FILL)
            val scale = maxOf(vh.toFloat() / encH, vw.toFloat() / encW)
            matrix.postScale(scale, scale, cx, cy)
            matrix.postRotate((90 * (displayRotation - 2)).toFloat(), cx, cy)
        } else if (displayRotation == Surface.ROTATION_180) {
            matrix.postRotate(180f, cx, cy)
        }

        // Rotação e espelho definidos pelo usuário (só afeta o preview local, não o stream)
        val userRot = multicamService?.userRotation ?: 0
        if (userRot != 0) matrix.postRotate(userRot.toFloat(), cx, cy)
        if (multicamService?.userMirror == true) matrix.postScale(-1f, 1f, cx, cy)

        textureView.setTransform(matrix)
    }

    private fun applyScreenOn(enabled: Boolean) {
        if (enabled) {
            window.addFlags(WindowManager.LayoutParams.FLAG_KEEP_SCREEN_ON)
        } else {
            window.clearFlags(WindowManager.LayoutParams.FLAG_KEEP_SCREEN_ON)
        }
        applyButtonActive(btnScreenOn, enabled, "Tela")
    }

    private fun applyButtonActive(btn: MaterialButton, active: Boolean, label: String) {
        btn.text = label
        if (active) {
            btn.backgroundTintList = ContextCompat.getColorStateList(this, R.color.color_accent)
            btn.setTextColor(ContextCompat.getColor(this, android.R.color.white))
        } else {
            btn.backgroundTintList = android.content.res.ColorStateList.valueOf(android.graphics.Color.parseColor("#1A2A3A"))
            btn.setTextColor(ContextCompat.getColor(this, R.color.text_secondary))
        }
    }

    private fun formatEv(steps: Int): String = when {
        steps > 0 -> "+$steps"
        else -> "$steps"
    }

    private fun parsePreset(preset: String): Pair<String, Int> {
        val parts = preset.split("/")
        return parts[0] to (parts.getOrNull(1)?.toIntOrNull() ?: 30)
    }

    private fun requestPermissionsIfNeeded() {
        val needed = mutableListOf<String>()
        if (ContextCompat.checkSelfPermission(this, Manifest.permission.CAMERA) != PackageManager.PERMISSION_GRANTED)
            needed.add(Manifest.permission.CAMERA)
        if (ContextCompat.checkSelfPermission(this, Manifest.permission.RECORD_AUDIO) != PackageManager.PERMISSION_GRANTED)
            needed.add(Manifest.permission.RECORD_AUDIO)
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.TIRAMISU &&
            ContextCompat.checkSelfPermission(this, Manifest.permission.POST_NOTIFICATIONS) != PackageManager.PERMISSION_GRANTED)
            needed.add(Manifest.permission.POST_NOTIFICATIONS)
        if (needed.isNotEmpty()) ActivityCompat.requestPermissions(this, needed.toTypedArray(), 1001)
        else startMulticamService()
    }

    override fun onRequestPermissionsResult(requestCode: Int, permissions: Array<out String>, grantResults: IntArray) {
        super.onRequestPermissionsResult(requestCode, permissions, grantResults)
        if (requestCode == 1001 && grantResults.all { it == PackageManager.PERMISSION_GRANTED })
            startMulticamService()
        else
            tvStatus.text = "Permissões necessárias negadas"
    }

    private fun startMulticamService() {
        val intent = Intent(this, MulticamService::class.java)
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.O) startForegroundService(intent)
        else startService(intent)
        if (!isBound) {
            val bound = bindService(Intent(this, MulticamService::class.java), serviceConn, Context.BIND_AUTO_CREATE)
            if (bound) isBound = true
        }
        tvStatus.text = "Iniciando..."
    }
}
