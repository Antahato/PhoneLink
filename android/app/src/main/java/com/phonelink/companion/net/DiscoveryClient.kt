package com.phonelink.companion.net

import android.content.Context
import android.net.wifi.WifiManager
import org.json.JSONObject
import java.net.DatagramPacket
import java.net.DatagramSocket
import java.net.Inet4Address
import java.net.InetAddress
import java.net.NetworkInterface

data class DiscoveredHost(
    val ip: String,
    val tcpPort: Int,
    val pcName: String,
    val hostId: String,
    val appVersion: String
)

object DiscoveryClient {
    const val DISCOVERY_PORT = 48249

    fun discover(context: Context? = null, timeoutMs: Int = 1800): List<DiscoveredHost> {
        val found = linkedMapOf<String, DiscoveredHost>()
        var socket: DatagramSocket? = null
        var multicastLock: WifiManager.MulticastLock? = null
        try {
            if (context != null) {
                val wm = context.applicationContext.getSystemService(Context.WIFI_SERVICE) as? WifiManager
                multicastLock = wm?.createMulticastLock("PhoneLinkDiscovery")?.apply {
                    setReferenceCounted(false)
                    acquire()
                }
            }

            socket = DatagramSocket().apply {
                broadcast = true
                soTimeout = 300
            }

            val targets = linkedSetOf<InetAddress>()
            try { targets.add(InetAddress.getByName("255.255.255.255")) } catch (_: Exception) {}
            try {
                val ifaces = NetworkInterface.getNetworkInterfaces()
                while (ifaces.hasMoreElements()) {
                    val ni = ifaces.nextElement()
                    if (!ni.isUp || ni.isLoopback) continue
                    for (ia in ni.interfaceAddresses) {
                        val addr = ia.address
                        val bcast = ia.broadcast
                        if (addr is Inet4Address && bcast != null) {
                            targets.add(bcast)
                        }
                    }
                }
            } catch (_: Exception) {}

            val req = """{"magic":"PHONELINK_DISCOVER","v":1}""".toByteArray(Charsets.UTF_8)
            fun sendBurst() {
                for (target in targets) {
                    try {
                        socket.send(DatagramPacket(req, req.size, target, DISCOVERY_PORT))
                    } catch (_: Exception) {}
                }
            }

            sendBurst()
            val startMs = System.currentTimeMillis()
            val deadline = startMs + timeoutMs
            var secondBurstSent = false
            val recvBuf = ByteArray(2048)

            while (System.currentTimeMillis() < deadline) {
                if (!secondBurstSent && found.isEmpty() && System.currentTimeMillis() - startMs >= 450) {
                    sendBurst()
                    secondBurstSent = true
                }
                try {
                    val resp = DatagramPacket(recvBuf, recvBuf.size)
                    socket.receive(resp)
                    val text = String(resp.data, 0, resp.length, Charsets.UTF_8)
                    val json = JSONObject(text)
                    if (json.optString("magic") == "PHONELINK_HOST") {
                        val ip = resp.address.hostAddress ?: continue
                        val port = json.optInt("tcpPort", 48250).let { if (it in 1..65535) it else 48250 }
                        found["$ip:$port"] = DiscoveredHost(
                            ip = ip,
                            tcpPort = port,
                            pcName = json.optString("pcName", "Windows PC"),
                            hostId = json.optString("hostId", ""),
                            appVersion = json.optString("appVersion", "1.0.0")
                        )
                    }
                } catch (_: Exception) {
                    // timeout slice
                }
            }
        } catch (_: Exception) {
        } finally {
            socket?.close()
            try { if (multicastLock?.isHeld == true) multicastLock.release() } catch (_: Exception) {}
        }
        return found.values.toList()
    }
}
