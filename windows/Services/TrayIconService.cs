using System.Reflection;
using Drawing = System.Drawing;
using Forms = System.Windows.Forms;

namespace PhoneLink.Windows.Services;

public sealed class TrayIconService : IDisposable
{
    private readonly Forms.NotifyIcon _notifyIcon;

    public event Action? OpenRequested;
    public event Action? ScreenMirrorRequested;
    public event Action? ExitRequested;

    public TrayIconService()
    {
        _notifyIcon = new Forms.NotifyIcon
        {
            Text = "PhoneLink — Ожидание подключения",
            Icon = LoadEmbeddedIcon() ?? Drawing.SystemIcons.Application,
            Visible = true
        };

        var menu = new Forms.ContextMenuStrip();
        menu.Items.Add("Открыть PhoneLink", null, (_, _) => OpenRequested?.Invoke());
        menu.Items.Add("Экран телефона (scrcpy)", null, (_, _) => ScreenMirrorRequested?.Invoke());
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add("Выход", null, (_, _) => ExitRequested?.Invoke());

        _notifyIcon.ContextMenuStrip = menu;
        _notifyIcon.DoubleClick += (_, _) => OpenRequested?.Invoke();
    }

    public void UpdateTooltip(string text)
    {
        _notifyIcon.Text = text.Length > 63 ? text[..63] : text;
    }

    public void ShowBalloon(string title, string text)
    {
        _notifyIcon.ShowBalloonTip(3500, title, text, Forms.ToolTipIcon.Info);
    }

    private static Drawing.Icon? LoadEmbeddedIcon()
    {
        try
        {
            var asm = Assembly.GetExecutingAssembly();
            string? resName = asm.GetManifestResourceNames().FirstOrDefault(n => n.EndsWith("phonelink.ico", StringComparison.OrdinalIgnoreCase));
            if (resName is null) return null;
            using var stream = asm.GetManifestResourceStream(resName);
            return stream is not null ? new Drawing.Icon(stream) : null;
        }
        catch
        {
            return null;
        }
    }

    public void Dispose()
    {
        _notifyIcon.Visible = false;
        _notifyIcon.Dispose();
    }
}
