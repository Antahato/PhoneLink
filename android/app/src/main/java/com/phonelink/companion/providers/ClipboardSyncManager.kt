package com.phonelink.companion.providers

import android.content.ClipData
import android.content.ClipboardManager
import android.content.Context
import android.os.Handler
import android.os.Looper
import com.phonelink.companion.crypto.WireCrypto

class ClipboardSyncManager(private val context: Context) {
    private val mainHandler = Handler(Looper.getMainLooper())
    @Volatile
    private var lastSha256: String = ""
    private var clipListener: ClipboardManager.OnPrimaryClipChangedListener? = null

    fun startForegroundListener(onCopied: (text: String, sha256: String) -> Unit) {
        mainHandler.post {
            try {
                val cm = context.getSystemService(Context.CLIPBOARD_SERVICE) as ClipboardManager
                stopForegroundListener()
                val l = ClipboardManager.OnPrimaryClipChangedListener {
                    val pair = readCurrentTextIfChanged() ?: return@OnPrimaryClipChangedListener
                    onCopied(pair.first, pair.second)
                }
                clipListener = l
                cm.addPrimaryClipChangedListener(l)
            } catch (_: Exception) {
            }
        }
    }

    fun stopForegroundListener() {
        val l = clipListener ?: return
        clipListener = null
        try {
            val cm = context.getSystemService(Context.CLIPBOARD_SERVICE) as ClipboardManager
            cm.removePrimaryClipChangedListener(l)
        } catch (_: Exception) {
        }
    }

    fun readCurrentTextIfChanged(): Pair<String, String>? {
        return try {
            val cm = context.getSystemService(Context.CLIPBOARD_SERVICE) as ClipboardManager
            val clip = cm.primaryClip ?: return null
            if (clip.itemCount <= 0) return null
            val text = clip.getItemAt(0).coerceToText(context)?.toString() ?: return null
            if (text.isEmpty()) return null
            val sha = WireCrypto.sha256Hex(text.toByteArray(Charsets.UTF_8))
            if (sha.equals(lastSha256, ignoreCase = true)) return null
            lastSha256 = sha
            text to sha
        } catch (_: Exception) {
            null
        }
    }

    fun applyRemoteText(text: String, sha256: String?) {
        if (text.isEmpty()) return
        lastSha256 = sha256?.ifBlank { null } ?: WireCrypto.sha256Hex(text.toByteArray(Charsets.UTF_8))
        mainHandler.post {
            try {
                val cm = context.getSystemService(Context.CLIPBOARD_SERVICE) as ClipboardManager
                cm.setPrimaryClip(ClipData.newPlainText("PhoneLink", text))
            } catch (_: Exception) {
            }
        }
    }

    fun readCurrentText(): Pair<String, String>? {
        return try {
            val cm = context.getSystemService(Context.CLIPBOARD_SERVICE) as ClipboardManager
            val clip = cm.primaryClip ?: return null
            if (clip.itemCount <= 0) return null
            val text = clip.getItemAt(0).coerceToText(context)?.toString() ?: return null
            if (text.isEmpty()) return null
            val sha = WireCrypto.sha256Hex(text.toByteArray(Charsets.UTF_8))
            lastSha256 = sha
            text to sha
        } catch (_: Exception) {
            null
        }
    }

    fun isEcho(sha256: String): Boolean = sha256.equals(lastSha256, ignoreCase = true)
}
