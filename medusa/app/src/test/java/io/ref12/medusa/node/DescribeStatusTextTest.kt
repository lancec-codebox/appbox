package io.ref12.medusa.node

import org.junit.Assert.assertEquals
import org.junit.Test
import java.time.Instant

class DescribeStatusTextTest {
    private val now = Instant.parse("2026-12-13T08:00:00Z").epochSecond
    private fun b(minAgo: Int) = Instant.ofEpochSecond((now - minAgo * 60L) / 600 * 600).toString()

    @Test fun noRecordsSaysNoData() {
        assertEquals(DescribeStatusText.NO_DATA, DescribeStatusText.text(emptyList(), now))
        assertEquals(DescribeStatusText.NO_DATA, DescribeStatusText.text(listOf("not json"), now))
    }

    @Test fun formatsTheBlockWithRateAndEta() {
        val doc = """{"v":1,"node":"dw-cfg","version":"0.13.200","lanes":20,"at":"2026-12-13T07:59:30Z","written":1712,"left":8088,"buckets":{"${b(5)}":[170,2,1,0],"${b(120)}":[400,1,0,3],"${b(26 * 60)}":[999,9,9,9]}}"""
        val t = DescribeStatusText.text(listOf(doc), now)
        assertEquals(
            "Describe\n" +
            "  written 1,712   1h 170   24h 570   left 8,088   ETA 47.6 h (~Dec 15 07:36 UTC at 170/h)\n" +
            "  failed 24h 3   held 24h 1\n" +
            "  node dw-cfg  v0.13.200  lanes 20  running  seen just now", t)
    }

    @Test fun anIdleNodeHasNoEtaAndIsMarkedIdle() {
        val doc = """{"v":1,"node":"n2","version":"0.13.199","lanes":4,"at":"2026-12-13T06:00:00Z","written":5,"left":50,"buckets":{}}"""
        val t = DescribeStatusText.text(listOf(doc), now)
        assertEquals(true, t.contains("ETA n/a (nothing finished in the last hour)"))
        assertEquals(true, t.contains("n2  v0.13.199  lanes 4  idle  seen 2h ago"))
    }
}
