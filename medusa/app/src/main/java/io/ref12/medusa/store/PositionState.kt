package io.ref12.medusa.store

import org.json.JSONArray
import org.json.JSONObject

/** The play position and the sync anchors of an item: what state.json holds. Sync stays sourced from sync.json; this is the record that goes up. */
class PlayState(val positionSec: Double, val durationSec: Double?, val updatedAt: Long, val anchors: JSONArray) {
    fun toJson(): JSONObject = JSONObject().put("v", 1).put("position", positionSec).put("durationSec", durationSec ?: JSONObject.NULL).put("updatedAt", updatedAt).put("sync", anchors)
    companion object {
        fun parse(text: String): PlayState? = try {
            val o = JSONObject(text)
            PlayState(o.optDouble("position", 0.0), if (o.isNull("durationSec")) null else o.optDouble("durationSec"), o.optLong("updatedAt"), o.optJSONArray("sync") ?: JSONArray())
        } catch (e: Exception) { null }
    }
}

object Position {
    const val SAVE_EVERY_MS = 15_000L
    const val START_GRACE_SEC = 10.0
    const val END_GRACE_SEC = 30.0

    /** Where the player opens: the saved position, unless it is within 10 s of the start or 30 s of the end (or nothing is saved). Null = from the start. */
    fun resumeAt(savedSec: Double?, durationSec: Double?): Double? {
        if (savedSec == null || savedSec.isNaN() || savedSec < START_GRACE_SEC) return null
        if (durationSec != null && durationSec > 0 && savedSec > durationSec - END_GRACE_SEC) return null
        return savedSec
    }
}

/** Decides when a state.json goes to Nexis: at most once per [minMs] while playing, and always once on pause or exit. */
class StateUploadGate(private val minMs: Long = 120_000, private val clock: () -> Long = System::currentTimeMillis) {
    private var last = Long.MIN_VALUE
    @Volatile var pending = false
        private set
    /** While playing: true when a copy should go up now. A position that arrives early is kept as pending. */
    @Synchronized fun playing(): Boolean { val n = clock(); return if (last == Long.MIN_VALUE || n - last >= minMs) { last = n; pending = false; true } else { pending = true; false } }
    /** Pause or exit: always up. */
    @Synchronized fun final(): Boolean { last = clock(); pending = false; return true }
}
