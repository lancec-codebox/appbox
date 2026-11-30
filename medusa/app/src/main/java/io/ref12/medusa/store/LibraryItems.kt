package io.ref12.medusa.store

import io.ref12.medusa.MediaStore
import org.json.JSONObject
import java.io.File

/** Per item: what goes up (video, item.json with the main subtitle, every sub-*.json and added-*.json), the upload record and the per-file resume state. */
class LibraryItems(private val media: MediaStore) {
    fun files(id: String): List<LibFile> {
        val out = ArrayList<LibFile>()
        media.videoFile(id)?.let { out.add(LibFile("video." + it.extension.ifEmpty { "mp4" }, it, "video/" + it.extension.ifEmpty { "mp4" })) }
        val dir = media.fileIn(id, "item.json").parentFile
        val item = File(dir, "item.json"); if (item.isFile) out.add(LibFile("item.json", item, "application/json"))
        (dir?.listFiles() ?: emptyArray()).filter { it.isFile && (it.name.startsWith("sub-") || it.name.startsWith("added-")) && it.name.endsWith(".json") }
            .sortedBy { it.name }.forEach { out.add(LibFile("subs/" + it.name, it, "application/json")) }
        return out
    }

    fun load(id: String): ItemUpload? = try { File(media.fileIn(id, "upload.json").path).takeIf { it.isFile }?.readText()?.let { ItemUpload.parse(JSONObject(it)) } } catch (e: Exception) { null }
    fun save(id: String, u: ItemUpload) { media.fileIn(id, "upload.json").writeText(u.toJson().toString()) }

    /** Removes the local video only when Nexis has it; item, subtitles, sync and state stay. */
    fun clearLocal(id: String): Boolean {
        val u = load(id) ?: return false
        val v = media.videoFile(id) ?: return false
        if (!ItemStatus.canClearLocal(u, true)) return false
        if (!v.delete()) return false
        save(id, ItemUpload(u.phase, u.pct, u.route, u.doneAt, null, true)); return true
    }

    /** Resume state of the files
, in the item's folder (upload-files.json). */
    fun stateStore(id: String): UploadStateStore = object : UploadStateStore {
        private val f = media.fileIn(id, "upload-files.json")
        private fun all(): JSONObject = try { if (f.isFile) JSONObject(f.readText()) else JSONObject() } catch (e: Exception) { JSONObject() }
        @Synchronized override fun get(mediaId: String, name: String): FileState = all().optJSONObject(name)?.let { FileState.parse(it) } ?: FileState()
        @Synchronized override fun save(mediaId: String, name: String, s: FileState) { f.writeText(all().put(name, s.toJson()).toString()) }
    }

    /** The whole state.json as it goes up: the play position and the current sync anchors (sync.json stays the source). */
    fun stateJson(id: String): ByteArray {
        val p = media.playState(id)
        return PlayState(p?.positionSec ?: 0.0, p?.durationSec, System.currentTimeMillis(), io.ref12.medusa.MediaJson.anchorsJson(media.sync(id))).toJson().toString().toByteArray(Charsets.UTF_8)
    }
}

/** The test button: a small random object to R2, Azure pulls it as one block, then the Azure test blob goes. R2 cleanup is left to the lifecycle rule. */
object LibraryCheck {
    fun run(r2: R2Api?, nexis: NexisApi?, said: (String) -> Unit, random: () -> String = { java.util.UUID.randomUUID().toString().replace("-", "").take(16) }): Boolean {
        if (r2 == null) { said("R2: no keys set"); return false }
        if (nexis == null) { said("Nexis: no storage key (SAS) in the index node settings"); return false }
        val rnd = random(); val key = "cache/_test/$rnd"; val blob = "medusa/library/_test/$rnd"
        val body = ("medusa test " + rnd).toByteArray()
        try { r2.putObject(key, body, "text/plain"); said("R2 write: ok") } catch (e: Exception) { said("R2 write: failed (" + LibRedact.clean(e.message) + ")"); return false }
        try { nexis.pullBlock(blob, Plans.blockId(0), r2.presignGet(key, 600), 0, body.size - 1L); said("Nexis pull from R2: ok") }
        catch (e: Exception) { said("Nexis pull from R2: failed (" + LibRedact.clean(e.message) + ")"); return false }
        try { nexis.commit(blob, listOf(Plans.blockId(0)), "text/plain"); said("Nexis commit: ok") } catch (e: Exception) { said("Nexis commit: failed (" + LibRedact.clean(e.message) + ")"); return false }
        try { nexis.delete(blob); said("Nexis test blob deleted") } catch (e: Exception) { said("Nexis delete: failed (" + LibRedact.clean(e.message) + ")") }
        return true
    }
}
