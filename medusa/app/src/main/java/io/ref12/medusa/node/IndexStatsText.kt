package io.ref12.medusa.node

import org.json.JSONObject

/** 0.13.177 (owner 2026-12-09): the index counts on the status page, from index/stats.json (written by the index jobs when they publish; one blob read, nothing listed). */
object IndexStatsText {
    const val PATH = "index/stats.json"

    private fun n(o: JSONObject?, k: String): String = if (o != null && o.has(k) && !o.isNull(k)) "%,d".format(o.optLong(k)) else "?"
    private fun at(o: JSONObject?): String = o?.optString("builtAt")?.takeIf { it.isNotEmpty() && it != "null" }?.replace('T', ' ')?.removeSuffix("Z")?.let { "$it UTC" } ?: "?"

    fun text(json: String): String {
        val o = JSONObject(json)
        val s = o.optJSONObject("search"); val a = o.optJSONObject("actors"); val f = o.optJSONObject("fresh"); val d = o.optJSONObject("described"); val dup = o.optJSONObject("dupAt")
        val lines = mutableListOf<String>()
        if (s != null) lines += "Search index v${s.optInt("version")}: ${n(s, "uploads")} uploads, built ${at(s)}"
        if (a != null) lines += "Actors index v${a.optInt("version")}: ${n(a, "uploads")} uploads, ${n(a, "actors")} actors, built ${at(a)}"
        if (f != null) lines += "Processed, not in the search index yet: ${n(f, "uploads")}"
        if (d != null) lines += "Described: ${n(d, "uploads")} uploads"
        if (dup != null) lines += "Duplicates caught at sample ${n(dup, "sample")}, preprocess ${n(dup, "preprocess")}, group ${n(dup, "group")}"
        lines += "As of " + (o.optString("at").replace('T', ' ').removeSuffix("Z").ifEmpty { "?" }) + " UTC (the last index publish)"
        return lines.joinToString("\n")
    }
}
