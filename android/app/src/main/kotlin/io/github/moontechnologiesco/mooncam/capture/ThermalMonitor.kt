package io.github.moontechnologiesco.mooncam.capture

import android.content.Context
import android.content.Intent
import android.content.IntentFilter
import android.os.BatteryManager
import android.os.Handler
import android.os.PowerManager

/** Reads the phone's temperature every few seconds while the camera is wanted. Runs on [handler]'s thread. */
class ThermalMonitor(private val context: Context, private val handler: Handler, private val onChanged: (HeatLevel) -> Unit) {
    private val power = context.getSystemService(PowerManager::class.java)
    private val policy = ThermalPolicy()
    private var running = false

    val level: HeatLevel get() = policy.level

    private val check = object : Runnable {
        override fun run() {
            if (!running) return
            read()
            handler.postDelayed(this, INTERVAL_MS)
        }
    }

    fun start() {
        if (running) return
        running = true
        check.run()
    }

    fun stop() {
        running = false
        handler.removeCallbacks(check)
    }

    private fun read() {
        val before = policy.level
        val after = policy.update(power.currentThermalStatus, batteryTenths())
        if (after != before) onChanged(after)
    }

    /** The battery broadcast is sticky: reading it registers nothing and costs next to nothing. */
    private fun batteryTenths(): Int? =
        context.registerReceiver(null, IntentFilter(Intent.ACTION_BATTERY_CHANGED))
            ?.getIntExtra(BatteryManager.EXTRA_TEMPERATURE, Int.MIN_VALUE)
            ?.takeIf { it in 1..1000 }

    private companion object {
        const val INTERVAL_MS = 5_000L
    }
}
