package com.phonelink.companion.providers

import android.Manifest
import android.content.ContentUris
import android.content.Context
import android.content.pm.PackageManager
import android.graphics.Bitmap
import android.graphics.BitmapFactory
import android.os.Build
import android.provider.MediaStore
import android.util.Size
import androidx.core.content.ContextCompat
import org.json.JSONArray
import org.json.JSONObject
import java.io.ByteArrayOutputStream
import java.io.InputStream

class MediaGalleryProvider(private val context: Context) {

    private fun hasMediaPermission(): Boolean {
        val perm = if (Build.VERSION.SDK_INT >= 33) Manifest.permission.READ_MEDIA_IMAGES else Manifest.permission.READ_EXTERNAL_STORAGE
        return ContextCompat.checkSelfPermission(context, perm) == PackageManager.PERMISSION_GRANTED
    }

    fun getAlbums(): JSONArray {
        val arr = JSONArray()
        if (!hasMediaPermission()) return arr

        val counts = linkedMapOf<String, Pair<String, Int>>()
        val proj = arrayOf(MediaStore.Images.Media.BUCKET_ID, MediaStore.Images.Media.BUCKET_DISPLAY_NAME)
        context.contentResolver.query(
            MediaStore.Images.Media.EXTERNAL_CONTENT_URI,
            proj,
            null,
            null,
            "${MediaStore.Images.Media.DATE_MODIFIED} DESC"
        )?.use { c ->
            while (c.moveToNext()) {
                val id = c.getString(0) ?: continue
                val name = c.getString(1) ?: "Album"
                val cur = counts[id]
                counts[id] = name to ((cur?.second ?: 0) + 1)
            }
        }

        for ((id, pair) in counts) {
            arr.put(JSONObject().apply {
                put("bucketId", id)
                put("name", pair.first)
                put("count", pair.second)
            })
        }
        return arr
    }

    fun getPhotos(bucketId: String, offset: Int, limit: Int): JSONArray {
        val arr = JSONArray()
        if (!hasMediaPermission()) return arr

        val proj = arrayOf(
            MediaStore.Images.Media._ID,
            MediaStore.Images.Media.DISPLAY_NAME,
            MediaStore.Images.Media.BUCKET_ID,
            MediaStore.Images.Media.BUCKET_DISPLAY_NAME,
            MediaStore.Images.Media.DATE_MODIFIED,
            MediaStore.Images.Media.SIZE,
            MediaStore.Images.Media.WIDTH,
            MediaStore.Images.Media.HEIGHT,
            MediaStore.Images.Media.MIME_TYPE
        )

        val selection = if (bucketId.isNotBlank()) "${MediaStore.Images.Media.BUCKET_ID} = ?" else null
        val args = if (bucketId.isNotBlank()) arrayOf(bucketId) else null

        context.contentResolver.query(
            MediaStore.Images.Media.EXTERNAL_CONTENT_URI,
            proj,
            selection,
            args,
            "${MediaStore.Images.Media.DATE_MODIFIED} DESC"
        )?.use { c ->
            if (offset > 0 && !c.moveToPosition(offset - 1)) return arr
            while (c.moveToNext() && arr.length() < limit) {
                arr.put(JSONObject().apply {
                    put("id", c.getLong(0))
                    put("name", c.getString(1) ?: "photo.jpg")
                    put("bucketId", c.getString(2) ?: "")
                    put("bucketName", c.getString(3) ?: "")
                    put("dateModifiedSec", c.getLong(4))
                    put("size", c.getLong(5))
                    put("width", c.getInt(6))
                    put("height", c.getInt(7))
                    put("mimeType", c.getString(8) ?: "image/jpeg")
                })
            }
        }
        return arr
    }

    fun getLatestPhoto(): JSONObject? {
        val arr = getPhotos("", 0, 1)
        return if (arr.length() > 0) arr.getJSONObject(0) else null
    }

    fun loadThumbnailJpeg(mediaId: Long): ByteArray? {
        if (!hasMediaPermission()) return null
        val uri = ContentUris.withAppendedId(MediaStore.Images.Media.EXTERNAL_CONTENT_URI, mediaId)
        val bmp: Bitmap? = try {
            if (Build.VERSION.SDK_INT >= 29) {
                context.contentResolver.loadThumbnail(uri, Size(320, 320), null)
            } else {
                val opts = BitmapFactory.Options().apply { inSampleSize = 4 }
                context.contentResolver.openInputStream(uri)?.use { BitmapFactory.decodeStream(it, null, opts) }
            }
        } catch (_: Exception) {
            null
        }
        if (bmp == null) return null
        return try {
            val out = ByteArrayOutputStream()
            bmp.compress(Bitmap.CompressFormat.JPEG, 76, out)
            out.toByteArray()
        } finally {
            bmp.recycle()
        }
    }

    fun openFullPhotoStream(mediaId: Long): InputStream? {
        if (!hasMediaPermission()) return null
        val uri = ContentUris.withAppendedId(MediaStore.Images.Media.EXTERNAL_CONTENT_URI, mediaId)
        return context.contentResolver.openInputStream(uri)
    }
}
