package io.ref12.medusa.store

import io.ref12.medusa.node.Redact
import io.ref12.medusa.node.SasUrl
import io.ref12.medusa.node.urlEnc
import java.io.IOException
import java.util.Base64

/** A failed Nexis (Azure Blob) call. [detail] is the error code and message with every URL query and secret removed. */
class NexisException(val status: Int, val errorCode: String?, val detail: String, message: String) : IOException(Redact.sas(message)) {
    /** Azure turned down the pull itself: a 4xx that names the copy source (the presigned R2 URL could not be read). */
    val refusedPull: Boolean get() = status in 400..499 && status != 408 && status != 429 &&
        (errorCode == "CannotVerifyCopySource" || detail.contains("copy source", true) || detail.contains("x-ms-copy-source", true) || detail.contains("source url", true))
}

/** What the upload needs from the Nexis drive; the tests use a fake. */
interface NexisApi {
    /** Put Block From URL: Azure reads [range] of [sourceUrl] into block [id]. */
    fun pullBlock(blob: String, id: String, sourceUrl: String, start: Long, endInclusive: Long)
    fun putBlock(blob: String, id: String, data: ByteArray, len: Int)
    /** Put Block List with the blocks in order; 201 is the file stored. */
    fun commit(blob: String, ids: List<String>, contentType: String)
    /** Put Blob: a small file in one call. */
    fun putBytes(blob: String, data: ByteArray, contentType: String)
    /** Uncommitted blocks of a blob (id -> size): what a rerun does not repeat. Empty when the blob does not exist yet. */
    fun uncommitted(blob: String): Map<String, Long>
    fun delete(blob: String)
    fun exists(blob: String): Boolean
    /** Get Blob: the whole (small) file, or null when it does not exist (404). */
    fun getBytes(blob: String): ByteArray?
}

class NexisClient(private val sas: SasUrl, private val http: HttpTransport = UrlConnTransport(), private val retryDelayMs: Long = 1000) : NexisApi {
    private fun h(extra: Map<String, String> = emptyMap()): Map<String, String> = LinkedHashMap<String, String>().apply { put("x-ms-version", VERSION); putAll(extra) }

    private fun fail(r: HttpResp, what: String): Nothing {
        val code = r.header("x-ms-error-code") ?: Regex("<Code>([^<]+)</Code>").find(r.text)?.groupValues?.get(1)
        val msg = Regex("<Message>([^<]*)</Message>").find(r.text)?.groupValues?.get(1)?.lineSequence()?.firstOrNull() ?: ""
        val detail = LibRedact.clean((code ?: "") + " " + msg).trim().take(300)
        throw NexisException(r.code, code, detail, "$what failed: HTTP ${r.code}" + (if (code != null) " $code" else ""))
    }

    private fun send(method: String, url: String, headers: Map<String, String>, body: ByteArray?, len: Int = body?.size ?: 0): HttpResp {
        var last: Exception? = null
        for (attempt in 1..3) {
            try {
                val r = http.send(method, url, headers, body, len)
                if (r.code in 500..599 || r.code == 408 || r.code == 429) { last = NexisException(r.code, r.header("x-ms-error-code"), "", "HTTP ${r.code}"); if (attempt < 3 && retryDelayMs > 0) Thread.sleep(retryDelayMs * attempt); if (attempt < 3) continue }
                return r
            } catch (e: R2Exception) { last = NexisException(0, null, "", e.message ?: "network error"); if (attempt < 3 && retryDelayMs > 0) Thread.sleep(retryDelayMs * attempt) }
        }
        throw (last as? NexisException) ?: NexisException(0, null, "", "network error")
    }

    override fun pullBlock(blob: String, id: String, sourceUrl: String, start: Long, endInclusive: Long) {
        val r = send("PUT", sas.blobUrl(blob, "comp=block&blockid=" + urlEnc(id)),
            h(mapOf("x-ms-copy-source" to sourceUrl, "x-ms-source-range" to "bytes=$start-$endInclusive", "Content-Length" to "0")), ByteArray(0))
        if (r.code != 201) fail(r, "Put Block From URL")
    }

    override fun putBlock(blob: String, id: String, data: ByteArray, len: Int) {
        val r = send("PUT", sas.blobUrl(blob, "comp=block&blockid=" + urlEnc(id)), h(mapOf("Content-Type" to "application/octet-stream")), data, len)
        if (r.code != 201) fail(r, "Put Block")
    }

    override fun commit(blob: String, ids: List<String>, contentType: String) {
        val xml = "<?xml version=\"1.0\" encoding=\"utf-8\"?><BlockList>" + ids.joinToString("") { "<Latest>$it</Latest>" } + "</BlockList>"
        val r = send("PUT", sas.blobUrl(blob, "comp=blocklist"), h(mapOf("Content-Type" to "application/xml", "x-ms-blob-content-type" to contentType)), xml.toByteArray(Charsets.UTF_8))
        if (r.code != 201) fail(r, "Put Block List")
    }

    override fun putBytes(blob: String, data: ByteArray, contentType: String) {
        val r = send("PUT", sas.blobUrl(blob), h(mapOf("x-ms-blob-type" to "BlockBlob", "Content-Type" to contentType)), data)
        if (r.code != 201) fail(r, "Put Blob")
    }

    override fun uncommitted(blob: String): Map<String, Long> {
        val r = send("GET", sas.blobUrl(blob, "comp=blocklist&blocklisttype=uncommitted"), h(), null)
        if (r.code == 404) return emptyMap()
        if (r.code != 200) fail(r, "Get Block List")
        val out = LinkedHashMap<String, Long>()
        val part = r.text.substringAfter("<UncommittedBlocks>", "").substringBefore("</UncommittedBlocks>")
        Regex("<Block><Name>([^<]+)</Name><Size>(\\d+)</Size></Block>").findAll(part).forEach { out[it.groupValues[1]] = it.groupValues[2].toLong() }
        return out
    }

    override fun delete(blob: String) {
        val r = send("DELETE", sas.blobUrl(blob), h(), null)
        if (r.code != 202 && r.code != 404) fail(r, "Delete")
    }

    override fun exists(blob: String): Boolean {
        val r = send("HEAD", sas.blobUrl(blob), h(), null)
        return when (r.code) { 200 -> true; 404 -> false; else -> fail(r, "Head") }
    }

    override fun getBytes(blob: String): ByteArray? {
        val r = send("GET", sas.blobUrl(blob), h(), null)
        if (r.code == 404) return null
        if (r.code != 200) fail(r, "Get Blob")
        return r.body
    }

    companion object { const val VERSION = "2021-12-02" }
}
