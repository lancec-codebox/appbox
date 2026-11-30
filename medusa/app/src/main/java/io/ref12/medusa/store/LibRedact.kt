package io.ref12.medusa.store

import io.ref12.medusa.node.Redact

/** Cleans text that may carry a presigned R2 URL (query: X-Amz-Signature, X-Amz-Credential) or a SAS before it is logged, shown or kept as an error. */
object LibRedact {
    private val URLQ = Regex("(https?://[^\\s\"'<>)?]+)\\?[^\\s\"'<>)]*")
    fun clean(s: String?): String = if (s == null) "" else Redact.sas(URLQ.replace(s) { it.groupValues[1] + "?REDACTED" })
}
