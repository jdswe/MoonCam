package io.github.moontechnologiesco.mooncam.capture

import org.junit.jupiter.api.Assertions.assertEquals
import org.junit.jupiter.api.Assertions.assertNull
import org.junit.jupiter.api.Test

class StreamPolicyTest {
    private val fullHd60 = StreamRequest("0", 1920, 1080, 60, 12_000_000)

    @Test
    fun `heat raises the level at once, from either signal`() {
        assertEquals(HeatLevel.COOL, ThermalPolicy().update(0, 350))
        assertEquals(HeatLevel.WARM, ThermalPolicy().update(0, 410))
        assertEquals(HeatLevel.HOT, ThermalPolicy().update(3, 300))
        assertEquals(HeatLevel.CRITICAL, ThermalPolicy().update(0, 480))
        assertEquals(HeatLevel.WARM, ThermalPolicy().update(2, null))
    }

    @Test
    fun `cooling down needs a margin and goes one level at a time`() {
        val policy = ThermalPolicy()
        policy.update(0, 485)
        assertEquals(HeatLevel.CRITICAL, policy.update(0, 470))
        assertEquals(HeatLevel.HOT, policy.update(0, 380))
        assertEquals(HeatLevel.WARM, policy.update(0, 380))
        assertEquals(HeatLevel.COOL, policy.update(0, 380))
    }

    @Test
    fun `limits get stricter and the critical level rests the camera`() {
        assertEquals(fullHd60, ThermalPolicy.limit(fullHd60, HeatLevel.COOL))
        val warm = ThermalPolicy.limit(fullHd60, HeatLevel.WARM)!!
        assertEquals(listOf(1920, 1080, 30, 4_800_000), listOf(warm.width, warm.height, warm.fps, warm.bitrateBps))
        val hot = ThermalPolicy.limit(fullHd60, HeatLevel.HOT)!!
        assertEquals(listOf(1280, 720, 24), listOf(hot.width, hot.height, hot.fps))
        assert(hot.bitrateBps < warm.bitrateBps)
        assertNull(ThermalPolicy.limit(fullHd60, HeatLevel.CRITICAL))
    }

    @Test
    fun `heat never raises a small request`() {
        val small = StreamRequest("0", 854, 480, 15, 700_000)
        val hot = ThermalPolicy.limit(small, HeatLevel.HOT)!!
        assertEquals(listOf(854, 480, 15), listOf(hot.width, hot.height, hot.fps))
        assert(hot.bitrateBps <= small.bitrateBps)
    }

    @Test
    fun `congestion lowers the bitrate once per second and it recovers to the target`() {
        var time = 0L
        val controller = BitrateController(4_000_000) { time }
        assertEquals(2_600_000, controller.onCongested())
        assertNull(controller.onCongested())
        time = 1_000
        assertEquals(1_690_000, controller.onCongested())
        assertNull(controller.onFlowing())
        repeat(20) { time += 4_000; controller.onFlowing() }
        assertEquals(4_000_000, controller.current)
        assertNull(controller.onFlowing())
    }

    @Test
    fun `a stream below the floor is never raised by congestion`() {
        var time = 0L
        val controller = BitrateController(300_000) { time }
        repeat(5) { time += 2_000; controller.onCongested() }
        assertEquals(300_000, controller.current)
    }
}
