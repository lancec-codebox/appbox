package io.ref12.medusa.store

import org.junit.Assert.*
import org.junit.Test

class SigV4Test {
    private val c = R2Creds("AKIAIOSFODNN7EXAMPLE", "wJalrXUtnFEMI/K7MDENG/bPxRfiCYEXAMPLEKEY", "us-east-1")

    @Test fun awsPresignedGetExample() {
        val q = SigV4.presignQuery("GET", "examplebucket.s3.amazonaws.com", "/test.txt", emptyMap(), c, "20130524T000000Z", 86400)
        assertTrue(q, q.endsWith("X-Amz-Signature=aeeed9bbccd4d02ee5c0109b86d86835f995330da4c265957d157751f604d404"))
        assertTrue(q.contains("X-Amz-Credential=AKIAIOSFODNN7EXAMPLE%2F20130524%2Fus-east-1%2Fs3%2Faws4_request"))
    }

    @Test fun awsHeaderSignedGetWithRangeExample() {
        val h = SigV4.signHeaders("GET", "examplebucket.s3.amazonaws.com", "/test.txt", emptyMap(), mapOf("Range" to "bytes=0-9"), SigV4.EMPTY_SHA256, c, "20130524T000000Z")
        val a = h["Authorization"]!!
        assertTrue(a, a.contains("SignedHeaders=host;range;x-amz-content-sha256;x-amz-date"))
        assertTrue(a, a.endsWith("Signature=f0e8bdb87c964420e857bd35b5d6ed310bd44f0170aba48dd91039c6036bdb41"))
    }

    @Test fun awsHeaderSignedPutExample() {
        val h = SigV4.signHeaders("PUT", "examplebucket.s3.amazonaws.com", "/test\$file.text", emptyMap(),
            mapOf("Date" to "Fri, 24 May 2013 00:00:00 GMT", "x-amz-storage-class" to "REDUCED_REDUNDANCY"),
            "44ce7dd67c959e0d3524ffac1771dfbba87d2b6b4b4e99e42034a8b803f8b072", c, "20130524T000000Z")
        assertTrue(h["Authorization"]!!, h["Authorization"]!!.endsWith("Signature=98ad721746da40c64f1a55b78f14c238d841ea1380cd77a1b5971af0ece108bd"))
    }

    @Test fun encodingKeepsSlashOnlyInPaths() {
        assertEquals("a%20b/c~d", SigV4.encode("a b/c~d", true))
        assertEquals("a%2Fb", SigV4.encode("a/b"))
    }

    @Test fun credsNeverPrint() {
        assertFalse(R2Creds("AKIDSECRET", "SECRETKEY").toString().contains("SECRET"))
    }
}
