using System.Windows;
using PhoneLink.Windows.Config;
using PhoneLink.Windows.Views;

namespace PhoneLink.Windows;

public partial class App : Application
{
    private const string MutexName = "PhoneLink_SingleInstance_Mutex_v1";
    private const string ActivateEventName = "PhoneLink_ActivateWindow_Event_v1";

    private Mutex? _singleInstanceMutex;
    private EventWaitHandle? _activateEvent;
    private MainWindow? _mainWindow;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        _singleInstanceMutex = new Mutex(true, MutexName, out bool isFirstInstance);
        if (!isFirstInstance)
        {
            try
            {
                using var ev = EventWaitHandle.OpenExisting(ActivateEventName);
                ev.Set();
            }
            catch { }
            Shutdown();
            return;
        }

        _activateEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ActivateEventName);
        Task.Run(() =>
        {
            while (_activateEvent.WaitOne())
            {
                Dispatcher.Invoke(() => _mainWindow?.RestoreFromTray());
            }
        });

        var settings = AppSettings.Load();
        bool startMinimized = e.Args.Contains("--minimized", StringComparer.OrdinalIgnoreCase) || settings.StartMinimized;

        _mainWindow = new MainWindow(settings);
        MainWindow = _mainWindow;

        if (!startMinimized)
        {
            _mainWindow.Show();
        }
        else
        {
            // Ensure HWND is created for clipboard listener without flashing window
            _mainWindow.Show();
            _mainWindow.Hide();
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        try { _activateEvent?.Dispose(); } catch { }
        try { _singleInstanceMutex?.ReleaseMutex(); } catch { }
        try { _singleInstanceMutex?.Dispose(); } catch { }
        base.OnExit(e);
    }
}
