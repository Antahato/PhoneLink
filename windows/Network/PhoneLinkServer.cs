using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using PhoneLink.Windows.Config;
using PhoneLink.Windows.Protocol;
using PhoneLink.Windows.Services;

namespace PhoneLink.Windows.Network;

public sealed record ConnectionStateChangedEventArgs(
    bool IsConnected,
    string DeviceId,
    string DeviceName,
    string RemoteEndpoint,
    bool IsLanConnection
);

public sealed record IncomingFileSavedEventArgs(
    string FileName,
    string SavedPath,
    long SizeBytes
);

internal interface ITransportChannel : IDisposable
{
    string RemoteEndpoint { get; }
    bool IsLan { get; }
    Task<byte[]?> ReadMessageAsync(CancellationToken ct);
    Task WriteMessageAsync(byte[] data, CancellationToken ct);
}

internal sealed class TcpLengthPrefixedChannel : ITransportChannel
{
    private const int MaxFrameBytes = 8 * 1024 * 1024;
    private readonly TcpClient _client;
    private readonly NetworkStream _stream;

    public string RemoteEndpoint { get; }
    public bool IsLan { get; }

    public TcpLengthPrefixedChannel(TcpClient client, string remoteEndpoint, bool isLan)
    {
        _client = client;
        _stream = client.GetStream();
        RemoteEndpoint = remoteEndpoint;
        IsLan = isLan;
    }

    public async Task<byte[]?> ReadMessageAsync(CancellationToken ct)
    {
        byte[] lenBuf = new byte[4];
        if (!await ReadExactAsync(_stream, lenBuf, ct)) return null;
        int len = (int)BinaryPrimitives.ReadUInt32BigEndian(lenBuf);
        if (len <= 0 || len > MaxFrameBytes) return null;
        byte[] buf = new byte[len];
        if (!await ReadExactAsync(_stream, buf, ct)) return null;
        return buf;
    }

    public async Task WriteMessageAsync(byte[] data, CancellationToken ct)
    {
        byte[] hdr = new byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(hdr, (uint)data.Length);
        await _stream.WriteAsync(hdr, ct);
        await _stream.WriteAsync(data, ct);
        await _stream.FlushAsync(ct);
    }

    private static async Task<bool> ReadExactAsync(Stream stream, byte[] buffer, CancellationToken ct)
    {
        int offset = 0;
        while (offset < buffer.Length)
        {
            int read = await stream.ReadAsync(buffer.AsMemory(offset, buffer.Length - offset), ct);
            if (read == 0) return false;
            offset += read;
        }
        return true;
    }

    public void Dispose()
    {
        try { _client.Close(); } catch { }
        _client.Dispose();
    }
}

internal sealed class WebSocketTransportChannel : ITransportChannel
{
    private const int MaxFrameBytes = 8 * 1024 * 1024;
    private readonly TcpClient _client;
    private readonly WebSocket _ws;

    public string RemoteEndpoint { get; }
    public bool IsLan => false;

    public WebSocketTransportChannel(TcpClient client, WebSocket ws, string remoteEndpoint)
    {
        _client = client;
        _ws = ws;
        RemoteEndpoint = remoteEndpoint;
    }

    public async Task<byte[]?> ReadMessageAsync(CancellationToken ct)
    {
        using var ms = new MemoryStream();
        byte[] buf = new byte[65536];
        while (true)
        {
            var res = await _ws.ReceiveAsync(buf, ct);
            if (res.MessageType == WebSocketMessageType.Close) return null;
            if (res.Count > 0)
            {
                if (ms.Length + res.Count > MaxFrameBytes) return null;
                ms.Write(buf, 0, res.Count);
            }
            if (res.EndOfMessage) return ms.ToArray();
        }
    }

    public async Task WriteMessageAsync(byte[] data, CancellationToken ct)
    {
        await _ws.SendAsync(data, WebSocketMessageType.Binary, endOfMessage: true, ct);
    }

    public void Dispose()
    {
        try { _ws.Dispose(); } catch { }
        try { _client.Close(); } catch { }
        _client.Dispose();
    }
}

public sealed class PhoneLinkServer : IDisposable
{
    private const int ChunkSize = 65536;
    private const string WsMagicGuid = "258EAFA5-E914-47DA-95CA-C5AB0DC85B11";

    private readonly AppSettings _settings;
    private TcpListener? _listener;
    private TcpListener? _wsListener;
    private CancellationTokenSource? _cts;

    private readonly object _sessionLock = new();
    private ActiveSession? _session;
    private int _nextStreamId = 1;

    public bool IsConnected => _session is not null;
    public string ConnectedDeviceName => _session?.DeviceName ?? "";
    public string ConnectedDeviceId => _session?.DeviceId ?? "";
    public bool IsLanConnection => _session?.IsLan ?? false;

    public event Action<ConnectionStateChangedEventArgs>? ConnectionChanged;
    public event Action<PhoneStatusDto>? StatusUpdated;
    public event Action<SmsMessageDto>? SmsReceived;
    public event Action<PhotoItemDto>? PhotoAdded;
    public event Action<ClipboardItemDto>? ClipboardReceived;
    public event Action? SyncRefreshRequested;
    public event Action<IncomingFileSavedEventArgs>? FileReceived;
    public event Action<string, string, long, long>? TransferProgressChanged;

    public PhoneLinkServer(AppSettings settings)
    {
        _settings = settings;
    }

    public void Start()
    {
        if (_cts is not null) return;
        _cts = new CancellationTokenSource();

        _listener = new TcpListener(IPAddress.Any, _settings.TcpPort);
        _listener.Start();
        _ = Task.Run(() => AcceptTcpLoopAsync(_cts.Token));

        _wsListener = new TcpListener(IPAddress.Loopback, _settings.WsTunnelPort);
        _wsListener.Start();
        _ = Task.Run(() => AcceptWsLoopAsync(_cts.Token));
    }

    public int BoundPort => (_listener?.LocalEndpoint as IPEndPoint)?.Port ?? _settings.TcpPort;
    public int BoundWsPort => (_wsListener?.LocalEndpoint as IPEndPoint)?.Port ?? _settings.WsTunnelPort;

    private async Task AcceptTcpLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested && _listener is not null)
        {
            TcpClient? client = null;
            try
            {
                client = await _listener.AcceptTcpClientAsync(ct);
                client.NoDelay = true;
                var remoteEp = client.Client.RemoteEndPoint as IPEndPoint;
                bool isLan = remoteEp is not null && IsPrivateAddress(remoteEp.Address);
                var channel = new TcpLengthPrefixedChannel(client, remoteEp?.ToString() ?? "", isLan);
                _ = Task.Run(() => HandleChannelAsync(channel, ct), ct);
            }
            catch (OperationCanceledException)
            {
                client?.Dispose();
                break;
            }
            catch
            {
                client?.Dispose();
            }
        }
    }

    private async Task AcceptWsLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested && _wsListener is not null)
        {
            TcpClient? client = null;
            try
            {
                client = await _wsListener.AcceptTcpClientAsync(ct);
                client.NoDelay = true;
                _ = Task.Run(() => HandleWsUpgradeAsync(client, ct), ct);
            }
            catch (OperationCanceledException)
            {
                client?.Dispose();
                break;
            }
            catch
            {
                client?.Dispose();
            }
        }
    }

    private async Task HandleWsUpgradeAsync(TcpClient client, CancellationToken ct)
    {
        try
        {
            var stream = client.GetStream();
            string headersText = await ReadHttpHeadersAsync(stream, ct);
            if (string.IsNullOrEmpty(headersText)) { client.Dispose(); return; }

            string? wsKey = null;
            foreach (string line in headersText.Split("\r\n", StringSplitOptions.RemoveEmptyEntries))
            {
                int colon = line.IndexOf(':');
                if (colon > 0 && line[..colon].Trim().Equals("Sec-WebSocket-Key", StringComparison.OrdinalIgnoreCase))
                {
                    wsKey = line[(colon + 1)..].Trim();
                    break;
                }
            }

            if (string.IsNullOrEmpty(wsKey))
            {
                byte[] okResp = Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nContent-Type: text/plain\r\nContent-Length: 12\r\nConnection: close\r\n\r\nPhoneLink OK");
                await stream.WriteAsync(okResp, ct);
                client.Dispose();
                return;
            }

            string accept = Convert.ToBase64String(SHA1.HashData(Encoding.ASCII.GetBytes(wsKey + WsMagicGuid)));
            string upgradeResp =
                "HTTP/1.1 101 Switching Protocols\r\n" +
                "Upgrade: websocket\r\n" +
                "Connection: Upgrade\r\n" +
                $"Sec-WebSocket-Accept: {accept}\r\n\r\n";
            await stream.WriteAsync(Encoding.ASCII.GetBytes(upgradeResp), ct);
            await stream.FlushAsync(ct);

            var ws = WebSocket.CreateFromStream(stream, isServer: true, subProtocol: null, keepAliveInterval: TimeSpan.FromSeconds(15));
            var channel = new WebSocketTransportChannel(client, ws, "Cloudflare WSS");
            await HandleChannelAsync(channel, ct);
        }
        catch
        {
            client.Dispose();
        }
    }

    private static async Task<string> ReadHttpHeadersAsync(Stream stream, CancellationToken ct)
    {
        var ms = new MemoryStream();
        byte[] one = new byte[1];
        int match = 0;
        while (ms.Length < 16384)
        {
            int r = await stream.ReadAsync(one, ct);
            if (r == 0) return "";
            byte b = one[0];
            ms.WriteByte(b);
            if ((match == 0 && b == '\r') || (match == 1 && b == '\n') || (match == 2 && b == '\r') || (match == 3 && b == '\n'))
            {
                match++;
                if (match == 4) break;
            }
            else match = (b == '\r') ? 1 : 0;
        }
        return Encoding.ASCII.GetString(ms.ToArray());
    }

    private async Task HandleChannelAsync(ITransportChannel channel, CancellationToken ct)
    {
        ActiveSession? session = null;
        try
        {
            // 1. Handshake
            byte[]? helloBytes = await channel.ReadMessageAsync(ct);
            if (helloBytes is null || helloBytes.Length == 0) return;

            using var helloDoc = JsonDocument.Parse(helloBytes);
            string op = helloDoc.RootElement.GetProperty("op").GetString() ?? "";

            string deviceId;
            string deviceName;
            byte[] deviceToken;
            byte[] clientNonce;
            byte[] serverNonce = WireCrypto.RandomBytes(16);

            if (op == "pair")
            {
                deviceId = helloDoc.RootElement.TryGetProperty("deviceId", out var did) && !string.IsNullOrWhiteSpace(did.GetString())
                    ? did.GetString()!
                    : Guid.NewGuid().ToString("N");
                deviceName = helloDoc.RootElement.TryGetProperty("deviceName", out var dn) ? (dn.GetString() ?? "Android") : "Android";
                string pin = helloDoc.RootElement.TryGetProperty("pin", out var p) ? (p.GetString() ?? "") : "";
                string cNonceHex = helloDoc.RootElement.GetProperty("clientNonce").GetString() ?? "";
                clientNonce = WireCrypto.FromHex(cNonceHex);

                if (!string.Equals(pin.Trim(), _settings.PairingPin.Trim(), StringComparison.Ordinal))
                {
                    await WritePlainJsonAsync(channel, new { op = "pair_err", error = "Неверный 6-значный PIN-код" }, ct);
                    return;
                }

                deviceToken = WireCrypto.RandomBytes(32);
                string tokenHex = WireCrypto.ToHex(deviceToken);

                lock (_settings)
                {
                    _settings.PairedDevices.RemoveAll(d => d.DeviceId == deviceId);
                    _settings.PairedDevices.Add(new PairedDevice
                    {
                        DeviceId = deviceId,
                        DeviceName = deviceName,
                        TokenHex = tokenHex,
                        LastLanIp = channel.IsLan ? channel.RemoteEndpoint.Split(':')[0] : "",
                        PairedAtUtc = DateTime.UtcNow
                    });
                    _settings.Save();
                }

                await WritePlainJsonAsync(channel, new
                {
                    op = "pair_ok",
                    deviceToken = tokenHex,
                    serverNonce = WireCrypto.ToHex(serverNonce),
                    pcName = _settings.PcName,
                    appVersion = GitHubUpdateService.CurrentVersion
                }, ct);
            }
            else if (op == "auth_hello")
            {
                deviceId = helloDoc.RootElement.GetProperty("deviceId").GetString() ?? "";
                string cNonceHex = helloDoc.RootElement.GetProperty("clientNonce").GetString() ?? "";
                clientNonce = WireCrypto.FromHex(cNonceHex);

                PairedDevice? paired;
                lock (_settings)
                {
                    paired = _settings.PairedDevices.FirstOrDefault(d => d.DeviceId == deviceId);
                }

                if (paired is null)
                {
                    await WritePlainJsonAsync(channel, new { op = "auth_err", error = "Устройство не сопряжено. Выполните сопряжение по PIN." }, ct);
                    return;
                }

                deviceName = paired.DeviceName;
                deviceToken = WireCrypto.FromHex(paired.TokenHex);

                await WritePlainJsonAsync(channel, new
                {
                    op = "auth_challenge",
                    serverNonce = WireCrypto.ToHex(serverNonce)
                }, ct);

                byte[]? proofBytes = await channel.ReadMessageAsync(ct);
                if (proofBytes is null || proofBytes.Length == 0) return;
                using var proofDoc = JsonDocument.Parse(proofBytes);
                string providedHmac = proofDoc.RootElement.GetProperty("hmac").GetString() ?? "";

                if (!WireCrypto.VerifyAuthHmac(deviceToken, clientNonce, serverNonce, providedHmac))
                {
                    await WritePlainJsonAsync(channel, new { op = "auth_err", error = "Ошибка проверки подписи токена" }, ct);
                    return;
                }

                if (channel.IsLan)
                {
                    lock (_settings)
                    {
                        paired.LastLanIp = channel.RemoteEndpoint.Split(':')[0];
                        _settings.Save();
                    }
                }

                await WritePlainJsonAsync(channel, new
                {
                    op = "auth_ok",
                    pcName = _settings.PcName,
                    appVersion = GitHubUpdateService.CurrentVersion
                }, ct);
            }
            else
            {
                return;
            }

            // 2. Derive AES-256-GCM session key
            byte[] sessionKey = WireCrypto.DeriveSessionKey(deviceToken, clientNonce, serverNonce);
            session = new ActiveSession(channel, sessionKey, deviceId, deviceName);

            ActiveSession? previous;
            lock (_sessionLock)
            {
                previous = _session;
                _session = session;
            }
            previous?.Dispose();

            ConnectionChanged?.Invoke(new ConnectionStateChangedEventArgs(true, deviceId, deviceName, session.RemoteEndpoint, session.IsLan));

            using var sessionCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            _ = Task.Run(() => PingLoopAsync(session, sessionCts.Token), sessionCts.Token);

            await ReadEncryptedLoopAsync(session, sessionCts.Token);
            sessionCts.Cancel();
        }
        catch
        {
            // Connection closed
        }
        finally
        {
            if (session is not null)
            {
                bool wasCurrent = false;
                lock (_sessionLock)
                {
                    if (ReferenceEquals(_session, session))
                    {
                        _session = null;
                        wasCurrent = true;
                    }
                }
                session.Dispose();
                if (wasCurrent)
                {
                    ConnectionChanged?.Invoke(new ConnectionStateChangedEventArgs(false, session.DeviceId, session.DeviceName, session.RemoteEndpoint, session.IsLan));
                }
            }
            else
            {
                channel.Dispose();
            }
        }
    }

    private async Task PingLoopAsync(ActiveSession session, CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                await Task.Delay(TimeSpan.FromSeconds(15), ct);
                if (DateTime.UtcNow - session.LastActivityUtc > TimeSpan.FromSeconds(45))
                {
                    session.Dispose();
                    break;
                }
                await session.SendFrameAsync(FrameType.Ping, 0, Array.Empty<byte>(), ct);
            }
        }
        catch { }
    }

    private async Task ReadEncryptedLoopAsync(ActiveSession session, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            byte[]? wire = await session.Channel.ReadMessageAsync(ct);
            if (wire is null) break;

            var (type, streamId, payload, counter) = WireCrypto.DecryptInnerFrame(
                session.SessionKey,
                WireCrypto.DirectionPhoneToPc,
                session.LastRxCounter,
                wire);
            session.LastRxCounter = counter;
            session.LastActivityUtc = DateTime.UtcNow;

            switch (type)
            {
                case FrameType.Ping:
                    await session.SendFrameAsync(FrameType.Pong, 0, Array.Empty<byte>(), ct);
                    break;
                case FrameType.Pong:
                    break;
                case FrameType.JsonRpc:
                    HandleRpcFrame(session, payload);
                    break;
                case FrameType.StreamStart:
                    HandleStreamStart(session, streamId, payload);
                    break;
                case FrameType.StreamChunk:
                    HandleStreamChunk(session, streamId, payload);
                    break;
                case FrameType.StreamEnd:
                    HandleStreamEnd(session, streamId, payload);
                    break;
            }
        }
    }

    private void HandleRpcFrame(ActiveSession session, byte[] payload)
    {
        try
        {
            var env = JsonSerializer.Deserialize<RpcEnvelope>(payload, JsonDefaults.Options);
            if (env is null) return;

            if (!string.IsNullOrEmpty(env.Id) && session.PendingRpcs.TryRemove(env.Id, out var tcs))
            {
                tcs.TrySetResult(env);
                return;
            }

            switch (env.Type)
            {
                case "status.update":
                    if (env.Payload is JsonElement stEl)
                    {
                        var dto = stEl.Deserialize<PhoneStatusDto>(JsonDefaults.Options);
                        if (dto is not null) StatusUpdated?.Invoke(dto);
                    }
                    break;
                case "sms.received":
                    if (env.Payload is JsonElement smsEl)
                    {
                        var dto = smsEl.Deserialize<SmsMessageDto>(JsonDefaults.Options);
                        if (dto is not null) SmsReceived?.Invoke(dto);
                    }
                    break;
                case "photos.added":
                    if (env.Payload is JsonElement phEl)
                    {
                        var dto = phEl.Deserialize<PhotoItemDto>(JsonDefaults.Options);
                        if (dto is not null) PhotoAdded?.Invoke(dto);
                    }
                    break;
                case "clipboard.push":
                    if (env.Payload is JsonElement cbEl)
                    {
                        var dto = cbEl.Deserialize<ClipboardItemDto>(JsonDefaults.Options);
                        if (dto is not null)
                        {
                            dto.Source = "phone";
                            ClipboardReceived?.Invoke(dto);
                        }
                    }
                    break;
                case "sync.refresh":
                    SyncRefreshRequested?.Invoke();
                    break;
            }
        }
        catch { }
    }

    private void HandleStreamStart(ActiveSession session, uint streamId, byte[] payload)
    {
        var meta = JsonSerializer.Deserialize<StreamStartMeta>(payload, JsonDefaults.Options);
        if (meta is null) return;

        if (session.ExpectedStreams.TryGetValue(streamId, out var expected))
        {
            expected.Meta = meta;
            return;
        }

        if (meta.Kind == "file_to_pc")
        {
            string dir = _settings.EnsureDownloadsSubdir();
            string safeName = SanitizeFileName(meta.Name);
            string destPath = GetUniquePath(Path.Combine(dir, safeName));
            var sink = new IncomingStreamSink(meta, destPath, File.Create(destPath));
            session.UnsolicitedStreams[streamId] = sink;
            TransferProgressChanged?.Invoke(meta.TransferId, safeName, 0, meta.Size);
        }
    }

    private void HandleStreamChunk(ActiveSession session, uint streamId, byte[] payload)
    {
        if (session.ExpectedStreams.TryGetValue(streamId, out var expected))
        {
            expected.Write(payload);
            if (expected.Meta is not null && expected.Meta.Kind is "photo" or "file_to_pc")
            {
                TransferProgressChanged?.Invoke(expected.Meta.TransferId, expected.Meta.Name, expected.BytesReceived, expected.Meta.Size);
            }
            return;
        }

        if (session.UnsolicitedStreams.TryGetValue(streamId, out var sink))
        {
            sink.Write(payload);
            TransferProgressChanged?.Invoke(sink.Meta.TransferId, sink.Meta.Name, sink.BytesReceived, sink.Meta.Size);
        }
    }

    private void HandleStreamEnd(ActiveSession session, uint streamId, byte[] payload)
    {
        var endMeta = JsonSerializer.Deserialize<StreamEndMeta>(payload, JsonDefaults.Options) ?? new StreamEndMeta();

        if (session.ExpectedStreams.TryRemove(streamId, out var expected))
        {
            expected.Complete(endMeta);
            return;
        }

        if (session.UnsolicitedStreams.TryRemove(streamId, out var sink))
        {
            string savedPath = sink.SavedPath;
            long size = sink.BytesReceived;
            string name = sink.Meta.Name;
            sink.CompleteAndDispose();
            if (endMeta.Ok)
            {
                FileReceived?.Invoke(new IncomingFileSavedEventArgs(name, savedPath, size));
            }
        }
    }

    public Task PushWanEndpointAsync(string wssUrl, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(wssUrl) || !IsConnected) return Task.CompletedTask;
        return SendEventAsync("config.wanEndpoint", new { wanEndpoint = wssUrl }, ct);
    }

    public async Task<RpcEnvelope> SendRpcAsync(string type, object? payload = null, TimeSpan? timeout = null, CancellationToken ct = default)
    {
        var session = _session ?? throw new InvalidOperationException("Телефон не подключён.");
        string id = Guid.NewGuid().ToString("N")[..12];
        var tcs = new TaskCompletionSource<RpcEnvelope>(TaskCreationOptions.RunContinuationsAsynchronously);
        session.PendingRpcs[id] = tcs;

        try
        {
            var msg = new { id, type, payload };
            byte[] jsonBytes = JsonSerializer.SerializeToUtf8Bytes(msg, JsonDefaults.Options);
            await session.SendFrameAsync(FrameType.JsonRpc, 0, jsonBytes, ct);

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(timeout ?? TimeSpan.FromSeconds(15));
            using var reg = timeoutCts.Token.Register(() => tcs.TrySetCanceled());
            return await tcs.Task;
        }
        finally
        {
            session.PendingRpcs.TryRemove(id, out _);
        }
    }

    public async Task SendEventAsync(string type, object? payload = null, CancellationToken ct = default)
    {
        var session = _session;
        if (session is null) return;
        var msg = new { id = "", type, payload };
        byte[] jsonBytes = JsonSerializer.SerializeToUtf8Bytes(msg, JsonDefaults.Options);
        await session.SendFrameAsync(FrameType.JsonRpc, 0, jsonBytes, ct);
    }

    public async Task<byte[]> RequestBinaryBytesAsync(string rpcType, object rpcPayload, TimeSpan? timeout = null, CancellationToken ct = default)
    {
        var session = _session ?? throw new InvalidOperationException("Телефон не подключён.");
        uint streamId = (uint)Interlocked.Increment(ref _nextStreamId);
        using var ms = new MemoryStream();
        var receiver = new ExpectedStreamReceiver(ms);
        session.ExpectedStreams[streamId] = receiver;

        try
        {
            var dict = JsonSerializer.Deserialize<Dictionary<string, object?>>(
                JsonSerializer.Serialize(rpcPayload, JsonDefaults.Options)) ?? new();
            dict["streamId"] = streamId;

            var rpcResp = await SendRpcAsync(rpcType, dict, timeout ?? TimeSpan.FromSeconds(20), ct);
            if (!rpcResp.Ok) throw new InvalidOperationException(rpcResp.Error ?? "Ошибка запроса потока");

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(timeout ?? TimeSpan.FromSeconds(45));
            using var reg = timeoutCts.Token.Register(() => receiver.TryCancel());
            var endMeta = await receiver.CompletionTask;
            if (!endMeta.Ok) throw new InvalidOperationException(endMeta.Error ?? "Поток завершён с ошибкой");

            return ms.ToArray();
        }
        finally
        {
            session.ExpectedStreams.TryRemove(streamId, out _);
        }
    }

    public async Task<string> RequestFileToDiskAsync(string rpcType, object rpcPayload, string destinationPath, CancellationToken ct = default)
    {
        var session = _session ?? throw new InvalidOperationException("Телефон не подключён.");
        uint streamId = (uint)Interlocked.Increment(ref _nextStreamId);
        Directory.CreateDirectory(Path.GetDirectoryName(destinationPath)!);
        await using var fs = File.Create(destinationPath);
        var receiver = new ExpectedStreamReceiver(fs);
        session.ExpectedStreams[streamId] = receiver;

        try
        {
            var dict = JsonSerializer.Deserialize<Dictionary<string, object?>>(
                JsonSerializer.Serialize(rpcPayload, JsonDefaults.Options)) ?? new();
            dict["streamId"] = streamId;

            var rpcResp = await SendRpcAsync(rpcType, dict, TimeSpan.FromSeconds(20), ct);
            if (!rpcResp.Ok) throw new InvalidOperationException(rpcResp.Error ?? "Ошибка скачивания файла");

            var endMeta = await receiver.CompletionTask;
            if (!endMeta.Ok) throw new InvalidOperationException(endMeta.Error ?? "Ошибка передачи файла");
            return destinationPath;
        }
        finally
        {
            session.ExpectedStreams.TryRemove(streamId, out _);
        }
    }

    public async Task SendFileToPhoneAsync(string localPath, string kind = "file_to_phone", CancellationToken ct = default)
    {
        var session = _session ?? throw new InvalidOperationException("Телефон не подключён.");
        var fi = new FileInfo(localPath);
        if (!fi.Exists) throw new FileNotFoundException("Файл не найден", localPath);

        uint streamId = (uint)Interlocked.Increment(ref _nextStreamId);
        string transferId = Guid.NewGuid().ToString("N")[..10];

        string sha256;
        await using (var hashStream = File.OpenRead(localPath))
        {
            byte[] hash = await SHA256.HashDataAsync(hashStream, ct);
            sha256 = WireCrypto.ToHex(hash);
        }

        var startMeta = new StreamStartMeta
        {
            TransferId = transferId,
            Kind = kind,
            Name = fi.Name,
            Size = fi.Length,
            Sha256 = sha256,
            Mime = kind == "apk_update" ? "application/vnd.android.package-archive" : "application/octet-stream"
        };
        await session.SendFrameAsync(FrameType.StreamStart, streamId, JsonSerializer.SerializeToUtf8Bytes(startMeta, JsonDefaults.Options), ct);

        long sent = 0;
        byte[] buffer = new byte[ChunkSize];
        await using (var fs = File.OpenRead(localPath))
        {
            int read;
            while ((read = await fs.ReadAsync(buffer, ct)) > 0)
            {
                await session.SendFrameAsync(FrameType.StreamChunk, streamId, buffer.AsSpan(0, read).ToArray(), ct);
                sent += read;
                TransferProgressChanged?.Invoke(transferId, fi.Name, sent, fi.Length);
            }
        }

        var endMeta = new StreamEndMeta { Ok = true, Sha256 = sha256 };
        await session.SendFrameAsync(FrameType.StreamEnd, streamId, JsonSerializer.SerializeToUtf8Bytes(endMeta, JsonDefaults.Options), ct);
    }

    private static Task WritePlainJsonAsync(ITransportChannel channel, object obj, CancellationToken ct)
        => channel.WriteMessageAsync(JsonSerializer.SerializeToUtf8Bytes(obj, JsonDefaults.Options), ct);

    private static bool IsPrivateAddress(IPAddress addr)
    {
        if (IPAddress.IsLoopback(addr)) return true;
        if (addr.IsIPv4MappedToIPv6) addr = addr.MapToIPv4();
        byte[] b = addr.GetAddressBytes();
        if (b.Length != 4) return false;
        return b[0] == 10 || (b[0] == 172 && b[1] >= 16 && b[1] <= 31) || (b[0] == 192 && b[1] == 168);
    }

    private static string SanitizeFileName(string name)
    {
        string clean = Path.GetFileName(name);
        if (string.IsNullOrWhiteSpace(clean)) clean = $"file_{DateTime.Now:yyyyMMdd_HHmmss}.bin";
        foreach (char c in Path.GetInvalidFileNameChars()) clean = clean.Replace(c, '_');
        return clean;
    }

    private static string GetUniquePath(string path)
    {
        if (!File.Exists(path)) return path;
        string dir = Path.GetDirectoryName(path)!;
        string name = Path.GetFileNameWithoutExtension(path);
        string ext = Path.GetExtension(path);
        int i = 1;
        while (true)
        {
            string candidate = Path.Combine(dir, $"{name} ({i}){ext}");
            if (!File.Exists(candidate)) return candidate;
            i++;
        }
    }

    public void Dispose()
    {
        _cts?.Cancel();
        try { _listener?.Stop(); } catch { }
        try { _wsListener?.Stop(); } catch { }
        lock (_sessionLock)
        {
            _session?.Dispose();
            _session = null;
        }
        _cts?.Dispose();
        _cts = null;
    }

    private sealed class ActiveSession : IDisposable
    {
        public ITransportChannel Channel { get; }
        public byte[] SessionKey { get; }
        public string DeviceId { get; }
        public string DeviceName { get; }
        public string RemoteEndpoint => Channel.RemoteEndpoint;
        public bool IsLan => Channel.IsLan;
        public ulong LastRxCounter { get; set; }
        public DateTime LastActivityUtc { get; set; } = DateTime.UtcNow;

        private ulong _txCounter;
        private readonly SemaphoreSlim _writeLock = new(1, 1);

        public ConcurrentDictionary<string, TaskCompletionSource<RpcEnvelope>> PendingRpcs { get; } = new();
        public ConcurrentDictionary<uint, ExpectedStreamReceiver> ExpectedStreams { get; } = new();
        public ConcurrentDictionary<uint, IncomingStreamSink> UnsolicitedStreams { get; } = new();

        public ActiveSession(ITransportChannel channel, byte[] sessionKey, string deviceId, string deviceName)
        {
            Channel = channel;
            SessionKey = sessionKey;
            DeviceId = deviceId;
            DeviceName = deviceName;
        }

        public async Task SendFrameAsync(FrameType type, uint streamId, byte[] payload, CancellationToken ct)
        {
            await _writeLock.WaitAsync(ct);
            try
            {
                ulong counter = ++_txCounter;
                byte[] encrypted = WireCrypto.EncryptInnerFrame(SessionKey, WireCrypto.DirectionPcToPhone, counter, type, streamId, payload);
                await Channel.WriteMessageAsync(encrypted, ct);
            }
            finally
            {
                _writeLock.Release();
            }
        }

        public void Dispose()
        {
            foreach (var kv in PendingRpcs) kv.Value.TrySetCanceled();
            foreach (var kv in ExpectedStreams) kv.Value.TryCancel();
            foreach (var kv in UnsolicitedStreams) kv.Value.CompleteAndDispose();
            Channel.Dispose();
            _writeLock.Dispose();
        }
    }

    private sealed class ExpectedStreamReceiver
    {
        private readonly Stream _target;
        private readonly TaskCompletionSource<StreamEndMeta> _tcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public StreamStartMeta? Meta { get; set; }
        public long BytesReceived { get; private set; }
        public Task<StreamEndMeta> CompletionTask => _tcs.Task;

        public ExpectedStreamReceiver(Stream target) => _target = target;
        public void Write(byte[] data) { _target.Write(data, 0, data.Length); BytesReceived += data.Length; }
        public void Complete(StreamEndMeta meta) => _tcs.TrySetResult(meta);
        public void TryCancel() => _tcs.TrySetCanceled();
    }

    private sealed class IncomingStreamSink
    {
        public StreamStartMeta Meta { get; }
        public string SavedPath { get; }
        private readonly FileStream _fs;
        public long BytesReceived { get; private set; }

        public IncomingStreamSink(StreamStartMeta meta, string savedPath, FileStream fs)
        {
            Meta = meta;
            SavedPath = savedPath;
            _fs = fs;
        }

        public void Write(byte[] data) { _fs.Write(data, 0, data.Length); BytesReceived += data.Length; }
        public void CompleteAndDispose() { try { _fs.Flush(); } catch { } _fs.Dispose(); }
    }
}
