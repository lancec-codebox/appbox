package io.ref12.medusa.store

import android.content.Context
import android.security.keystore.KeyGenParameterSpec
import android.security.keystore.KeyProperties
import android.util.Base64
import org.json.JSONArray
import org.json.JSONObject
import java.security.KeyStore
import javax.crypto.Cipher
import javax.crypto.KeyGenerator
import javax.crypto.SecretKey
import javax.crypto.spec.GCMParameterSpec

class R2Keys(val endpoint: String, val accessKeyId: String, val secretAccessKey: String) {
    val creds get() = R2Creds(accessKeyId, secretAccessKey)
    override fun toString() = "R2Keys(REDACTED)"
}

/** Settings > Library storage. The R2 endpoint and keys are kept encrypted with an Android Keystore AES-GCM key (like the SAS) and never logged. */
class LibrarySettings(ctx: Context) : R2KeySink {
    private val prefs = ctx.applicationContext.getSharedPreferences("library_storage", Context.MODE_PRIVATE)

    private fun key(): SecretKey {
        val ks = KeyStore.getInstance("AndroidKeyStore").apply { load(null) }
        (ks.getKey(ALIAS, null) as? SecretKey)?.let { return it }
        val g = KeyGenerator.getInstance(KeyProperties.KEY_ALGORITHM_AES, "AndroidKeyStore")
        g.init(KeyGenParameterSpec.Builder(ALIAS, KeyProperties.PURPOSE_ENCRYPT or KeyProperties.PURPOSE_DECRYPT)
            .setBlockModes(KeyProperties.BLOCK_MODE_GCM).setEncryptionPaddings(KeyProperties.ENCRYPTION_PADDING_NONE).setKeySize(256).build())
        return g.generateKey()
    }

    override fun saveR2(endpoint: String, id: String, secret: String) {
        val c = Cipher.getInstance("AES/GCM/NoPadding"); c.init(Cipher.ENCRYPT_MODE, key())
        val ct = c.doFinal(JSONObject().put("e", endpoint.trim()).put("i", id.trim()).put("s", secret.trim()).toString().toByteArray(Charsets.UTF_8))
        prefs.edit().putString("r2", Base64.encodeToString(c.iv, Base64.NO_WRAP) + ":" + Base64.encodeToString(ct, Base64.NO_WRAP)).apply()
        if (!prefs.contains("uploadLibrary")) uploadLibrary = true
    }

    fun r2(): R2Keys? = try {
        val s = prefs.getString("r2", null) ?: return null
        val (iv, ct) = s.split(':').let { Base64.decode(it[0], Base64.NO_WRAP) to Base64.decode(it[1], Base64.NO_WRAP) }
        val c = Cipher.getInstance("AES/GCM/NoPadding"); c.init(Cipher.DECRYPT_MODE, key(), GCMParameterSpec(128, iv))
        val o = JSONObject(String(c.doFinal(ct), Charsets.UTF_8))
        R2Keys(o.getString("e"), o.getString("i"), o.getString("s")).takeIf { it.endpoint.isNotEmpty() && it.accessKeyId.isNotEmpty() && it.secretAccessKey.isNotEmpty() }
    } catch (e: Exception) { null }

    override fun hasR2() = prefs.contains("r2")
    fun clearR2() { prefs.edit().remove("r2").apply() }
    fun r2Client(): R2Client? = r2()?.let { R2Client(it.endpoint, it.creds) }

    /** "Upload my library": on once keys are set. */
    var uploadLibrary: Boolean get() = prefs.getBoolean("uploadLibrary", false); set(v) { prefs.edit().putBoolean("uploadLibrary", v).apply() }
    /** "Use mobile data for uploads": off. */
    var mobile: Boolean get() = prefs.getBoolean("mobile", false); set(v) { prefs.edit().putBoolean("mobile", v).apply() }

    /** Items waiting to go up (media ids), kept so a killed process loses nothing. */
    @Synchronized fun queue(): List<String> = try { JSONArray(prefs.getString("queue", "[]")).let { a -> (0 until a.length()).map { a.getString(it) } } } catch (e: Exception) { emptyList() }
    @Synchronized fun enqueue(id: String) { val q = queue(); if (id !in q) prefs.edit().putString("queue", JSONArray(q + id).toString()).apply() }
    @Synchronized fun dequeue(id: String) { prefs.edit().putString("queue", JSONArray(queue().filter { it != id }).toString()).apply() }

    private companion object { const val ALIAS = "medusa_library_r2" }
}
