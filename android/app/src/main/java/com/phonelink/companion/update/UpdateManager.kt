package com.phonelink.companion.update

import android.content.Context
import android.content.Intent
import android.net.Uri
import android.provider.Settings
import androidx.core.content.FileProvider
import org.json.JSONObject
import java.io.File
import java.io.FileOutputStream
import java.net.HttpURLConnection
import java.net.URL

data class UpdateInfo(
    val currentVersion: String,
    val latestVersion: String,
    val releaseNotes: String,
    val assetName: String,
    val downloadUrl: String,
    val assetSizeBytes: Long
)

data class UpdateCheckResult(
    val success: Boolean,
    val updateAvailable: Boolean,
    val update: UpdateInfo?,
    val message: String
)

object UpdateManager {
    const val CURRENT_VERSION = "1.1.0"

    fun isNewerVersion(remoteTag: String, localVersion: String = CURRENT_VERSION): Boolean {
        val r = parseSemVer(remoteTag) ?: return false
        val l = parseSemVer(localVersion) ?: return false
        if (r[0] != l[0]) return r[0] > l[0]
        if (r[1] != l[1]) return r[1] > l[1]
        return r[2] > l[2]
    }

    private fun parseSemVer(raw: String): IntArray? {
        val s = raw.trim().removePrefix("v").removePrefix("V").substringBefore('-').substringBefore('+')
        val p = s.split('.')
        if (p.size !in 2..3) return null
        val maj = p[0].toIntOrNull() ?: return null
        val min = p[1].toIntOrNull() ?: return null
        val pat = if (p.size == 3) (p[2].toIntOrNull() ?: return null) else 0
        return intArrayOf(maj, min, pat)
    }

    fun checkForUpdate(repo: String): UpdateCheckResult {
        val trimmed = repo.trim()
        if (!trimmed.contains('/')) return UpdateCheckResult(false, false, null, "Укажите репозиторий owner/repo")
        var conn: HttpURLConnection? = null
        return try {
            conn = (URL("https://api.github.com/repos/$trimmed/releases/latest").openConnection() as HttpURLConnection).apply {
                connectTimeout = 10000
                readTimeout = 15000
                setRequestProperty("User-Agent", "PhoneLink-Android/$CURRENT_VERSION")
                setRequestProperty("Accept", "application/vnd.github+json")
            }
            val code = conn.responseCode
            if (code == 404) return UpdateCheckResult(false, false, null, "Релиз не найден (404)")
            if (code !in 200..299) return UpdateCheckResult(false, false, null, "GitHub API HTTP $code")

            val json = JSONObject(conn.inputStream.bufferedReader().use { it.readText() })
            val tag = json.optString("tag_name", "")
            if (!isNewerVersion(tag, CURRENT_VERSION)) {
                return UpdateCheckResult(true, false, null, "Установлена актуальная версия v$CURRENT_VERSION")
            }
            val assets = json.optJSONArray("assets")
            if (assets != null) {
                for (i in 0 until assets.length()) {
                    val a = assets.getJSONObject(i)
                    val name = a.optString("name", "")
                    val url = a.optString("browser_download_url", "")
                    if (name.lowercase().endsWith(".apk") && url.startsWith("https://", true)) {
                        val ver = tag.removePrefix("v").removePrefix("V")
                        return UpdateCheckResult(true, true, UpdateInfo(CURRENT_VERSION, ver, json.optString("body", ""), name, url, a.optLong("size", 0L)), "Доступно обновление v$ver")
                    }
                }
            }
            UpdateCheckResult(false, true, null, "Найдена версия $tag, но .apk не прикреплён")
        } catch (e: Exception) {
            UpdateCheckResult(false, false, null, "Ошибка сети: ${e.message}")
        } finally {
            conn?.disconnect()
        }
    }

    fun downloadApk(context: Context, info: UpdateInfo, onProgress: (Int) -> Unit): File {
        val updatesDir = File(context.cacheDir, "updates").apply { mkdirs() }
        val destFile = File(updatesDir, File(info.assetName).name.ifBlank { "PhoneLink-update.apk" })
        var url = info.downloadUrl
        var conn: HttpURLConnection? = null
        try {
            repeat(5) {
                conn = (URL(url).openConnection() as HttpURLConnection).apply {
                    connectTimeout = 15000
                    readTimeout = 30000
                    instanceFollowRedirects = false
                    setRequestProperty("User-Agent", "PhoneLink-Android/$CURRENT_VERSION")
                }
                val c = conn!!.responseCode
                if (c in listOf(301, 302, 303, 307, 308)) {
                    url = conn!!.getHeaderField("Location") ?: return@repeat
                    conn!!.disconnect()
                } else {
                    return@repeat
                }
            }
            val finalConn = conn ?: throw IllegalStateException("Нет соединения")
            val total = finalConn.contentLengthLong.takeIf { it > 0 } ?: info.assetSizeBytes
            finalConn.inputStream.use { input ->
                FileOutputStream(destFile).use { output ->
                    val buf = ByteArray(32768)
                    var received = 0L
                    var read: Int
                    while (input.read(buf).also { read = it } != -1) {
                        output.write(buf, 0, read)
                        received += read
                        if (total > 0) onProgress(((received * 100L) / total).toInt().coerceIn(0, 100))
                    }
                }
            }
            return destFile
        } finally {
            conn?.disconnect()
        }
    }

    fun getUpdatesCacheFile(context: Context, name: String): File {
        val dir = File(context.cacheDir, "updates").apply { mkdirs() }
        return File(dir, File(name).name.ifBlank { "PhoneLink-ota.apk" })
    }

    fun launchInstallApk(context: Context, apkFile: File): Boolean {
        if (!context.packageManager.canRequestPackageInstalls()) {
            val intent = Intent(Settings.ACTION_MANAGE_UNKNOWN_APP_SOURCES, Uri.parse("package:${context.packageName}")).apply {
                addFlags(Intent.FLAG_ACTIVITY_NEW_TASK)
            }
            context.startActivity(intent)
            return false
        }
        val uri = FileProvider.getUriForFile(context, "${context.packageName}.fileprovider", apkFile)
        val intent = Intent(Intent.ACTION_VIEW).apply {
            setDataAndType(uri, "application/vnd.android.package-archive")
            addFlags(Intent.FLAG_GRANT_READ_URI_PERMISSION or Intent.FLAG_ACTIVITY_NEW_TASK)
        }
        context.startActivity(intent)
        return true
    }
}
