package io.github.moontechnologiesco.mooncam

import org.junit.jupiter.api.Assertions.assertFalse
import org.junit.jupiter.api.Assertions.assertTrue
import org.junit.jupiter.api.Test

class StreamingStateTest {
    @Test
    fun `opening the app connects again after MoonCam was closed on the computer`() {
        assertTrue(StreamingState.Idle.mayAutoConnect)
        assertTrue(StreamingState.Disconnected("Laptop").mayAutoConnect)
    }

    @Test
    fun `the app does not insist when the computer forgot or refused this phone`() {
        assertFalse(StreamingState.Disconnected("Laptop", unpaired = true).mayAutoConnect)
        assertFalse(StreamingState.Rejected("not paired").mayAutoConnect)
        assertFalse(StreamingState.Streaming("Laptop").mayAutoConnect)
    }
}
