package io.ref12.medusa.store

import io.ref12.medusa.node.Redact
import java.io.IOException
import java.net.HttpURLConnection
import java.net.URI
import java.net.URL
import java.text.SimpleDateFormat
import java.util.Date
import java.util.Locale
import java.util.TimeZone

/** A failed R2 call. The text holds the status and the S3 error code only: never a key, a signature or a URL. */
class R2Exception(val status: Int, val code: String?, message: String) : IOException(Redact.sas(message))

class HttpResp(val code: Int, val headers: Map<String, String>, val body: ByteArray) {
    fun header(n: String) = headers[n.lowercase()]
    val text get() = String(body, Charsets.UTF_8)
}

/** The one place the bytes leave the process, so the tests can stand in for the network. */
interface HttpTransport {
    fun send(method: String, url: String, headers: Map<String, String>, body: ByteArray?, len: Int = body?.size ?: 0): HttpResp
}

class UrlConnTransport(private val readTimeoutMs: Int = 120_000) : HttpTransport {
    override fun send(method: String, url: String, headers: Map<String, String>, body: ByteArray?, len: Int): HttpResp {
        val c = URL(url).openConnection() as HttpURLConnection
        try {
            c.requestMethod = method; c.connectTimeout = 20_000; c.readTimeout = readTimeoutMs
            headers.forEach { (k, v) -> c.setRequestProperty(k, v) }
            if (body != null) { c.doOutput = true; c.setFixedLengthStreamingMode(len); c.outputStream.use { it.write(body, 0, len) } }
            val code = c.responseCode
            val bytes = (if (code >= 400) c.errorStream else c.inputStream)?.use { it.readBytes() } ?: ByteArray(0)
            val h = HashMap<String, String>()
            for ((k, v) in c.headerFields) if (k != null && v.isNotEmpty()) h[k.lowercase()] = v[0]
            return HttpResp(code, h, bytes)
        } catch (e: IOException) { throw R2Exception(0, null, "network error: " + e.javaClass.simpleName)
        } finally { c.disconnect() }
    }
}

/** What the upload needs from R2 (the S3 API); the tests use a fake. */
interface R2Api {
    fun putObject(key: String, data: ByteArray, contentType: String = "application/octet-stream")
    fun createMultipart(key: String): String
    /** Returns the part's ETag. */
    fun uploadPart(key: String, uploadId: String, number: Int, data: ByteArray): String
    fun completeMultipart(key: String, uploadId: String, parts: List<Pair<Int, String>>)
    fun presignGet(key: String, expiresSec: Int): String
}

/** R2's S3 API, path style: <endpoint>/<bucket>/<key>, SigV4, region auto. */
class R2Client(endpoint: String, private val creds: R2Creds, private val transport: HttpTransport = UrlConnTransport(),
               private val bucket: String = BUCKET, private val clock: () -> Long = System::currentTimeMillis) : R2Api {
    private val base = endpoint.trim().trimEnd('/')
    private val host: String = URI(base).let { u -> if (u.port > 0) u.host + ":" + u.port else u.host }

    private fun amzDate(): String = SimpleDateFormat("yyyyMMdd'T'HHmmss'Z'", Locale.US).apply { timeZone = TimeZone.getTimeZone("UTC") }.format(Date(clock()))
    private fun path(key: String) = "/" + bucket + "/" + key

    private fun call(method: String, key: String, query: Map<String, String>, headers: Map<String, String>, body: ByteArray?, what: String): HttpResp {
        val signed = SigV4.signHeaders(method, host, path(key), query, headers, SigV4.UNSIGNED, creds, amzDate())
        val url = base + SigV4.encode(path(key), true) + (if (query.isEmpty()) "" else "?" + SigV4.canonicalQuery(query))
        return transport.send(method, url, signed, body)
    }

    private fun fail(r: HttpResp, what: String): Nothing {
        val code = Regex("<Code>([^<]+)</Code>").find(r.text)?.groupValues?.get(1)
        throw R2Exception(r.code, code, "$what failed: HTTP ${r.code}" + (if (code != null) " $code" else ""))
    }

    override fun putObject(key: String, data: ByteArray, contentType: String) {
        val r = call("PUT", key, emptyMap(), mapOf("Content-Type" to contentType), data, "Put")
        if (r.code != 200) fail(r, "R2 put")
    }

    override fun createMultipart(key: String): String {
        val r = call("POST", key, mapOf("uploads" to ""), emptyMap(), ByteArray(0), "Create")
        if (r.code != 200) fail(r, "R2 create multipart")
        return Regex("<UploadId>([^<]+)</UploadId>").find(r.text)?.groupValues?.get(1) ?: throw R2Exception(r.code, null, "R2 create multipart failed: no UploadId")
    }

    override fun uploadPart(key: String, uploadId: String, number: Int, data: ByteArray): String {
        val r = call("PUT", key, mapOf("partNumber" to number.toString(), "uploadId" to uploadId), emptyMap(), data, "Part")
        if (r.code != 200) fail(r, "R2 part $number")
        return r.header("etag") ?: throw R2Exception(r.code, null, "R2 part $number failed: no ETag")
    }

    override fun completeMultipart(key: String, uploadId: String, parts: List<Pair<Int, String>>) {
        val xml = "<CompleteMultipartUpload>" + parts.sortedBy { it.first }.joinToString("") { "<Part><PartNumber>${it.first}</PartNumber><ETag>${it.second}</ETag></Part>" } + "</CompleteMultipartUpload>"
        val r = call("POST", key, mapOf("uploadId" to uploadId), mapOf("Content-Type" to "application/xml"), xml.toByteArray(Charsets.UTF_8), "Complete")
        // S3 may answer 200 with an error document
        if (r.code != 200 || r.text.contains("<Error>")) fail(r, "R2 complete multipart")
    }

    override fun presignGet(key: String, expiresSec: Int): String {
        val q = SigV4.presignQuery("GET", host, path(key), emptyMap(), creds, amzDate(), expiresSec)
        return base + SigV4.encode(path(key), true) + "?" + q
    }

    companion object { const val BUCKET = "medusa-cache" }
}
