package io.ref12.medusa.store

import android.content.Context
import androidx.work.Constraints
import androidx.work.CoroutineWorker
import androidx.work.ExistingWorkPolicy
import androidx.work.NetworkType
import androidx.work.OneTimeWorkRequestBuilder
import androidx.work.WorkManager
import androidx.work.WorkerParameters
import io.ref12.medusa.app
import io.ref12.medusa.node.BlobCancelled
import io.ref12.medusa.node.BlobClient
import io.ref12.medusa.node.NodeLive
import io.ref12.medusa.node.NodeSettings
import io.ref12.medusa.node.StatusNotifier
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.withContext

/** Uploads library items one at a time to R2 and Nexis, resuming where it stopped. Wi-Fi only unless the owner allows mobile data. */
class LibraryWorker(private val ctx: Context, params: WorkerParameters) : CoroutineWorker(ctx, params) {
    override suspend fun doWork(): Result = withContext(Dispatchers.IO) {
        val ls = LibrarySettings(ctx); val ns = NodeSettings(ctx)
        if (!ls.uploadLibrary) return@withContext Result.success()
        val sas = ns.vault.load() ?: return@withContext Result.success()
        val items = LibraryItems(ctx.app.media)
        val nexis = NexisClient(sas)
        var retry = false
        for (id in ls.queue()) {
            if (isStopped) { retry = true; break }
            val meta = ctx.app.media.get(id)
            if (meta == null || ctx.app.media.videoFile(id) == null) { ls.dequeue(id); continue }
            val up = items.load(id) ?: ItemUpload(Phase.QUEUED)
            try {
                var current = ItemUpload(Phase.UPLOADING, 0, null)
                val engine = UploadEngine(ls.r2Client(), nexis, items.stateStore(id))
                val files = items.files(id)
                val total = files.sumOf { it.file.length() }.coerceAtLeast(1)
                var before = 0L; var route: Route? = null
                fun publish(ph: Phase, sent: Long) {
                    current = ItemUpload(ph, ((before + sent) * 100 / total).toInt().coerceIn(0, 99), route); items.save(id, current)
                    NodeLive.store = "Uploading " + meta.title.take(40) + " \u2014 " + current.pct + "%"; StatusNotifier.refresh(ctx, ns, null)
                }
                publish(Phase.UPLOADING, 0)
                for (f in files) {
                    route = engine.upload(id, f, { isStopped }, object : UploadEngine.Listener {
                        override fun step(text: String) { publish(if (text.startsWith("Copying")) Phase.COPYING else Phase.UPLOADING, 0) }
                        override fun progress(sent: Long, total: Long) { publish(Phase.UPLOADING, sent) }
                    })
                    before += f.file.length()
                }
                // state.json goes up whole, last
                nexis.putBytes("medusa/library/$id/state.json", items.stateJson(id), "application/json")
                items.save(id, ItemUpload(Phase.DONE, 100, route, System.currentTimeMillis(), null, up.clearedLocal))
                ls.dequeue(id)
            } catch (x: UploadCancelled) { retry = true; break
            } catch (x: BlobCancelled) { retry = true; break
            } catch (x: Exception) {
                val msg = LibRedact.clean(x.message ?: x.javaClass.simpleName).take(200)
                items.save(id, ItemUpload(Phase.FAILED, up.pct, up.route, 0, msg)); ns.log("library upload of $id failed: $msg")
                ls.dequeue(id)
            } finally { NodeLive.store = null }
        }
        if (retry) Result.retry() else Result.success()
    }

    companion object {
        const val UNIQUE = "library-upload"
        fun constraints(ls: LibrarySettings) = Constraints.Builder()
            .setRequiredNetworkType(if (ls.mobile) NetworkType.CONNECTED else NetworkType.UNMETERED)
            .setRequiresBatteryNotLow(true).setRequiresStorageNotLow(true).build()

        /** Copies state.json whole to Nexis (best effort, off the main thread); only for an item that is already in Nexis. */
        fun pushState(ctx: Context, id: String) {
            val app = ctx.app
            Thread {
                try {
                    val items = LibraryItems(app.media)
                    if (items.load(id)?.phase != Phase.DONE) return@Thread
                    val sas = NodeSettings(ctx).vault.load() ?: return@Thread
                    NexisClient(sas).putBytes("medusa/library/$id/state.json", items.stateJson(id), "application/json")
                } catch (e: Exception) { /* the next pause or exit tries again */ }
            }.apply { isDaemon = true; name = "state-push" }.start()
        }

        fun enqueue(ctx: Context, id: String) {
 LibrarySettings(ctx).enqueue(id); kick(ctx) }

        fun kick(ctx: Context) {
            val ls = LibrarySettings(ctx)
            if (!ls.uploadLibrary || !NodeSettings(ctx).vault.has()) return
            WorkManager.getInstance(ctx).enqueueUniqueWork(UNIQUE, ExistingWorkPolicy.KEEP, OneTimeWorkRequestBuilder<LibraryWorker>().setConstraints(constraints(ls)).build())
        }

        /** "Upload existing items": every item with a video that is not yet in Nexis. */
        fun enqueueExisting(ctx: Context): Int {
            val app = ctx.app; val items = LibraryItems(app.media); val ls = LibrarySettings(ctx); var n = 0
            for (m in app.media.list()) {
                if (app.media.videoFile(m.mediaId) == null) continue
                if (items.load(m.mediaId)?.phase == Phase.DONE) continue
                ls.enqueue(m.mediaId); n++
            }
            kick(ctx); return n
        }
    }
}
