package io.ref12.medusa.store

import android.app.AlertDialog
import android.text.InputType
import android.view.View
import android.widget.CheckBox
import android.widget.EditText
import android.widget.LinearLayout
import android.widget.TextView
import io.ref12.medusa.MainActivity
import io.ref12.medusa.R
import io.ref12.medusa.Ui
import io.ref12.medusa.app
import io.ref12.medusa.node.NodeSettings

/** Settings > Library storage, and the upload line of an item. */
object LibraryUi {
    fun settingsSection(a: MainActivity, col: LinearLayout, section: (String) -> LinearLayout) {
        val ls = LibrarySettings(a); val ns = NodeSettings(a)
        val s = section("Library storage")
        s.addView(Ui.muted(a, "Finished downloads and their subtitles go to Cloudflare R2 (a cache that empties after 7 days) and from there to Nexis, the lasting copy."))
        s.addView(Ui.muted(a, if (ns.vault.has()) "Nexis: ready (storage key from the index node settings)." else "Nexis: no storage key yet. Add one in Settings > Index node.", 13f).apply { tag = "nexis-state" })
        val cur = ls.r2()
        fun field(hint: String, v: String, tg: String, secret: Boolean = false) = EditText(a).apply {
            this.hint = hint; setText(v); tag = tg; contentDescription = hint; textSize = 14f; setSingleLine()
            setTextColor(Ui.color(a, R.color.on_surface)); setHintTextColor(Ui.color(a, R.color.muted))
            inputType = InputType.TYPE_CLASS_TEXT or (if (secret) InputType.TYPE_TEXT_VARIATION_PASSWORD else InputType.TYPE_TEXT_VARIATION_URI)
        }
        val ep = field("R2 endpoint (https://<account>.r2.cloudflarestorage.com)", cur?.endpoint ?: "", "r2-endpoint")
        val id = field("R2 access key ID", cur?.accessKeyId ?: "", "r2-key-id")
        val sec = field(if (cur != null) "R2 secret access key (saved, type to replace)" else "R2 secret access key", "", "r2-secret", true)
        s.addView(ep); s.addView(id); s.addView(sec)
        s.addView(Ui.button(a, "Save keys") {
            val secret = sec.text.toString().ifBlank { cur?.secretAccessKey ?: "" }
            if (ep.text.isBlank() || id.text.isBlank() || secret.isBlank()) { android.widget.Toast.makeText(a, "Fill in all three fields", android.widget.Toast.LENGTH_SHORT).show() }
            else { ls.saveR2(ep.text.toString(), id.text.toString(), secret); sec.setText(""); android.widget.Toast.makeText(a, "Saved", android.widget.Toast.LENGTH_SHORT).show(); LibraryWorker.kick(a) }
        }, Ui.lp(-2, -2, 0f, 0, 6, 0, 0, a))
        s.addView(CheckBox(a).apply {
            text = "Upload my library"; tag = "upload-library"; isChecked = ls.uploadLibrary; setTextColor(Ui.color(a, R.color.on_surface))
            setOnCheckedChangeListener { _, on -> ls.uploadLibrary = on; if (on) LibraryWorker.kick(a) }
        })
        s.addView(CheckBox(a).apply {
            text = "Use mobile data for uploads"; tag = "upload-mobile"; isChecked = ls.mobile; setTextColor(Ui.color(a, R.color.on_surface))
            setOnCheckedChangeListener { _, on -> ls.mobile = on; androidx.work.WorkManager.getInstance(a).cancelUniqueWork(LibraryWorker.UNIQUE); LibraryWorker.kick(a) }
        })
        s.addView(Ui.button(a, "Upload existing items") {
            val n = LibraryWorker.enqueueExisting(a)
            android.widget.Toast.makeText(a, if (n == 0) "Nothing to upload" else "$n items queued", android.widget.Toast.LENGTH_SHORT).show()
        }.apply { tag = "upload-existing" }, Ui.lp(-2, -2, 0f, 0, 6, 0, 0, a))
        val out = Ui.muted(a, "", 13f).apply { tag = "test-result" }
        s.addView(Ui.button(a, "Test R2 and Nexis") {
            out.text = "Testing\u2026"
            val r2 = ls.r2Client(); val nx = ns.vault.load()?.let { NexisClient(it) }
            Thread {
                val lines = ArrayList<String>()
                val ok = LibraryCheck.run(r2, nx, { lines.add(it); a.runOnUiThread { out.text = lines.joinToString("\n") } })
                a.runOnUiThread { out.text = lines.joinToString("\n") + "\n" + (if (ok) "All steps passed." else "Stopped at the first failure.") }
            }.apply { isDaemon = true }.start()
        }.apply { tag = "test-storage" }, Ui.lp(-2, -2, 0f, 0, 6, 0, 0, a))
        s.addView(Ui.button(a, "Load from Nexis") {
            val sas = ns.vault.load()
            if (sas == null) { out.text = "No Nexis storage key yet. Add one in Settings > Index node." }
            else {
                out.text = "Loading\u2026"
                Thread {
                    val r = LibraryConfig.load(NexisClient(sas), ls) { ns.log(it) }
                    a.runOnUiThread {
                        out.text = r.message
                        if (r.ok) { val k = ls.r2(); ep.setText(k?.endpoint ?: ""); id.setText(k?.accessKeyId ?: ""); sec.setText(""); LibraryWorker.kick(a) }
                    }
                }.apply { isDaemon = true }.start()
            }
        }.apply { tag = "load-from-nexis" }, Ui.lp(-2, -2, 0f, 0, 6, 0, 0, a))
        s.addView(out)
    }

    /** The upload status of an item with its Retry and Clear local copy buttons; null when nothing to show. */
    fun itemSection(a: MainActivity, mediaId: String, hasLocalVideo: Boolean, refresh: () -> Unit): View? {
        val items = LibraryItems(a.app.media); val u = items.load(mediaId) ?: return null
        val text = ItemStatus.text(u) { Ui.date(it) } ?: return null
        val box = LinearLayout(a).apply { orientation = LinearLayout.VERTICAL; tag = "upload-status" }
        box.addView(Ui.text(a, text, 14f, bold = true))
        if (ItemStatus.clearedNote(u) || (u.clearedLocal)) box.addView(Ui.muted(a, ItemStatus.CLEARED_PLAY_NOTE, 12f))
        val row = LinearLayout(a).apply { orientation = LinearLayout.HORIZONTAL }
        if (ItemStatus.canRetry(u)) row.addView(Ui.button(a, "Retry") { LibraryWorker.enqueue(a, mediaId); refresh() }.apply { tag = "upload-retry" })
        if (ItemStatus.canClearLocal(u, hasLocalVideo)) row.addView(Ui.button(a, "Clear local copy") {
            AlertDialog.Builder(a).setTitle("Clear the local copy?").setMessage("The video stays in Nexis. Subtitles, sync and your place are kept here. This version of Medusa cannot play it from Nexis yet.")
                .setPositiveButton("Clear") { _, _ -> if (items.clearLocal(mediaId)) refresh() }.setNegativeButton("Cancel", null).show()
        }.apply { tag = "clear-local" })
        if (row.childCount > 0) box.addView(row)
        return box
    }
}
