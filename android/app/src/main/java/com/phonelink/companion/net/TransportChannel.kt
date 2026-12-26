package com.phonelink.companion.net

import android.util.Base64
import java.io.*
import java.net.InetSocketAddress
import java.net.Socket
import java.net.URI
import java.nio.ByteBuffer
import java.security.SecureRandom
import javax.net.ssl.SSLSocket
import javax.net.ssl.SSLSocketFactory

interface TransportChannel {
    fun readMessage(): ByteArray
    fun writeMessage(data: ByteArray)
    fun close()
}

class RawTcpChannel(private val socket: Socket) : TransportChannel {
    private val dis = DataInputStream(BufferedInputStream(socket.getInputStream()))
    private val dos = DataOutputStream(BufferedOutputStream(socket.getOutputStream()))

    companion object {
        fun connect(host: String, port: Int, timeoutMs: Int = 3000): RawTcpChannel {
            val s = Socket()
            s.connect(InetSocketAddress(host, port), timeoutMs)
            s.tcpNoDelay = true
            return RawTcpChannel(s)
        }
    }

    override fun readMessage(): ByteArray {
        val len = dis.readInt()
        require(len in 1..(8 * 1024 * 1024)) { "Invalid frame length: $len" }
        val buf = ByteArray(len)
        dis.readFully(buf)
        return buf
    }

    override fun writeMessage(data: ByteArray) {
        dos.writeInt(data.size)
        dos.write(data)
        dos.flush()
    }

    override fun close() {
        try { socket.close() } catch (_: Exception) {}
    }
}

class WebSocketChannel private constructor(
    private val socket: Socket,
    private val dis: DataInputStream,
    private val dos: DataOutputStream
) : TransportChannel {

    private val rng = SecureRandom()

    companion object {
        fun connect(url: String, timeoutMs: Int = 6000): WebSocketChannel {
            val uri = URI(url.trim())
            val isTls = uri.scheme.equals("wss", true) || uri.scheme.equals("https", true)
            val host = uri.host ?: throw IllegalArgumentException("Invalid WebSocket URL: $url")
            val port = if (uri.port > 0) uri.port else if (isTls) 443 else 80
            val path = uri.rawPath?.ifBlank { "/ws" } ?: "/ws"

            val rawSocket = Socket()
            rawSocket.connect(InetSocketAddress(host, port), timeoutMs)
            rawSocket.tcpNoDelay = true

            val socket: Socket = if (isTls) {
                val factory = SSLSocketFactory.getDefault() as SSLSocketFactory
                val ssl = factory.createSocket(rawSocket, host, port, true) as SSLSocket
                ssl.startHandshake()
                ssl
            } else {
                rawSocket
            }

            val dis = DataInputStream(BufferedInputStream(socket.getInputStream()))
            val dos = DataOutputStream(BufferedOutputStream(socket.getOutputStream()))

            val keyBytes = ByteArray(16).also { SecureRandom().nextBytes(it) }
            val wsKey = Base64.encodeToString(keyBytes, Base64.NO_WRAP)
            val req = "GET $path HTTP/1.1\r\n" +
                "Host: $host\r\n" +
                "Upgrade: websocket\r\n" +
                "Connection: Upgrade\r\n" +
                "Sec-WebSocket-Key: $wsKey\r\n" +
                "Sec-WebSocket-Version: 13\r\n\r\n"
            dos.write(req.toByteArray(Charsets.US_ASCII))
            dos.flush()

            // Read HTTP 101 response headers
            val statusLine = readHeaderLine(dis) ?: throw EOFException("Closed during WS handshake")
            if (!statusLine.contains(" 101 ")) {
                socket.close()
                throw IOException("WebSocket upgrade failed: $statusLine")
            }
            while (true) {
                val line = readHeaderLine(dis) ?: throw EOFException("Truncated WS headers")
                if (line.isEmpty()) break
            }

            return WebSocketChannel(socket, dis, dos)
        }

        private fun readHeaderLine(dis: DataInputStream): String? {
            val sb = StringBuilder()
            while (true) {
                val b = dis.read()
                if (b == -1) return if (sb.isEmpty()) null else sb.toString()
                if (b == '\n'.code) {
                    if (sb.isNotEmpty() && sb[sb.length - 1] == '\r') sb.deleteCharAt(sb.length - 1)
                    return sb.toString()
                }
                sb.append(b.toChar())
            }
        }
    }

    override fun readMessage(): ByteArray {
        val acc = ByteArrayOutputStream()
        while (true) {
            val b0 = dis.readUnsignedByte()
            val b1 = dis.readUnsignedByte()
            val fin = (b0 and 0x80) != 0
            val opcode = b0 and 0x0F
            val masked = (b1 and 0x80) != 0
            var len = (b1 and 0x7F).toLong()
            if (len == 126L) {
                len = dis.readUnsignedShort().toLong()
            } else if (len == 127L) {
                len = dis.readLong()
            }
            require(len in 0..(8 * 1024 * 1024)) { "Invalid WS frame size: $len" }

            val maskKey = if (masked) ByteArray(4).also { dis.readFully(it) } else null
            val payload = ByteArray(len.toInt())
            if (payload.isNotEmpty()) {
                dis.readFully(payload)
                if (maskKey != null) {
                    for (i in payload.indices) {
                        payload[i] = (payload[i].toInt() xor maskKey[i and 3].toInt()).toByte()
                    }
                }
            }

            when (opcode) {
                0x08 -> throw EOFException("WebSocket closed by server")
                0x09 -> sendMaskedFrame(0x0A, payload) // Ping -> Pong
                0x0A -> {} // Pong
                0x00, 0x01, 0x02 -> {
                    acc.write(payload)
                    if (fin) return acc.toByteArray()
                }
            }
        }
    }

    override fun writeMessage(data: ByteArray) {
        sendMaskedFrame(0x02, data)
    }

    @Synchronized
    private fun sendMaskedFrame(opcode: Int, data: ByteArray) {
        val mask = ByteArray(4).also { rng.nextBytes(it) }
        dos.writeByte(0x80 or (opcode and 0x0F))
        when {
            data.size < 126 -> dos.writeByte(0x80 or data.size)
            data.size <= 65535 -> {
                dos.writeByte(0x80 or 126)
                dos.writeShort(data.size)
            }
            else -> {
                dos.writeByte(0x80 or 127)
                dos.writeLong(data.size.toLong())
            }
        }
        dos.write(mask)
        val masked = ByteArray(data.size)
        for (i in data.indices) {
            masked[i] = (data[i].toInt() xor mask[i and 3].toInt()).toByte()
        }
        dos.write(masked)
        dos.flush()
    }

    override fun close() {
        try { socket.close() } catch (_: Exception) {}
    }
}
