package io.ref12.medusa.store

import org.junit.Assert.*
import org.junit.Test

class PositionTest {
    @Test fun resumeSkipsStartAndEnd() {
        assertNull(Position.resumeAt(null, 600.0)); assertNull(Position.resumeAt(9.9, 600.0))
        assertEquals(10.0, Position.resumeAt(10.0, 600.0)!!, 0.0)
        assertEquals(570.0, Position.resumeAt(570.0, 600.0)!!, 0.0)
        assertNull(Position.resumeAt(570.1, 600.0)); assertEquals(100.0, Position.resumeAt(100.0, null)!!, 0.0)
    }

    @Test fun stateUploadsAtMostEveryTwoMinutesAndAlwaysOnPause() {
        var t = 1000L; val g = StateUploadGate(120_000) { t }
        assertTrue(g.playing()); t += 60_000; assertFalse(g.playing()); assertTrue(g.pending)
        t += 59_999; assertFalse(g.playing()); t += 1; assertTrue(g.playing()); assertFalse(g.pending)
        t += 1; assertTrue(g.final())
        t += 1000; assertFalse(g.playing())
    }

    @Test fun stateJsonRoundTrips() {
        val a = org.json.JSONArray("[{\"t\":1,\"o\":0.5}]")
        val p = PlayState.parse(PlayState(42.5, 600.0, 7L, a).toJson().toString())!!
        assertEquals(42.5, p.positionSec, 0.0); assertEquals(1, p.anchors.length()); assertNull(PlayState.parse("nope"))
    }

    @Test fun statusLines() {
        val f = { _: Long -> "now" }
        assertEquals("Uploading 34%", ItemStatus.text(ItemUpload(Phase.UPLOADING, 34), f))
        assertEquals("Copying to Nexis", ItemStatus.text(ItemUpload(Phase.COPYING), f))
        assertTrue(ItemStatus.text(ItemUpload(Phase.DONE, doneAt = 1), f)!!.startsWith("In Nexis"))
        assertTrue(ItemStatus.canClearLocal(ItemUpload(Phase.DONE), true)); assertFalse(ItemStatus.canClearLocal(ItemUpload(Phase.UPLOADING), true))
        assertTrue(ItemStatus.canRetry(ItemUpload(Phase.FAILED)))
    }
}
