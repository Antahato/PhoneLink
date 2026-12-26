using System.Text.Json;
using System.Text.Json.Serialization;

namespace PhoneLink.Windows.Protocol;

public static class JsonDefaults
{
    public static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };
}

public sealed class RpcEnvelope
{
    public string Id { get; set; } = "";
    public string Type { get; set; } = "";
    public bool Ok { get; set; } = true;
    public string? Error { get; set; }
    public JsonElement? Payload { get; set; }
}

public sealed class StreamStartMeta
{
    public string TransferId { get; set; } = "";
    public string Kind { get; set; } = ""; // thumb, photo, file_to_pc, file_to_phone, apk_update
    public string Name { get; set; } = "";
    public long Size { get; set; }
    public string Sha256 { get; set; } = "";
    public string Mime { get; set; } = "application/octet-stream";
    public string MediaId { get; set; } = "";
}

public sealed class StreamEndMeta
{
    public bool Ok { get; set; } = true;
    public string Sha256 { get; set; } = "";
    public string? Error { get; set; }
}

public sealed class PhoneStatusDto
{
    public int BatteryPercent { get; set; }
    public bool IsCharging { get; set; }
    public bool WifiConnected { get; set; }
    public string WifiSsid { get; set; } = "";
    public string NetworkType { get; set; } = "";
    public int SignalLevel { get; set; }
    public string RingerMode { get; set; } = "normal"; // normal, vibrate, silent
    public bool DndEnabled { get; set; }
    public string DeviceModel { get; set; } = "";
    public string AndroidVersion { get; set; } = "";
    public string OneUiVersion { get; set; } = "";
    public string AppVersion { get; set; } = "";
    public string LanIp { get; set; } = "";
    public long TimestampMs { get; set; }
}

public sealed class SmsThreadDto
{
    public long ThreadId { get; set; }
    public string Address { get; set; } = "";
    public string ContactName { get; set; } = "";
    public string Snippet { get; set; } = "";
    public long DateMs { get; set; }
    public int UnreadCount { get; set; }
}

public sealed class SmsMessageDto
{
    public long Id { get; set; }
    public long ThreadId { get; set; }
    public string Address { get; set; } = "";
    public string Body { get; set; } = "";
    public long DateMs { get; set; }
    public bool IsIncoming { get; set; }
}

public sealed class ContactDto
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Number { get; set; } = "";
}

public sealed class CallLogItemDto
{
    public long Id { get; set; }
    public string Number { get; set; } = "";
    public string ContactName { get; set; } = "";
    public string CallType { get; set; } = "incoming"; // incoming, outgoing, missed, rejected
    public long DateMs { get; set; }
    public long DurationSec { get; set; }
}

public sealed class PhotoAlbumDto
{
    public string BucketId { get; set; } = "";
    public string Name { get; set; } = "";
    public int Count { get; set; }
}

public sealed class PhotoItemDto
{
    public long Id { get; set; }
    public string Name { get; set; } = "";
    public string BucketId { get; set; } = "";
    public string BucketName { get; set; } = "";
    public long DateModifiedSec { get; set; }
    public long Size { get; set; }
    public int Width { get; set; }
    public int Height { get; set; }
    public string MimeType { get; set; } = "image/jpeg";
}

public sealed class ClipboardItemDto
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Text { get; set; } = "";
    public string Sha256 { get; set; } = "";
    public string Source { get; set; } = "pc"; // pc or phone
    public long TimestampMs { get; set; } = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
}

public sealed class FileEntryDto
{
    public string Name { get; set; } = "";
    public string Path { get; set; } = "";
    public bool IsDirectory { get; set; }
    public long Size { get; set; }
    public long LastModifiedMs { get; set; }
}
