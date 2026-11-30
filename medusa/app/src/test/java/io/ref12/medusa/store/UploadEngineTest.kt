package io.ref12.medusa.store

import org.junit.Assert.*
import org.junit.Test
import java.io.File
import java.nio.file.Files

class UploadEngineTest {
    class FakeR2 : R2Api {
        val puts = ArrayList<String>(); val partCalls = ArrayList<Int>(); var created = 0; var completed: List<Pair<Int, String>>? = null
        var failPartOnce: Int? = null; var staleOnce = false
        override fun putObject(key: String, data: ByteArray, contentType: String) { puts.add(key) }
        override fun createMultipart(key: String): String = "up-" + (++created)
        override fun uploadPart(key: String, uploadId: String, number: Int, data: ByteArray): String {
            if (failPartOnce == number) { failPartOnce = null; throw R2Exception(0, null, "network error") }
            if (staleOnce && uploadId == "up-1") { staleOnce = false; throw R2Exception(404, "NoSuchUpload", "gone") }
            partCalls.add(number); return "etag$number"
        }
        override fun completeMultipart(key: String, uploadId: String, parts: List<Pair<Int, String>>) { completed = parts }
        override fun presignGet(key: String, expiresSec: Int) = "https://r2.example/$key?X-Amz-Signature=SECRET"
    }
    class FakeNexis : NexisApi {
        val pulls = ArrayList<String>(); val blocks = ArrayList<String>(); val commits = ArrayList<List<String>>(); val smalls = ArrayList<String>()
        var preset = HashMap<String, Long>(); var refuse = false; var failCommitOnce = false
        override fun pullBlock(blob: String, id: String, sourceUrl: String, start: Long, endInclusive: Long) {
            if (refuse) throw NexisException(403, "CannotVerifyCopySource", "copy source", "refused"); pulls.add(id)
        }
        override fun putBlock(blob: String, id: String, data: ByteArray, len: Int) { blocks.add(id) }
        override fun commit(blob: String, ids: List<String>, contentType: String) {
            if (failCommitOnce) { failCommitOnce = false; throw NexisException(0, null, "", "network error") }
            commits.add(ids)
        }
        override fun putBytes(blob: String, data: ByteArray, contentType: String) { smalls.add(blob) }
        override fun uncommitted(blob: String): Map<String, Long> = preset
        override fun delete(blob: String) {}
        override fun exists(blob: String) = false
    override fun getBytes(blob: String): ByteArray? = null
    }

    private fun file(size: Int): LibFile { val f = Files.createTempFile("up", ".bin").toFile(); f.writeBytes(ByteArray(size)); return LibFile("video.mp4", f, "video/mp4") }
    private val big = 40 * 1024 * 1024

    @Test fun smallFileGoesR2PutThenPull() {
        val r2 = FakeR2(); val nx = FakeNexis(); val e = UploadEngine(r2, nx, MemoryStateStore())
        assertEquals(Route.R2_PULL, e.upload("m1", file(1000)))
        assertEquals(listOf("cache/m1/video.mp4"), r2.puts); assertEquals(1, nx.pulls.size); assertEquals(1, nx.commits.size)
    }

    @Test fun largeFileIsMultipartAndResumesFromTheSavedParts() {
        val r2 = FakeR2(); val nx = FakeNexis(); val st = MemoryStateStore(); val e = UploadEngine(r2, nx, st)
        val f = file(big); r2.failPartOnce = 3
        try { e.upload("m1", f); fail() } catch (x: R2Exception) {}
        assertEquals(listOf(1, 2), r2.partCalls)
        assertEquals(1, r2.created)
        // reload from JSON as after a killed process
        val s2 = MemoryStateStore().also { m -> m.save("m1", "video.mp4", FileState.parse(st.get("m1", "video.mp4").toJson())) }
        UploadEngine(r2, nx, s2).upload("m1", f)
        assertEquals(listOf(1, 2, 3), r2.partCalls); assertEquals(1, r2.created)
        assertEquals(3, r2.completed!!.size)
    }

    @Test fun staleUploadIdRestartsOnce() {
        val r2 = FakeR2(); val nx = FakeNexis(); val st = MemoryStateStore()
        st.save("m1", "video.mp4", FileState("up-1").also { it.etags[1] = "old" })
        r2.staleOnce = true
        UploadEngine(r2, nx, st).upload("m1", file(big))
        assertEquals(1, r2.created); assertEquals(listOf(1, 2, 3), r2.partCalls)
    }

    @Test fun pullRefusalFallsBackToDirectBlocks() {
        val r2 = FakeR2(); val nx = FakeNexis(); nx.refuse = true
        assertEquals(Route.DIRECT, UploadEngine(r2, nx, MemoryStateStore()).upload("m1", file(big)))
        assertEquals(5, nx.blocks.size); assertEquals(1, nx.commits.size)
    }

    @Test fun noR2KeysUploadsDirectly() {
        val nx = FakeNexis()
        assertEquals(Route.DIRECT, UploadEngine(null, nx, MemoryStateStore()).upload("m1", file(1000)))
        assertEquals(1, nx.blocks.size)
    }

    @Test fun interruptionAtCommitRepeatsOnlyTheCommitWhenBlocksAreStaged() {
        val r2 = FakeR2(); val nx = FakeNexis(); val st = MemoryStateStore(); val f = file(1000)
        nx.failCommitOnce = true
        try { UploadEngine(r2, nx, st).upload("m1", f); fail() } catch (x: NexisException) {}
        assertEquals(1, nx.pulls.size)
        nx.preset = hashMapOf(Plans.blockId(0) to 1000L)
        UploadEngine(r2, nx, st).upload("m1", f)
        assertEquals(1, nx.pulls.size); assertEquals(1, r2.puts.size); assertEquals(1, nx.commits.size)
    }

    @Test fun aFinishedFileIsNotUploadedAgain() {
        val r2 = FakeR2(); val nx = FakeNexis(); val st = MemoryStateStore(); val f = file(10)
        val e = UploadEngine(r2, nx, st); e.upload("m1", f); e.upload("m1", f)
        assertEquals(1, nx.commits.size)
    }

    @Test fun cancelStopsAndKeepsProgress() {
        val r2 = FakeR2(); val nx = FakeNexis(); val st = MemoryStateStore(); var n = 0
        try { UploadEngine(r2, nx, st).upload("m1", file(big), { ++n > 2 }); fail() } catch (x: UploadCancelled) {}
        assertEquals(2, st.get("m1", "video.mp4").etags.size)
    }

    @Test fun secretsDoNotAppearInErrors() {
        val t = LibRedact.clean("failed https://r2.example/cache/m1/v?X-Amz-Signature=SECRET&X-Amz-Credential=AKIA")
        assertFalse(t, t.contains("SECRET")); assertFalse(t.contains("AKIA"))
        assertFalse(R2Exception(403, "SignatureDoesNotMatch", "bad sig=abc123").message!!.contains("abc123"))
    }
}
