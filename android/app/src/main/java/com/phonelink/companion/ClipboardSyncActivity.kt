package com.phonelink.companion

import android.app.Activity
import android.os.Bundle
import android.widget.Toast
import com.phonelink.companion.net.PhoneLinkService

class ClipboardSyncActivity : Activity() {
    private var handled = false

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
    }

    override fun onWindowFocusChanged(hasFocus: Boolean) {
        super.onWindowFocusChanged(hasFocus)
        if (hasFocus && !handled) {
            handled = true
            val ok = PhoneLinkService.instance?.client?.pushCurrentClipboardToPc(onlyIfChanged = false) == true
            Toast.makeText(
                applicationContext,
                if (ok) "Буфер отправлен на ПК" else "Буфер пуст или ПК не подключён",
                Toast.LENGTH_SHORT
            ).show()
            finish()
        }
    }
}
