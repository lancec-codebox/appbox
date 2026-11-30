package io.ref12.medusa.store

import org.junit.Assert.*
import org.junit.Test

class LibraryConfigTest {
    private class Sink(var keys: Triple<String, String, String>? = null) : R2KeySink {
        var uploads = false; var saves = 0
        override fun hasR2() = keys != null
        override fun saveR2(endpoint: String, id: String, secret: String) { keys = Triple(endpoint, id, secret); uploads = true; saves++ }
    }
    private class Nx(val body: ByteArray?, val fail: Boolean = false) : NexisApi {
        var reads = 0; var asked: String? = null
        override fun pullBlock(blob: String, id: String, sourceUrl: String, start: Long, endInclusive: Long) {}
        override fun putBlock(blob: String, id: String, data: ByteArray, len: Int) {}
        override fun commit(blob: String, ids: List<String>, contentType: String) {}
        override fun putBytes(blob: String, data: ByteArray, contentType: String) {}
        override fun uncommitted(blob: String): Map<String, Long> = emptyMap()
        override fun delete(blob: String) {}
        override fun exists(blob: String) = false
        override fun getBytes(blob: String): ByteArray? { reads++; asked = blob; if (fail) throw NexisException(500, null, "", "boom?sig=SECRETSIG"); return body }
    }
    private val ID = "AKIDKEYTEXT1234"; private val SEC = "TOPSECRETKEYTEXT5678"
    private fun json(ep: String = "https://acct.r2.cloudflarestorage.com", id: String = ID, sec: String = SEC, v: Int = 1) =
        """{"v":$v,"bucket":"medusa-cache","r2Endpoint":"$ep","r2AccessKeyId":"$id","r2SecretAccessKey":"$sec"}""".toByteArray()
    private fun noLeak(vararg s: String) { s.forEach { assertFalse(it, it.contains(ID) || it.contains(SEC) || it.contains("SECRETSIG")) } }

    @Test fun validFileSavesKeysAndTurnsUploadsOn() {
        val s = Sink(); val n = Nx(json()); val logs = ArrayList<String>()
        val r = LibraryConfig.load(n, s) { logs.add(it) }
        assertTrue(r.ok); assertEquals("Loaded: endpoint and keys", r.message)
        assertEquals(Triple("https://acct.r2.cloudflarestorage.com", ID, SEC), s.keys); assertTrue(s.uploads)
        assertEquals("medusa/config/library.json", n.asked); noLeak(r.message, *logs.toTypedArray())
    }

    private fun bad(body: ByteArray?, msg: String) {
        val s = Sink(Triple("e", "i", "s")); val logs = ArrayList<String>()
        val r = LibraryConfig.load(Nx(body), s) { logs.add(it) }
        assertFalse(r.ok); assertEquals(msg, r.message); assertEquals(Triple("e", "i", "s"), s.keys); assertEquals(0, s.saves); noLeak(r.message, *logs.toTypedArray())
    }
    @Test fun missingFile() = bad(null, "No library settings in Nexis")
    @Test fun emptyBody() = bad(ByteArray(0), "The settings file in Nexis is empty or not valid")
    @Test fun badJson() = bad("{nope".toByteArray(), "The settings file in Nexis is empty or not valid")
    @Test fun httpEndpoint() = bad(json(ep = "http://acct.r2.example.com"), "r2Endpoint in the Nexis settings must be an https URL")
    @Test fun missingId() = bad(json(id = ""), "The Nexis settings have no r2AccessKeyId")
    @Test fun missingSecret() = bad(json(sec = ""), "The Nexis settings have no r2SecretAccessKey")
    @Test fun wrongVersion() = bad(json(v = 2), "The settings in Nexis are version 2; this Medusa reads version 1")

    @Test fun networkErrorIsAMessageWithoutSecrets() {
        val s = Sink(); val logs = ArrayList<String>()
        val r = LibraryConfig.load(Nx(null, fail = true), s) { logs.add(it) }
        assertFalse(r.ok); assertNull(s.keys); noLeak(r.message, *logs.toTypedArray()); assertTrue(logs.isNotEmpty())
    }

    @Test fun startupLoadsOnlyWithoutKeys() {
        val empty = Sink(); val n1 = Nx(json())
        assertTrue(LibraryConfig.autoLoad(empty, { n1 })!!.ok); assertEquals(1, n1.reads)
        val has = Sink(Triple("e", "i", "s")); val n2 = Nx(json())
        assertNull(LibraryConfig.autoLoad(has, { n2 })); assertEquals(0, n2.reads); assertEquals(Triple("e", "i", "s"), has.keys)
        val noSas = Sink(); assertNull(LibraryConfig.autoLoad(noSas, { null })); assertNull(noSas.keys)
    }

    @Test fun buttonReplacesKeysAlreadySet() {
        val s = Sink(Triple("https://old.example.com", "oldid", "oldsecret"))
        assertTrue(LibraryConfig.load(Nx(json()), s).ok)
        assertEquals(Triple("https://acct.r2.cloudflarestorage.com", ID, SEC), s.keys)
    }
}
