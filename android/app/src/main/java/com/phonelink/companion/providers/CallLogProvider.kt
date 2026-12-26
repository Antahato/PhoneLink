package com.phonelink.companion.providers

import android.Manifest
import android.content.Context
import android.content.Intent
import android.content.pm.PackageManager
import android.net.Uri
import android.provider.CallLog
import androidx.core.content.ContextCompat
import org.json.JSONArray
import org.json.JSONObject

class CallLogProvider(private val context: Context) {

    fun getCallLog(limit: Int = 50): JSONArray {
        val arr = JSONArray()
        if (ContextCompat.checkSelfPermission(context, Manifest.permission.READ_CALL_LOG) != PackageManager.PERMISSION_GRANTED) {
            return arr
        }

        val projection = arrayOf(
            CallLog.Calls._ID,
            CallLog.Calls.NUMBER,
            CallLog.Calls.CACHED_NAME,
            CallLog.Calls.TYPE,
            CallLog.Calls.DATE,
            CallLog.Calls.DURATION
        )

        context.contentResolver.query(
            CallLog.Calls.CONTENT_URI,
            projection,
            null,
            null,
            "${CallLog.Calls.DATE} DESC"
        )?.use { c ->
            while (c.moveToNext() && arr.length() < limit) {
                val typeStr = when (c.getInt(3)) {
                    CallLog.Calls.INCOMING_TYPE -> "Входящий"
                    CallLog.Calls.OUTGOING_TYPE -> "Исходящий"
                    CallLog.Calls.MISSED_TYPE -> "Пропущенный"
                    CallLog.Calls.REJECTED_TYPE -> "Отклонённый"
                    else -> "Звонок"
                }
                val num = c.getString(1) ?: ""
                val name = c.getString(2) ?: ""
                arr.put(JSONObject().apply {
                    put("id", c.getLong(0))
                    put("number", num)
                    put("contactName", name.ifBlank { num })
                    put("callType", typeStr)
                    put("dateMs", c.getLong(4))
                    put("durationSec", c.getLong(5))
                })
            }
        }
        return arr
    }

    fun dial(number: String) {
        val hasCall = ContextCompat.checkSelfPermission(context, Manifest.permission.CALL_PHONE) == PackageManager.PERMISSION_GRANTED
        val action = if (hasCall) Intent.ACTION_CALL else Intent.ACTION_DIAL
        val intent = Intent(action, Uri.parse("tel:${Uri.encode(number)}")).apply {
            addFlags(Intent.FLAG_ACTIVITY_NEW_TASK)
        }
        context.startActivity(intent)
    }
}
