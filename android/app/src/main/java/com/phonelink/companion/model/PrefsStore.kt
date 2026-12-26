package com.phonelink.companion.model

import android.content.Context
import java.util.UUID

class PrefsStore(context: Context) {
    private val prefs = context.getSharedPreferences("phonelink_prefs", Context.MODE_PRIVATE)

    var deviceId: String
        get() {
            var id = prefs.getString("device_id", null)
            if (id.isNullOrBlank()) {
                id = UUID.randomUUID().toString().replace("-", "")
                prefs.edit().putString("device_id", id).apply()
            }
            return id
        }
        set(value) = prefs.edit().putString("device_id", value).apply()

    var deviceTokenHex: String
        get() = prefs.getString("device_token", "") ?: ""
        set(value) = prefs.edit().putString("device_token", value).apply()

    var lanHost: String
        get() = prefs.getString("lan_host", "") ?: ""
        set(value) = prefs.edit().putString("lan_host", value).apply()

    var lanPort: Int
        get() = prefs.getInt("lan_port", 48250)
        set(value) = prefs.edit().putInt("lan_port", value).apply()

    var wanEndpoint: String
        get() = prefs.getString("wan_endpoint", "") ?: ""
        set(value) = prefs.edit().putString("wan_endpoint", value.trim()).apply()

    var pcName: String
        get() = prefs.getString("pc_name", "") ?: ""
        set(value) = prefs.edit().putString("pc_name", value).apply()

    var githubRepo: String
        get() = prefs.getString("github_repo", "Antahato/PhoneLink") ?: "Antahato/PhoneLink"
        set(value) = prefs.edit().putString("github_repo", value.trim()).apply()

    var autoStartOnBoot: Boolean
        get() = prefs.getBoolean("auto_start", true)
        set(value) = prefs.edit().putBoolean("auto_start", value).apply()

    fun isPaired(): Boolean = deviceTokenHex.length == 64
}
