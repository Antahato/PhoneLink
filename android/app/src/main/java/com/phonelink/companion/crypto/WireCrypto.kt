package com.phonelink.companion.crypto

import java.nio.ByteBuffer
import java.security.MessageDigest
import java.security.SecureRandom
import javax.crypto.Cipher
import javax.crypto.Mac
import javax.crypto.spec.GCMParameterSpec
import javax.crypto.spec.SecretKeySpec

object WireCrypto {
    const val DIR_PC_TO_PHONE: Byte = 0x01
    const val DIR_PHONE_TO_PC: Byte = 0x02

    const val FRAME_JSON_RPC: Byte = 0x01
    const val FRAME_STREAM_START: Byte = 0x02
    const val FRAME_STREAM_CHUNK: Byte = 0x03
    const val FRAME_STREAM_END: Byte = 0x04
    const val FRAME_PING: Byte = 0x05
    const val FRAME_PONG: Byte = 0x06

    private const val NONCE_SIZE = 12
    private const val TAG_BITS = 128
    private val AUTH_SUFFIX = "phonelink-auth".toByteArray(Charsets.UTF_8)
    private val HKDF_INFO = "phonelink-v1-aes256gcm".toByteArray(Charsets.UTF_8)
    private val rng = SecureRandom()

    fun randomBytes(len: Int): ByteArray = ByteArray(len).also { rng.nextBytes(it) }

    fun toHex(bytes: ByteArray): String = bytes.joinToString("") { "%02x".format(it) }

    fun fromHex(hex: String): ByteArray {
        val clean = hex.trim()
        val out = ByteArray(clean.length / 2)
        for (i in out.indices) {
            out[i] = clean.substring(i * 2, i * 2 + 2).toInt(16).toByte()
        }
        return out
    }

    fun sha256Hex(bytes: ByteArray): String {
        val digest = MessageDigest.getInstance("SHA-256").digest(bytes)
        return toHex(digest)
    }

    fun hmacSha256(key: ByteArray, data: ByteArray): ByteArray {
        val mac = Mac.getInstance("HmacSHA256")
        mac.init(SecretKeySpec(key, "HmacSHA256"))
        return mac.doFinal(data)
    }

    fun computeAuthHmacHex(deviceToken: ByteArray, clientNonce: ByteArray, serverNonce: ByteArray): String {
        val msg = ByteArray(clientNonce.size + serverNonce.size + AUTH_SUFFIX.size)
        System.arraycopy(clientNonce, 0, msg, 0, clientNonce.size)
        System.arraycopy(serverNonce, 0, msg, clientNonce.size, serverNonce.size)
        System.arraycopy(AUTH_SUFFIX, 0, msg, clientNonce.size + serverNonce.size, AUTH_SUFFIX.size)
        return toHex(hmacSha256(deviceToken, msg))
    }

    /** RFC 5869 HKDF-SHA256 matching .NET HKDF.DeriveKey(SHA256, ikm, 32, salt, info). */
    fun deriveSessionKey(deviceToken: ByteArray, clientNonce: ByteArray, serverNonce: ByteArray): ByteArray {
        val salt = ByteArray(clientNonce.size + serverNonce.size)
        System.arraycopy(clientNonce, 0, salt, 0, clientNonce.size)
        System.arraycopy(serverNonce, 0, salt, clientNonce.size, serverNonce.size)
        // Extract
        val prk = hmacSha256(salt, deviceToken)
        // Expand (32 bytes = single block T(1))
        val infoWithCounter = ByteArray(HKDF_INFO.size + 1)
        System.arraycopy(HKDF_INFO, 0, infoWithCounter, 0, HKDF_INFO.size)
        infoWithCounter[HKDF_INFO.size] = 0x01
        return hmacSha256(prk, infoWithCounter)
    }

    private fun buildNonce(direction: Byte, counter: Long): ByteArray {
        val buf = ByteBuffer.allocate(NONCE_SIZE)
        buf.put(direction)
        buf.put(0)
        buf.put(0)
        buf.put(0)
        buf.putLong(counter)
        return buf.array()
    }

    fun encryptInnerFrame(
        sessionKey: ByteArray,
        direction: Byte,
        counter: Long,
        frameType: Byte,
        streamId: Int,
        payload: ByteArray
    ): ByteArray {
        val plain = ByteBuffer.allocate(5 + payload.size).apply {
            put(frameType)
            putInt(streamId)
            put(payload)
        }.array()

        val nonce = buildNonce(direction, counter)
        val cipher = Cipher.getInstance("AES/GCM/NoPadding")
        cipher.init(Cipher.ENCRYPT_MODE, SecretKeySpec(sessionKey, "AES"), GCMParameterSpec(TAG_BITS, nonce))
        val cipherAndTag = cipher.doFinal(plain)

        val out = ByteArray(NONCE_SIZE + cipherAndTag.size)
        System.arraycopy(nonce, 0, out, 0, NONCE_SIZE)
        System.arraycopy(cipherAndTag, 0, out, NONCE_SIZE, cipherAndTag.size)
        return out
    }

    data class DecryptedFrame(val type: Byte, val streamId: Int, val payload: ByteArray, val counter: Long)

    fun decryptInnerFrame(
        sessionKey: ByteArray,
        expectedDirection: Byte,
        lastAcceptedCounter: Long,
        wirePayload: ByteArray
    ): DecryptedFrame {
        require(wirePayload.size >= NONCE_SIZE + 5 + 16) { "Frame too short" }
        val nonce = wirePayload.copyOfRange(0, NONCE_SIZE)
        require(nonce[0] == expectedDirection) { "Invalid direction" }
        val counter = ByteBuffer.wrap(nonce, 4, 8).long
        require(counter > lastAcceptedCounter) { "Replay counter" }

        val cipher = Cipher.getInstance("AES/GCM/NoPadding")
        cipher.init(Cipher.DECRYPT_MODE, SecretKeySpec(sessionKey, "AES"), GCMParameterSpec(TAG_BITS, nonce))
        val plain = cipher.doFinal(wirePayload, NONCE_SIZE, wirePayload.size - NONCE_SIZE)

        val buf = ByteBuffer.wrap(plain)
        val type = buf.get()
        val streamId = buf.int
        val payload = if (plain.size > 5) plain.copyOfRange(5, plain.size) else ByteArray(0)
        return DecryptedFrame(type, streamId, payload, counter)
    }
}
