using System.IO;
using System.Text.Json;
using PhoneLink.Windows.Config;
using PhoneLink.Windows.Protocol;

namespace PhoneLink.Windows.Cache;

public sealed class LocalCacheStore
{
    private readonly string _cacheDir;
    private readonly string _thumbsDir;
    private readonly object _lock = new();

    public LocalCacheStore(string? baseDir = null)
    {
        _cacheDir = baseDir ?? Path.Combine(AppSettings.AppDataDir, "cache");
        _thumbsDir = Path.Combine(_cacheDir, "thumbs");
        Directory.CreateDirectory(_cacheDir);
        Directory.CreateDirectory(_thumbsDir);
    }

    public string CacheDirectory => _cacheDir;
    public string ThumbsDirectory => _thumbsDir;

    public void SaveJson<T>(string key, T value)
    {
        try
        {
            string path = Path.Combine(_cacheDir, SanitizeKey(key) + ".json");
            string json = JsonSerializer.Serialize(value, JsonDefaults.Options);
            lock (_lock)
            {
                File.WriteAllText(path, json);
            }
        }
        catch
        {
            // Non-fatal cache write error
        }
    }

    public Task SaveJsonAsync<T>(string key, T value)
        => Task.Run(() => SaveJson(key, value));

    public T? LoadJson<T>(string key)
    {
        try
        {
            string path = Path.Combine(_cacheDir, SanitizeKey(key) + ".json");
            if (!File.Exists(path)) return default;
            string json;
            lock (_lock)
            {
                json = File.ReadAllText(path);
            }
            return JsonSerializer.Deserialize<T>(json, JsonDefaults.Options);
        }
        catch
        {
            return default;
        }
    }

    public string GetThumbnailPath(long mediaId, long dateModifiedSec)
        => Path.Combine(_thumbsDir, $"{mediaId}_{dateModifiedSec}.jpg");

    public bool TryGetThumbnailBytes(long mediaId, long dateModifiedSec, out byte[] bytes)
    {
        string path = GetThumbnailPath(mediaId, dateModifiedSec);
        if (File.Exists(path))
        {
            try
            {
                bytes = File.ReadAllBytes(path);
                return bytes.Length > 0;
            }
            catch
            {
                // ignore
            }
        }
        bytes = Array.Empty<byte>();
        return false;
    }

    public void SaveThumbnailBytes(long mediaId, long dateModifiedSec, byte[] bytes)
    {
        try
        {
            string path = GetThumbnailPath(mediaId, dateModifiedSec);
            File.WriteAllBytes(path, bytes);
        }
        catch
        {
            // ignore
        }
    }

    private static string SanitizeKey(string key)
    {
        char[] invalid = Path.GetInvalidFileNameChars();
        return string.Concat(key.Select(c => invalid.Contains(c) ? '_' : c));
    }
}
