using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace PhoneLink.Windows.Protocol;

public enum FrameType : byte
{
    JsonRpc = 0x01,
    StreamStart = 0x02,
    StreamChunk = 0x03,
    StreamEnd = 0x04,
    Ping = 0x05,
    Pong = 0x06
}

public static class WireCrypto
{
    public const byte DirectionPcToPhone = 0x01;
    public const byte DirectionPhoneToPc = 0x02;
    public const int NonceSize = 12;
    public const int TagSize = 16;

    private static readonly byte[] AuthSuffix = Encoding.UTF8.GetBytes("phonelink-auth");
    private static readonly byte[] HkdfInfo = Encoding.UTF8.GetBytes("phonelink-v1-aes256gcm");

    public static byte[] RandomBytes(int length)
    {
        byte[] buf = new byte[length];
        RandomNumberGenerator.Fill(buf);
        return buf;
    }

    public static string ToHex(ReadOnlySpan<byte> data) => Convert.ToHexString(data).ToLowerInvariant();

    public static byte[] FromHex(string hex) => Convert.FromHexString(hex.Trim());

    public static string ComputeSha256Hex(ReadOnlySpan<byte> data)
    {
        Span<byte> hash = stackalloc byte[32];
        SHA256.HashData(data, hash);
        return ToHex(hash);
    }

    public static string ComputeAuthHmacHex(byte[] deviceToken, byte[] clientNonce, byte[] serverNonce)
    {
        byte[] msg = new byte[clientNonce.Length + serverNonce.Length + AuthSuffix.Length];
        Buffer.BlockCopy(clientNonce, 0, msg, 0, clientNonce.Length);
        Buffer.BlockCopy(serverNonce, 0, msg, clientNonce.Length, serverNonce.Length);
        Buffer.BlockCopy(AuthSuffix, 0, msg, clientNonce.Length + serverNonce.Length, AuthSuffix.Length);

        byte[] mac = HMACSHA256.HashData(deviceToken, msg);
        return ToHex(mac);
    }

    public static bool VerifyAuthHmac(byte[] deviceToken, byte[] clientNonce, byte[] serverNonce, string providedHex)
    {
        try
        {
            byte[] expected = FromHex(ComputeAuthHmacHex(deviceToken, clientNonce, serverNonce));
            byte[] provided = FromHex(providedHex);
            return CryptographicOperations.FixedTimeEquals(expected, provided);
        }
        catch
        {
            return false;
        }
    }

    public static byte[] DeriveSessionKey(byte[] deviceToken, byte[] clientNonce, byte[] serverNonce)
    {
        byte[] salt = new byte[clientNonce.Length + serverNonce.Length];
        Buffer.BlockCopy(clientNonce, 0, salt, 0, clientNonce.Length);
        Buffer.BlockCopy(serverNonce, 0, salt, clientNonce.Length, serverNonce.Length);
        return HKDF.DeriveKey(HashAlgorithmName.SHA256, deviceToken, 32, salt, HkdfInfo);
    }

    public static void BuildNonce(byte direction, ulong counter, Span<byte> nonce)
    {
        if (nonce.Length != NonceSize) throw new ArgumentException("Nonce must be 12 bytes");
        nonce[0] = direction;
        nonce[1] = 0;
        nonce[2] = 0;
        nonce[3] = 0;
        BinaryPrimitives.WriteUInt64BigEndian(nonce[4..12], counter);
    }

    /// <summary>
    /// Encrypts inner frame into [12-byte nonce][ciphertext][16-byte GCM tag].
    /// </summary>
    public static byte[] EncryptInnerFrame(byte[] sessionKey, byte direction, ulong counter, FrameType type, uint streamId, ReadOnlySpan<byte> payload)
    {
        byte[] plaintext = new byte[5 + payload.Length];
        plaintext[0] = (byte)type;
        BinaryPrimitives.WriteUInt32BigEndian(plaintext.AsSpan(1, 4), streamId);
        payload.CopyTo(plaintext.AsSpan(5));

        byte[] output = new byte[NonceSize + plaintext.Length + TagSize];
        Span<byte> nonce = output.AsSpan(0, NonceSize);
        BuildNonce(direction, counter, nonce);

        Span<byte> ciphertext = output.AsSpan(NonceSize, plaintext.Length);
        Span<byte> tag = output.AsSpan(NonceSize + plaintext.Length, TagSize);

        using var aes = new AesGcm(sessionKey, TagSize);
        aes.Encrypt(nonce, plaintext, ciphertext, tag);
        return output;
    }

    /// <summary>
    /// Decrypts [12-byte nonce][ciphertext][16-byte GCM tag] and verifies direction + monotonic counter.
    /// </summary>
    public static (FrameType Type, uint StreamId, byte[] Payload, ulong Counter) DecryptInnerFrame(
        byte[] sessionKey,
        byte expectedDirection,
        ulong lastAcceptedCounter,
        ReadOnlySpan<byte> wirePayload)
    {
        if (wirePayload.Length < NonceSize + 5 + TagSize)
        {
            throw new CryptographicException("Encrypted frame too short.");
        }

        ReadOnlySpan<byte> nonce = wirePayload[..NonceSize];
        if (nonce[0] != expectedDirection)
        {
            throw new CryptographicException("Invalid frame direction.");
        }

        ulong counter = BinaryPrimitives.ReadUInt64BigEndian(nonce[4..12]);
        if (counter <= lastAcceptedCounter)
        {
            throw new CryptographicException($"Replay or out-of-order frame counter ({counter} <= {lastAcceptedCounter}).");
        }

        int cipherLen = wirePayload.Length - NonceSize - TagSize;
        ReadOnlySpan<byte> ciphertext = wirePayload.Slice(NonceSize, cipherLen);
        ReadOnlySpan<byte> tag = wirePayload.Slice(NonceSize + cipherLen, TagSize);

        byte[] plaintext = new byte[cipherLen];
        using var aes = new AesGcm(sessionKey, TagSize);
        aes.Decrypt(nonce, ciphertext, tag, plaintext);

        FrameType type = (FrameType)plaintext[0];
        uint streamId = BinaryPrimitives.ReadUInt32BigEndian(plaintext.AsSpan(1, 4));
        byte[] payload = plaintext.Length > 5 ? plaintext[5..] : Array.Empty<byte>();
        return (type, streamId, payload, counter);
    }
}
