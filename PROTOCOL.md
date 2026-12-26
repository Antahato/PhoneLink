# PhoneLink Wire Protocol v1

Single-port multiplexed encrypted protocol designed for both **Local Wi-Fi (LAN)** and **Internet (WAN)** connections (Playit.gg TCP tunnel, Tailscale, ZeroTier, WireGuard, or router port-forwarding).

## Architecture
- **PC (Windows C# WPF)** acts as the TCP server listening on `0.0.0.0:48250` (configurable) and UDP LAN discovery responder on `48249`.
- **Phone (Android Kotlin)** initiates outbound TCP connections — tries discovered LAN IP first (fast 2s timeout), then falls back to configured WAN `host:port`. Because the phone connects outbound, mobile CGNAT never blocks WAN connectivity.

## 1. LAN Auto-Discovery (UDP 48249)
Phone broadcasts UTF-8 JSON to `255.255.255.255:48249`:
```json
{"magic":"PHONELINK_DISCOVER","v":1}
```
PC replies directly to sender:
```json
{
  "magic": "PHONELINK_HOST",
  "v": 1,
  "pcName": "MY-PC",
  "tcpPort": 48250,
  "hostId": "uuid",
  "appVersion": "1.0.0"
}
```

## 2. Handshake (Plaintext JSON, 4-byte Big-Endian Length Prefix)
Each handshake message is `[4-byte big-endian uint32 length][UTF-8 JSON]`.

### Pairing Mode (First-time)
1. Phone → PC:
   `{"op":"pair","deviceId":"<uuid>","deviceName":"Samsung Galaxy A16","pin":"123456","clientNonce":"<hex32>"}`
2. PC verifies 6-digit `pin`, generates 256-bit `deviceToken` (`<hex64>`), saves paired device, replies:
   `{"op":"pair_ok","deviceToken":"<hex64>","serverNonce":"<hex32>","pcName":"MY-PC","appVersion":"1.0.0"}`
   (or `{"op":"pair_err","error":"Неверный PIN"}`).

### Authenticated Reconnect Mode
1. Phone → PC:
   `{"op":"auth_hello","deviceId":"<uuid>","clientNonce":"<hex32>"}`
2. PC looks up `deviceToken` for `deviceId`, generates 16-byte `serverNonce` (`<hex32>`), replies:
   `{"op":"auth_challenge","serverNonce":"<hex32>"}` (or `{"op":"auth_err","error":"Устройство не сопряжено"}`).
3. Phone computes `hmac = HMAC-SHA256(key = deviceTokenBytes, data = clientNonceBytes || serverNonceBytes || UTF8("phonelink-auth"))` and sends:
   `{"op":"auth_proof","hmac":"<hex64>"}`
4. PC verifies HMAC in constant time and replies:
   `{"op":"auth_ok","pcName":"MY-PC","appVersion":"1.0.0"}` (or `{"op":"auth_err","error":"Ошибка подписи"}`).

## 3. Session Encryption (AES-256-GCM)
Both sides derive a 32-byte session key using **HKDF-SHA256**:
- `IKM` = `deviceTokenBytes` (32 bytes)
- `Salt` = `clientNonceBytes || serverNonceBytes` (32 bytes)
- `Info` = UTF-8 `"phonelink-v1-aes256gcm"`
- `Output Length` = 32 bytes

Every post-auth frame on the wire is:
```
[4-byte big-endian totalLen][12-byte nonce][ciphertext][16-byte GCM tag]
```
where `totalLen = 12 + ciphertext.Length + 16`.

### Nonce Layout (12 bytes)
- Byte 0: Direction (`0x01` = PC → Phone, `0x02` = Phone → PC)
- Bytes 1..3: `0x00, 0x00, 0x00`
- Bytes 4..11: 64-bit big-endian monotonic counter starting at `1`

## 4. Multiplexed Inner Frame
Decrypted plaintext is:
```
[1-byte frameType][4-byte big-endian uint32 streamId][payloadBytes]
```

| `frameType` | Name | Description |
|---|---|---|
| `0x01` | `JsonRpc` | UTF-8 JSON `{"id":"...","type":"...","ok":true,"error":null,"payload":{...}}` |
| `0x02` | `StreamStart` | UTF-8 JSON metadata (`transferId`, `kind`, `name`, `size`, `sha256`, `mime`, `mediaId`) |
| `0x03` | `StreamChunk` | Raw binary chunk (up to 64 KB) |
| `0x04` | `StreamEnd` | UTF-8 JSON `{"ok":true,"sha256":"...","error":null}` |
| `0x05` | `Ping` | Keepalive ping (every 15s) |
| `0x06` | `Pong` | Keepalive pong |

## 5. RPC Methods & Push Events
- `status.get` / event `status.update`
- `status.setRinger` (`normal|vibrate|silent`), `status.setDnd` (`enabled`), `status.findPhone` (`ring: true|false`)
- `calls.list`, `calls.dial` (`number`)
- `sms.threads`, `sms.messages` (`threadId`, `limit`), `sms.send` (`address`, `body`), `contacts.list`
- event `sms.received`
- `photos.albums`, `photos.list` (`bucketId`, `offset`, `limit`), `photos.thumb` (`mediaId`, `streamId`), `photos.full` (`mediaId`, `streamId`)
- event `photos.added`
- `clipboard.push` (`text`, `sha256`) — bidirectional
- `files.list` (`path`), `files.download` (`path`, `streamId`)
- Binary streams initiated by PC (`kind="file_to_phone"`, `kind="apk_update"`) or Phone (`kind="file_to_pc"`, `kind="thumb"`, `kind="photo"`).
