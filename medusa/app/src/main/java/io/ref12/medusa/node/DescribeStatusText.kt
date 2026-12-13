package io.ref12.medusa.node

import org.json.JSONObject
import java.time.Instant
import java.util.Locale

/**
 * 0.13.200 (owner 2026-12-12: "the metrics on describe finishing"): the Describe block of the status page, from the describe nodes' own progress records
 * (index/describe/progress/<node>.json, one small file per node, written by the describe stage at most once a minute: counts per 10-minute bucket, totals, the candidates left).
 * The phone lists that one folder and reads those files; it never lists or reads the drama store. Same arithmetic as IndexNode's DescribeProgress.Summarize.
 */
object DescribeStatusText {
    const val DIR = "index/describe/progress/"
    private const val BUCKET_S = 600L
    const val NO_DATA = "Describe: no data yet (a describe node writes its progress record from 0.13.200)"

    private fun bucketStart(t: Long) = t / BUCKET_S * BUCKET_S
    private fun n(v: Long) = "%,d".format(Locale.US, v)
    private fun parse(s: String?): Long? = try { if (s.isNullOrEmpty()) null else Instant.parse(s).epochSecond } catch (e: Exception) { null }
    private fun fmtDate(t: Long): String { val z = Instant.ofEpochSecond(t).atZone(java.time.ZoneOffset.UTC); return z.month.getDisplayName(java.time.format.TextStyle.SHORT, Locale.US) + " " + z.dayOfMonth + " " + "%02d:%02d".format(z.hour, z.minute) + " UTC" }
    private fun ago(at: Long?, now: Long): String {
        if (at == null) return "?"; val m = (now - at) / 60.0
        return if (m < 1.5) "just now" else if (m < 90) "${m.toInt()}m ago" else if (m < 36 * 60) "${(m / 60).toInt()}h ago" else "${(m / 1440).toInt()}d ago"
    }

    /** kind: 0 written, 1 failed, 2 held, 3 skipped; buckets that STARTED within the span (rounded down to a bucket) count. */
    private fun sum(d: JSONObject, kind: Int, now: Long, spanS: Long): Int {
        val bs = d.optJSONObject("buckets") ?: return 0; val cut = bucketStart(now - spanS); var total = 0L
        for (k in bs.keys()) { val t = parse(k) ?: continue; if (t >= cut) total += bs.optJSONArray(k)?.optLong(kind, 0) ?: 0 }
        return total.toInt()
    }

    fun text(records: List<String>, nowSeconds: Long): String {
        val docs = records.mapNotNull { try { JSONObject(it) } catch (e: Exception) { null } }
        if (docs.isEmpty()) return NO_DATA
        var written = 0L; var w1 = 0; var w24 = 0; var f24 = 0; var h24 = 0; var left: Long? = null; var newest = ""
        for (d in docs) {
            written += d.optLong("written", 0)
            w1 += sum(d, 0, nowSeconds, 3600); w24 += sum(d, 0, nowSeconds, 86400); f24 += sum(d, 1, nowSeconds, 86400); h24 += sum(d, 2, nowSeconds, 86400)
            val at = d.optString("at", ""); if (d.has("left") && !d.isNull("left") && at >= newest) { newest = at; left = d.optLong("left") }
        }
        val rate = if (w1 > 0) w1.toDouble() else null
        val eta = if (left != null && rate != null) Math.round(left!! / rate * 10) / 10.0 else null
        val etaText = when { eta != null -> "${"%.1f".format(Locale.US, eta).removeSuffix(".0")} h (~${fmtDate(nowSeconds + (eta * 3600).toLong())} at ${"%.1f".format(Locale.US, rate).removeSuffix(".0")}/h)"; left == 0L -> "done"; else -> "n/a (nothing finished in the last hour)" }
        val lines = mutableListOf("Describe",
            "  written ${n(written)}   1h ${n(w1.toLong())}   24h ${n(w24.toLong())}   left ${left?.let { n(it) } ?: "?"}   ETA $etaText",
            "  failed 24h ${n(f24.toLong())}   held 24h ${n(h24.toLong())}")
        for (d in docs.sortedBy { it.optString("node") }) {
            val at = parse(d.optString("at")); val active = at != null && nowSeconds - at < 300
            lines += "  node ${d.optString("node", "?")}  v${d.optString("version", "?")}  lanes ${if (d.has("lanes")) d.optInt("lanes").toString() else "?"}  ${if (active) "running" else "idle"}  seen ${ago(at, nowSeconds)}"
        }
        return lines.joinToString("\n")
    }
}
