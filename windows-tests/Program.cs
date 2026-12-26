using System.Buffers.Binary;
using System.IO;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using PhoneLink.Windows.Cache;
using PhoneLink.Windows.Config;
using PhoneLink.Windows.Network;
using PhoneLink.Windows.Protocol;
using PhoneLink.Windows.Services;

int passed = 0;
int failed = 0;

void Assert(bool condition, string name)
{
    if (condition)
    {
        Console.WriteLine($"  [PASS] {name}");
        passed++;
    }
    else
    {
        Console.WriteLine($"  [FAIL] {name}");
        failed++;
    }
}

Console.WriteLine("=== PhoneLink Automated Test Suite ===");

// 1. WireCrypto tests
{
    byte[] token = WireCrypto.RandomBytes(32);
    byte[] cNonce = WireCrypto.RandomBytes(16);
    byte[] sNonce = WireCrypto.RandomBytes(16);

    string mac = WireCrypto.ComputeAuthHmacHex(token, cNonce, sNonce);
    Assert(WireCrypto.VerifyAuthHmac(token, cNonce, sNonce, mac), "HMAC-SHA256 auth verification succeeds");
    Assert(!WireCrypto.VerifyAuthHmac(token, cNonce, sNonce, "00" + mac[2..]), "HMAC-SHA256 rejects tampered proof");

    byte[] key = WireCrypto.DeriveSessionKey(token, cNonce, sNonce);
    Assert(key.Length == 32, "HKDF-SHA256 derives 32-byte AES-256 key");

    byte[] payload = Encoding.UTF8.GetBytes("{\"hello\":\"world\"}");
    byte[] wire = WireCrypto.EncryptInnerFrame(key, WireCrypto.DirectionPcToPhone, 1, FrameType.JsonRpc, 42, payload);
    var dec = WireCrypto.DecryptInnerFrame(key, WireCrypto.DirectionPcToPhone, 0, wire);
    Assert(dec.Type == FrameType.JsonRpc && dec.StreamId == 42 && dec.Payload.SequenceEqual(payload), "AES-256-GCM encrypt/decrypt roundtrip");

    bool replayBlocked = false;
    try { WireCrypto.DecryptInnerFrame(key, WireCrypto.DirectionPcToPhone, 1, wire); }
    catch (CryptographicException) { replayBlocked = true; }
    Assert(replayBlocked, "Replay counter protection blocks duplicate counter");

    bool dirBlocked = false;
    try { WireCrypto.DecryptInnerFrame(key, WireCrypto.DirectionPhoneToPc, 0, wire); }
    catch (CryptographicException) { dirBlocked = true; }
    Assert(dirBlocked, "Direction isolation blocks swapped direction");

    wire[^1] ^= 0xFF;
    bool tamperBlocked = false;
    try { WireCrypto.DecryptInnerFrame(key, WireCrypto.DirectionPcToPhone, 0, wire); }
    catch (CryptographicException) { tamperBlocked = true; }
    Assert(tamperBlocked, "GCM tag rejects tampered ciphertext");
}

// 2. AppSettings default downloads folder rule
{
    string defaultDir = AppSettings.GetDefaultDownloadsDirectory();
    if (Directory.Exists(@"D:\"))
    {
        Assert(defaultDir == @"D:\Завантаження\PhoneLink", "Default downloads directory uses D:\\Завантаження\\PhoneLink");
    }
    else
    {
        Assert(!defaultDir.Contains(@"\Downloads", StringComparison.OrdinalIgnoreCase), "Default downloads directory avoids %USERPROFILE%\\Downloads");
    }
}

// 3. LocalCacheStore roundtrip
{
    string tmpDir = Path.Combine(Path.GetTempPath(), "phonelink_cache_test_" + Guid.NewGuid().ToString("N"));
    try
    {
        var cache = new LocalCacheStore(tmpDir);
        var status = new PhoneStatusDto { BatteryPercent = 87, IsCharging = true, DeviceModel = "Samsung A16" };
        cache.SaveJson("status", status);
        var loaded = cache.LoadJson<PhoneStatusDto>("status");
        Assert(loaded?.BatteryPercent == 87 && loaded.DeviceModel == "Samsung A16", "LocalCacheStore JSON roundtrip");

        byte[] thumb = [1, 2, 3, 4, 5, 6];
        cache.SaveThumbnailBytes(101, 1700000000, thumb);
        Assert(cache.TryGetThumbnailBytes(101, 1700000000, out var readThumb) && readThumb.SequenceEqual(thumb), "LocalCacheStore thumbnail roundtrip");
    }
    finally
    {
        if (Directory.Exists(tmpDir)) Directory.Delete(tmpDir, true);
    }
}

// 4. GitHubUpdateService SemVer & JSON parsing
{
    Assert(GitHubUpdateService.IsNewerVersion("v1.1.0", "1.0.0"), "SemVer detects newer minor version");
    Assert(!GitHubUpdateService.IsNewerVersion("v1.0.0", "1.0.0"), "SemVer ignores identical version");
    Assert(GitHubUpdateService.IsValidRepo("Antahato/PhoneLink"), "Repo format validation accepts owner/repo");
    Assert(!GitHubUpdateService.IsValidRepo("invalid repo"), "Repo format validation rejects invalid string");

    string fakeRelease = """
    {
      "tag_name": "v1.2.0",
      "body": "Bug fixes",
      "html_url": "https://github.com/Antahato/PhoneLink/releases/tag/v1.2.0",
      "assets": [
        { "name": "PhoneLink-windows.zip", "browser_download_url": "https://github.com/Antahato/PhoneLink/releases/download/v1.2.0/PhoneLink-windows.zip", "size": 123456 }
      ]
    }
    """;
    var parsed = GitHubUpdateService.ParseReleaseJson(fakeRelease, "1.0.0");
    Assert(parsed.Success && parsed.UpdateAvailable && parsed.Update?.LatestVersion == "1.2.0", "GitHub release JSON parsing selects windows zip");
}

// 5. ScrcpyService argument builder
{
    var cliArgs = ScrcpyService.BuildScrcpyArgs("192.168.1.50:5555", new ScrcpyLaunchOptions("Fast", false, true, true, true, true));
    Assert(cliArgs.Contains("-s") && cliArgs.Contains("192.168.1.50:5555") && cliArgs.Contains("--max-size=1280") && cliArgs.Contains("--no-audio") && cliArgs.Contains("--turn-screen-off"), "ScrcpyService builds expected CLI arguments");
}

// 6. End-to-end Loopback TCP Pairing + Encrypted RPC + Binary Stream
{
    var settings = new AppSettings
    {
        TcpPort = 0, // ephemeral free port
        WsTunnelPort = 0,
        PairingPin = "654321",
        PairedDevices = new(),
        PersistEnabled = false
    };
    using var server = new PhoneLinkServer(settings);
    server.Start();
    int port = server.BoundPort;

    // 6a. Invalid PIN rejected
    using (var badClient = new TcpClient("127.0.0.1", port))
    {
        var ns = badClient.GetStream();
        await WritePlainJsonAsync(ns, new { op = "pair", deviceId = "dev1", deviceName = "Galaxy A16", pin = "000000", clientNonce = WireCrypto.ToHex(WireCrypto.RandomBytes(16)) });
        using var resp = await ReadPlainJsonAsync(ns);
        Assert(resp.RootElement.GetProperty("op").GetString() == "pair_err", "Loopback pairing rejects wrong PIN");
    }

    // 6b. Valid PIN pairing -> encrypted session -> RPC roundtrip
    var connectedTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
    server.ConnectionChanged += e => { if (e.IsConnected) connectedTcs.TrySetResult(true); };

    using (var client = new TcpClient("127.0.0.1", port))
    {
        var ns = client.GetStream();
        byte[] cNonce = WireCrypto.RandomBytes(16);
        await WritePlainJsonAsync(ns, new { op = "pair", deviceId = "dev1", deviceName = "Galaxy A16", pin = "654321", clientNonce = WireCrypto.ToHex(cNonce) });
        using var resp = await ReadPlainJsonAsync(ns);
        Assert(resp.RootElement.GetProperty("op").GetString() == "pair_ok", "Loopback pairing accepts valid PIN");

        byte[] token = WireCrypto.FromHex(resp.RootElement.GetProperty("deviceToken").GetString()!);
        byte[] sNonce = WireCrypto.FromHex(resp.RootElement.GetProperty("serverNonce").GetString()!);
        byte[] sessionKey = WireCrypto.DeriveSessionKey(token, cNonce, sNonce);

        await connectedTcs.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert(server.IsConnected && server.ConnectedDeviceName == "Galaxy A16", "Server registers connected encrypted session");

        // Send status.update event from phone -> server
        var statusReceivedTcs = new TaskCompletionSource<PhoneStatusDto>(TaskCreationOptions.RunContinuationsAsynchronously);
        server.StatusUpdated += st => statusReceivedTcs.TrySetResult(st);

        byte[] evPayload = JsonSerializer.SerializeToUtf8Bytes(new
        {
            id = "",
            type = "status.update",
            ok = true,
            payload = new { batteryPercent = 93, isCharging = false, deviceModel = "Samsung Galaxy A16" }
        }, JsonDefaults.Options);

        byte[] enc = WireCrypto.EncryptInnerFrame(sessionKey, WireCrypto.DirectionPhoneToPc, 1, FrameType.JsonRpc, 0, evPayload);
        byte[] hdr = new byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(hdr, (uint)enc.Length);
        await ns.WriteAsync(hdr);
        await ns.WriteAsync(enc);
        await ns.FlushAsync();

        var receivedStatus = await statusReceivedTcs.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert(receivedStatus.BatteryPercent == 93 && receivedStatus.DeviceModel == "Samsung Galaxy A16", "Encrypted event delivery over loopback TCP");
    }

    // 6c. End-to-end WebSocket (Cloudflare Tunnel WAN) loopback pairing + encrypted event
    using (var ws = new ClientWebSocket())
    {
        await ws.ConnectAsync(new Uri($"ws://127.0.0.1:{server.BoundWsPort}/ws"), CancellationToken.None);
        byte[] cNonce = WireCrypto.RandomBytes(16);
        byte[] pairReq = JsonSerializer.SerializeToUtf8Bytes(new { op = "pair", deviceId = "dev_ws", deviceName = "Galaxy S26 Ultra", pin = "654321", clientNonce = WireCrypto.ToHex(cNonce) }, JsonDefaults.Options);
        await ws.SendAsync(pairReq, WebSocketMessageType.Binary, true, CancellationToken.None);

        byte[] rbuf = new byte[4096];
        var res = await ws.ReceiveAsync(rbuf, CancellationToken.None);
        using var resp = JsonDocument.Parse(rbuf.AsMemory(0, res.Count));
        Assert(resp.RootElement.GetProperty("op").GetString() == "pair_ok", "WebSocket WAN pairing accepts valid PIN");

        byte[] token = WireCrypto.FromHex(resp.RootElement.GetProperty("deviceToken").GetString()!);
        byte[] sNonce = WireCrypto.FromHex(resp.RootElement.GetProperty("serverNonce").GetString()!);
        byte[] sessionKey = WireCrypto.DeriveSessionKey(token, cNonce, sNonce);

        var wsStatusTcs = new TaskCompletionSource<PhoneStatusDto>(TaskCreationOptions.RunContinuationsAsynchronously);
        server.StatusUpdated += st => wsStatusTcs.TrySetResult(st);

        byte[] evPayload = JsonSerializer.SerializeToUtf8Bytes(new
        {
            id = "",
            type = "status.update",
            ok = true,
            payload = new { batteryPercent = 81, isCharging = true, deviceModel = "SM-S948B" }
        }, JsonDefaults.Options);
        byte[] enc = WireCrypto.EncryptInnerFrame(sessionKey, WireCrypto.DirectionPhoneToPc, 1, FrameType.JsonRpc, 0, evPayload);
        await ws.SendAsync(enc, WebSocketMessageType.Binary, true, CancellationToken.None);

        var wsStatus = await wsStatusTcs.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert(wsStatus.BatteryPercent == 81 && !server.IsLanConnection, "Encrypted event delivery over WebSocket WAN tunnel");
    }
}

Console.WriteLine($"\nResult: {passed} passed, {failed} failed.");
return failed == 0 ? 0 : 1;

static async Task WritePlainJsonAsync(NetworkStream ns, object obj)
{
    byte[] body = JsonSerializer.SerializeToUtf8Bytes(obj, JsonDefaults.Options);
    byte[] frame = new byte[4 + body.Length];
    BinaryPrimitives.WriteUInt32BigEndian(frame.AsSpan(0, 4), (uint)body.Length);
    Buffer.BlockCopy(body, 0, frame, 4, body.Length);
    await ns.WriteAsync(frame);
    await ns.FlushAsync();
}

static async Task<JsonDocument> ReadPlainJsonAsync(NetworkStream ns)
{
    byte[] lenBuf = new byte[4];
    await ns.ReadExactlyAsync(lenBuf);
    int len = (int)BinaryPrimitives.ReadUInt32BigEndian(lenBuf);
    byte[] body = new byte[len];
    await ns.ReadExactlyAsync(body);
    return JsonDocument.Parse(body);
}
