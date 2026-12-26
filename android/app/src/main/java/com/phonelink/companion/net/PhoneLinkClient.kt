package com.phonelink.companion.net

import android.content.Context
import android.net.Uri
import android.os.Build
import android.provider.OpenableColumns
import com.phonelink.companion.crypto.WireCrypto
import com.phonelink.companion.model.PrefsStore
import com.phonelink.companion.providers.*
import com.phonelink.companion.update.UpdateManager
import org.json.JSONObject
import java.io.*
import java.net.InetSocketAddress
import java.net.Socket
import java.nio.ByteBuffer
import java.security.MessageDigest
import java.util.UUID
import java.util.concurrent.ConcurrentHashMap
import java.util.concurrent.Executors
import java.util.concurrent.atomic.AtomicBoolean
import java.util.concurrent.atomic.AtomicInteger
import java.util.concurrent.atomic.AtomicLong

class PhoneLinkClient(
    private val context: Context,
    private val prefs: PrefsStore,
    private val onStateChanged: (connected: Boolean, modeText: String) -> Unit
) {
    private val statusProvider = StatusProvider(context)
    private val smsProvider = SmsContactsProvider(context)
    private val callLogProvider = CallLogProvider(context)
    private val mediaProvider = MediaGalleryProvider(context)
    private val fileProvider = FileTransferProvider(context)
    val clipboardManager = ClipboardSyncManager(context)

    private val running = AtomicBoolean(false)
    private val workerPool = Executors.newCachedThreadPool()
    private val writeLock = Any()
    private val reconnectSignal = Object()
    private val streamIdGen = AtomicInteger(1000)

    @Volatile private var activeChannel: TransportChannel? = null
    @Volatile private var activeIsLan: Boolean = false
    @Volatile private var sessionKey: ByteArray? = null
    private val txCounter = AtomicLong(0)
    private var rxCounter = 0L

    private data class IncomingStream(val kind: String, val name: String, val expectedSha: String, val out: OutputStream, val apkFile: File?)
    private val incomingStreams = ConcurrentHashMap<Int, IncomingStream>()

    fun startLoop() {
        if (!running.compareAndSet(false, true)) return
        SmsBroadcastReceiver.onIncomingSms = { address, body, dateMs ->
            sendEvent("sms.received", JSONObject().apply {
                put("address", address)
                put("body", body)
                put("dateMs", dateMs)
                put("isIncoming", true)
            })
        }
        workerPool.execute { connectionLoop() }
    }

    fun stop() {
        running.set(false)
        closeSocket()
        triggerImmediateReconnect()
    }

    fun triggerImmediateReconnect() {
        synchronized(reconnectSignal) {
            reconnectSignal.notifyAll()
        }
    }

    fun onNetworkChanged(hasWifi: Boolean) {
        if (!prefs.isPaired()) return
        if (!hasWifi && activeIsLan && activeChannel != null) {
            // Left Wi-Fi while on LAN: drop dead LAN socket immediately and switch to WAN!
            closeChannel()
            triggerImmediateReconnect()
        } else if (hasWifi && !activeIsLan && activeChannel != null) {
            // Returned to Wi-Fi while on WAN: probe LAN and upgrade if PC is reachable
            workerPool.execute {
                val hosts = DiscoveryClient.discover(context, 1000)
                if (hosts.isNotEmpty()) {
                    prefs.lanHost = hosts[0].ip
                    prefs.lanPort = hosts[0].tcpPort
                    closeChannel()
                    triggerImmediateReconnect()
                }
            }
        } else if (activeChannel == null) {
            triggerImmediateReconnect()
        }
    }

    private fun waitInterruptible(ms: Long) {
        synchronized(reconnectSignal) {
            try { reconnectSignal.wait(ms) } catch (_: InterruptedException) {}
        }
    }

    fun pairWithHost(host: String, port: Int, pin: String): Pair<Boolean, String> {
        return try {
            val s = Socket()
            s.connect(InetSocketAddress(host, port), 5000)
            s.tcpNoDelay = true
            val dos = DataOutputStream(BufferedOutputStream(s.getOutputStream()))
            val dis = DataInputStream(BufferedInputStream(s.getInputStream()))

            val clientNonce = WireCrypto.randomBytes(16)
            val req = JSONObject().apply {
                put("op", "pair")
                put("deviceId", prefs.deviceId)
                put("deviceName", "${Build.MANUFACTURER} ${Build.MODEL}".trim())
                put("pin", pin.trim())
                put("clientNonce", WireCrypto.toHex(clientNonce))
            }
            writePlainJson(dos, req)
            val resp = readPlainJson(dis)
            s.close()

            if (resp.optString("op") == "pair_ok") {
                prefs.deviceTokenHex = resp.optString("deviceToken")
                prefs.pcName = resp.optString("pcName", "Windows PC")
                prefs.lanHost = host
                prefs.lanPort = port
                true to "Сопряжено с ${prefs.pcName}"
            } else {
                false to resp.optString("error", "Ошибка сопряжения")
            }
        } catch (e: Exception) {
            false to "Ошибка подключения: ${e.message}"
        }
    }

    private fun connectionLoop() {
        while (running.get()) {
            if (!prefs.isPaired()) {
                onStateChanged(false, "Не сопряжено — введите PIN")
                waitInterruptible(2000)
                continue
            }

            // 1. Try LAN discovery or saved LAN host
            var connected = false
            val discovered = DiscoveryClient.discover(context, 1200)
            val lanCandidate = discovered.firstOrNull()
            if (lanCandidate != null) {
                prefs.lanHost = lanCandidate.ip
                prefs.lanPort = lanCandidate.tcpPort
                connected = runSession(
                    isLan = true,
                    modeLabel = "Wi-Fi LAN (${lanCandidate.pcName})"
                ) { RawTcpChannel.connect(lanCandidate.ip, lanCandidate.tcpPort, 2500) }
            } else if (prefs.lanHost.isNotBlank()) {
                connected = runSession(
                    isLan = true,
                    modeLabel = "Wi-Fi LAN (${prefs.lanHost})"
                ) { RawTcpChannel.connect(prefs.lanHost, prefs.lanPort, 2000) }
            }

            // 2. Fallback to WAN endpoint (Cloudflare WSS Tunnel or Playit/Tailscale TCP)
            if (!connected && running.get() && prefs.wanEndpoint.isNotBlank()) {
                val wan = prefs.wanEndpoint.trim()
                if (wan.startsWith("wss://", true) || wan.startsWith("ws://", true) || wan.startsWith("https://", true)) {
                    runSession(
                        isLan = false,
                        modeLabel = "Сеть WAN (Cloudflare)"
                    ) { WebSocketChannel.connect(wan, 6000) }
                } else {
                    val (wHost, wPort) = parseHostPort(wan, 48250)
                    if (wHost.isNotBlank()) {
                        runSession(
                            isLan = false,
                            modeLabel = "Сеть WAN ($wHost)"
                        ) { RawTcpChannel.connect(wHost, wPort, 4000) }
                    }
                }
            }

            if (running.get()) {
                onStateChanged(false, "Поиск ПК (LAN / WAN)...")
                waitInterruptible(3000)
            }
        }
    }

    private fun runSession(isLan: Boolean, modeLabel: String, openChannel: () -> TransportChannel): Boolean {
        var ch: TransportChannel? = null
        val sessionActive = AtomicBoolean(true)
        return try {
            ch = openChannel()
            val token = WireCrypto.fromHex(prefs.deviceTokenHex)
            val clientNonce = WireCrypto.randomBytes(16)
            ch.writeMessage(JSONObject().apply {
                put("op", "auth_hello")
                put("deviceId", prefs.deviceId)
                put("clientNonce", WireCrypto.toHex(clientNonce))
            }.toString().toByteArray(Charsets.UTF_8))

            val challenge = JSONObject(String(ch.readMessage(), Charsets.UTF_8))
            if (challenge.optString("op") != "auth_challenge") {
                ch.close()
                return false
            }
            val serverNonce = WireCrypto.fromHex(challenge.optString("serverNonce"))
            val hmac = WireCrypto.computeAuthHmacHex(token, clientNonce, serverNonce)
            ch.writeMessage(JSONObject().apply {
                put("op", "auth_proof")
                put("hmac", hmac)
            }.toString().toByteArray(Charsets.UTF_8))

            val okResp = JSONObject(String(ch.readMessage(), Charsets.UTF_8))
            if (okResp.optString("op") != "auth_ok") {
                ch.close()
                return false
            }

            sessionKey = WireCrypto.deriveSessionKey(token, clientNonce, serverNonce)
            txCounter.set(0)
            rxCounter = 0L
            activeChannel = ch
            activeIsLan = isLan

            onStateChanged(true, modeLabel)
            sendEvent("status.update", statusProvider.getStatusJson(UpdateManager.CURRENT_VERSION))

            // Client keepalive ping every 15s (keeps 5G/LTE NAT & Cloudflare tunnel alive)
            workerPool.execute {
                while (running.get() && sessionActive.get()) {
                    try {
                        Thread.sleep(15000)
                        if (running.get() && sessionActive.get()) {
                            sendEncryptedFrame(WireCrypto.FRAME_PING, 0, ByteArray(0))
                        }
                    } catch (_: Exception) {
                        break
                    }
                }
            }

            // Read encrypted frames
            while (running.get()) {
                val wire = ch.readMessage()
                val frame = WireCrypto.decryptInnerFrame(sessionKey!!, WireCrypto.DIR_PC_TO_PHONE, rxCounter, wire)
                rxCounter = frame.counter

                when (frame.type) {
                    WireCrypto.FRAME_PING -> sendEncryptedFrame(WireCrypto.FRAME_PONG, 0, ByteArray(0))
                    WireCrypto.FRAME_PONG -> {}
                    WireCrypto.FRAME_JSON_RPC -> {
                        val json = JSONObject(String(frame.payload, Charsets.UTF_8))
                        workerPool.execute { handleRpc(json) }
                    }
                    WireCrypto.FRAME_STREAM_START -> handleStreamStart(frame.streamId, frame.payload)
                    WireCrypto.FRAME_STREAM_CHUNK -> handleStreamChunk(frame.streamId, frame.payload)
                    WireCrypto.FRAME_STREAM_END -> handleStreamEnd(frame.streamId, frame.payload)
                }
            }
            true
        } catch (_: Exception) {
            false
        } finally {
            sessionActive.set(false)
            closeChannel()
            ch?.close()
            onStateChanged(false, "Отключено")
        }
    }

    private fun handleRpc(env: JSONObject) {
        val id = env.optString("id", "")
        val type = env.optString("type", "")
        val payload = env.optJSONObject("payload") ?: JSONObject()

        try {
            when (type) {
                "status.get" -> sendRpcReply(id, type, true, statusProvider.getStatusJson(UpdateManager.CURRENT_VERSION))
                "status.setRinger" -> {
                    val (ok, err) = statusProvider.setRingerMode(payload.optString("mode", "normal"))
                    sendRpcReply(id, type, ok, null, err)
                }
                "status.setDnd" -> {
                    val (ok, err) = statusProvider.setDnd(payload.optBoolean("enabled", false))
                    sendRpcReply(id, type, ok, null, err)
                }
                "status.findPhone" -> {
                    statusProvider.setFindPhone(payload.optBoolean("ring", true))
                    sendRpcReply(id, type, true, null)
                }
                "calls.list" -> sendRpcReply(id, type, true, callLogProvider.getCallLog(payload.optInt("limit", 50)))
                "calls.dial" -> {
                    callLogProvider.dial(payload.optString("number", ""))
                    sendRpcReply(id, type, true, null)
                }
                "sms.threads" -> sendRpcReply(id, type, true, smsProvider.getThreads(payload.optInt("limit", 80)))
                "sms.messages" -> sendRpcReply(id, type, true, smsProvider.getThreadMessages(payload.optLong("threadId"), payload.optInt("limit", 100)))
                "sms.send" -> {
                    val (ok, err) = smsProvider.sendSms(payload.optString("address"), payload.optString("body"))
                    sendRpcReply(id, type, ok, null, err)
                }
                "contacts.list" -> sendRpcReply(id, type, true, smsProvider.getContacts(payload.optInt("limit", 500)))
                "photos.albums" -> sendRpcReply(id, type, true, mediaProvider.getAlbums())
                "photos.list" -> sendRpcReply(id, type, true, mediaProvider.getPhotos(payload.optString("bucketId", ""), payload.optInt("offset", 0), payload.optInt("limit", 240)))
                "photos.thumb" -> {
                    val streamId = payload.optInt("streamId")
                    val mediaId = payload.optLong("mediaId")
                    sendRpcReply(id, type, true, null)
                    val bytes = mediaProvider.loadThumbnailJpeg(mediaId) ?: ByteArray(0)
                    streamBytesToPc(streamId, "thumb", "$mediaId.jpg", bytes)
                }
                "photos.full" -> {
                    val streamId = payload.optInt("streamId")
                    val mediaId = payload.optLong("mediaId")
                    val input = mediaProvider.openFullPhotoStream(mediaId)
                    if (input == null) {
                        sendRpcReply(id, type, false, null, "Фото недоступно")
                    } else {
                        sendRpcReply(id, type, true, null)
                        streamInputToPc(streamId, "photo", "$mediaId.jpg", 0L, input)
                    }
                }
                "clipboard.push" -> {
                    val text = payload.optString("text", "")
                    val sha = payload.optString("sha256", "")
                    if (!clipboardManager.isEcho(sha)) {
                        clipboardManager.applyRemoteText(text, sha)
                    }
                }
                "config.wanEndpoint" -> {
                    val wan = payload.optString("wanEndpoint", "").trim()
                    if (wan.isNotBlank()) {
                        prefs.wanEndpoint = wan
                    }
                }
                "files.list" -> sendRpcReply(id, type, true, fileProvider.listDirectory(payload.optString("path", "/Download")))
                "files.download" -> {
                    val streamId = payload.optInt("streamId")
                    val file = fileProvider.getFileForDownload(payload.optString("path", ""))
                    if (file == null) {
                        sendRpcReply(id, type, false, null, "Файл не найден")
                    } else {
                        sendRpcReply(id, type, true, null)
                        streamInputToPc(streamId, "file_to_pc", file.name, file.length(), FileInputStream(file))
                    }
                }
                else -> if (id.isNotBlank()) sendRpcReply(id, type, false, null, "Неизвестная команда: $type")
            }
        } catch (e: Exception) {
            if (id.isNotBlank()) sendRpcReply(id, type, false, null, e.message)
        }
    }

    private fun handleStreamStart(streamId: Int, payload: ByteArray) {
        try {
            val meta = JSONObject(String(payload, Charsets.UTF_8))
            val kind = meta.optString("kind", "file_to_phone")
            val name = meta.optString("name", "file.bin")
            val sha = meta.optString("sha256", "")
            val mime = meta.optString("mime", "application/octet-stream")

            if (kind == "apk_update") {
                val apkFile = UpdateManager.getUpdatesCacheFile(context, name)
                incomingStreams[streamId] = IncomingStream(kind, name, sha, FileOutputStream(apkFile), apkFile)
            } else {
                val (os, _) = fileProvider.createIncomingDownloadStream(name, mime)
                incomingStreams[streamId] = IncomingStream(kind, name, sha, os, null)
            }
        } catch (_: Exception) {
        }
    }

    private fun handleStreamChunk(streamId: Int, payload: ByteArray) {
        try {
            incomingStreams[streamId]?.out?.write(payload)
        } catch (_: Exception) {
        }
    }

    private fun handleStreamEnd(streamId: Int, payload: ByteArray) {
        val st = incomingStreams.remove(streamId) ?: return
        try {
            st.out.flush()
            st.out.close()
            if (st.kind == "apk_update" && st.apkFile != null && st.apkFile.exists()) {
                if (st.expectedSha.isNotBlank()) {
                    val actual = WireCrypto.sha256Hex(st.apkFile.readBytes())
                    if (!actual.equals(st.expectedSha, ignoreCase = true)) return
                }
                UpdateManager.launchInstallApk(context, st.apkFile)
            }
        } catch (_: Exception) {
        }
    }

    fun pushCurrentClipboardToPc(onlyIfChanged: Boolean = false): Boolean {
        val pair = if (onlyIfChanged) clipboardManager.readCurrentTextIfChanged() else clipboardManager.readCurrentText()
        if (pair == null) return false
        sendEvent("clipboard.push", JSONObject().apply {
            put("text", pair.first)
            put("sha256", pair.second)
            put("source", "phone")
        })
        return true
    }

    fun pushClipboardText(text: String) {
        if (text.isEmpty()) return
        val sha = WireCrypto.sha256Hex(text.toByteArray(Charsets.UTF_8))
        if (clipboardManager.isEcho(sha)) return
        sendEvent("clipboard.push", JSONObject().apply {
            put("text", text)
            put("sha256", sha)
            put("source", "phone")
        })
    }

    fun notifySyncRefresh() {
        sendEvent("sync.refresh", JSONObject())
    }

    fun notifyPhotoAdded(photoJson: JSONObject) {
        sendEvent("photos.added", photoJson)
    }

    fun sendUriToPc(uri: Uri) {
        workerPool.execute {
            try {
                var name = "shared_${System.currentTimeMillis()}"
                var size = 0L
                context.contentResolver.query(uri, null, null, null, null)?.use { c ->
                    if (c.moveToFirst()) {
                        val nIdx = c.getColumnIndex(OpenableColumns.DISPLAY_NAME)
                        val sIdx = c.getColumnIndex(OpenableColumns.SIZE)
                        if (nIdx >= 0) name = c.getString(nIdx) ?: name
                        if (sIdx >= 0) size = c.getLong(sIdx)
                    }
                }
                val input = context.contentResolver.openInputStream(uri) ?: return@execute
                streamInputToPc(streamIdGen.incrementAndGet(), "file_to_pc", name, size, input)
            } catch (_: Exception) {
            }
        }
    }

    private fun streamBytesToPc(streamId: Int, kind: String, name: String, bytes: ByteArray) {
        val start = JSONObject().apply {
            put("transferId", UUID.randomUUID().toString().take(8))
            put("kind", kind)
            put("name", name)
            put("size", bytes.size)
        }
        sendEncryptedFrame(WireCrypto.FRAME_STREAM_START, streamId, start.toString().toByteArray(Charsets.UTF_8))
        var offset = 0
        while (offset < bytes.size) {
            val len = minOf(65536, bytes.size - offset)
            sendEncryptedFrame(WireCrypto.FRAME_STREAM_CHUNK, streamId, bytes.copyOfRange(offset, offset + len))
            offset += len
        }
        sendEncryptedFrame(WireCrypto.FRAME_STREAM_END, streamId, """{"ok":true}""".toByteArray(Charsets.UTF_8))
    }

    private fun streamInputToPc(streamId: Int, kind: String, name: String, size: Long, input: InputStream) {
        input.use { stream ->
            val start = JSONObject().apply {
                put("transferId", UUID.randomUUID().toString().take(8))
                put("kind", kind)
                put("name", name)
                put("size", size)
            }
            sendEncryptedFrame(WireCrypto.FRAME_STREAM_START, streamId, start.toString().toByteArray(Charsets.UTF_8))
            val md = MessageDigest.getInstance("SHA-256")
            val buf = ByteArray(65536)
            var read: Int
            while (stream.read(buf).also { read = it } != -1) {
                val chunk = if (read == buf.size) buf else buf.copyOf(read)
                md.update(chunk)
                sendEncryptedFrame(WireCrypto.FRAME_STREAM_CHUNK, streamId, chunk)
            }
            val end = JSONObject().apply {
                put("ok", true)
                put("sha256", WireCrypto.toHex(md.digest()))
            }
            sendEncryptedFrame(WireCrypto.FRAME_STREAM_END, streamId, end.toString().toByteArray(Charsets.UTF_8))
        }
    }

    private fun sendRpcReply(id: String, type: String, ok: Boolean, payload: Any?, error: String? = null) {
        val obj = JSONObject().apply {
            put("id", id)
            put("type", type)
            put("ok", ok)
            if (payload != null) put("payload", payload)
            if (error != null) put("error", error)
        }
        sendEncryptedFrame(WireCrypto.FRAME_JSON_RPC, 0, obj.toString().toByteArray(Charsets.UTF_8))
    }

    fun sendEvent(type: String, payload: JSONObject) {
        val obj = JSONObject().apply {
            put("id", "")
            put("type", type)
            put("ok", true)
            put("payload", payload)
        }
        sendEncryptedFrame(WireCrypto.FRAME_JSON_RPC, 0, obj.toString().toByteArray(Charsets.UTF_8))
    }

    private fun sendEncryptedFrame(type: Byte, streamId: Int, payload: ByteArray) {
        val key = sessionKey ?: return
        val ch = activeChannel ?: return
        synchronized(writeLock) {
            try {
                val counter = txCounter.incrementAndGet()
                val enc = WireCrypto.encryptInnerFrame(key, WireCrypto.DIR_PHONE_TO_PC, counter, type, streamId, payload)
                ch.writeMessage(enc)
            } catch (_: Exception) {
                closeChannel()
            }
        }
    }

    private fun writePlainJson(dos: DataOutputStream, obj: JSONObject) {
        val bytes = obj.toString().toByteArray(Charsets.UTF_8)
        dos.writeInt(bytes.size)
        dos.write(bytes)
        dos.flush()
    }

    private fun readPlainJson(dis: DataInputStream): JSONObject {
        val len = dis.readInt()
        require(len in 1..65536) { "Invalid handshake frame size" }
        val buf = ByteArray(len)
        dis.readFully(buf)
        return JSONObject(String(buf, Charsets.UTF_8))
    }

    private fun parseHostPort(endpoint: String, defaultPort: Int): Pair<String, Int> {
        val trimmed = endpoint.trim()
        val idx = trimmed.lastIndexOf(':')
        return if (idx > 0 && idx < trimmed.length - 1) {
            trimmed.substring(0, idx) to (trimmed.substring(idx + 1).toIntOrNull() ?: defaultPort)
        } else {
            trimmed to defaultPort
        }
    }

    private fun closeChannel() {
        try { activeChannel?.close() } catch (_: Exception) {}
        activeChannel = null
        activeIsLan = false
        sessionKey = null
    }

    private fun closeSocket() = closeChannel()
}
