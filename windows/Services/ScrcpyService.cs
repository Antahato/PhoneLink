using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using PhoneLink.Windows.Config;

namespace PhoneLink.Windows.Services;

public sealed record AdbDeviceInfo(string Serial, string State, string Model, bool IsWireless);

public sealed record ScrcpyLaunchOptions(
    string Preset, // Fast, Balanced, Max
    bool Audio,
    bool TurnScreenOff,
    bool StayAwake,
    bool AlwaysOnTop,
    bool Borderless
);

public sealed class ScrcpyService : IDisposable
{
    private readonly AppSettings _settings;
    private Process? _scrcpyProcess;

    public bool IsRunning => _scrcpyProcess is { HasExited: false };
    public event Action<bool>? RunningChanged;

    public ScrcpyService(AppSettings settings)
    {
        _settings = settings;
    }

    public static string ToolsDir => Path.Combine(AppSettings.AppDataDir, "tools", "scrcpy");

    public string? FindScrcpyPath()
    {
        if (!string.IsNullOrWhiteSpace(_settings.ScrcpyPath) && File.Exists(_settings.ScrcpyPath))
            return _settings.ScrcpyPath;

        string local = Path.Combine(ToolsDir, "scrcpy.exe");
        if (File.Exists(local)) return local;

        return FindOnPath("scrcpy.exe");
    }

    public string? FindAdbPath()
    {
        string localSdk = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Android", "Sdk", "platform-tools", "adb.exe");
        if (File.Exists(localSdk)) return localSdk;

        string scrcpyAdb = Path.Combine(ToolsDir, "adb.exe");
        if (File.Exists(scrcpyAdb)) return scrcpyAdb;

        return FindOnPath("adb.exe");
    }

    public static List<string> BuildScrcpyArgs(string? serial, ScrcpyLaunchOptions opts)
    {
        var args = new List<string>();
        if (!string.IsNullOrWhiteSpace(serial))
        {
            args.Add("-s");
            args.Add(serial);
        }

        switch (opts.Preset)
        {
            case "Fast":
                args.AddRange(["--max-size=1280", "--max-fps=60", "--video-bit-rate=4M"]);
                break;
            case "Max":
                args.AddRange(["--max-fps=60", "--video-bit-rate=16M"]);
                break;
            default: // Balanced
                args.AddRange(["--max-size=1920", "--max-fps=60", "--video-bit-rate=8M"]);
                break;
        }

        if (!opts.Audio) args.Add("--no-audio");
        if (opts.TurnScreenOff) args.Add("--turn-screen-off");
        if (opts.StayAwake) args.Add("--stay-awake");
        if (opts.AlwaysOnTop) args.Add("--always-on-top");
        if (opts.Borderless) args.Add("--window-borderless");

        args.Add("--window-title=PhoneLink — Экран телефона");
        return args;
    }

    public async Task<List<AdbDeviceInfo>> ListDevicesAsync(CancellationToken ct = default)
    {
        string? adb = FindAdbPath();
        if (adb is null) return new();

        var (ok, output) = await RunProcessAsync(adb, "devices -l", ct);
        if (!ok) return new();

        var list = new List<AdbDeviceInfo>();
        foreach (string rawLine in output.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            string line = rawLine.Trim();
            if (line.StartsWith("List of devices") || line.StartsWith("*")) continue;
            string[] parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 2) continue;

            string serial = parts[0];
            string state = parts[1];
            string model = parts.FirstOrDefault(p => p.StartsWith("model:"))?.Split(':')[1].Replace('_', ' ') ?? serial;
            bool wireless = serial.Contains(':') || serial.Contains("_adb-tls-connect");
            list.Add(new AdbDeviceInfo(serial, state, model, wireless));
        }
        return list;
    }

    public async Task<(bool Ok, string Message)> EnableWirelessTcpIpAsync(string usbSerial, string phoneLanIp, CancellationToken ct = default)
    {
        string? adb = FindAdbPath();
        if (adb is null) return (false, "adb.exe не найден.");

        var r1 = await RunProcessAsync(adb, $"-s {usbSerial} tcpip 5555", ct);
        if (!r1.Ok) return (false, $"Ошибка tcpip: {r1.Output}");

        await Task.Delay(1200, ct);
        return await ConnectWirelessAsync($"{phoneLanIp}:5555", ct);
    }

    public async Task<(bool Ok, string Message)> PairWirelessAsync(string ipPort, string pairingCode, CancellationToken ct = default)
    {
        string? adb = FindAdbPath();
        if (adb is null) return (false, "adb.exe не найден.");
        var r = await RunProcessAsync(adb, $"pair {ipPort.Trim()} {pairingCode.Trim()}", ct);
        return (r.Ok && r.Output.Contains("Successfully", StringComparison.OrdinalIgnoreCase), r.Output.Trim());
    }

    public async Task<(bool Ok, string Message)> ConnectWirelessAsync(string ipPort, CancellationToken ct = default)
    {
        string? adb = FindAdbPath();
        if (adb is null) return (false, "adb.exe не найден.");
        var r = await RunProcessAsync(adb, $"connect {ipPort.Trim()}", ct);
        bool ok = r.Ok && r.Output.Contains("connected", StringComparison.OrdinalIgnoreCase);
        return (ok, r.Output.Trim());
    }

    public (bool Ok, string Message) LaunchScrcpy(string? serial, ScrcpyLaunchOptions opts)
    {
        string? scrcpy = FindScrcpyPath();
        if (scrcpy is null) return (false, "scrcpy.exe не найден. Нажмите «Скачать scrcpy».");

        StopScrcpy();
        var args = BuildScrcpyArgs(serial, opts);
        var psi = new ProcessStartInfo(scrcpy)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = Path.GetDirectoryName(scrcpy)!
        };
        foreach (string a in args) psi.ArgumentList.Add(a);

        var proc = Process.Start(psi);
        if (proc is null) return (false, "Не удалось запустить scrcpy.");

        proc.EnableRaisingEvents = true;
        proc.Exited += (_, _) => RunningChanged?.Invoke(false);
        _scrcpyProcess = proc;
        RunningChanged?.Invoke(true);
        return (true, "Экран телефона запущен");
    }

    public void StopScrcpy()
    {
        if (_scrcpyProcess is { HasExited: false })
        {
            try { _scrcpyProcess.Kill(true); } catch { }
        }
        _scrcpyProcess?.Dispose();
        _scrcpyProcess = null;
        RunningChanged?.Invoke(false);
    }

    public async Task<(bool Ok, string Message)> DownloadOfficialScrcpyAsync(IProgress<int>? progress = null, CancellationToken ct = default)
    {
        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(3) };
            http.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("PhoneLink-Windows", GitHubUpdateService.CurrentVersion));
            http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));

            string json = await http.GetStringAsync("https://api.github.com/repos/Genymobile/scrcpy/releases/latest", ct);
            using var doc = JsonDocument.Parse(json);
            string? zipUrl = null;
            foreach (var asset in doc.RootElement.GetProperty("assets").EnumerateArray())
            {
                string name = asset.GetProperty("name").GetString() ?? "";
                string url = asset.GetProperty("browser_download_url").GetString() ?? "";
                if (name.Contains("win64", StringComparison.OrdinalIgnoreCase) && name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
                {
                    zipUrl = url;
                    break;
                }
            }
            if (zipUrl is null) return (false, "Не найден архив scrcpy-win64 в релизе GitHub.");

            Directory.CreateDirectory(ToolsDir);
            string zipPath = Path.Combine(ToolsDir, "scrcpy-win64.zip");

            using (var resp = await http.GetAsync(zipUrl, HttpCompletionOption.ResponseHeadersRead, ct))
            {
                resp.EnsureSuccessStatusCode();
                long? total = resp.Content.Headers.ContentLength;
                await using var net = await resp.Content.ReadAsStreamAsync(ct);
                await using var fs = File.Create(zipPath);
                byte[] buf = new byte[65536];
                long received = 0;
                int read;
                while ((read = await net.ReadAsync(buf, ct)) > 0)
                {
                    await fs.WriteAsync(buf.AsMemory(0, read), ct);
                    received += read;
                    if (total is > 0) progress?.Report((int)(received * 100 / total.Value));
                }
            }

            string extractDir = Path.Combine(ToolsDir, "_extract");
            if (Directory.Exists(extractDir)) Directory.Delete(extractDir, true);
            ZipFile.ExtractToDirectory(zipPath, extractDir);

            string? foundExe = Directory.GetFiles(extractDir, "scrcpy.exe", SearchOption.AllDirectories).FirstOrDefault();
            if (foundExe is null) return (false, "В архиве не найден scrcpy.exe.");

            string srcFolder = Path.GetDirectoryName(foundExe)!;
            foreach (string file in Directory.GetFiles(srcFolder))
            {
                File.Copy(file, Path.Combine(ToolsDir, Path.GetFileName(file)), true);
            }

            Directory.Delete(extractDir, true);
            File.Delete(zipPath);
            progress?.Report(100);
            return (true, $"scrcpy установлен в {ToolsDir}");
        }
        catch (Exception ex)
        {
            return (false, $"Ошибка установки scrcpy: {ex.Message}");
        }
    }

    private static async Task<(bool Ok, string Output)> RunProcessAsync(string exe, string args, CancellationToken ct)
    {
        try
        {
            var psi = new ProcessStartInfo(exe, args)
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };
            using var proc = Process.Start(psi);
            if (proc is null) return (false, "Failed to start process");
            string stdout = await proc.StandardOutput.ReadToEndAsync(ct);
            string stderr = await proc.StandardError.ReadToEndAsync(ct);
            await proc.WaitForExitAsync(ct);
            return (proc.ExitCode == 0, string.IsNullOrWhiteSpace(stdout) ? stderr : stdout);
        }
        catch (Exception ex)
        {
            return (false, ex.Message);
        }
    }

    private static string? FindOnPath(string exeName)
    {
        string? pathEnv = Environment.GetEnvironmentVariable("PATH");
        if (string.IsNullOrEmpty(pathEnv)) return null;
        foreach (string dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            string full = Path.Combine(dir.Trim(), exeName);
            if (File.Exists(full)) return full;
        }
        return null;
    }

    public void Dispose() => StopScrcpy();
}
