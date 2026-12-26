using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace PhoneLink.Windows.Config;

public sealed class PairedDevice
{
    public string DeviceId { get; set; } = "";
    public string DeviceName { get; set; } = "";
    public string TokenHex { get; set; } = "";
    public string LastLanIp { get; set; } = "";
    public DateTime PairedAtUtc { get; set; } = DateTime.UtcNow;
}

public sealed class AppSettings
{
    public string HostId { get; set; } = Guid.NewGuid().ToString("N");
    public string PcName { get; set; } = Environment.MachineName;
    public int TcpPort { get; set; } = 48250;
    public int WsTunnelPort { get; set; } = 48251;
    public int DiscoveryPort { get; set; } = 48249;
    public bool EnableCloudflareTunnel { get; set; } = true;
    public bool AutoInstallUpdates { get; set; } = true;
    public string PairingPin { get; set; } = GeneratePin();
    public List<PairedDevice> PairedDevices { get; set; } = new();
    public string WanAddressHint { get; set; } = "";
    public string DownloadsDirectory { get; set; } = GetDefaultDownloadsDirectory();
    public bool AutoSyncClipboard { get; set; } = true;
    public bool AutoSaveNewPhotos { get; set; } = false;
    public bool MinimizeToTray { get; set; } = true;
    public bool StartMinimized { get; set; } = false;
    public bool StartWithWindows { get; set; } = false;
    public string GitHubRepo { get; set; } = "Antahato/PhoneLink";
    public string ScrcpyPath { get; set; } = "";
    public string ScrcpyPreset { get; set; } = "Balanced";
    public bool ScrcpyAudio { get; set; } = true;
    public bool ScrcpyTurnScreenOff { get; set; } = false;
    public bool ScrcpyStayAwake { get; set; } = true;
    public bool ScrcpyAlwaysOnTop { get; set; } = false;
    public bool ScrcpyBorderless { get; set; } = false;

    [JsonIgnore]
    public bool PersistEnabled { get; set; } = true;

    public static string AppDataDir => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "PhoneLink");

    public static string SettingsPath => Path.Combine(AppDataDir, "settings.json");

    public static string GetDefaultDownloadsDirectory()
    {
        if (Directory.Exists(@"D:\"))
        {
            return @"D:\Завантаження\PhoneLink";
        }
        return Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
            "PhoneLink");
    }

    public static string GeneratePin()
    {
        int value = RandomNumberGenerator.GetInt32(100000, 1000000);
        return value.ToString("D6");
    }

    public static AppSettings Load()
    {
        try
        {
            if (File.Exists(SettingsPath))
            {
                string json = File.ReadAllText(SettingsPath);
                var loaded = JsonSerializer.Deserialize<AppSettings>(json);
                if (loaded is not null)
                {
                    if (string.IsNullOrWhiteSpace(loaded.HostId)) loaded.HostId = Guid.NewGuid().ToString("N");
                    if (string.IsNullOrWhiteSpace(loaded.PcName)) loaded.PcName = Environment.MachineName;
                    if (loaded.TcpPort <= 0 || loaded.TcpPort > 65535) loaded.TcpPort = 48250;
                    if (loaded.WsTunnelPort <= 0 || loaded.WsTunnelPort > 65535) loaded.WsTunnelPort = 48251;
                    if (loaded.DiscoveryPort <= 0 || loaded.DiscoveryPort > 65535) loaded.DiscoveryPort = 48249;
                    if (string.IsNullOrWhiteSpace(loaded.PairingPin)) loaded.PairingPin = GeneratePin();
                    if (string.IsNullOrWhiteSpace(loaded.DownloadsDirectory)) loaded.DownloadsDirectory = GetDefaultDownloadsDirectory();
                    if (string.IsNullOrWhiteSpace(loaded.GitHubRepo)) loaded.GitHubRepo = "Antahato/PhoneLink";
                    loaded.PairedDevices ??= new();
                    return loaded;
                }
            }
        }
        catch
        {
            // Fall through to defaults
        }

        var defaults = new AppSettings();
        defaults.Save();
        return defaults;
    }

    public void Save()
    {
        if (!PersistEnabled) return;
        Directory.CreateDirectory(AppDataDir);
        var json = JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true });
        File.WriteAllText(SettingsPath, json);
    }

    public string EnsureDownloadsSubdir(string? sub = null)
    {
        string baseDir = string.IsNullOrWhiteSpace(DownloadsDirectory)
            ? GetDefaultDownloadsDirectory()
            : DownloadsDirectory;
        string target = string.IsNullOrWhiteSpace(sub) ? baseDir : Path.Combine(baseDir, sub);
        Directory.CreateDirectory(target);
        return target;
    }
}
