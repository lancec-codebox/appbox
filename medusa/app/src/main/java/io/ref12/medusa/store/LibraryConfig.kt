package io.ref12.medusa.store

import org.json.JSONObject

/** Where loaded R2 keys go; LibrarySettings is the real one (saving turns uploads on). */
interface R2KeySink {
    fun hasR2(): Boolean
    fun saveR2(endpoint: String, id: String, secret: String)
}

class LibraryConfigResult(val ok: Boolean, val message: String)

/** 1.11.1: the R2 keys come from medusa/config/library.json in the Nexis drive. Messages name fields, never values. */
object LibraryConfig {
    const val BLOB = "medusa/config/library.json"
    const val NO_FILE = "No library settings in Nexis"
    const val BAD_FILE = "The settings file in Nexis is empty or not valid"
    const val LOADED = "Loaded: endpoint and keys"

    /** Reads and validates the file; saves only when everything is valid. Never throws. */
    fun load(nexis: NexisApi, sink: R2KeySink, log: (String) -> Unit = {}): LibraryConfigResult {
        val bytes = try { nexis.getBytes(BLOB) } catch (e: Exception) {
            val m = "Could not read the settings from Nexis: " + LibRedact.clean(e.message ?: e.javaClass.simpleName).take(160)
            log(m); return LibraryConfigResult(false, m)
        } ?: return LibraryConfigResult(false, NO_FILE)
        val bad = LibraryConfigResult(false, BAD_FILE)
        if (bytes.isEmpty() || bytes.size > 16 * 1024) return bad
        val o = try { JSONObject(String(bytes, Charsets.UTF_8).trim().removePrefix("\uFEFF")) } catch (e: Exception) { return bad }
        fun str(k: String): String = (o.opt(k) as? String)?.trim() ?: ""
        if (o.optInt("v", -1) != 1) return LibraryConfigResult(false, "The settings in Nexis are version " + o.opt("v") + "; this Medusa reads version 1")
        val ep = str("r2Endpoint"); val id = str("r2AccessKeyId"); val sec = str("r2SecretAccessKey")
        if (!ep.startsWith("https://", ignoreCase = true) || ep.length <= 8) return LibraryConfigResult(false, "r2Endpoint in the Nexis settings must be an https URL")
        if (id.isEmpty()) return LibraryConfigResult(false, "The Nexis settings have no r2AccessKeyId")
        if (sec.isEmpty()) return LibraryConfigResult(false, "The Nexis settings have no r2SecretAccessKey")
        return try { sink.saveR2(ep, id, sec); LibraryConfigResult(true, LOADED) }
        catch (e: Exception) { LibraryConfigResult(false, "Could not save the library settings") }
    }

    /** Once at startup: only when no R2 keys are set and a Nexis SAS exists. Returns null when it did not try. */
    fun autoLoad(sink: R2KeySink, nexis: () -> NexisApi?, log: (String) -> Unit = {}): LibraryConfigResult? {
        if (sink.hasR2()) return null
        val n = try { nexis() } catch (e: Exception) { null } ?: return null
        return load(n, sink, log)
    }
}
