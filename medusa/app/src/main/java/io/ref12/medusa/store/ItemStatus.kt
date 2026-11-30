package io.ref12.medusa.store

import org.json.JSONObject

enum class Phase { QUEUED, UPLOADING, COPYING, DONE, FAILED }

/** What the item page says about the item's upload, and what the queue needs to know about it. */
class ItemUpload(val phase: Phase, val pct: Int = 0, val route: Route? = null, val doneAt: Long = 0, val error: String? = null, val clearedLocal: Boolean = false) {
    fun toJson(): JSONObject = JSONObject().put("phase", phase.name).put("pct", pct).put("route", route?.wire ?: JSONObject.NULL).put("doneAt", doneAt).put("error", error ?: JSONObject.NULL).put("cleared", clearedLocal)
    companion object {
        fun parse(o: JSONObject) = ItemUpload(Phase.values().firstOrNull { it.name == o.optString("phase") } ?: Phase.QUEUED, o.optInt("pct"), Route.values().firstOrNull { it.wire == o.optString("route") },
            o.optLong("doneAt"), o.optString("error", "").ifEmpty { null }, o.optBoolean("cleared"))
    }
}

object ItemStatus {
    /** The one status line: "Uploading 34%", "Copying to Nexis", "In Nexis" with the time, a failure; plus which path was used. */
    fun text(u: ItemUpload?, fmtTime: (Long) -> String): String? = when (u?.phase) {
        null -> null
        Phase.QUEUED -> "Waiting to upload"
        Phase.UPLOADING -> "Uploading " + u.pct + "%" + routeNote(u)
        Phase.COPYING -> "Copying to Nexis" + routeNote(u)
        Phase.DONE -> (if (u.clearedLocal) "In Nexis, cleared from this phone" else "In Nexis") + " \u00b7 " + fmtTime(u.doneAt) + routeNote(u)
        Phase.FAILED -> "Upload failed: " + (u.error ?: "unknown error")
    }
    private fun routeNote(u: ItemUpload) = u.route?.let { " (" + it.label + ")" } ?: ""

    fun canClearLocal(u: ItemUpload?, hasLocalVideo: Boolean) = u?.phase == Phase.DONE && hasLocalVideo
    fun canRetry(u: ItemUpload?) = u?.phase == Phase.FAILED
    fun clearedNote(u: ItemUpload?) = u?.phase == Phase.DONE && u.clearedLocal
    const val CLEARED_PLAY_NOTE = "The video is in Nexis only. Playing from Nexis is not in this version of Medusa yet."
}
