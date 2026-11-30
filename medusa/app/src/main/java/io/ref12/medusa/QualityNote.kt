package io.ref12.medusa

/**
 * 1.10.1 (owner 2026-11-30: a "720p" download was 360p and nothing said so): what the job says when the file it got is a whole quality step
 * below the one asked for. Measured on the short side (a vertical 720x1280 video is 720p). A file between the asked quality and the next lower
 * one (a 1920x800 film asked as 1080p) says nothing.
 */
object QualityNote {
    fun of(asked: Quality, width: Int?, height: Int?): String? {
        if (width == null || height == null || width <= 0 || height <= 0) return null
        val short = minOf(width, height)
        val lower = Quality.entries.map { it.height }.filter { it < asked.height }.maxOrNull() ?: return null
        return if (short <= lower) "Downloaded ${short}p: YouTube offered nothing closer to ${asked.wire} for this video." else null
    }

    /** "720p" for the item page, from the stored size; null when unknown. */
    fun label(width: Int?, height: Int?): String? = if (width != null && height != null && width > 0 && height > 0) "${minOf(width, height)}p" else null
}
