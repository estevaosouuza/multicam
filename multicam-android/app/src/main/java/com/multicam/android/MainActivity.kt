package com.multicam.android

import android.Manifest
import android.content.BroadcastReceiver
import android.content.Context
import android.content.Intent
import android.content.IntentFilter
import android.content.pm.PackageManager
import android.os.Build
import android.os.Bundle
import android.view.View
import android.widget.Button
import android.widget.TextView
import androidx.appcompat.app.AppCompatActivity
import androidx.core.app.ActivityCompat
import androidx.core.content.ContextCompat
import androidx.core.content.ContextCompat.RECEIVER_NOT_EXPORTED

class MainActivity : AppCompatActivity() {

    private lateinit var tvStatus: TextView
    private lateinit var tvTally: TextView
    private lateinit var viewTallyOverlay: View
    private lateinit var btnStart: Button
    private lateinit var btnStop: Button

    private val tallyReceiver = object : BroadcastReceiver() {
        override fun onReceive(context: Context?, intent: Intent?) {
            val state = intent?.getStringExtra(MulticamService.EXTRA_TALLY_STATE) ?: "inactive"
            applyTallyState(state)
        }
    }

    private val statusReceiver = object : BroadcastReceiver() {
        override fun onReceive(context: Context?, intent: Intent?) {
            val status = intent?.getStringExtra(MulticamService.EXTRA_STATUS) ?: ""
            tvStatus.text = status
        }
    }

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        setContentView(R.layout.activity_main)

        tvStatus = findViewById(R.id.tv_status)
        tvTally = findViewById(R.id.tv_tally)
        viewTallyOverlay = findViewById(R.id.view_tally_overlay)
        btnStart = findViewById(R.id.btn_start)
        btnStop = findViewById(R.id.btn_stop)

        btnStart.setOnClickListener {
            requestPermissionsIfNeeded()
        }
        btnStop.setOnClickListener {
            stopService(Intent(this, MulticamService::class.java))
            tvStatus.text = "Parado"
            applyTallyState("inactive")
        }
    }

    override fun onResume() {
        super.onResume()
        ContextCompat.registerReceiver(this, tallyReceiver, IntentFilter(MulticamService.ACTION_TALLY), RECEIVER_NOT_EXPORTED)
        ContextCompat.registerReceiver(this, statusReceiver, IntentFilter(MulticamService.ACTION_STATUS), RECEIVER_NOT_EXPORTED)
    }

    override fun onPause() {
        super.onPause()
        unregisterReceiver(tallyReceiver)
        unregisterReceiver(statusReceiver)
    }

    private fun applyTallyState(state: String) {
        val (color, label) = when (state) {
            "program" -> Pair(0xFFDD0000.toInt(), "● AO VIVO")
            "preview" -> Pair(0xFF00AA00.toInt(), "● PREVIEW")
            else -> Pair(0x00000000.toInt(), "")
        }
        viewTallyOverlay.setBackgroundColor(color)
        tvTally.text = label
        tvTally.visibility = if (label.isEmpty()) View.GONE else View.VISIBLE
    }

    private fun requestPermissionsIfNeeded() {
        val needed = mutableListOf<String>()
        if (ContextCompat.checkSelfPermission(this, Manifest.permission.CAMERA) != PackageManager.PERMISSION_GRANTED)
            needed.add(Manifest.permission.CAMERA)
        if (ContextCompat.checkSelfPermission(this, Manifest.permission.RECORD_AUDIO) != PackageManager.PERMISSION_GRANTED)
            needed.add(Manifest.permission.RECORD_AUDIO)
        if (needed.isNotEmpty()) {
            ActivityCompat.requestPermissions(this, needed.toTypedArray(), 1001)
        } else {
            startMulticamService()
        }
    }

    override fun onRequestPermissionsResult(requestCode: Int, permissions: Array<out String>, grantResults: IntArray) {
        super.onRequestPermissionsResult(requestCode, permissions, grantResults)
        if (requestCode == 1001 && grantResults.all { it == PackageManager.PERMISSION_GRANTED }) {
            startMulticamService()
        } else {
            tvStatus.text = "Permissões necessárias negadas"
        }
    }

    private fun startMulticamService() {
        val intent = Intent(this, MulticamService::class.java)
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.O) startForegroundService(intent)
        else startService(intent)
        tvStatus.text = "Iniciando..."
    }
}
