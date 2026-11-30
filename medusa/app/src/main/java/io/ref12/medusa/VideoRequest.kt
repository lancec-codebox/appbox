package io.ref12.medusa

import com.yausername.youtubedl_android.YoutubeDLRequest

/** One yt-dlp option: a flag, or a flag with a value. */
class Opt(val key: String, val value: String? = null) {
    override fun toString() = if (value == null) key else "$key $value"
}

/**
 * The video request of Medusa's own download (YtDlpFetcher.fetchVideo), shared with the index node so that both ask YouTube for the video in exactly the same way.
 * Pure: no Android classes, so the unit tests can compare the two.
 */
object VideoRequest {
    /** The heights the library offers (Quality), ascending. */
    val HEIGHTS: List<Int> = Quality.entries.map { it.height }.sorted()

    /**
     * 1.10.1: any video plus any audio, else one file with both. No height or container filter: up to 1.10.0 the selector was
     * `bv*[height<=H][ext=mp4]+ba[ext=m4a]/b[height<=H][ext=mp4]/b[height<=H]`, which quietly fell to YouTube's 360p single file when no MP4
     * video at the height was offered, and filtered on height, so a vertical 720x1280 video never matched 720p (owner 2026-11-30: a 2-hour
     * "720p" download was 225 MB). The height now goes in [sort]. The result is merged into MP4 either way.
     */
    const val SELECTOR = "bv*+ba/b"
    fun selector(@Suppress("UNUSED_PARAMETER") height: Int) = SELECTOR

    /**
     * Resolution first: the largest no larger than [height] on the SHORT side (yt-dlp's `res`, so vertical videos count right), the smallest
     * when nothing is that small; then H.264 and AAC among equal resolutions (they play on every Android phone), without excluding VP9 or AV1.
     */
    fun sort(height: Int) = "res:$height,vcodec:h264,acodec:aac"

    /** The next height the library offers above [height], or null when [height] is already the highest. */
    fun nextHeightAbove(height: Int): Int? = HEIGHTS.firstOrNull { it > height }

    /** The video options; [out] is the yt-dlp output template, [resume] the options that continue an unfinished file. */
    fun options(out: String, height: Int, resume: List<String> = emptyList()): List<Opt> {
        val l = ArrayList<Opt>()
        for (o in resume) l.add(Opt(o))
        l.add(Opt("--no-playlist")); l.add(Opt("--no-warnings"))
        l.add(Opt("-S", sort(height)))
        l.add(Opt("-f", SELECTOR))
        l.add(Opt("--merge-output-format", "mp4"))
        l.add(Opt("-o", out))
        return l
    }

    fun apply(req: YoutubeDLRequest, opts: List<Opt>): YoutubeDLRequest {
        for (o in opts) if (o.value == null) req.addOption(o.key) else req.addOption(o.key, o.value)
        return req
    }
}
