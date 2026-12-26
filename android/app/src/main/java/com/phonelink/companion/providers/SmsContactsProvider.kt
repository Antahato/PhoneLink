package com.phonelink.companion.providers

import android.Manifest
import android.content.BroadcastReceiver
import android.content.Context
import android.content.Intent
import android.content.pm.PackageManager
import android.net.Uri
import android.os.Build
import android.provider.ContactsContract
import android.provider.Telephony
import android.telephony.SmsManager
import androidx.core.content.ContextCompat
import org.json.JSONArray
import org.json.JSONObject

class SmsContactsProvider(private val context: Context) {

    private fun hasPerm(p: String) =
        ContextCompat.checkSelfPermission(context, p) == PackageManager.PERMISSION_GRANTED

    fun getThreads(limit: Int = 80): JSONArray {
        val arr = JSONArray()
        if (!hasPerm(Manifest.permission.READ_SMS)) return arr

        val seenThreads = linkedMapOf<Long, JSONObject>()
        val projection = arrayOf(
            Telephony.Sms.THREAD_ID,
            Telephony.Sms.ADDRESS,
            Telephony.Sms.BODY,
            Telephony.Sms.DATE,
            Telephony.Sms.READ
        )

        context.contentResolver.query(
            Telephony.Sms.CONTENT_URI,
            projection,
            null,
            null,
            "${Telephony.Sms.DATE} DESC"
        )?.use { c ->
            while (c.moveToNext() && seenThreads.size < limit) {
                val threadId = c.getLong(0)
                if (seenThreads.containsKey(threadId)) continue
                val address = c.getString(1) ?: ""
                val body = c.getString(2) ?: ""
                val dateMs = c.getLong(3)
                val read = c.getInt(4)
                val contactName = resolveContactName(address)

                seenThreads[threadId] = JSONObject().apply {
                    put("threadId", threadId)
                    put("address", address)
                    put("contactName", contactName.ifBlank { address })
                    put("snippet", body)
                    put("dateMs", dateMs)
                    put("unreadCount", if (read == 0) 1 else 0)
                }
            }
        }

        seenThreads.values.forEach { arr.put(it) }
        return arr
    }

    fun getThreadMessages(threadId: Long, limit: Int = 100): JSONArray {
        val list = mutableListOf<JSONObject>()
        if (!hasPerm(Manifest.permission.READ_SMS)) return JSONArray()

        val projection = arrayOf(
            Telephony.Sms._ID,
            Telephony.Sms.THREAD_ID,
            Telephony.Sms.ADDRESS,
            Telephony.Sms.BODY,
            Telephony.Sms.DATE,
            Telephony.Sms.TYPE
        )

        context.contentResolver.query(
            Telephony.Sms.CONTENT_URI,
            projection,
            "${Telephony.Sms.THREAD_ID} = ?",
            arrayOf(threadId.toString()),
            "${Telephony.Sms.DATE} DESC"
        )?.use { c ->
            while (c.moveToNext() && list.size < limit) {
                list.add(JSONObject().apply {
                    put("id", c.getLong(0))
                    put("threadId", c.getLong(1))
                    put("address", c.getString(2) ?: "")
                    put("body", c.getString(3) ?: "")
                    put("dateMs", c.getLong(4))
                    put("isIncoming", c.getInt(5) == Telephony.Sms.MESSAGE_TYPE_INBOX)
                })
            }
        }

        list.reverse()
        val arr = JSONArray()
        list.forEach { arr.put(it) }
        return arr
    }

    fun sendSms(address: String, body: String): Pair<Boolean, String?> {
        if (!hasPerm(Manifest.permission.SEND_SMS)) {
            return false to "Нет разрешения SEND_SMS на телефоне"
        }
        return try {
            val mgr = if (Build.VERSION.SDK_INT >= 31) {
                context.getSystemService(SmsManager::class.java)
            } else {
                @Suppress("DEPRECATION")
                SmsManager.getDefault()
            }
            val parts = mgr.divideMessage(body)
            if (parts.size > 1) {
                mgr.sendMultipartTextMessage(address, null, parts, null, null)
            } else {
                mgr.sendTextMessage(address, null, body, null, null)
            }
            true to null
        } catch (e: Exception) {
            false to (e.message ?: "Ошибка отправки SMS")
        }
    }

    fun getContacts(limit: Int = 500): JSONArray {
        val arr = JSONArray()
        if (!hasPerm(Manifest.permission.READ_CONTACTS)) return arr

        val projection = arrayOf(
            ContactsContract.CommonDataKinds.Phone.CONTACT_ID,
            ContactsContract.CommonDataKinds.Phone.DISPLAY_NAME,
            ContactsContract.CommonDataKinds.Phone.NUMBER
        )

        context.contentResolver.query(
            ContactsContract.CommonDataKinds.Phone.CONTENT_URI,
            projection,
            null,
            null,
            "${ContactsContract.CommonDataKinds.Phone.DISPLAY_NAME} ASC"
        )?.use { c ->
            while (c.moveToNext() && arr.length() < limit) {
                arr.put(JSONObject().apply {
                    put("id", c.getString(0) ?: "")
                    put("name", c.getString(1) ?: "")
                    put("number", c.getString(2) ?: "")
                })
            }
        }
        return arr
    }

    fun resolveContactName(address: String): String {
        if (address.isBlank() || !hasPerm(Manifest.permission.READ_CONTACTS)) return ""
        return try {
            val uri = Uri.withAppendedPath(ContactsContract.PhoneLookup.CONTENT_FILTER_URI, Uri.encode(address))
            context.contentResolver.query(uri, arrayOf(ContactsContract.PhoneLookup.DISPLAY_NAME), null, null, null)?.use { c ->
                if (c.moveToFirst()) c.getString(0) ?: "" else ""
            } ?: ""
        } catch (_: Exception) {
            ""
        }
    }
}

class SmsBroadcastReceiver : BroadcastReceiver() {
    companion object {
        @Volatile
        var onIncomingSms: ((address: String, body: String, dateMs: Long) -> Unit)? = null
    }

    override fun onReceive(context: Context, intent: Intent) {
        if (intent.action != Telephony.Sms.Intents.SMS_RECEIVED_ACTION) return
        val msgs = Telephony.Sms.Intents.getMessagesFromIntent(intent) ?: return
        val grouped = linkedMapOf<String, StringBuilder>()
        var ts = System.currentTimeMillis()
        for (m in msgs) {
            val addr = m.originatingAddress ?: continue
            ts = m.timestampMillis
            grouped.getOrPut(addr) { StringBuilder() }.append(m.messageBody ?: "")
        }
        for ((addr, body) in grouped) {
            onIncomingSms?.invoke(addr, body.toString(), ts)
        }
    }
}
