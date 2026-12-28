package io.github.moontechnologiesco.mooncam.capture

/** How hot the phone is, from the camera's point of view. */
enum class HeatLevel { COOL, WARM, HOT, CRITICAL }

/**
 * Decides how hard the camera may work, so a long recording slows down gently instead of overheating the phone
 * until Android throttles or freezes it. Pure logic: [ThermalMonitor] feeds it.
 *
 * Two signals count, and the worse one wins: Android's own thermal status, and the battery temperature, because
 * many phones never report a thermal status. Going up is immediate; going down needs the battery to be
 * [HYSTERESIS] tenths of a degree cooler and happens one level per reading, so the picture does not flicker
 * between two qualities.
 */
class ThermalPolicy {
    var level = HeatLevel.COOL
        private set

    /**
     * @param status PowerManager.THERMAL_STATUS_* (0 none … 6 shutdown)
     * @param batteryTenths battery temperature in tenths of a degree Celsius, or null when unknown
     */
    fun update(status: Int, batteryTenths: Int?): HeatLevel {
        val measured = maxOf(fromStatus(status), fromBattery(batteryTenths, 0))
        if (measured >= level) {
            level = measured
        } else {
            val withMargin = maxOf(fromStatus(status), fromBattery(batteryTenths, HYSTERESIS))
            if (withMargin < level) level = HeatLevel.entries[level.ordinal - 1]
        }
        return level
    }

    private fun fromStatus(status: Int) = when {
        status >= 4 -> HeatLevel.CRITICAL // CRITICAL, EMERGENCY, SHUTDOWN
        status == 3 -> HeatLevel.HOT // SEVERE
        status == 2 -> HeatLevel.WARM // MODERATE
        else -> HeatLevel.COOL
    }

    private fun fromBattery(tenths: Int?, margin: Int) = when {
        tenths == null -> HeatLevel.COOL
        tenths + margin >= CRITICAL_TENTHS -> HeatLevel.CRITICAL
        tenths + margin >= HOT_TENTHS -> HeatLevel.HOT
        tenths + margin >= WARM_TENTHS -> HeatLevel.WARM
        else -> HeatLevel.COOL
    }

    companion object {
        const val WARM_TENTHS = 410
        const val HOT_TENTHS = 440
        const val CRITICAL_TENTHS = 480
        const val HYSTERESIS = 15

        /** What the camera may do at each level; null means it must rest until the phone cools down. */
        fun limit(request: StreamRequest, level: HeatLevel): StreamRequest? = when (level) {
            HeatLevel.COOL -> request
            HeatLevel.WARM -> request.copy(fps = minOf(request.fps, 30), bitrateBps = scaled(request, 30, 0.8))
            HeatLevel.HOT -> {
                val small = request.width * request.height > 1280 * 720
                val pixels = if (small) 1280.0 * 720 / (request.width * request.height) else 1.0
                request.copy(
                    width = if (small) 1280 else request.width,
                    height = if (small) 720 else request.height,
                    fps = minOf(request.fps, 24),
                    bitrateBps = scaled(request, 24, 0.7 * pixels),
                )
            }
            HeatLevel.CRITICAL -> null
        }

        /** Person masks per second: the neural network is the most expensive thing the phone does. */
        fun maskFps(level: HeatLevel): Int = when (level) {
            HeatLevel.COOL -> 15
            HeatLevel.WARM -> 10
            else -> 8 // fewer than this and the outline trails behind a moving person
        }

        private fun scaled(request: StreamRequest, maxFps: Int, factor: Double): Int {
            val fps = minOf(request.fps, maxFps).toDouble() / request.fps
            return (request.bitrateBps * fps * factor).toInt().coerceAtLeast(MIN_BITRATE)
        }

        private const val MIN_BITRATE = 250_000
    }
}
