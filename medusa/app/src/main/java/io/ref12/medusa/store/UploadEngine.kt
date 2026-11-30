package io.ref12.medusa.store

import org.json.JSONObject
import java.io.File
import java.io.RandomAccessFile

/** One file of an item that goes up: [name] is the blob name below medusa/library/<mediaId>/ (video.mp4, subs/sub-en.json, state.json). */
class LibFile(val name: String, val file: File, val contentType: String)

/** Which route a file took. Shown in the item's status. */
enum class Route(val wire: String, val label: String) { R2_PULL("r2", "via R2"), DIRECT("direct", "directly to Nexis") }

/** Per file progress that survives a killed process: the multipart upload, the finished parts, the R2 object, the route. */
class FileState(var uploadId: String? = null, val etags: MutableMap<Int, String> = java.util.TreeMap(), var r2Done: Boolean = false, var direct: Boolean = false, var route: Route? = null, var done: Boolean = false) {
    fun toJson(): JSONObject = JSONObject().put("uploadId", uploadId ?: JSONObject.NULL).put("r2Done", r2Done).put("direct", direct).put("done", done).put("route", route?.wire ?: JSONObject.NULL)
        .put("etags", JSONObject().also { o -> etags.forEach { (k, v) -> o.put(k.toString(), v) } })
    companion object {
        fun parse(o: JSONObject) = FileState(o.optString("uploadId", "").ifEmpty { null }, java.util.TreeMap<Int, String>().also { m -> o.optJSONObject("etags")?.let { e -> e.keys().forEach { k -> m[k.toInt()] = e.getString(k) } } },
            o.optBoolean("r2Done"), o.optBoolean("direct"), Route.values().firstOrNull { it.wire == o.optString("route") }, o.optBoolean("done"))
    }
}

/** Where the engine keeps [FileState] between runs. */
interface UploadStateStore {
    fun get(mediaId: String, name: String): FileState
    fun save(mediaId: String, name: String, s: FileState)
}

class MemoryStateStore : UploadStateStore {
    val map = HashMap<String, FileState>()
    override fun get(mediaId: String, name: String) = map.getOrPut("$mediaId/$name") { FileState() }
    override fun save(mediaId: String, name: String, s: FileState) { map["$mediaId/$name"] = s }
}

class UploadCancelled : java.io.IOException("cancelled")

/**
 * The upload of one file: R2 (single PUT, or 16 MiB multipart that resumes), then Nexis pulls it from a presigned R2 URL in 100 MiB blocks and commits.
 * No R2 keys, or Azure refusing the pull: Put Block of 8 MiB straight to Nexis. A rerun repeats only what is missing. Success = the final commit answered.
 */
class UploadEngine(private val r2: R2Api?, private val nexis: NexisApi, private val state: UploadStateStore, private val presignSec: Int = 3600) {
    interface Listener {
        fun step(text: String) {}
        fun progress(sent: Long, total: Long) {}
    }

    private fun r2Key(mediaId: String, name: String) = "cache/$mediaId/$name"
    private fun blobOf(mediaId: String, name: String) = "medusa/library/$mediaId/$name"

    /** Returns the route taken. Throws on failure; the state keeps what is done. */
    fun upload(mediaId: String, f: LibFile, cancelled: () -> Boolean = { false }, l: Listener = object : Listener {}): Route {
        val st = state.get(mediaId, f.name)
        if (st.done && st.route != null) return st.route!!
        val size = f.file.length()
        val blob = blobOf(mediaId, f.name)
        if (r2 != null && !st.direct) {
            try {
                toR2(mediaId, f, st, size, cancelled, l)
                pull(mediaId, f, st, size, blob, cancelled, l)
                st.route = Route.R2_PULL; st.done = true; state.save(mediaId, f.name, st)
                return Route.R2_PULL
            } catch (e: NexisException) {
                if (!e.refusedPull) throw e
                st.direct = true; state.save(mediaId, f.name, st)
            }
        }
        direct(f, st, size, blob, cancelled, l)
        st.route = Route.DIRECT; st.done = true; state.save(mediaId, f.name, st)
        return Route.DIRECT
    }

    private fun check(cancelled: () -> Boolean) { if (cancelled()) throw UploadCancelled() }

    private fun toR2(mediaId: String, f: LibFile, st: FileState, size: Long, cancelled: () -> Boolean, l: Listener) {
        if (st.r2Done) return
        val key = r2Key(mediaId, f.name)
        l.step("Uploading")
        if (!Plans.needsMultipart(size)) {
            check(cancelled)
            r2!!.putObject(key, f.file.readBytes(), f.contentType)
            st.r2Done = true; state.save(mediaId, f.name, st); l.progress(size, size); return
        }
        var restarted = false
        while (true) {
            try {
                if (st.uploadId == null) { st.uploadId = r2!!.createMultipart(key); st.etags.clear(); state.save(mediaId, f.name, st) }
                RandomAccessFile(f.file, "r").use { raf ->
                    for (part in Plans.parts(size)) {
                        check(cancelled)
                        if (st.etags.containsKey(part.number)) { l.progress(part.offset + part.length, size); continue }
                        val buf = ByteArray(part.length); raf.seek(part.offset); raf.readFully(buf)
                        st.etags[part.number] = r2!!.uploadPart(key, st.uploadId!!, part.number, buf)
                        state.save(mediaId, f.name, st); l.progress(part.offset + part.length, size)
                    }
                }
                r2!!.completeMultipart(key, st.uploadId!!, st.etags.map { it.key to it.value })
                st.r2Done = true; state.save(mediaId, f.name, st); return
            } catch (e: R2Exception) {
                // an UploadId R2 no longer knows: start over once
                if (!restarted && (e.code == "NoSuchUpload" || e.status == 404) && st.uploadId != null) { restarted = true; st.uploadId = null; st.etags.clear(); state.save(mediaId, f.name, st); continue }
                throw e
            }
        }
    }

    private fun pull(mediaId: String, f: LibFile, st: FileState, size: Long, blob: String, cancelled: () -> Boolean, l: Listener) {
        l.step("Copying to Nexis")
        if (size == 0L) { nexis.putBytes(blob, ByteArray(0), f.contentType); return }
        val key = r2Key(mediaId, f.name)
        val have = nexis.uncommitted(blob)
        val ranges = Plans.blocks(size, Plans.PULL_BLOCK)
        for (b in ranges) {
            check(cancelled)
            val id = Plans.blockId(b.index)
            if (have[id] != b.length) nexis.pullBlock(blob, id, r2!!.presignGet(key, presignSec), b.start, b.endInclusive)
            l.progress(b.endInclusive + 1, size)
        }
        check(cancelled)
        nexis.commit(blob, ranges.map { Plans.blockId(it.index) }, f.contentType)
    }

    private fun direct(f: LibFile, st: FileState, size: Long, blob: String, cancelled: () -> Boolean, l: Listener) {
        l.step("Uploading to Nexis")
        if (size == 0L) { nexis.putBytes(blob, ByteArray(0), f.contentType); return }
        val have = nexis.uncommitted(blob)
        val ranges = Plans.blocks(size, Plans.DIRECT_BLOCK)
        RandomAccessFile(f.file, "r").use { raf ->
            for (b in ranges) {
                check(cancelled)
                val id = Plans.blockId(b.index)
                if (have[id] != b.length) { val buf = ByteArray(b.length.toInt()); raf.seek(b.start); raf.readFully(buf); nexis.putBlock(blob, id, buf, buf.size) }
                l.progress(b.endInclusive + 1, size)
            }
        }
        check(cancelled)
        nexis.commit(blob, ranges.map { Plans.blockId(it.index) }, f.contentType)
    }
}
