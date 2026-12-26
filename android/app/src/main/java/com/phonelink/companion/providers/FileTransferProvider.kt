package com.phonelink.companion.providers

import android.content.ContentValues
import android.content.Context
import android.os.Build
import android.os.Environment
import android.provider.MediaStore
import org.json.JSONArray
import org.json.JSONObject
import java.io.File
import java.io.FileOutputStream
import java.io.OutputStream

class FileTransferProvider(private val context: Context) {

    private fun resolveSafeDir(relPath: String): File {
        val root = Environment.getExternalStorageDirectory()
        val clean = relPath.trim().trimStart('/').replace("..", "")
        val target = if (clean.isEmpty()) File(root, "Download") else File(root, clean)
        return target
    }

    fun listDirectory(relPath: String): JSONArray {
        val arr = JSONArray()
        val dir = resolveSafeDir(relPath)
        val files = dir.listFiles()?.sortedWith(compareByDescending<File> { it.isDirectory }.thenBy { it.name.lowercase() }) ?: return arr
        val rootPath = Environment.getExternalStorageDirectory().absolutePath

        for (f in files.take(300)) {
            if (f.name.startsWith(".")) continue
            val rel = f.absolutePath.removePrefix(rootPath).replace('\\', '/')
            arr.put(JSONObject().apply {
                put("name", f.name)
                put("path", if (rel.startsWith("/")) rel else "/$rel")
                put("isDirectory", f.isDirectory)
                put("size", if (f.isDirectory) 0L else f.length())
                put("lastModifiedMs", f.lastModified())
            })
        }
        return arr
    }

    fun getFileForDownload(relPath: String): File? {
        val f = resolveSafeDir(relPath)
        return if (f.exists() && f.isFile && f.canRead()) f else null
    }

    fun createIncomingDownloadStream(fileName: String, mime: String): Pair<OutputStream, String> {
        val safeName = File(fileName).name.ifBlank { "file_${System.currentTimeMillis()}.bin" }
        if (Build.VERSION.SDK_INT >= 29) {
            val values = ContentValues().apply {
                put(MediaStore.Downloads.DISPLAY_NAME, safeName)
                put(MediaStore.Downloads.MIME_TYPE, mime.ifBlank { "application/octet-stream" })
                put(MediaStore.Downloads.RELATIVE_PATH, "${Environment.DIRECTORY_DOWNLOADS}/PhoneLink")
            }
            val uri = context.contentResolver.insert(MediaStore.Downloads.EXTERNAL_CONTENT_URI, values)
            if (uri != null) {
                val os = context.contentResolver.openOutputStream(uri)
                if (os != null) return os to "Download/PhoneLink/$safeName"
            }
        }
        val dir = File(Environment.getExternalStoragePublicDirectory(Environment.DIRECTORY_DOWNLOADS), "PhoneLink").apply { mkdirs() }
        val dest = File(dir, safeName)
        return FileOutputStream(dest) to dest.absolutePath
    }
}
