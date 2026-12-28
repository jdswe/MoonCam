package io.github.moontechnologiesco.mooncam.capture

/**
 * Fits the video to the network. When frames pile up, asking for another key frame (the biggest kind) at the same
 * bitrate only makes the jam worse, so the bitrate drops at once and climbs back slowly while the link keeps up.
 * Pure logic; times are in milliseconds of any monotonic clock.
 */
class BitrateController(private val target: Int, private val now: () -> Long) {
    var current = target
        private set
    private var lastChange = now()

    /** The send queue overflowed. Returns the new bitrate, or null when it stays (already low, or just lowered). */
    fun onCongested(): Int? {
        val time = now()
        val next = (current * DROP).toInt().coerceAtLeast(minOf(target, FLOOR))
        if (next == current || (current < target && time - lastChange < SETTLE_MS)) {
            lastChange = time
            return null
        }
        return change(next, time)
    }

    /** A frame left without trouble. Returns the new bitrate when it is time to try a little more. */
    fun onFlowing(): Int? {
        val time = now()
        if (current >= target || time - lastChange < RAISE_EVERY_MS) return null
        return change((current * RAISE).toInt().coerceAtMost(target), time)
    }

    private fun change(bitrate: Int, time: Long): Int {
        current = bitrate
        lastChange = time
        return bitrate
    }

    private companion object {
        const val DROP = 0.65
        const val RAISE = 1.15
        const val FLOOR = 500_000
        const val SETTLE_MS = 1_000L
        const val RAISE_EVERY_MS = 4_000L
    }
}
