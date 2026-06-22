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
import android.widget.LinearLayout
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

    private val handler = Handler(Looper.getMainLooper())
    private val statsRunnable = object : Runnable {
        override fun run() {
            if (isServiceRunning) updateHardwareStats()
            handler.postDelayed(this, 3000)
        }
    }
    private var isServiceRunning = false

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
            if (status == "camera_streaming") {
                val encW = intent?.getStringExtra(MulticamService.EXTRA_ENC_W)?.toIntOrNull() ?: 0
                val encH = intent?.getStringExtra(MulticamService.EXTRA_ENC_H)?.toIntOrNull() ?: 0
                val sensorOri = intent?.getStringExtra(MulticamService.EXTRA_SENSOR_ORIENTATION)?.toIntOrNull() ?: 90
                if (encW > 0 && encH > 0)
                    textureView.post { configureTransform(encW, encH, sensorOri) }
            }
            updateStreamStatus(status, detail)
        }
    }

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        setContentView(R.layout.activity_main)

        textureView = findViewById(R.id.textureView)
        tvStatus = findViewById(R.id.tv_status)
        tvDeviceName = findViewById(R.id.tv_device_name)
        tvTally = findViewById(R.id.tv_tally)
        tvTallyState = findViewById(R.id.tv_tally_state)
        tvStreamStatus = findViewById(R.id.tv_stream_status)
        tvStreamDetail = findViewById(R.id.tv_stream_detail)
        tvBattery = findViewById(R.id.tv_battery)
        tvRssi = findViewById(R.id.tv_rssi)
        viewTallyOverlay = findViewById(R.id.view_tally_overlay)
        viewStatusDot = findViewById(R.id.view_status_dot)
        viewStreamDot = findViewById(R.id.view_stream_dot)
        layoutTallyBanner = findViewById(R.id.layout_tally_banner)
        btnStart = findViewById(R.id.btn_start)
        btnStop = findViewById(R.id.btn_stop)
        btnFlipCamera = findViewById(R.id.btn_flip_camera)

        tvDeviceName.text = Build.MODEL ?: "Câmera"

        textureView.surfaceTextureListener = object : TextureView.SurfaceTextureListener {
            override fun onSurfaceTextureAvailable(surface: SurfaceTexture, width: Int, height: Int) {
                multicamService?.setPreviewTexture(surface)
                val svc = multicamService ?: return
                if (svc.encWidthForTexture > 0 && svc.encHeightForTexture > 0)
                    configureTransform(svc.encWidthForTexture, svc.encHeightForTexture, svc.lastSensorOrientation)
            }
            override fun onSurfaceTextureSizeChanged(surface: SurfaceTexture, width: Int, height: Int) {
                // Called when phone rotates (configChanges prevents recreation)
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

        btnStart.setOnClickListener { requestPermissionsIfNeeded() }
        btnFlipCamera.setOnClickListener {
            multicamService?.switchCamera()
            val isFront = multicamService?.currentCameraFacing ==
                android.hardware.camera2.CameraCharacteristics.LENS_FACING_FRONT
            tvStatus.text = if (isFront) "Câmera frontal" else "Câmera traseira"
        }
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
    }

    override fun onStart() {
        super.onStart()
        // Bind without BIND_AUTO_CREATE — só conecta se o serviço já estiver rodando
        // Isso evita iniciar o foreground service sem permissão de câmera no Android 14+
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
        handler.post(statsRunnable)
    }

    override fun onPause() {
        super.onPause()
        unregisterReceiver(tallyReceiver)
        unregisterReceiver(statusReceiver)
        unregisterReceiver(previewReceiver)
        handler.removeCallbacks(statsRunnable)
    }

    private fun applyTallyState(state: String) {
        tvTallyState.text = state
        when (state) {
            "program" -> {
                viewTallyOverlay.setBackgroundColor(0xBBCC0000.toInt())
                layoutTallyBanner.visibility = View.VISIBLE
                tvTally.text = "● AO VIVO"
            }
            "preview" -> {
                viewTallyOverlay.setBackgroundColor(0x8800AA44.toInt())
                layoutTallyBanner.visibility = View.VISIBLE
                tvTally.text = "● PREVIEW"
            }
            else -> {
                viewTallyOverlay.setBackgroundColor(0x00000000)
                layoutTallyBanner.visibility = View.GONE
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
            // Landscape: buffer and display dimensions are "crossed" → need rotation + scale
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
        // ROTATION_0 (portrait): standard rear camera (sensorOrientation=90) shows correctly
        textureView.setTransform(matrix)
    }

    private fun requestPermissionsIfNeeded() {
        val needed = mutableListOf<String>()
        if (ContextCompat.checkSelfPermission(this, Manifest.permission.CAMERA) != PackageManager.PERMISSION_GRANTED)
            needed.add(Manifest.permission.CAMERA)
        if (ContextCompat.checkSelfPermission(this, Manifest.permission.RECORD_AUDIO) != PackageManager.PERMISSION_GRANTED)
            needed.add(Manifest.permission.RECORD_AUDIO)
        // Android 13+ requires explicit notification permission for foreground service notification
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
        // Bind agora que o serviço foi iniciado corretamente via startForegroundService
        if (!isBound) {
            val bound = bindService(Intent(this, MulticamService::class.java), serviceConn, Context.BIND_AUTO_CREATE)
            if (bound) isBound = true
        }
        tvStatus.text = "Iniciando..."
    }
}
