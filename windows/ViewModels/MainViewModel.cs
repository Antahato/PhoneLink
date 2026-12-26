using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Media.Imaging;
using PhoneLink.Windows.Cache;
using PhoneLink.Windows.Config;
using PhoneLink.Windows.Network;
using PhoneLink.Windows.Protocol;
using PhoneLink.Windows.Services;

namespace PhoneLink.Windows.ViewModels;

public sealed class PhotoTileViewModel : ObservableObject
{
    public PhotoItemDto Item { get; }
    private BitmapImage? _thumbnail;
    public BitmapImage? Thumbnail { get => _thumbnail; set => SetProperty(ref _thumbnail, value); }
    public string Title => Item.Name;
    public string DateText => DateTimeOffset.FromUnixTimeSeconds(Item.DateModifiedSec).ToLocalTime().ToString("dd.MM.yyyy");

    public PhotoTileViewModel(PhotoItemDto item) => Item = item;
}

public sealed class PhotoRowViewModel
{
    public List<PhotoTileViewModel> Items { get; }
    public PhotoRowViewModel(List<PhotoTileViewModel> items) => Items = items;
}

public sealed class TransferItemViewModel : ObservableObject
{
    public string TransferId { get; }
    public string FileName { get; }
    private long _bytes;
    private long _total;
    private string _status = "Передача...";

    public long Bytes { get => _bytes; set { if (SetProperty(ref _bytes, value)) RaisePropertyChanged(nameof(Percent)); } }
    public long Total { get => _total; set { if (SetProperty(ref _total, value)) RaisePropertyChanged(nameof(Percent)); } }
    public int Percent => Total > 0 ? (int)Math.Clamp(Bytes * 100L / Total, 0, 100) : 0;
    public string Status { get => _status; set => SetProperty(ref _status, value); }

    public TransferItemViewModel(string id, string name, long total)
    {
        TransferId = id;
        FileName = name;
        _total = total;
    }
}

public sealed class MainViewModel : ObservableObject, IDisposable
{
    public AppSettings Settings { get; }
    public LocalCacheStore Cache { get; }
    public PhoneLinkServer Server { get; }
    public DiscoveryService Discovery { get; }
    public ScrcpyService Scrcpy { get; }
    public ClipboardMonitorService ClipboardMonitor { get; }
    public GitHubUpdateService Updater { get; }
    public CloudflareTunnelService Tunnel { get; }
    public TrayIconService Tray { get; }

    private readonly SemaphoreSlim _thumbGate = new(4, 4);
    private CancellationTokenSource? _thumbCts;
    private readonly CancellationTokenSource _periodicCts = new();
    private bool _suppressAlbumChange;
    private bool _isFindingPhone;

    // Navigation (0=Messages, 1=Photos, 2=Calls, 3=Files&Clipboard, 4=Screen, 5=Settings)
    private int _selectedTabIndex;
    public int SelectedTabIndex { get => _selectedTabIndex; set => SetProperty(ref _selectedTabIndex, value); }

    // Connection & Phone Status
    private bool _isConnected;
    public bool IsConnected { get => _isConnected; set => SetProperty(ref _isConnected, value); }

    private string _connectionBadge = "Ожидание телефона...";
    public string ConnectionBadge { get => _connectionBadge; set => SetProperty(ref _connectionBadge, value); }

    private string _deviceTitle = "Нет подключения";
    public string DeviceTitle { get => _deviceTitle; set => SetProperty(ref _deviceTitle, value); }

    private PhoneStatusDto _phoneStatus = new();
    public PhoneStatusDto PhoneStatus
    {
        get => _phoneStatus;
        set
        {
            if (SetProperty(ref _phoneStatus, value))
            {
                RaisePropertyChanged(nameof(BatteryText));
                RaisePropertyChanged(nameof(BatteryPercent));
                RaisePropertyChanged(nameof(NetworkText));
                RaisePropertyChanged(nameof(RingerText));
                RaisePropertyChanged(nameof(RingerGlyph));
                RaisePropertyChanged(nameof(IsDndEnabled));
            }
        }
    }

    public int BatteryPercent => PhoneStatus.BatteryPercent;
    public string BatteryText => PhoneStatus.BatteryPercent > 0
        ? $"{PhoneStatus.BatteryPercent}%{(PhoneStatus.IsCharging ? " ⚡" : "")}"
        : "—";

    public string NetworkText => PhoneStatus.WifiConnected
        ? "Wi-Fi подключён"
        : (string.IsNullOrWhiteSpace(PhoneStatus.NetworkType) ? "Сеть: —" : PhoneStatus.NetworkType);

    public string RingerText => PhoneStatus.RingerMode switch
    {
        "silent" => "Без звука",
        "vibrate" => "Вибрация",
        _ => "Звук"
    };

    public string RingerGlyph => PhoneStatus.RingerMode switch
    {
        "silent" => "\uE74F",
        "vibrate" => "\uE877",
        _ => "\uE767"
    };

    public bool IsDndEnabled => PhoneStatus.DndEnabled;
    public bool IsFindingPhone { get => _isFindingPhone; set => SetProperty(ref _isFindingPhone, value); }

    private string _statusMessage = "Готово к подключению";
    public string StatusMessage { get => _statusMessage; set => SetProperty(ref _statusMessage, value); }

    // Left panel live activity previews
    public string LatestClipboardPreview => ClipboardHistory.FirstOrDefault()?.Text is { Length: > 0 } t
        ? (t.Length > 90 ? t[..90] + "…" : t)
        : "Буфер обмена пока пуст";

    public string LatestSmsSender => SmsThreads.FirstOrDefault()?.ContactName ?? "Нет сообщений";
    public string LatestSmsSnippet => SmsThreads.FirstOrDefault()?.Snippet ?? "Подключите телефон для синхронизации";

    // Calls & Dialer
    public ObservableCollection<CallLogItemDto> CallLog { get; } = new();
    private string _dialNumber = "";
    public string DialNumber { get => _dialNumber; set => SetProperty(ref _dialNumber, value); }

    // SMS & Contacts
    public ObservableCollection<SmsThreadDto> SmsThreads { get; } = new();
    public ObservableCollection<SmsMessageDto> ActiveMessages { get; } = new();
    public ObservableCollection<ContactDto> Contacts { get; } = new();

    private SmsThreadDto? _selectedThread;
    public SmsThreadDto? SelectedThread
    {
        get => _selectedThread;
        set
        {
            if (SetProperty(ref _selectedThread, value) && value is not null)
            {
                _ = LoadThreadMessagesAsync(value.ThreadId);
            }
        }
    }

    private string _smsSearch = "";
    public string SmsSearch { get => _smsSearch; set { if (SetProperty(ref _smsSearch, value)) FilterThreads(); } }
    private List<SmsThreadDto> _allThreads = new();

    private string _smsDraft = "";
    public string SmsDraft { get => _smsDraft; set => SetProperty(ref _smsDraft, value); }

    private string _newSmsAddress = "";
    public string NewSmsAddress { get => _newSmsAddress; set => SetProperty(ref _newSmsAddress, value); }

    // Photos
    public ObservableCollection<PhotoAlbumDto> PhotoAlbums { get; } = new();
    public ObservableCollection<PhotoRowViewModel> PhotoRows { get; } = new();
    private List<PhotoTileViewModel> _allPhotoTiles = new();

    private PhotoAlbumDto? _selectedAlbum;
    public PhotoAlbumDto? SelectedAlbum
    {
        get => _selectedAlbum;
        set
        {
            if (SetProperty(ref _selectedAlbum, value) && !_suppressAlbumChange && value is not null)
            {
                _ = RefreshPhotosAsync(value.BucketId);
            }
        }
    }

    private PhotoTileViewModel? _lightboxTile;
    public PhotoTileViewModel? LightboxTile
    {
        get => _lightboxTile;
        set
        {
            if (SetProperty(ref _lightboxTile, value))
            {
                RaisePropertyChanged(nameof(IsLightboxOpen));
                RaisePropertyChanged(nameof(LightboxCounterText));
            }
        }
    }
    public bool IsLightboxOpen => LightboxTile is not null;
    public string LightboxCounterText
    {
        get
        {
            if (LightboxTile is null) return "";
            int idx = _allPhotoTiles.IndexOf(LightboxTile);
            return idx >= 0 ? $"{idx + 1} / {_allPhotoTiles.Count}" : "";
        }
    }

    private BitmapImage? _lightboxImage;
    public BitmapImage? LightboxImage { get => _lightboxImage; set => SetProperty(ref _lightboxImage, value); }

    // Clipboard & Files
    public ObservableCollection<ClipboardItemDto> ClipboardHistory { get; } = new();
    public ObservableCollection<TransferItemViewModel> Transfers { get; } = new();
    public ObservableCollection<FileEntryDto> PhoneFiles { get; } = new();

    private string _currentPhonePath = "/Download";
    public string CurrentPhonePath { get => _currentPhonePath; set => SetProperty(ref _currentPhonePath, value); }

    // Scrcpy
    public ObservableCollection<AdbDeviceInfo> AdbDevices { get; } = new();
    private AdbDeviceInfo? _selectedAdbDevice;
    public AdbDeviceInfo? SelectedAdbDevice { get => _selectedAdbDevice; set => SetProperty(ref _selectedAdbDevice, value); }
    private string _scrcpyStatus = "";
    public string ScrcpyStatus { get => _scrcpyStatus; set => SetProperty(ref _scrcpyStatus, value); }
    private bool _isScrcpyRunning;
    public bool IsScrcpyRunning { get => _isScrcpyRunning; set => SetProperty(ref _isScrcpyRunning, value); }
    private string _wirelessPairAddress = "";
    public string WirelessPairAddress { get => _wirelessPairAddress; set => SetProperty(ref _wirelessPairAddress, value); }
    private string _wirelessPairCode = "";
    public string WirelessPairCode { get => _wirelessPairCode; set => SetProperty(ref _wirelessPairCode, value); }
    private string _wirelessConnectAddress = "";
    public string WirelessConnectAddress { get => _wirelessConnectAddress; set => SetProperty(ref _wirelessConnectAddress, value); }

    // Settings / Network / Updates
    public string LanAddressesText => string.Join(", ", DiscoveryService.GetLocalLanAddresses().Select(ip => $"{ip}:{Settings.TcpPort}"));
    public string PairingPin { get => Settings.PairingPin; set { Settings.PairingPin = value; Settings.Save(); RaisePropertyChanged(); } }
    public string WanAddressHint { get => Settings.WanAddressHint; set { Settings.WanAddressHint = value; Settings.Save(); RaisePropertyChanged(); } }
    public string DownloadsDirectory { get => Settings.DownloadsDirectory; set { Settings.DownloadsDirectory = value; Settings.Save(); RaisePropertyChanged(); } }
    public bool AutoSyncClipboard { get => Settings.AutoSyncClipboard; set { Settings.AutoSyncClipboard = value; Settings.Save(); RaisePropertyChanged(); } }
    public bool AutoSaveNewPhotos { get => Settings.AutoSaveNewPhotos; set { Settings.AutoSaveNewPhotos = value; Settings.Save(); RaisePropertyChanged(); } }
    public bool MinimizeToTray { get => Settings.MinimizeToTray; set { Settings.MinimizeToTray = value; Settings.Save(); RaisePropertyChanged(); } }
    public bool StartWithWindows
    {
        get => Settings.StartWithWindows;
        set { Settings.StartWithWindows = value; StartupRegistryService.SetEnabled(value); Settings.Save(); RaisePropertyChanged(); }
    }
    public string GitHubRepo { get => Settings.GitHubRepo; set { Settings.GitHubRepo = value; Settings.Save(); RaisePropertyChanged(); } }
    public bool EnableCloudflareTunnel
    {
        get => Settings.EnableCloudflareTunnel;
        set
        {
            Settings.EnableCloudflareTunnel = value;
            Settings.Save();
            RaisePropertyChanged();
            if (value) Tunnel.Start(); else Tunnel.Stop();
        }
    }
    public bool AutoInstallUpdates { get => Settings.AutoInstallUpdates; set { Settings.AutoInstallUpdates = value; Settings.Save(); RaisePropertyChanged(); } }
    private string _tunnelStatusText = "Запуск туннеля...";
    public string TunnelStatusText { get => _tunnelStatusText; set => SetProperty(ref _tunnelStatusText, value); }
    private string _updateStatus = $"Версия v{GitHubUpdateService.CurrentVersion}";
    public string UpdateStatus { get => _updateStatus; set => SetProperty(ref _updateStatus, value); }
    private UpdateInfo? _availableUpdate;
    public bool HasAvailableUpdate => _availableUpdate is not null;

    public MainViewModel(AppSettings settings)
    {
        Settings = settings;
        Cache = new LocalCacheStore();
        Server = new PhoneLinkServer(settings);
        Discovery = new DiscoveryService(settings);
        Scrcpy = new ScrcpyService(settings);
        ClipboardMonitor = new ClipboardMonitorService();
        Updater = new GitHubUpdateService();
        Tunnel = new CloudflareTunnelService(settings.WsTunnelPort);
        Tray = new TrayIconService();

        WireEvents();
        LoadFromLocalCacheInstant();

        Discovery.Start();
        Server.Start();
        if (Settings.EnableCloudflareTunnel) Tunnel.Start();
        _ = RefreshAdbDevicesAsync();
        _ = CheckUpdateSilentAsync();
        _ = RunPeriodicUpdateLoopAsync(_periodicCts.Token);
    }

    private static string FormatFriendlyDeviceName(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "Android";
        if (raw.Contains("SM-S948", StringComparison.OrdinalIgnoreCase)) return "Galaxy S26 Ultra";
        if (raw.Contains("SM-S938", StringComparison.OrdinalIgnoreCase)) return "Galaxy S25 Ultra";
        if (raw.Contains("SM-S928", StringComparison.OrdinalIgnoreCase)) return "Galaxy S24 Ultra";
        return raw;
    }

    private void WireEvents()
    {
        Server.ConnectionChanged += e => Dispatch(() =>
        {
            IsConnected = e.IsConnected;
            if (e.IsConnected)
            {
                DeviceTitle = FormatFriendlyDeviceName(e.DeviceName);
                ConnectionBadge = e.IsLanConnection ? "Wi-Fi LAN" : "Сеть WAN";
                StatusMessage = $"Подключено: {DeviceTitle}";
                Tray.UpdateTooltip($"PhoneLink — {DeviceTitle} ({(e.IsLanConnection ? "LAN" : "WAN")})");
                if (!string.IsNullOrWhiteSpace(Tunnel.CurrentWssUrl))
                {
                    _ = Server.PushWanEndpointAsync(Tunnel.CurrentWssUrl);
                }
                _ = SyncAllAsync();
            }
            else
            {
                ConnectionBadge = "Не в сети";
                StatusMessage = "Ожидание подключения телефона...";
                Tray.UpdateTooltip("PhoneLink — Ожидание подключения");
            }
        });

        Server.StatusUpdated += st =>
        {
            _ = Cache.SaveJsonAsync("status", st);
            Dispatch(() =>
            {
                PhoneStatus = st;
                if (!string.IsNullOrWhiteSpace(st.DeviceModel)) DeviceTitle = FormatFriendlyDeviceName(st.DeviceModel);
                if (!string.IsNullOrWhiteSpace(st.LanIp) && string.IsNullOrWhiteSpace(WirelessConnectAddress))
                {
                    WirelessConnectAddress = $"{st.LanIp}:5555";
                }
            });
        };

        Server.SyncRefreshRequested += () => Dispatch(() => _ = SyncAllAsync());

        Server.SmsReceived += msg => Dispatch(() =>
        {
            if (SelectedThread?.ThreadId == msg.ThreadId)
            {
                ActiveMessages.Add(msg);
            }
            Tray.ShowBalloon($"Новое SMS ({msg.Address})", msg.Body);
            _ = RefreshSmsThreadsAsync();
        });

        Server.PhotoAdded += photo => Dispatch(() =>
        {
            if (_allPhotoTiles.Any(t => t.Item.Id == photo.Id)) return;
            var tile = new PhotoTileViewModel(photo);
            _allPhotoTiles.Insert(0, tile);
            RebuildPhotoRows();
            StatusMessage = $"Новое фото: {photo.Name}";
            _ = LoadThumbnailAsync(tile, CancellationToken.None);
            if (Settings.AutoSaveNewPhotos)
            {
                _ = SavePhotoToDownloadsAsync(tile);
            }
        });

        Server.ClipboardReceived += item => Dispatch(() =>
        {
            AddClipboardHistory(item);
            if (Settings.AutoSyncClipboard && !string.IsNullOrEmpty(item.Text))
            {
                ClipboardMonitor.ApplyRemoteText(item.Text, item.Sha256);
                StatusMessage = "Буфер обновлён с телефона";
            }
        });

        Server.FileReceived += ev => Dispatch(() =>
        {
            StatusMessage = $"Получен файл: {ev.FileName}";
            Tray.ShowBalloon("Файл получен с телефона", $"{ev.FileName}\nСохранён в {ev.SavedPath}");
        });

        Server.TransferProgressChanged += (id, name, bytes, total) => Dispatch(() =>
        {
            var existing = Transfers.FirstOrDefault(t => t.TransferId == id);
            if (existing is null)
            {
                existing = new TransferItemViewModel(id, name, total);
                Transfers.Insert(0, existing);
                while (Transfers.Count > 25) Transfers.RemoveAt(Transfers.Count - 1);
            }
            existing.Bytes = bytes;
            existing.Total = total;
            existing.Status = total > 0 && bytes >= total ? "Готово" : $"{bytes / 1024} / {Math.Max(1, total / 1024)} КБ";
        });

        ClipboardMonitor.LocalTextCopied += (text, sha) =>
        {
            var item = new ClipboardItemDto { Text = text, Sha256 = sha, Source = "pc" };
            Dispatch(() => AddClipboardHistory(item));
            if (Settings.AutoSyncClipboard && Server.IsConnected)
            {
                _ = Server.SendEventAsync("clipboard.push", item);
                Dispatch(() => StatusMessage = "Буфер отправлен на телефон");
            }
        };

        Scrcpy.RunningChanged += running => Dispatch(() => IsScrcpyRunning = running);

        Tunnel.TunnelStatusChanged += status => Dispatch(() => TunnelStatusText = status);
        Tunnel.TunnelUrlChanged += wssUrl =>
        {
            Dispatch(() => WanAddressHint = wssUrl);
            if (Server.IsConnected)
            {
                _ = Server.PushWanEndpointAsync(wssUrl);
            }
        };
    }

    private void LoadFromLocalCacheInstant()
    {
        if (Cache.LoadJson<PhoneStatusDto>("status") is { } st)
        {
            PhoneStatus = st;
            if (!string.IsNullOrWhiteSpace(st.DeviceModel)) DeviceTitle = FormatFriendlyDeviceName(st.DeviceModel);
        }
        if (Cache.LoadJson<List<CallLogItemDto>>("calls") is { } calls)
        {
            foreach (var c in calls) CallLog.Add(c);
        }
        if (Cache.LoadJson<List<SmsThreadDto>>("sms_threads") is { } threads)
        {
            _allThreads = threads;
            FilterThreads();
        }
        if (Cache.LoadJson<List<ContactDto>>("contacts") is { } contacts)
        {
            foreach (var c in contacts) Contacts.Add(c);
        }
        if (Cache.LoadJson<List<ClipboardItemDto>>("clipboard") is { } clip)
        {
            foreach (var c in clip) ClipboardHistory.Add(c);
            RaisePropertyChanged(nameof(LatestClipboardPreview));
        }
        if (Cache.LoadJson<List<PhotoItemDto>>("photos_index") is { } photos)
        {
            _allPhotoTiles = photos.Take(120).Select(p => new PhotoTileViewModel(p)).ToList();
            RebuildPhotoRows();
            // Decode cached thumbnails asynchronously off the UI thread!
            var snapshot = _allPhotoTiles.ToList();
            _ = Task.Run(() => DecodeCachedThumbnailsWorkerAsync(snapshot, CancellationToken.None));
        }
    }

    private async Task DecodeCachedThumbnailsWorkerAsync(List<PhotoTileViewModel> tiles, CancellationToken ct)
    {
        foreach (var tile in tiles)
        {
            if (ct.IsCancellationRequested) break;
            if (tile.Thumbnail is not null) continue;
            if (Cache.TryGetThumbnailBytes(tile.Item.Id, tile.Item.DateModifiedSec, out var bytes))
            {
                var bmp = DecodeFrozenBitmap(bytes, 200);
                if (bmp is not null)
                {
                    Dispatch(() => tile.Thumbnail = bmp);
                }
            }
        }
    }

    public async Task SyncAllAsync()
    {
        if (!Server.IsConnected) return;
        await Task.WhenAll(
            RefreshStatusAsync(),
            RefreshCallLogAsync(),
            RefreshSmsThreadsAsync(),
            RefreshContactsAsync(),
            RefreshAlbumsAsync(),
            RefreshPhotosAsync(SelectedAlbum?.BucketId ?? ""),
            RefreshPhoneFilesAsync(CurrentPhonePath)
        );
    }

    public async Task RefreshStatusAsync()
    {
        if (!Server.IsConnected) return;
        try
        {
            var resp = await Server.SendRpcAsync("status.get");
            if (resp.Ok && resp.Payload is JsonElement el)
            {
                var st = el.Deserialize<PhoneStatusDto>(JsonDefaults.Options);
                if (st is not null)
                {
                    _ = Cache.SaveJsonAsync("status", st);
                    Dispatch(() =>
                    {
                        PhoneStatus = st;
                        if (!string.IsNullOrWhiteSpace(st.DeviceModel)) DeviceTitle = FormatFriendlyDeviceName(st.DeviceModel);
                    });
                }
            }
        }
        catch { }
    }

    public async Task CycleRingerModeAsync()
    {
        string next = PhoneStatus.RingerMode switch
        {
            "normal" => "vibrate",
            "vibrate" => "silent",
            _ => "normal"
        };
        await SetRingerModeAsync(next);
    }

    public async Task SetRingerModeAsync(string mode)
    {
        if (!Server.IsConnected) return;
        try
        {
            var resp = await Server.SendRpcAsync("status.setRinger", new { mode });
            if (!resp.Ok && !string.IsNullOrEmpty(resp.Error)) StatusMessage = resp.Error;
            await RefreshStatusAsync();
        }
        catch (Exception ex) { StatusMessage = ex.Message; }
    }

    public async Task ToggleDndAsync()
    {
        if (!Server.IsConnected) return;
        try
        {
            var resp = await Server.SendRpcAsync("status.setDnd", new { enabled = !PhoneStatus.DndEnabled });
            if (!resp.Ok && !string.IsNullOrEmpty(resp.Error)) StatusMessage = resp.Error;
            await RefreshStatusAsync();
        }
        catch (Exception ex) { StatusMessage = ex.Message; }
    }

    public async Task ToggleFindPhoneAsync()
    {
        bool next = !IsFindingPhone;
        await TriggerFindPhoneAsync(next);
    }

    public async Task TriggerFindPhoneAsync(bool ring)
    {
        if (!Server.IsConnected) return;
        try
        {
            await Server.SendRpcAsync("status.findPhone", new { ring });
            IsFindingPhone = ring;
            StatusMessage = ring ? "Телефон звонит..." : "Сигнал остановлен";
        }
        catch (Exception ex) { StatusMessage = ex.Message; }
    }

    public void AppendDialDigit(string digit) => DialNumber += digit;
    public void BackspaceDial()
    {
        if (DialNumber.Length > 0) DialNumber = DialNumber[..^1];
    }

    public async Task RefreshCallLogAsync()
    {
        if (!Server.IsConnected) return;
        try
        {
            var resp = await Server.SendRpcAsync("calls.list", new { limit = 60 });
            if (resp.Ok && resp.Payload is JsonElement el)
            {
                var list = el.Deserialize<List<CallLogItemDto>>(JsonDefaults.Options) ?? new();
                _ = Cache.SaveJsonAsync("calls", list);
                Dispatch(() =>
                {
                    CallLog.Clear();
                    foreach (var c in list) CallLog.Add(c);
                });
            }
        }
        catch { }
    }

    public async Task DialAsync(string? number = null)
    {
        string target = (number ?? DialNumber).Trim();
        if (string.IsNullOrEmpty(target) || !Server.IsConnected) return;
        try
        {
            await Server.SendRpcAsync("calls.dial", new { number = target });
            StatusMessage = $"Вызов {target} открыт на телефоне";
        }
        catch (Exception ex) { StatusMessage = ex.Message; }
    }

    public async Task RefreshSmsThreadsAsync()
    {
        if (!Server.IsConnected) return;
        try
        {
            var resp = await Server.SendRpcAsync("sms.threads", new { limit = 80 });
            if (resp.Ok && resp.Payload is JsonElement el)
            {
                var list = el.Deserialize<List<SmsThreadDto>>(JsonDefaults.Options) ?? new();
                _ = Cache.SaveJsonAsync("sms_threads", list);
                Dispatch(() =>
                {
                    _allThreads = list;
                    FilterThreads();
                    RaisePropertyChanged(nameof(LatestSmsSender));
                    RaisePropertyChanged(nameof(LatestSmsSnippet));
                });
            }
        }
        catch { }
    }

    private void FilterThreads()
    {
        string q = SmsSearch.Trim();
        SmsThreads.Clear();
        foreach (var t in _allThreads)
        {
            if (string.IsNullOrEmpty(q) ||
                t.ContactName.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                t.Address.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                t.Snippet.Contains(q, StringComparison.OrdinalIgnoreCase))
            {
                SmsThreads.Add(t);
            }
        }
        RaisePropertyChanged(nameof(LatestSmsSender));
        RaisePropertyChanged(nameof(LatestSmsSnippet));
    }

    public async Task LoadThreadMessagesAsync(long threadId)
    {
        if (Cache.LoadJson<List<SmsMessageDto>>($"sms_thread_{threadId}") is { } cached)
        {
            Dispatch(() =>
            {
                ActiveMessages.Clear();
                foreach (var m in cached) ActiveMessages.Add(m);
            });
        }

        if (!Server.IsConnected) return;
        try
        {
            var resp = await Server.SendRpcAsync("sms.messages", new { threadId, limit = 100 });
            if (resp.Ok && resp.Payload is JsonElement el)
            {
                var list = el.Deserialize<List<SmsMessageDto>>(JsonDefaults.Options) ?? new();
                _ = Cache.SaveJsonAsync($"sms_thread_{threadId}", list);
                Dispatch(() =>
                {
                    if (SelectedThread?.ThreadId != threadId) return;
                    ActiveMessages.Clear();
                    foreach (var m in list) ActiveMessages.Add(m);
                });
            }
        }
        catch { }
    }

    public async Task SendSmsAsync()
    {
        string body = SmsDraft.Trim();
        string address = !string.IsNullOrWhiteSpace(NewSmsAddress) ? NewSmsAddress.Trim() : (SelectedThread?.Address ?? "");
        if (string.IsNullOrEmpty(body) || string.IsNullOrEmpty(address) || !Server.IsConnected) return;

        SmsDraft = "";
        try
        {
            var resp = await Server.SendRpcAsync("sms.send", new { address, body });
            if (!resp.Ok)
            {
                StatusMessage = resp.Error ?? "Не удалось отправить SMS";
                return;
            }
            if (SelectedThread is not null && SelectedThread.Address == address)
            {
                ActiveMessages.Add(new SmsMessageDto
                {
                    Address = address,
                    Body = body,
                    DateMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                    IsIncoming = false,
                    ThreadId = SelectedThread.ThreadId
                });
            }
            NewSmsAddress = "";
            StatusMessage = "SMS отправлено";
            _ = RefreshSmsThreadsAsync();
        }
        catch (Exception ex) { StatusMessage = ex.Message; }
    }

    public async Task RefreshContactsAsync()
    {
        if (!Server.IsConnected) return;
        try
        {
            var resp = await Server.SendRpcAsync("contacts.list", new { limit = 500 });
            if (resp.Ok && resp.Payload is JsonElement el)
            {
                var list = el.Deserialize<List<ContactDto>>(JsonDefaults.Options) ?? new();
                _ = Cache.SaveJsonAsync("contacts", list);
                Dispatch(() =>
                {
                    Contacts.Clear();
                    foreach (var c in list) Contacts.Add(c);
                });
            }
        }
        catch { }
    }

    public async Task RefreshAlbumsAsync()
    {
        if (!Server.IsConnected) return;
        try
        {
            var albumsResp = await Server.SendRpcAsync("photos.albums");
            if (albumsResp.Ok && albumsResp.Payload is JsonElement aEl)
            {
                var albums = aEl.Deserialize<List<PhotoAlbumDto>>(JsonDefaults.Options) ?? new();
                albums.Insert(0, new PhotoAlbumDto { BucketId = "", Name = "Все фото", Count = albums.Sum(a => a.Count) });
                Dispatch(() =>
                {
                    _suppressAlbumChange = true;
                    try
                    {
                        string currentBucket = _selectedAlbum?.BucketId ?? "";
                        PhotoAlbums.Clear();
                        foreach (var a in albums) PhotoAlbums.Add(a);
                        _selectedAlbum = PhotoAlbums.FirstOrDefault(a => a.BucketId == currentBucket) ?? PhotoAlbums.FirstOrDefault();
                        RaisePropertyChanged(nameof(SelectedAlbum));
                    }
                    finally
                    {
                        _suppressAlbumChange = false;
                    }
                });
            }
        }
        catch { }
    }

    public async Task RefreshPhotosAsync(string bucketId = "")
    {
        if (!Server.IsConnected) return;
        try
        {
            var listResp = await Server.SendRpcAsync("photos.list", new { bucketId, offset = 0, limit = 120 });
            if (listResp.Ok && listResp.Payload is JsonElement pEl)
            {
                var items = pEl.Deserialize<List<PhotoItemDto>>(JsonDefaults.Options) ?? new();
                if (string.IsNullOrEmpty(bucketId)) _ = Cache.SaveJsonAsync("photos_index", items);

                _thumbCts?.Cancel();
                _thumbCts = new CancellationTokenSource();
                var ct = _thumbCts.Token;

                var tiles = items.Select(i => new PhotoTileViewModel(i)).ToList();
                Dispatch(() =>
                {
                    _allPhotoTiles = tiles;
                    RebuildPhotoRows();
                });

                // Controlled bounded thumbnail worker (max 4 concurrent, zero task storm!)
                _ = Task.Run(async () =>
                {
                    await Parallel.ForEachAsync(
                        tiles,
                        new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = ct },
                        async (tile, token) => await LoadThumbnailAsync(tile, token));
                }, ct);
            }
        }
        catch { }
    }

    private void RebuildPhotoRows()
    {
        PhotoRows.Clear();
        const int cols = 5;
        for (int i = 0; i < _allPhotoTiles.Count; i += cols)
        {
            PhotoRows.Add(new PhotoRowViewModel(_allPhotoTiles.Skip(i).Take(cols).ToList()));
        }
    }

    private async Task LoadThumbnailAsync(PhotoTileViewModel tile, CancellationToken ct)
    {
        if (ct.IsCancellationRequested || tile.Thumbnail is not null) return;
        if (Cache.TryGetThumbnailBytes(tile.Item.Id, tile.Item.DateModifiedSec, out var cached))
        {
            var bmp = DecodeFrozenBitmap(cached, 200);
            if (bmp is not null) { Dispatch(() => tile.Thumbnail = bmp); return; }
        }

        if (!Server.IsConnected) return;
        try
        {
            await _thumbGate.WaitAsync(ct);
            try
            {
                byte[] bytes = await Server.RequestBinaryBytesAsync("photos.thumb", new { mediaId = tile.Item.Id }, TimeSpan.FromSeconds(15), ct);
                if (bytes.Length > 0)
                {
                    Cache.SaveThumbnailBytes(tile.Item.Id, tile.Item.DateModifiedSec, bytes);
                    var bmp = DecodeFrozenBitmap(bytes, 200);
                    if (bmp is not null) Dispatch(() => tile.Thumbnail = bmp);
                }
            }
            finally
            {
                _thumbGate.Release();
            }
        }
        catch { }
    }

    public async Task OpenLightboxAsync(PhotoTileViewModel tile)
    {
        LightboxTile = tile;
        LightboxImage = tile.Thumbnail;
        if (!Server.IsConnected) return;
        try
        {
            byte[] fullBytes = await Server.RequestBinaryBytesAsync("photos.full", new { mediaId = tile.Item.Id }, TimeSpan.FromSeconds(45));
            var fullBmp = DecodeFrozenBitmap(fullBytes, 0);
            if (fullBmp is not null && ReferenceEquals(LightboxTile, tile))
            {
                LightboxImage = fullBmp;
            }
        }
        catch (Exception ex) { StatusMessage = $"Ошибка загрузки фото: {ex.Message}"; }
    }

    public async Task LightboxNextAsync()
    {
        if (LightboxTile is null) return;
        int idx = _allPhotoTiles.IndexOf(LightboxTile);
        if (idx >= 0 && idx + 1 < _allPhotoTiles.Count)
            await OpenLightboxAsync(_allPhotoTiles[idx + 1]);
    }

    public async Task LightboxPreviousAsync()
    {
        if (LightboxTile is null) return;
        int idx = _allPhotoTiles.IndexOf(LightboxTile);
        if (idx > 0)
            await OpenLightboxAsync(_allPhotoTiles[idx - 1]);
    }

    public async Task SavePhotoToDownloadsAsync(PhotoTileViewModel tile)
    {
        if (!Server.IsConnected) return;
        try
        {
            string dir = Settings.EnsureDownloadsSubdir("Photos");
            string dest = Path.Combine(dir, Path.GetFileName(tile.Item.Name));
            await Server.RequestFileToDiskAsync("photos.full", new { mediaId = tile.Item.Id }, dest);
            StatusMessage = $"Фото сохранено: {Path.GetFileName(dest)}";
        }
        catch (Exception ex) { StatusMessage = ex.Message; }
    }

    public async Task CopyPhotoToClipboardAsync(PhotoTileViewModel tile)
    {
        if (!Server.IsConnected) return;
        try
        {
            StatusMessage = "Копирование фото...";
            byte[] fullBytes = await Server.RequestBinaryBytesAsync("photos.full", new { mediaId = tile.Item.Id }, TimeSpan.FromSeconds(30));
            var bmp = DecodeFrozenBitmap(fullBytes, 0);
            if (bmp is not null)
            {
                Dispatch(() =>
                {
                    Clipboard.SetImage(bmp);
                    StatusMessage = "Фото скопировано в буфер обмена";
                });
            }
        }
        catch (Exception ex) { StatusMessage = ex.Message; }
    }

    public void CopyLightboxToClipboard()
    {
        if (LightboxImage is not null)
        {
            Clipboard.SetImage(LightboxImage);
            StatusMessage = "Фото скопировано в буфер обмена";
        }
    }

    public void AddClipboardHistory(ClipboardItemDto item)
    {
        if (string.IsNullOrWhiteSpace(item.Text)) return;
        var existing = ClipboardHistory.FirstOrDefault(c => c.Sha256 == item.Sha256);
        if (existing is not null) ClipboardHistory.Remove(existing);
        ClipboardHistory.Insert(0, item);
        while (ClipboardHistory.Count > 30) ClipboardHistory.RemoveAt(ClipboardHistory.Count - 1);
        RaisePropertyChanged(nameof(LatestClipboardPreview));
        _ = Cache.SaveJsonAsync("clipboard", ClipboardHistory.ToList());
    }

    public async Task PushClipboardTextToPhoneAsync(string text)
    {
        if (string.IsNullOrEmpty(text) || !Server.IsConnected) return;
        var item = new ClipboardItemDto
        {
            Text = text,
            Sha256 = WireCrypto.ComputeSha256Hex(Encoding.UTF8.GetBytes(text)),
            Source = "pc"
        };
        AddClipboardHistory(item);
        await Server.SendEventAsync("clipboard.push", item);
        StatusMessage = "Текст отправлен в буфер телефона";
    }

    public async Task SendFilesToPhoneAsync(IEnumerable<string> paths)
    {
        if (!Server.IsConnected) { StatusMessage = "Телефон не подключён"; return; }
        foreach (string p in paths)
        {
            if (File.Exists(p))
            {
                try
                {
                    await Server.SendFileToPhoneAsync(p, "file_to_phone");
                    StatusMessage = $"Отправлен файл: {Path.GetFileName(p)}";
                }
                catch (Exception ex) { StatusMessage = $"Ошибка отправки: {ex.Message}"; }
            }
        }
    }

    public async Task RefreshPhoneFilesAsync(string path)
    {
        if (!Server.IsConnected) return;
        CurrentPhonePath = path;
        try
        {
            var resp = await Server.SendRpcAsync("files.list", new { path });
            if (resp.Ok && resp.Payload is JsonElement el)
            {
                var list = el.Deserialize<List<FileEntryDto>>(JsonDefaults.Options) ?? new();
                Dispatch(() =>
                {
                    PhoneFiles.Clear();
                    foreach (var f in list) PhoneFiles.Add(f);
                });
            }
        }
        catch { }
    }

    public async Task DownloadPhoneFileAsync(FileEntryDto entry)
    {
        if (entry.IsDirectory)
        {
            await RefreshPhoneFilesAsync(entry.Path);
            return;
        }
        if (!Server.IsConnected) return;
        try
        {
            string dir = Settings.EnsureDownloadsSubdir();
            string dest = Path.Combine(dir, Path.GetFileName(entry.Name));
            await Server.RequestFileToDiskAsync("files.download", new { path = entry.Path }, dest);
            StatusMessage = $"Скачано: {Path.GetFileName(dest)}";
        }
        catch (Exception ex) { StatusMessage = ex.Message; }
    }

    public async Task RefreshAdbDevicesAsync()
    {
        var list = await Scrcpy.ListDevicesAsync();
        Dispatch(() =>
        {
            AdbDevices.Clear();
            foreach (var d in list) AdbDevices.Add(d);
            SelectedAdbDevice ??= AdbDevices.FirstOrDefault();
            bool hasScrcpy = Scrcpy.FindScrcpyPath() is not null;
            ScrcpyStatus = hasScrcpy
                ? (AdbDevices.Count > 0 ? $"Найдено устройств ADB: {AdbDevices.Count}" : "scrcpy готов. Подключите телефон по USB или Wi-Fi ADB.")
                : "scrcpy не установлен — нажмите «Скачать scrcpy» (1 клик).";
        });
    }

    public void LaunchScrcpy()
    {
        var opts = new ScrcpyLaunchOptions(
            Settings.ScrcpyPreset,
            Settings.ScrcpyAudio,
            Settings.ScrcpyTurnScreenOff,
            Settings.ScrcpyStayAwake,
            Settings.ScrcpyAlwaysOnTop,
            Settings.ScrcpyBorderless);
        var res = Scrcpy.LaunchScrcpy(SelectedAdbDevice?.Serial, opts);
        ScrcpyStatus = res.Message;
    }

    public async Task DownloadScrcpyAsync()
    {
        ScrcpyStatus = "Скачивание scrcpy с GitHub...";
        var prog = new Progress<int>(p => ScrcpyStatus = $"Скачивание scrcpy: {p}%");
        var res = await Scrcpy.DownloadOfficialScrcpyAsync(prog);
        ScrcpyStatus = res.Message;
        await RefreshAdbDevicesAsync();
    }

    public async Task CheckUpdateAsync(bool silent = false)
    {
        if (!silent) UpdateStatus = "Проверка обновлений...";
        var res = await Updater.CheckForUpdateAsync(Settings.GitHubRepo);
        _availableUpdate = res.UpdateAvailable ? res.Update : null;
        RaisePropertyChanged(nameof(HasAvailableUpdate));
        if (!silent || res.UpdateAvailable)
        {
            UpdateStatus = res.Message;
        }
        if (silent && res.UpdateAvailable && Settings.AutoInstallUpdates)
        {
            Tray.ShowBalloon("Обновление PhoneLink", $"Найдена версия v{res.Update?.LatestVersion}, идёт автоустановка...");
            await InstallAvailableUpdateAsync();
        }
    }

    private Task CheckUpdateSilentAsync() => CheckUpdateAsync(silent: true);

    private async Task RunPeriodicUpdateLoopAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromHours(4));
        try
        {
            while (await timer.WaitForNextTickAsync(ct))
            {
                await CheckUpdateSilentAsync();
            }
        }
        catch { }
    }

    public async Task InstallAvailableUpdateAsync()
    {
        if (_availableUpdate is null) return;
        try
        {
            var prog = new Progress<DownloadProgress>(p => UpdateStatus = $"Загрузка обновления: {p.Percent}%");
            string file = await Updater.DownloadAssetAsync(_availableUpdate, prog);
            var (ok, msg) = GitHubUpdateService.ApplyUpdateAndRestart(file);
            UpdateStatus = msg;
            if (ok)
            {
                Application.Current.Shutdown();
            }
        }
        catch (Exception ex) { UpdateStatus = $"Ошибка обновления: {ex.Message}"; }
    }

    public async Task PushApkToPhoneAsync(string apkPath)
    {
        if (!Server.IsConnected) { UpdateStatus = "Подключите телефон для отправки APK"; return; }
        try
        {
            UpdateStatus = "Отправка APK на телефон...";
            await Server.SendFileToPhoneAsync(apkPath, "apk_update");
            UpdateStatus = "APK отправлен! Подтвердите установку на телефоне.";
        }
        catch (Exception ex) { UpdateStatus = $"Ошибка отправки APK: {ex.Message}"; }
    }

    public void OpenDownloadsFolder()
    {
        string dir = Settings.EnsureDownloadsSubdir();
        Process.Start(new ProcessStartInfo("explorer.exe", dir) { UseShellExecute = true });
    }

    private static BitmapImage? DecodeFrozenBitmap(byte[] bytes, int decodeWidth)
    {
        try
        {
            using var ms = new MemoryStream(bytes);
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            if (decodeWidth > 0) bmp.DecodePixelWidth = decodeWidth;
            bmp.StreamSource = ms;
            bmp.EndInit();
            bmp.Freeze();
            return bmp;
        }
        catch
        {
            return null;
        }
    }

    private static void Dispatch(Action action)
    {
        var disp = Application.Current?.Dispatcher;
        if (disp is null || disp.CheckAccess()) action();
        else disp.InvokeAsync(action);
    }

    public void Dispose()
    {
        _periodicCts.Cancel();
        _periodicCts.Dispose();
        _thumbCts?.Cancel();
        Tunnel.Dispose();
        ClipboardMonitor.Dispose();
        Scrcpy.Dispose();
        Server.Dispose();
        Discovery.Dispose();
        Tray.Dispose();
    }
}
