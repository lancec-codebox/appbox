package io.ref12.medusa.store

import org.junit.Assert.*
import org.junit.Test
import java.io.File
import java.nio.file.Files

class FakeR2 : R2Api {
    val objects = HashMap<String, Int>(); val log = ArrayList<String>()
    var failPartOnce: Int? = null; var staleUpload = false
    override fun putObject(key: String, data: ByteArray, contentType: String) { log.add("put $key"); objects[key] = data.size }
    override fun createMultipart(key: String): String { log.add("create"); return "U" + log.size }
    override fun uploadPart(key: String, uploadId: String, number: Int, data: ByteArray): String {
        if (staleUpload) { staleUpload = false; throw R2Exception(404, "NoSuchUpload", "gone") }
        if (failPartOnce == number) { failPartOnce = null; throw R2Exception(500, null, "boom") }
        log.add("part $number"); return "etag$number"
    }
    override fun completeMultipart(key: String, uploadId: String, parts: List<Pair<Int, String>>) { log.add("complete ${parts.size}"); objects[key] = parts.size }
    override fun presignGet(key: String, expiresSec: Int) = "https://r2.example/$key?X-Amz-Signature=SECRET"
}

class FakeNexis : NexisApi {
    val log = ArrayList<String>(); var refuse = false; var failCommitOnce = false
    val staged = HashMap<String, Long>()
    override fun pullBlock(blob: String, id: String, sourceUrl: String, start: Long, endInclusive: Long) {
        if (refuse) throw NexisException(403, "CannotVerifyCopySource", "CannotVerifyCopySource", "Put Block From URL failed")
        log.add("pull $id $start-$endInclusive"); staged[id] = endInclusive - start + 1
    }
    override fun putBlock(blob: String, id: String, data: ByteArray, len: Int) { log.add("block $id"); staged[id] = len.toLong() }
    override fun commit(blob: String, ids: List<String>, contentType: String) {
        if (failCommitOnce) { failCommitOnce = false; throw NexisException(500, null, "", "x") }
        log.add("commit ${ids.size}")
    }
    override fun putBytes(blob: String, data: ByteArray, contentType: String) { log.add("putbytes") }
    override fun uncommitted(blob: String): Map<String, Long> = HashMap(staged)
    override fun delete(blob: String) {}
    override fun exists(blob: String) = false
    override fun getBytes(blob: String): ByteArray? = null
}

class StorageTest {
    private fun file(n: Int): File = Files.createTempFile("m", ".bin").toFile().also { it.writeBytes(ByteArray(n)) }

    @Test fun awsPresignExample() {
        val c = R2Creds("AKIAIOSFODNN7EXAMPLE", "wJalrXUtnFEMI/K7MDENG/bPxRfiCYEXAMPLEKEY", "us-east-1")
        val q = SigV4.presignQuery("GET", "examplebucket.s3.amazonaws.com", "/test.txt", emptyMap(), c, "20130524T000000Z", 86400)
        assertTrue(q, q.endsWith("X-Amz-Signature=aeeed9bbccd4d02ee5c0109b86d86835f995330da4c265957d157751f604d404"))
    }

    @Test fun awsHeaderExample() {
        val c = R2Creds("AKIAIOSFODNN7EXAMPLE", "wJalrXUtnFEMI/K7MDENG/bPxRfiCYEXAMPLEKEY", "us-east-1")
        val h = SigV4.signHeaders("GET", "examplebucket.s3.amazonaws.com", "/test.txt", emptyMap(), mapOf("Range" to "bytes=0-9"), SigV4.EMPTY_SHA256, c, "20130524T000000Z")
        assertTrue(h["Authorization"]!!, h["Authorization"]!!.endsWith("Signature=f0e8bdb87c964420e857bd35b5d6ed310bd44f0170aba48dd91039c6036bdb41"))
    }

    @Test fun plans() {
        assertFalse(Plans.needsMultipart(16L * 1024 * 1024)); assertTrue(Plans.needsMultipart(16L * 1024 * 1024 + 1))
        val p = Plans.parts(40L * 1024 * 1024); assertEquals(3, p.size); assertEquals(8 * 1024 * 1024, p[2].length)
        val b = Plans.blocks(100L * 1024 * 1024 + 1, Plans.PULL_BLOCK); assertEquals(2, b.size)
        assertEquals(100L * 1024 * 1024 - 1, b[0].endInclusive); assertEquals(100L * 1024 * 1024, b[1].start); assertEquals(1, b[1].length)
        assertEquals(1, Plans.blocks(100L * 1024 * 1024, Plans.PULL_BLOCK).size)
        assertEquals("YmxrLTAwMDAw", Plans.blockId(0))
    }

    @Test fun smallFileGoesR2ThenPull() {
        val r2 = FakeR2(); val nx = FakeNexis(); val e = UploadEngine(r2, nx, MemoryStateStore())
        assertEquals(Route.R2_PULL, e.upload("m1", LibFile("video.mp4", file(1000), "video/mp4")))
        assertEquals(listOf("put cache/m1/video.mp4"), r2.log); assertEquals(listOf("pull YmxrLTAwMDAw 0-999", "commit 1"), nx.log)
    }

    @Test fun multipartResumesAfterInterruption() {
        val r2 = FakeR2(); val nx = FakeNexis(); val st = MemoryStateStore(); val e = UploadEngine(r2, nx, st)
        val f = LibFile("video.mp4", file(40 * 1024 * 1024), "video/mp4")
        r2.failPartOnce = 2
        try { e.upload("m1", f); fail() } catch (x: R2Exception) {}
        e.upload("m1", f)
        assertEquals(1, r2.log.count { it == "part 1" }); assertEquals(1, r2.log.count { it == "create" }); assertTrue(r2.log.contains("complete 3"))
    }

    @Test fun staleUploadIdRestarts() {
        val r2 = FakeR2(); val st = MemoryStateStore()
        st.save("m1", "video.mp4", FileState(uploadId = "old", etags = java.util.TreeMap(mapOf(1 to "x"))))
        r2.staleUpload = true
        UploadEngine(r2, FakeNexis(), st).upload("m1", LibFile("video.mp4", file(20 * 1024 * 1024), "video/mp4"))
        assertEquals(1, r2.log.count { it == "create" }); assertTrue(r2.log.contains("complete 2"))
    }

    @Test fun refusedPullFallsBackToDirect() {
        val nx = FakeNexis(); nx.refuse = true
        assertEquals(Route.DIRECT, UploadEngine(FakeR2(), nx, MemoryStateStore()).upload("m1", LibFile("video.mp4", file(9 * 1024 * 1024), "video/mp4")))
        assertEquals(listOf("block YmxrLTAwMDAw", "block YmxrLTAwMDAx", "commit 2"), nx.log)
    }

    @Test fun noR2KeysGoesDirect() {
        val nx = FakeNexis()
        assertEquals(Route.DIRECT, UploadEngine(null, nx, MemoryStateStore()).upload("m1", LibFile("state.json", file(10), "application/json")))
    }

    @Test fun commitFailureThenRerunSkipsStagedBlocks() {
        val r2 = FakeR2(); val nx = FakeNexis(); val st = MemoryStateStore(); val e = UploadEngine(r2, nx, st)
        val f = LibFile("video.mp4", file(1000), "video/mp4"); nx.failCommitOnce = true
        try { e.upload("m1", f); fail() } catch (x: NexisException) {}
        e.upload("m1", f)
        assertEquals(1, nx.log.count { it.startsWith("pull") }); assertEquals(1, r2.log.count { it.startsWith("put") })
    }

    @Test fun otherNexisErrorsAreNotAPullRefusal() {
        val nx = FakeNexis()
        val x = NexisException(403, "AuthenticationFailed", "Server failed to authenticate", "x")
        assertFalse(x.refusedPull); assertTrue(NexisException(409, null, "bad x-ms-copy-source", "x").refusedPull)
    }

    @Test fun positionAndDebounce() {
        assertNull(Position.resumeAt(5.0, 600.0)); assertNull(Position.resumeAt(580.0, 600.0)); assertEquals(100.0, Position.resumeAt(100.0, 600.0)!!, 0.0); assertNull(Position.resumeAt(null, 1.0))
        var t = 0L; val g = StateUploadGate(120_000) { t }
        assertTrue(g.playing()); t = 60_000; assertFalse(g.playing()); assertTrue(g.pending); t = 121_000; assertTrue(g.playing())
        t = 122_000; assertTrue(g.final())
    }

    @Test fun secretsAreRedacted() {
        val s = LibRedact.clean("failed https://x.r2.cloudflarestorage.com/medusa-cache/a?X-Amz-Signature=abc&X-Amz-Credential=KEY")
        assertFalse(s, s.contains("abc")); assertFalse(s.contains("KEY"))
        assertEquals("R2Creds(REDACTED)", R2Creds("AK", "SK").toString())
        assertFalse(R2Exception(403, "X", "https://h/p?X-Amz-Signature=zzz").message!!.contains("zzz"))
    }
}
