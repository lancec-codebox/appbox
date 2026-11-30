package io.ref12.medusa.store

import java.security.MessageDigest
import javax.crypto.Mac
import javax.crypto.spec.SecretKeySpec

/** AWS Signature Version 4 for the S3 API (R2 speaks it, region "auto"). Pure functions: the time is passed in, nothing is logged. */
class R2Creds(val accessKeyId: String, val secretAccessKey: String, val region: String = "auto") {
    /** Never prints a key. */
    override fun toString() = "R2Creds(REDACTED)"
}

object SigV4 {
    const val UNSIGNED = "UNSIGNED-PAYLOAD"
    const val EMPTY_SHA256 = "e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855"

    fun hex(b: ByteArray) = b.joinToString("") { "%02x".format(it) }
    fun sha256Hex(b: ByteArray): String = hex(MessageDigest.getInstance("SHA-256").digest(b))
    private fun hmac(key: ByteArray, data: String): ByteArray = Mac.getInstance("HmacSHA256").run { init(SecretKeySpec(key, "HmacSHA256")); doFinal(data.toByteArray(Charsets.UTF_8)) }

    /** RFC 3986 encoding as SigV4 wants it: only A-Z a-z 0-9 - _ . ~ stay; '/' stays when [keepSlash]. */
    fun encode(s: String, keepSlash: Boolean = false): String {
        val sb = StringBuilder()
        for (byte in s.toByteArray(Charsets.UTF_8)) {
            val c = byte.toInt() and 0xff
            val ch = c.toChar()
            if (ch in 'A'..'Z' || ch in 'a'..'z' || ch in '0'..'9' || ch == '-' || ch == '_' || ch == '.' || ch == '~' || (keepSlash && ch == '/')) sb.append(ch)
            else sb.append('%').append("%02X".format(c))
        }
        return sb.toString()
    }

    fun canonicalQuery(q: Map<String, String>): String =
        q.entries.map { encode(it.key) to encode(it.value) }.sortedWith(compareBy({ it.first }, { it.second })).joinToString("&") { it.first + "=" + it.second }

    private fun signingKey(c: R2Creds, day: String): ByteArray {
        val k1 = hmac(("AWS4" + c.secretAccessKey).toByteArray(Charsets.UTF_8), day)
        val k2 = hmac(k1, c.region); val k3 = hmac(k2, "s3")
        return hmac(k3, "aws4_request")
    }

    private fun stringToSign(amzDate: String, scope: String, canonical: String) = "AWS4-HMAC-SHA256\n$amzDate\n$scope\n" + sha256Hex(canonical.toByteArray(Charsets.UTF_8))

    /** The query string (without '?') of a presigned URL: X-Amz-* fields and the signature. [path] is already the URI path ("/bucket/key", not yet encoded). */
    fun presignQuery(method: String, host: String, path: String, extra: Map<String, String>, c: R2Creds, amzDate: String, expiresSec: Int): String {
        val day = amzDate.substring(0, 8)
        val scope = "$day/${c.region}/s3/aws4_request"
        val q = LinkedHashMap<String, String>(extra)
        q["X-Amz-Algorithm"] = "AWS4-HMAC-SHA256"
        q["X-Amz-Credential"] = c.accessKeyId + "/" + scope
        q["X-Amz-Date"] = amzDate
        q["X-Amz-Expires"] = expiresSec.toString()
        q["X-Amz-SignedHeaders"] = "host"
        val canonical = method + "\n" + encode(path, true) + "\n" + canonicalQuery(q) + "\nhost:$host\n\nhost\n" + UNSIGNED
        val sig = hex(hmac(signingKey(c, day), stringToSign(amzDate, scope, canonical)))
        return canonicalQuery(q) + "&X-Amz-Signature=" + sig
    }

    /** Headers for a signed request: the given ones plus x-amz-date, x-amz-content-sha256 and Authorization. [host] is signed as "host". */
    fun signHeaders(method: String, host: String, path: String, query: Map<String, String>, headers: Map<String, String>, payloadHash: String, c: R2Creds, amzDate: String): Map<String, String> {
        val day = amzDate.substring(0, 8)
        val scope = "$day/${c.region}/s3/aws4_request"
        val all = java.util.TreeMap<String, String>()
        headers.forEach { (k, v) -> all[k.lowercase()] = v.trim().replace(Regex("\\s+"), " ") }
        all["host"] = host; all["x-amz-date"] = amzDate; all["x-amz-content-sha256"] = payloadHash
        val signed = all.keys.joinToString(";")
        val canonical = method + "\n" + encode(path, true) + "\n" + canonicalQuery(query) + "\n" + all.entries.joinToString("") { it.key + ":" + it.value + "\n" } + "\n" + signed + "\n" + payloadHash
        val sig = hex(hmac(signingKey(c, day), stringToSign(amzDate, scope, canonical)))
        val out = LinkedHashMap<String, String>(headers)
        out["x-amz-date"] = amzDate; out["x-amz-content-sha256"] = payloadHash
        out["Authorization"] = "AWS4-HMAC-SHA256 Credential=" + c.accessKeyId + "/" + scope + ",SignedHeaders=" + signed + ",Signature=" + sig
        return out
    }
}
