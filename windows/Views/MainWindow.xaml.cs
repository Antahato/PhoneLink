using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media.Animation;
using Microsoft.Win32;
using PhoneLink.Windows.Config;
using PhoneLink.Windows.Protocol;
using PhoneLink.Windows.ViewModels;

namespace PhoneLink.Windows.Views;

public partial class MainWindow : Window
{
    private const int DWMWA_USE_IMMERSIVE_DARK_MODE = 20;
    private const int DWMWA_WINDOW_CORNER_PREFERENCE = 33;

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

    private readonly MainViewModel _vm;
    private bool _forceExit;

    public MainWindow(AppSettings settings)
    {
        InitializeComponent();
        _vm = new MainViewModel(settings);
        DataContext = _vm;

        _vm.Tray.OpenRequested += () => Dispatcher.Invoke(RestoreFromTray);
        _vm.Tray.ScreenMirrorRequested += () => Dispatcher.Invoke(() =>
        {
            RestoreFromTray();
            _vm.LaunchScrcpy();
        });
        _vm.Tray.ExitRequested += () => Dispatcher.Invoke(() =>
        {
            _forceExit = true;
            _vm.Dispose();
            Application.Current.Shutdown();
        });
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        var handle = new WindowInteropHelper(this).Handle;
        if (handle != IntPtr.Zero)
        {
            int dark = 1;
            DwmSetWindowAttribute(handle, DWMWA_USE_IMMERSIVE_DARK_MODE, ref dark, sizeof(int));
            int rounded = 2; // DWMWCP_ROUND
            DwmSetWindowAttribute(handle, DWMWA_WINDOW_CORNER_PREFERENCE, ref rounded, sizeof(int));
        }
        _vm.ClipboardMonitor.Start(this);
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (!_forceExit && _vm.Settings.MinimizeToTray)
        {
            e.Cancel = true;
            Hide();
            return;
        }
        _vm.Dispose();
        base.OnClosing(e);
        Application.Current.Shutdown();
    }

    public void RestoreFromTray()
    {
        Show();
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
        Topmost = true;
        Topmost = false;
        Focus();
    }

    private void AnimateTabEntrance()
    {
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        var fade = new DoubleAnimation(0.0, 1.0, TimeSpan.FromMilliseconds(180)) { EasingFunction = ease };
        var slide = new DoubleAnimation(10.0, 0.0, TimeSpan.FromMilliseconds(180)) { EasingFunction = ease };
        AnimatedContentHost.BeginAnimation(OpacityProperty, fade);
        ContentSlideTransform.BeginAnimation(System.Windows.Media.TranslateTransform.YProperty, slide);
    }

    private void AnimateLightboxOpen()
    {
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        LightboxOverlay.BeginAnimation(OpacityProperty, new DoubleAnimation(0.0, 1.0, TimeSpan.FromMilliseconds(160)) { EasingFunction = ease });
        LightboxScale.BeginAnimation(System.Windows.Media.ScaleTransform.ScaleXProperty, new DoubleAnimation(0.95, 1.0, TimeSpan.FromMilliseconds(170)) { EasingFunction = ease });
        LightboxScale.BeginAnimation(System.Windows.Media.ScaleTransform.ScaleYProperty, new DoubleAnimation(0.95, 1.0, TimeSpan.FromMilliseconds(170)) { EasingFunction = ease });
    }

    private void SelectTab(int idx)
    {
        if (_vm.SelectedTabIndex == idx) return;
        _vm.SelectedTabIndex = idx;
        NavMessages.IsChecked = idx == 0;
        NavPhotos.IsChecked = idx == 1;
        NavCalls.IsChecked = idx == 2;
        NavFiles.IsChecked = idx == 3;
        NavScreen.IsChecked = idx == 4;
        NavSettings.IsChecked = idx == 5;
        AnimateTabEntrance();
    }

    private void Nav_Click(object sender, RoutedEventArgs e)
    {
        if (sender is RadioButton rb && int.TryParse(rb.Tag?.ToString(), out int idx))
        {
            SelectTab(idx);
        }
    }

    private void JumpToMessages_Click(object s, MouseButtonEventArgs e) => SelectTab(0);
    private void JumpToFiles_Click(object s, MouseButtonEventArgs e) => SelectTab(3);
    private void PickFilesCard_Click(object s, MouseButtonEventArgs e) => PickFilesToSend_Click(s, new RoutedEventArgs());

    private void Window_DragEnter(object sender, DragEventArgs e)
    {
        if (e.Data.GetDataPresent(DataFormats.FileDrop))
        {
            DragOverlay.Visibility = Visibility.Visible;
            DragOverlay.BeginAnimation(OpacityProperty, new DoubleAnimation(0.0, 1.0, TimeSpan.FromMilliseconds(140)));
        }
    }

    private void Window_DragLeave(object sender, DragEventArgs e)
    {
        DragOverlay.Visibility = Visibility.Collapsed;
    }

    private void Window_DragOver(object sender, DragEventArgs e)
    {
        e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private async void Window_Drop(object sender, DragEventArgs e)
    {
        DragOverlay.Visibility = Visibility.Collapsed;
        if (e.Data.GetDataPresent(DataFormats.FileDrop) && e.Data.GetData(DataFormats.FileDrop) is string[] files)
        {
            await _vm.SendFilesToPhoneAsync(files);
        }
    }

    private async void Window_KeyDown(object sender, KeyEventArgs e)
    {
        if (_vm.IsLightboxOpen)
        {
            if (e.Key == Key.Escape) { _vm.LightboxTile = null; e.Handled = true; }
            else if (e.Key == Key.Right) { await _vm.LightboxNextAsync(); e.Handled = true; }
            else if (e.Key == Key.Left) { await _vm.LightboxPreviousAsync(); e.Handled = true; }
        }
    }

    // Left Phone Card Quick Controls
    private async void CycleRinger_Click(object s, RoutedEventArgs e) => await _vm.CycleRingerModeAsync();
    private async void ToggleDnd_Click(object s, RoutedEventArgs e) => await _vm.ToggleDndAsync();
    private async void ToggleFindPhone_Click(object s, RoutedEventArgs e) => await _vm.ToggleFindPhoneAsync();
    private void QuickLaunchScrcpy_Click(object s, RoutedEventArgs e) => _vm.LaunchScrcpy();
    private async void SyncAll_Click(object s, RoutedEventArgs e) => await _vm.SyncAllAsync();

    // Calls & Dialpad
    private async void RefreshCalls_Click(object s, RoutedEventArgs e) => await _vm.RefreshCallLogAsync();
    private void DialDigit_Click(object s, RoutedEventArgs e)
    {
        if (s is Button b && b.Tag is string d) _vm.AppendDialDigit(d);
    }
    private void DialBackspace_Click(object s, RoutedEventArgs e) => _vm.BackspaceDial();
    private async void Dial_Click(object s, RoutedEventArgs e) => await _vm.DialAsync();
    private async void DialFromLog_Click(object s, RoutedEventArgs e)
    {
        if (s is Button b && b.Tag is string num) await _vm.DialAsync(num);
    }

    // SMS
    private async void RefreshSms_Click(object s, RoutedEventArgs e) => await _vm.RefreshSmsThreadsAsync();
    private async void SendSms_Click(object s, RoutedEventArgs e) => await _vm.SendSmsAsync();
    private async void SmsDraft_KeyDown(object s, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            await _vm.SendSmsAsync();
        }
    }

    // Photos
    private async void RefreshPhotos_Click(object s, RoutedEventArgs e)
    {
        await _vm.RefreshAlbumsAsync();
        await _vm.RefreshPhotosAsync(_vm.SelectedAlbum?.BucketId ?? "");
    }
    private void OpenDownloads_Click(object s, RoutedEventArgs e) => _vm.OpenDownloadsFolder();
    private async void PhotoTile_Click(object s, MouseButtonEventArgs e)
    {
        if (s is FrameworkElement fe && fe.Tag is PhotoTileViewModel tile)
        {
            AnimateLightboxOpen();
            await _vm.OpenLightboxAsync(tile);
        }
    }
    private async void TileCopy_Click(object s, RoutedEventArgs e)
    {
        e.Handled = true;
        if (s is Button b && b.Tag is PhotoTileViewModel tile) await _vm.CopyPhotoToClipboardAsync(tile);
    }
    private async void TileSave_Click(object s, RoutedEventArgs e)
    {
        e.Handled = true;
        if (s is Button b && b.Tag is PhotoTileViewModel tile) await _vm.SavePhotoToDownloadsAsync(tile);
    }
    private async void LightboxPrev_Click(object s, RoutedEventArgs e) => await _vm.LightboxPreviousAsync();
    private async void LightboxNext_Click(object s, RoutedEventArgs e) => await _vm.LightboxNextAsync();
    private void LightboxCopy_Click(object s, RoutedEventArgs e) => _vm.CopyLightboxToClipboard();
    private async void LightboxSave_Click(object s, RoutedEventArgs e)
    {
        if (_vm.LightboxTile is not null) await _vm.SavePhotoToDownloadsAsync(_vm.LightboxTile);
    }
    private void LightboxClose_Click(object s, RoutedEventArgs e) => _vm.LightboxTile = null;

    // Clipboard & Files
    private async void SendCurrentClipboard_Click(object s, RoutedEventArgs e)
    {
        if (Clipboard.ContainsText())
            await _vm.PushClipboardTextToPhoneAsync(Clipboard.GetText());
    }
    private void CopyClipItem_Click(object s, RoutedEventArgs e)
    {
        if (s is Button b && b.Tag is string txt) _vm.ClipboardMonitor.ApplyRemoteText(txt);
    }
    private async void PushClipItem_Click(object s, RoutedEventArgs e)
    {
        if (s is Button b && b.Tag is string txt) await _vm.PushClipboardTextToPhoneAsync(txt);
    }
    private async void PickFilesToSend_Click(object s, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog { Multiselect = true, Title = "Выберите файлы для отправки на телефон" };
        if (dlg.ShowDialog() == true)
            await _vm.SendFilesToPhoneAsync(dlg.FileNames);
    }
    private async void BrowseFolder_Click(object s, RoutedEventArgs e)
    {
        if (s is Button b && b.Tag is string path) await _vm.RefreshPhoneFilesAsync(path);
    }
    private async void DownloadPhoneFile_Click(object s, RoutedEventArgs e)
    {
        if (s is Button b && b.Tag is FileEntryDto entry) await _vm.DownloadPhoneFileAsync(entry);
    }

    // Scrcpy
    private async void RefreshAdb_Click(object s, RoutedEventArgs e) => await _vm.RefreshAdbDevicesAsync();
    private async void DownloadScrcpy_Click(object s, RoutedEventArgs e) => await _vm.DownloadScrcpyAsync();
    private void LaunchScrcpy_Click(object s, RoutedEventArgs e) { _vm.Settings.Save(); _vm.LaunchScrcpy(); }
    private void StopScrcpy_Click(object s, RoutedEventArgs e) => _vm.Scrcpy.StopScrcpy();
    private async void PairAdb_Click(object s, RoutedEventArgs e)
    {
        var res = await _vm.Scrcpy.PairWirelessAsync(_vm.WirelessPairAddress, _vm.WirelessPairCode);
        _vm.ScrcpyStatus = res.Message;
    }
    private async void ConnectAdb_Click(object s, RoutedEventArgs e)
    {
        var res = await _vm.Scrcpy.ConnectWirelessAsync(_vm.WirelessConnectAddress);
        _vm.ScrcpyStatus = res.Message;
        await _vm.RefreshAdbDevicesAsync();
    }

    // Settings & OTA
    private void RegeneratePin_Click(object s, RoutedEventArgs e) => _vm.PairingPin = AppSettings.GeneratePin();
    private async void CheckUpdate_Click(object s, RoutedEventArgs e) => await _vm.CheckUpdateAsync();
    private async void InstallUpdate_Click(object s, RoutedEventArgs e) => await _vm.InstallAvailableUpdateAsync();
    private async void PushApk_Click(object s, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog { Filter = "Android APK (*.apk)|*.apk", Title = "Выберите PhoneLink APK для установки на телефон" };
        if (dlg.ShowDialog() == true)
            await _vm.PushApkToPhoneAsync(dlg.FileName);
    }
}
