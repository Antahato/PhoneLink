package com.phonelink.companion

import android.Manifest
import android.content.Intent
import android.content.pm.PackageManager
import android.graphics.Color
import android.graphics.drawable.GradientDrawable
import android.net.Uri
import android.os.Build
import android.os.Bundle
import android.os.PowerManager
import android.provider.Settings
import android.view.Gravity
import android.widget.*
import androidx.activity.result.contract.ActivityResultContracts
import androidx.appcompat.app.AppCompatActivity
import androidx.core.app.ActivityCompat
import androidx.core.content.ContextCompat
import androidx.core.view.ViewCompat
import androidx.core.view.WindowInsetsCompat
import com.phonelink.companion.model.PrefsStore
import com.phonelink.companion.net.DiscoveryClient
import com.phonelink.companion.net.PhoneLinkService
import com.phonelink.companion.update.UpdateManager
import java.util.concurrent.Executors

class MainActivity : AppCompatActivity() {

    private lateinit var prefs: PrefsStore
    private val io = Executors.newSingleThreadExecutor()

    private lateinit var statusLabel: TextView
    private lateinit var pairFeedbackLabel: TextView
    private lateinit var hostEdit: EditText
    private lateinit var wanEdit: EditText
    private lateinit var pinEdit: EditText
    private lateinit var updateStatusLabel: TextView

    private val permLauncher = registerForActivityResult(ActivityResultContracts.RequestMultiplePermissions()) {
        PhoneLinkService.instance?.client?.notifySyncRefresh()
        Toast.makeText(this, "Разрешения обновлены, синхронизация с ПК...", Toast.LENGTH_SHORT).show()
    }

    private val filePicker = registerForActivityResult(ActivityResultContracts.GetContent()) { uri ->
        if (uri != null) {
            PhoneLinkService.instance?.client?.sendUriToPc(uri)
            Toast.makeText(this, "Файл отправляется на ПК...", Toast.LENGTH_SHORT).show()
        }
    }

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        prefs = PrefsStore(this)
        buildUi()

        PhoneLinkService.onUiStateListener = { connected, text ->
            runOnUiThread {
                statusLabel.text = if (connected) "🟢 $text" else "🟡 $text"
            }
        }

        startForegroundService(Intent(this, PhoneLinkService::class.java))
        ensureLocalNetworkPermission()
        handleShareIntent(intent)
    }

    private fun ensureLocalNetworkPermission() {
        if (Build.VERSION.SDK_INT >= 36) {
            val perm = "android.permission.ACCESS_LOCAL_NETWORK"
            if (ContextCompat.checkSelfPermission(this, perm) != PackageManager.PERMISSION_GRANTED) {
                ActivityCompat.requestPermissions(this, arrayOf(perm), 1001)
            }
        }
    }

    override fun onWindowFocusChanged(hasFocus: Boolean) {
        super.onWindowFocusChanged(hasFocus)
        if (hasFocus) {
            if (::wanEdit.isInitialized && prefs.wanEndpoint.isNotBlank() && wanEdit.text.toString() != prefs.wanEndpoint) {
                wanEdit.setText(prefs.wanEndpoint)
            }
            if (PhoneLinkService.isConnected) {
                PhoneLinkService.instance?.client?.pushCurrentClipboardToPc(onlyIfChanged = true)
            }
        }
    }

    override fun onNewIntent(intent: Intent) {
        super.onNewIntent(intent)
        handleShareIntent(intent)
    }

    private fun handleShareIntent(intent: Intent?) {
        when (intent?.action) {
            Intent.ACTION_SEND -> {
                val sharedText = intent.getStringExtra(Intent.EXTRA_TEXT)
                if (!sharedText.isNullOrEmpty() && intent.type == "text/plain") {
                    PhoneLinkService.instance?.client?.pushClipboardText(sharedText)
                    Toast.makeText(this, "Текст отправлен в буфер ПК", Toast.LENGTH_SHORT).show()
                    return
                }
                val uri = if (Build.VERSION.SDK_INT >= 33) intent.getParcelableExtra(Intent.EXTRA_STREAM, Uri::class.java)
                else @Suppress("DEPRECATION") intent.getParcelableExtra(Intent.EXTRA_STREAM)
                if (uri != null) {
                    PhoneLinkService.instance?.client?.sendUriToPc(uri)
                    Toast.makeText(this, "Отправка файла на ПК...", Toast.LENGTH_SHORT).show()
                }
            }
            Intent.ACTION_SEND_MULTIPLE -> {
                val uris = if (Build.VERSION.SDK_INT >= 33) intent.getParcelableArrayListExtra(Intent.EXTRA_STREAM, Uri::class.java)
                else @Suppress("DEPRECATION") intent.getParcelableArrayListExtra(Intent.EXTRA_STREAM)
                uris?.forEach { PhoneLinkService.instance?.client?.sendUriToPc(it) }
                if (!uris.isNullOrEmpty()) Toast.makeText(this, "Отправка ${uris.size} файлов на ПК...", Toast.LENGTH_SHORT).show()
            }
        }
    }

    private fun buildUi() {
        val scroll = ScrollView(this).apply { setBackgroundColor(Color.parseColor("#0F1117")) }
        val root = LinearLayout(this).apply {
            orientation = LinearLayout.VERTICAL
            setPadding(42, 48, 42, 64)
        }

        // Title
        root.addView(TextView(this).apply {
            text = "PhoneLink"
            textSize = 26f
            setTextColor(Color.WHITE)
        })
        statusLabel = TextView(this).apply {
            text = "🟡 ${PhoneLinkService.lastStatusText}"
            textSize = 14f
            setTextColor(Color.parseColor("#9CA3AF"))
            setPadding(0, 8, 0, 28)
        }
        root.addView(statusLabel)

        // Card 1: Connection & Pairing
        val connCard = makeCard()
        connCard.addView(makeSectionTitle("Подключение (LAN + Интернет)"))

        hostEdit = makeEdit("Локальный IP ПК (например 192.168.1.10)", prefs.lanHost)
        wanEdit = makeEdit("WAN адрес (Playit / Tailscale host:port)", prefs.wanEndpoint)
        pinEdit = makeEdit("6-значный PIN с экрана ПК", "")
        connCard.addView(hostEdit)
        connCard.addView(wanEdit)
        connCard.addView(pinEdit)

        val btnRow = LinearLayout(this).apply { orientation = LinearLayout.HORIZONTAL }
        btnRow.addView(makeButton("🔍 Найти в Wi-Fi", false) {
            pairFeedbackLabel.text = "Поиск ПК в Wi-Fi..."
            io.execute {
                val hosts = DiscoveryClient.discover(applicationContext, 1800)
                runOnUiThread {
                    if (hosts.isNotEmpty()) {
                        hostEdit.setText(hosts[0].ip)
                        prefs.lanPort = hosts[0].tcpPort
                        val msg = "Найден ПК: ${hosts[0].pcName} (${hosts[0].ip}:${hosts[0].tcpPort})"
                        pairFeedbackLabel.text = msg
                        Toast.makeText(this, msg, Toast.LENGTH_SHORT).show()
                    } else {
                        val msg = "ПК не найден. Проверьте разрешение «Локальная сеть» в настройках приложения."
                        pairFeedbackLabel.text = msg
                        Toast.makeText(this, msg, Toast.LENGTH_SHORT).show()
                    }
                }
            }
        }, LinearLayout.LayoutParams(0, LinearLayout.LayoutParams.WRAP_CONTENT, 1f).apply { marginEnd = 12 })

        btnRow.addView(makeButton("🔗 Сопрячь", true) {
            val host = hostEdit.text.toString().trim()
            val pin = pinEdit.text.toString().trim()
            prefs.wanEndpoint = wanEdit.text.toString().trim()
            if (host.isBlank() || pin.length < 4) {
                pairFeedbackLabel.text = "Укажите IP и 6-значный PIN"
                return@makeButton
            }
            pairFeedbackLabel.text = "Подключение к $host..."
            io.execute {
                val svc = PhoneLinkService.instance
                val res = svc?.client?.pairWithHost(host, prefs.lanPort.takeIf { it in 1..65535 } ?: 48250, pin) ?: (false to "Сервис не запущен")
                if (res.first) {
                    svc?.client?.triggerImmediateReconnect()
                }
                runOnUiThread {
                    pairFeedbackLabel.text = res.second
                    Toast.makeText(this, res.second, Toast.LENGTH_LONG).show()
                }
            }
        }, LinearLayout.LayoutParams(0, LinearLayout.LayoutParams.WRAP_CONTENT, 1f))
        connCard.addView(btnRow)

        pairFeedbackLabel = TextView(this).apply {
            text = ""
            textSize = 12.5f
            setTextColor(Color.parseColor("#93C5FD"))
            setPadding(4, 10, 4, 10)
        }
        connCard.addView(pairFeedbackLabel)

        connCard.addView(makeButton("💾 Сохранить WAN-адрес", false) {
            prefs.wanEndpoint = wanEdit.text.toString().trim()
            Toast.makeText(this, "WAN-адрес сохранён", Toast.LENGTH_SHORT).show()
        })
        root.addView(connCard)

        // Card 2: Quick Actions
        val actCard = makeCard()
        actCard.addView(makeSectionTitle("Быстрые действия"))
        actCard.addView(makeButton("📋 Отправить буфер обмена на ПК", true) {
            PhoneLinkService.instance?.client?.pushCurrentClipboardToPc()
            Toast.makeText(this, "Буфер отправлен на ПК", Toast.LENGTH_SHORT).show()
        })
        actCard.addView(makeButton("📤 Отправить файл на ПК", false) {
            filePicker.launch("*/*")
        })
        root.addView(actCard)

        // Card 3: Samsung One UI & Permissions
        val permCard = makeCard()
        permCard.addView(makeSectionTitle("Разрешения и Samsung One UI"))
        permCard.addView(makeButton("✅ Выдать разрешения (SMS, Фото, Звонки)", true) {
            val perms = mutableListOf(
                Manifest.permission.READ_SMS,
                Manifest.permission.SEND_SMS,
                Manifest.permission.RECEIVE_SMS,
                Manifest.permission.READ_CONTACTS,
                Manifest.permission.READ_CALL_LOG,
                Manifest.permission.CALL_PHONE
            )
            if (Build.VERSION.SDK_INT >= 36) {
                perms.add("android.permission.ACCESS_LOCAL_NETWORK")
            }
            if (Build.VERSION.SDK_INT >= 33) {
                perms.add(Manifest.permission.READ_MEDIA_IMAGES)
                perms.add(Manifest.permission.POST_NOTIFICATIONS)
            } else {
                perms.add(Manifest.permission.READ_EXTERNAL_STORAGE)
            }
            permLauncher.launch(perms.toTypedArray())
        })
        permCard.addView(makeButton("🔋 Батарея: Без ограничений (One UI)", false) {
            val pm = getSystemService(PowerManager::class.java)
            if (!pm.isIgnoringBatteryOptimizations(packageName)) {
                startActivity(Intent(Settings.ACTION_REQUEST_IGNORE_BATTERY_OPTIMIZATIONS, Uri.parse("package:$packageName")))
            } else {
                Toast.makeText(this, "Уже без ограничений!", Toast.LENGTH_SHORT).show()
            }
        })
        permCard.addView(makeButton("🌙 Доступ «Не беспокоить»", false) {
            startActivity(Intent(Settings.ACTION_NOTIFICATION_POLICY_ACCESS_SETTINGS))
        })
        permCard.addView(makeButton("⚙️ Настройки приложения (если SMS ограничены)", false) {
            startActivity(Intent(Settings.ACTION_APPLICATION_DETAILS_SETTINGS, Uri.parse("package:$packageName")))
        })
        root.addView(permCard)

        // Card 4: OTA Updates
        val updCard = makeCard()
        updCard.addView(makeSectionTitle("Обновления по сети (OTA)"))
        updateStatusLabel = TextView(this).apply {
            text = "Версия v${UpdateManager.CURRENT_VERSION} • ${prefs.githubRepo}"
            textSize = 13f
            setTextColor(Color.parseColor("#9CA3AF"))
            setPadding(0, 0, 0, 14)
        }
        updCard.addView(updateStatusLabel)
        updCard.addView(makeButton("🔄 Проверить и установить обновление", false) {
            updateStatusLabel.text = "Проверка GitHub Releases..."
            io.execute {
                val res = UpdateManager.checkForUpdate(prefs.githubRepo)
                if (res.updateAvailable && res.update != null) {
                    runOnUiThread { updateStatusLabel.text = "Загрузка v${res.update.latestVersion}..." }
                    try {
                        val apk = UpdateManager.downloadApk(this, res.update) { pct ->
                            runOnUiThread { updateStatusLabel.text = "Загрузка: $pct%" }
                        }
                        runOnUiThread {
                            updateStatusLabel.text = "Установка v${res.update.latestVersion}..."
                            UpdateManager.launchInstallApk(this, apk)
                        }
                    } catch (e: Exception) {
                        runOnUiThread { updateStatusLabel.text = "Ошибка загрузки: ${e.message}" }
                    }
                } else {
                    runOnUiThread { updateStatusLabel.text = res.message }
                }
            }
        })
        root.addView(updCard)

        scroll.addView(root)
        ViewCompat.setOnApplyWindowInsetsListener(scroll) { view, windowInsets ->
            val insets = windowInsets.getInsets(WindowInsetsCompat.Type.systemBars() or WindowInsetsCompat.Type.displayCutout())
            view.setPadding(insets.left, insets.top, insets.right, insets.bottom)
            windowInsets
        }
        setContentView(scroll)
    }

    private fun makeCard(): LinearLayout = LinearLayout(this).apply {
        orientation = LinearLayout.VERTICAL
        background = GradientDrawable().apply {
            setColor(Color.parseColor("#1A1E29"))
            cornerRadius = 32f
        }
        setPadding(36, 32, 36, 32)
        layoutParams = LinearLayout.LayoutParams(LinearLayout.LayoutParams.MATCH_PARENT, LinearLayout.LayoutParams.WRAP_CONTENT).apply {
            bottomMargin = 28
        }
    }

    private fun makeSectionTitle(title: String): TextView = TextView(this).apply {
        text = title
        textSize = 16f
        setTextColor(Color.WHITE)
        setPadding(0, 0, 0, 18)
    }

    private fun makeEdit(hintText: String, initial: String): EditText = EditText(this).apply {
        hint = hintText
        setText(initial)
        setTextColor(Color.WHITE)
        setHintTextColor(Color.parseColor("#6B7280"))
        background = GradientDrawable().apply {
            setColor(Color.parseColor("#111318"))
            cornerRadius = 18f
            setStroke(2, Color.parseColor("#2E3444"))
        }
        setPadding(28, 22, 28, 22)
        layoutParams = LinearLayout.LayoutParams(LinearLayout.LayoutParams.MATCH_PARENT, LinearLayout.LayoutParams.WRAP_CONTENT).apply {
            bottomMargin = 16
        }
    }

    private fun makeButton(label: String, accent: Boolean, onClick: () -> Unit): Button = Button(this).apply {
        text = label
        isAllCaps = false
        setTextColor(Color.WHITE)
        gravity = Gravity.CENTER
        background = GradientDrawable().apply {
            setColor(Color.parseColor(if (accent) "#3B82F6" else "#262C3B"))
            cornerRadius = 22f
        }
        setPadding(24, 22, 24, 22)
        layoutParams = LinearLayout.LayoutParams(LinearLayout.LayoutParams.MATCH_PARENT, LinearLayout.LayoutParams.WRAP_CONTENT).apply {
            bottomMargin = 14
        }
        setOnClickListener { onClick() }
    }
}
