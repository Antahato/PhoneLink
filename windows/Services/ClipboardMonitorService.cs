using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Interop;
using PhoneLink.Windows.Protocol;

namespace PhoneLink.Windows.Services;

public sealed class ClipboardMonitorService : IDisposable
{
    private const int WM_CLIPBOARDUPDATE = 0x031D;

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool AddClipboardFormatListener(IntPtr hwnd);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool RemoveClipboardFormatListener(IntPtr hwnd);

    private HwndSource? _hwndSource;
    private string _lastSha256 = "";

    public event Action<string, string>? LocalTextCopied; // (text, sha256)

    public void Start(Window ownerWindow)
    {
        var helper = new WindowInteropHelper(ownerWindow);
        if (helper.Handle == IntPtr.Zero) return;
        _hwndSource = HwndSource.FromHwnd(helper.Handle);
        _hwndSource?.AddHook(WndProc);
        AddClipboardFormatListener(helper.Handle);
    }

    public void ApplyRemoteText(string text, string? sha256 = null)
    {
        if (string.IsNullOrEmpty(text)) return;
        string hash = string.IsNullOrEmpty(sha256)
            ? WireCrypto.ComputeSha256Hex(Encoding.UTF8.GetBytes(text))
            : sha256;
        _lastSha256 = hash;

        Application.Current?.Dispatcher.InvokeAsync(() =>
        {
            try
            {
                Clipboard.SetText(text);
            }
            catch
            {
                // Clipboard temporarily locked by another process
            }
        });
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WM_CLIPBOARDUPDATE)
        {
            try
            {
                if (Clipboard.ContainsText())
                {
                    string text = Clipboard.GetText();
                    if (!string.IsNullOrEmpty(text) && text.Length <= 200_000)
                    {
                        string hash = WireCrypto.ComputeSha256Hex(Encoding.UTF8.GetBytes(text));
                        if (!string.Equals(hash, _lastSha256, StringComparison.OrdinalIgnoreCase))
                        {
                            _lastSha256 = hash;
                            LocalTextCopied?.Invoke(text, hash);
                        }
                    }
                }
            }
            catch
            {
                // Ignore transient clipboard lock
            }
        }
        return IntPtr.Zero;
    }

    public void Dispose()
    {
        if (_hwndSource is not null)
        {
            try { RemoveClipboardFormatListener(_hwndSource.Handle); } catch { }
            _hwndSource.RemoveHook(WndProc);
            _hwndSource = null;
        }
    }
}
