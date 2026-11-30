package io.ref12.medusa.store

import org.junit.Assert.*
import org.junit.Test

class PlansTest {
    private val mib = 1024L * 1024L
    @Test fun smallFilesUseOnePut() { assertFalse(Plans.needsMultipart(16 * mib)); assertTrue(Plans.needsMultipart(16 * mib + 1)) }

    @Test fun partsAre16MibAndTheLastIsShort() {
        val p = Plans.parts(40 * mib)
        assertEquals(3, p.size); assertEquals(1, p[0].number); assertEquals(16 * 1024 * 1024, p[0].length)
        assertEquals(32 * mib, p[2].offset); assertEquals(8 * 1024 * 1024, p[2].length)
    }

    @Test fun blocksAroundThe100MibBoundary() {
        val b = 100 * mib
        assertEquals(1, Plans.blocks(b, Plans.PULL_BLOCK).size)
        val two = Plans.blocks(b + 1, Plans.PULL_BLOCK)
        assertEquals(2, two.size); assertEquals(b - 1, two[0].endInclusive); assertEquals(b, two[1].start); assertEquals(b, two[1].endInclusive)
        val exact = Plans.blocks(2 * b, Plans.PULL_BLOCK)
        assertEquals(2, exact.size); assertEquals(2 * b - 1, exact[1].endInclusive)
        assertTrue(Plans.blocks(0, Plans.PULL_BLOCK).isEmpty())
    }

    @Test fun blockIdsAreDeterministicAndEqualLength() {
        assertEquals("YmxrLTAwMDAw", Plans.blockId(0))
        assertEquals(Plans.blockId(0).length, Plans.blockId(99999).length)
        assertEquals(Plans.blockId(7), Plans.blockId(7))
    }

    @Test fun pullRefusalIsA4xxNamingTheCopySource() {
        fun ex(status: Int, code: String?, detail: String) = NexisException(status, code, detail, "x")
        assertTrue(ex(403, "CannotVerifyCopySource", "").refusedPull)
        assertTrue(ex(400, null, "Invalid copy source URL").refusedPull)
        assertFalse(ex(403, "AuthenticationFailed", "Server failed to authenticate").refusedPull)
        assertFalse(ex(503, "CannotVerifyCopySource", "").refusedPull)
        assertFalse(ex(429, null, "copy source").refusedPull)
    }
}
