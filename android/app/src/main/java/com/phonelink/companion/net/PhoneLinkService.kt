package com.phonelink.companion.net

import android.app.Notification
import android.app.NotificationChannel
import android.app.NotificationManager
import android.app.PendingIntent
import android.app.Service
import android.content.BroadcastReceiver
import android.content.Context
import android.content.Intent
import android.content.pm.ServiceInfo
import android.database.ContentObserver
import android.net.ConnectivityManager
import android.net.Network
import android.net.NetworkCapabilities
import android.net.NetworkRequest
import android.os.Build
import android.os.Handler
import android.os.IBinder
import android.os.Looper
import android.provider.MediaStore
import androidx.core.app.NotificationCompat
import androidx.core.content.FileProvider
import com.phonelink.companion.ClipboardSyncActivity
import com.phonelink.companion.MainActivity
import com.phonelink.companion.model.PrefsStore
import com.phonelink.companion.providers.MediaGalleryProvider
import com.phonelink.companion.update.UpdateManager
import org.json.JSONObject
import java.util.concurrent.Executors
import java.util.concurrent.ScheduledExecutorService
import java.util.concurrent.TimeUnit

class PhoneLinkService : Service() {
    companion object {
        const val CHANNEL_ID = "phonelink_sync"
        const val NOTIF_ID = 48250
        const val ACTION_PUSH_CLIPBOARD = "com.phonelink.companion.PUSH_CLIPBOARD"

        @Volatile var instance: PhoneLinkService? = null
        @Volatile var lastStatusText: String = "Ожидание подключения..."
        @Volatile var isConnected: Boolean = false
        @Volatile var onUiStateListener: ((Boolean, String) -> Unit)? = null
    }

    lateinit var client: PhoneLinkClient
        private set

    private val mainHandler = Handler(Looper.getMainLooper())
    private val observerExecutor = Executors.newSingleThreadExecutor()
    private val updateScheduler: ScheduledExecutorService = Executors.newSingleThreadScheduledExecutor()
    private var mediaObserver: ContentObserver? = null
    private var networkCallback: ConnectivityManager.NetworkCallback? = null
    @Volatile private var lastSeenPhotoId: Long = 0L

    private val checkNewPhotoRunnable = Runnable {
        observerExecutor.execute {
            try {
                val latest = MediaGalleryProvider(this).getLatestPhoto() ?: return@execute
                val id = latest.optLong("id", 0L)
                if (id > lastSeenPhotoId) {
                    lastSeenPhotoId = id
                    client.notifyPhotoAdded(latest)
                }
            } catch (_: Exception) {
            }
        }
    }

    override fun onCreate() {
        super.onCreate()
        instance = this
        createChannel()
        val prefs = PrefsStore(this)
        client = PhoneLinkClient(this, prefs) { connected, text ->
            isConnected = connected
            lastStatusText = text
            updateNotification(text)
            onUiStateListener?.invoke(connected, text)
        }

        val notif = buildNotification(lastStatusText)
        if (Build.VERSION.SDK_INT >= 34) {
            startForeground(NOTIF_ID, notif, ServiceInfo.FOREGROUND_SERVICE_TYPE_DATA_SYNC)
        } else {
            startForeground(NOTIF_ID, notif)
        }

        // Seed last seen photo ID and observe new photos/screenshots
        observerExecutor.execute {
            try {
                lastSeenPhotoId = MediaGalleryProvider(this).getLatestPhoto()?.optLong("id", 0L) ?: 0L
            } catch (_: Exception) {}
        }
        val observer = object : ContentObserver(mainHandler) {
            override fun onChange(selfChange: Boolean) {
                mainHandler.removeCallbacks(checkNewPhotoRunnable)
                mainHandler.postDelayed(checkNewPhotoRunnable, 600)
            }
        }
        mediaObserver = observer
        contentResolver.registerContentObserver(MediaStore.Images.Media.EXTERNAL_CONTENT_URI, true, observer)

        // Foreground clipboard listener
        client.clipboardManager.startForegroundListener { text, sha ->
            client.sendEvent("clipboard.push", JSONObject().apply {
                put("text", text)
                put("sha256", sha)
                put("source", "phone")
            })
        }

        // Instant LAN <-> WAN handoff on Wi-Fi / 5G transition
        registerNetworkHandoff()

        // Automatic background OTA update checker (startup + every 6 hours)
        updateScheduler.scheduleWithFixedDelay({
            try {
                val res = UpdateManager.checkForUpdate(prefs.githubRepo)
                if (res.updateAvailable && res.update != null) {
                    val apk = UpdateManager.downloadApk(this, res.update) {}
                    showUpdateReadyNotification(res.update.latestVersion, apk)
                }
            } catch (_: Exception) {
            }
        }, 15, 6 * 3600, TimeUnit.SECONDS)

        client.startLoop()
    }

    private fun registerNetworkHandoff() {
        try {
            val cm = getSystemService(Context.CONNECTIVITY_SERVICE) as ConnectivityManager
            val req = NetworkRequest.Builder()
                .addCapability(NetworkCapabilities.NET_CAPABILITY_INTERNET)
                .build()
            val cb = object : ConnectivityManager.NetworkCallback() {
                override fun onAvailable(network: Network) {
                    val caps = cm.getNetworkCapabilities(network)
                    client.onNetworkChanged(caps?.hasTransport(NetworkCapabilities.TRANSPORT_WIFI) == true)
                }
                override fun onLost(network: Network) {
                    val activeCaps = cm.getNetworkCapabilities(cm.activeNetwork)
                    client.onNetworkChanged(activeCaps?.hasTransport(NetworkCapabilities.TRANSPORT_WIFI) == true)
                }
                override fun onCapabilitiesChanged(network: Network, caps: NetworkCapabilities) {
                    client.onNetworkChanged(caps.hasTransport(NetworkCapabilities.TRANSPORT_WIFI))
                }
            }
            networkCallback = cb
            cm.registerNetworkCallback(req, cb)
        } catch (_: Exception) {
        }
    }

    private fun showUpdateReadyNotification(version: String, apkFile: java.io.File) {
        try {
            val nm = getSystemService(NotificationManager::class.java)
            val chId = "phonelink_updates"
            nm.createNotificationChannel(NotificationChannel(chId, "Обновления PhoneLink", NotificationManager.IMPORTANCE_HIGH))
            val uri = FileProvider.getUriForFile(this, "$packageName.fileprovider", apkFile)
            val installIntent = Intent(Intent.ACTION_VIEW).apply {
                setDataAndType(uri, "application/vnd.android.package-archive")
                addFlags(Intent.FLAG_GRANT_READ_URI_PERMISSION or Intent.FLAG_ACTIVITY_NEW_TASK)
            }
            val pi = PendingIntent.getActivity(this, 48251, installIntent, PendingIntent.FLAG_IMMUTABLE or PendingIntent.FLAG_UPDATE_CURRENT)
            val notif = NotificationCompat.Builder(this, chId)
                .setContentTitle("Обновление PhoneLink v$version")
                .setContentText("Загружено по сети — нажмите для установки")
                .setSmallIcon(android.R.drawable.stat_sys_download_done)
                .setAutoCancel(true)
                .setContentIntent(pi)
                .build()
            nm.notify(48251, notif)
        } catch (_: Exception) {
        }
    }

    override fun onStartCommand(intent: Intent?, flags: Int, startId: Int): Int {
        if (intent?.action == ACTION_PUSH_CLIPBOARD) {
            client.pushCurrentClipboardToPc()
        }
        return START_STICKY
    }

    override fun onDestroy() {
        networkCallback?.let {
            try { (getSystemService(Context.CONNECTIVITY_SERVICE) as ConnectivityManager).unregisterNetworkCallback(it) } catch (_: Exception) {}
        }
        networkCallback = null
        updateScheduler.shutdownNow()
        mediaObserver?.let { contentResolver.unregisterContentObserver(it) }
        mediaObserver = null
        mainHandler.removeCallbacks(checkNewPhotoRunnable)
        client.clipboardManager.stopForegroundListener()
        client.stop()
        instance = null
        super.onDestroy()
    }

    override fun onBind(intent: Intent?): IBinder? = null

    private fun createChannel() {
        val nm = getSystemService(NotificationManager::class.java)
        val ch = NotificationChannel(CHANNEL_ID, "Синхронизация PhoneLink", NotificationManager.IMPORTANCE_LOW)
        nm.createNotificationChannel(ch)
    }

    private fun buildNotification(text: String): Notification {
        val openIntent = PendingIntent.getActivity(
            this, 0, Intent(this, MainActivity::class.java),
            PendingIntent.FLAG_IMMUTABLE or PendingIntent.FLAG_UPDATE_CURRENT
        )
        val clipIntent = PendingIntent.getActivity(
            this, 1, Intent(this, ClipboardSyncActivity::class.java).apply {
                addFlags(Intent.FLAG_ACTIVITY_NEW_TASK or Intent.FLAG_ACTIVITY_CLEAR_TOP)
            },
            PendingIntent.FLAG_IMMUTABLE or PendingIntent.FLAG_UPDATE_CURRENT
        )

        return NotificationCompat.Builder(this, CHANNEL_ID)
            .setContentTitle("PhoneLink")
            .setContentText(text)
            .setSmallIcon(android.R.drawable.stat_sys_data_bluetooth)
            .setOngoing(true)
            .setContentIntent(openIntent)
            .addAction(0, "📋 Буфер на ПК", clipIntent)
            .build()
    }

    private fun updateNotification(text: String) {
        val nm = getSystemService(NotificationManager::class.java)
        nm.notify(NOTIF_ID, buildNotification(text))
    }
}

class BootReceiver : BroadcastReceiver() {
    override fun onReceive(context: Context, intent: Intent) {
        if (intent.action == Intent.ACTION_BOOT_COMPLETED) {
            val prefs = PrefsStore(context)
            if (prefs.autoStartOnBoot && prefs.isPaired()) {
                context.startForegroundService(Intent(context, PhoneLinkService::class.java))
            }
        }
    }
}
