using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Text.RegularExpressions;
using PhoneLink.Windows.Config;

namespace PhoneLink.Windows.Services;

public sealed class CloudflareTunnelService : IDisposable
{
    private static readonly Regex TunnelUrlRegex = new(
        @"https://([a-z0-9-]+\.trycloudflare\.com)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private readonly int _localWsPort;
    private CancellationTokenSource? _cts;
    private Process? _process;

    public string CurrentWssUrl { get; private set; } = "";
    public string StatusText { get; private set; } = "Туннель остановлен";

    public event Action<string>? TunnelUrlChanged;
    public event Action<string>? TunnelStatusChanged;

    public CloudflareTunnelService(int localWsPort)
    {
        _localWsPort = localWsPort;
    }

    public static string LocalBinaryPath => Path.Combine(AppSettings.AppDataDir, "tools", "cloudflared.exe");

    public void Start()
    {
        if (_cts is not null) return;
        _cts = new CancellationTokenSource();
        _ = Task.Run(() => RunSupervisorLoopAsync(_cts.Token));
    }

    public void Stop()
    {
        _cts?.Cancel();
        KillProcess();
        _cts?.Dispose();
        _cts = null;
        CurrentWssUrl = "";
        UpdateStatus("Удалённый туннель выключен");
    }

    private async Task RunSupervisorLoopAsync(CancellationToken ct)
    {
        string? exe = await EnsureCloudflaredAsync(ct);
        if (exe is null)
        {
            UpdateStatus("Не удалось получить cloudflared.exe");
            return;
        }

        while (!ct.IsCancellationRequested)
        {
            try
            {
                UpdateStatus("Запуск Cloudflare Tunnel...");
                var psi = new ProcessStartInfo(exe, $"tunnel --url http://127.0.0.1:{_localWsPort} --no-autoupdate")
                {
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    CreateNoWindow = true
                };

                var proc = Process.Start(psi);
                if (proc is null)
                {
                    await Task.Delay(5000, ct);
                    continue;
                }
                _process = proc;

                var errTask = ReadStreamForUrlAsync(proc.StandardError, ct);
                var outTask = ReadStreamForUrlAsync(proc.StandardOutput, ct);
                await proc.WaitForExitAsync(ct);
                await Task.WhenAll(errTask, outTask);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                UpdateStatus($"Ошибка туннеля: {ex.Message}");
            }
            finally
            {
                KillProcess();
            }

            if (!ct.IsCancellationRequested)
            {
                UpdateStatus("Переподключение туннеля...");
                try { await Task.Delay(5000, ct); } catch { break; }
            }
        }
    }

    private async Task ReadStreamForUrlAsync(StreamReader reader, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            string? line = await reader.ReadLineAsync(ct);
            if (line is null) break;
            var m = TunnelUrlRegex.Match(line);
            if (m.Success)
            {
                string wss = $"wss://{m.Groups[1].Value}/ws";
                if (!string.Equals(wss, CurrentWssUrl, StringComparison.OrdinalIgnoreCase))
                {
                    CurrentWssUrl = wss;
                    UpdateStatus($"Активен: {wss}");
                    TunnelUrlChanged?.Invoke(wss);
                }
            }
        }
    }

    private async Task<string?> EnsureCloudflaredAsync(CancellationToken ct)
    {
        if (File.Exists(LocalBinaryPath)) return LocalBinaryPath;

        // Reuse existing local copy if present
        string[] knownPaths =
        [
            @"D:\Завантаження\MalachiteBookStudio_v2_Desktop (1)\MalachiteBookStudio\bin\cloudflared.exe"
        ];
        foreach (string kp in knownPaths)
        {
            if (File.Exists(kp))
            {
                try
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(LocalBinaryPath)!);
                    File.Copy(kp, LocalBinaryPath, true);
                    return LocalBinaryPath;
                }
                catch { return kp; }
            }
        }

        // Check PATH
        string? pathEnv = Environment.GetEnvironmentVariable("PATH");
        if (!string.IsNullOrEmpty(pathEnv))
        {
            foreach (string dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            {
                string full = Path.Combine(dir.Trim(), "cloudflared.exe");
                if (File.Exists(full)) return full;
            }
        }

        // Download official cloudflared binary
        try
        {
            UpdateStatus("Загрузка cloudflared.exe...");
            Directory.CreateDirectory(Path.GetDirectoryName(LocalBinaryPath)!);
            using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(3) };
            http.DefaultRequestHeaders.UserAgent.ParseAdd("PhoneLink-Windows/1.1.0");
            using var resp = await http.GetAsync(
                "https://github.com/cloudflare/cloudflared/releases/latest/download/cloudflared-windows-amd64.exe",
                HttpCompletionOption.ResponseHeadersRead, ct);
            resp.EnsureSuccessStatusCode();
            await using var net = await resp.Content.ReadAsStreamAsync(ct);
            await using var fs = File.Create(LocalBinaryPath);
            await net.CopyToAsync(fs, ct);
            return LocalBinaryPath;
        }
        catch
        {
            return null;
        }
    }

    private void UpdateStatus(string text)
    {
        StatusText = text;
        TunnelStatusChanged?.Invoke(text);
    }

    private void KillProcess()
    {
        if (_process is { HasExited: false })
        {
            try { _process.Kill(true); } catch { }
        }
        _process?.Dispose();
        _process = null;
    }

    public void Dispose() => Stop();
}
