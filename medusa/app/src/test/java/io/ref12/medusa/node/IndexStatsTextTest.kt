package io.ref12.medusa.node

import org.junit.Assert.assertEquals
import org.junit.Assert.assertTrue
import org.junit.Test

class IndexStatsTextTest {
    @Test fun formatsEveryCount() {
        val t = IndexStatsText.text("""{"v":1,"at":"2026-12-10T06:00:00Z","search":{"version":536,"builtAt":"2026-12-10T05:00:00Z","uploads":10400},"actors":{"version":854,"builtAt":"2026-12-10T05:46:29Z","uploads":10161,"actors":30067},"fresh":{"uploads":42},"described":{"uploads":310},"dupAt":{"sample":3048,"preprocess":659,"group":1008}}""")
        assertEquals(
            "Search index v536: 10,400 uploads, built 2026-12-10 05:00:00 UTC\n" +
            "Actors index v854: 10,161 uploads, 30,067 actors, built 2026-12-10 05:46:29 UTC\n" +
            "Processed, not in the search index yet: 42\n" +
            "Described: 310 uploads\n" +
            "Duplicates caught at sample 3,048, preprocess 659, group 1,008\n" +
            "As of 2026-12-10 06:00:00 UTC (the last index publish)", t)
    }
    @Test fun missingPartsAreLeftOut() {
        val t = IndexStatsText.text("""{"v":1,"at":"2026-12-10T06:00:00Z","search":{"version":535}}""")
        assertTrue(t.startsWith("Search index v535: ? uploads, built ?"))
        assertTrue(!t.contains("Actors"))
    }
}
