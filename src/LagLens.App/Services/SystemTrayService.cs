using System.Drawing;
using System.IO;
using System.Windows;
using System.Windows.Forms;
using Application = System.Windows.Application;

namespace LagLens.App.Services;

/// <summary>
/// Manages the Windows system tray icon and context menu cleanly without third-party dependencies.
/// Disposes all Win32 icon handles on exit.
/// </summary>
public sealed class SystemTrayService : IDisposable
{
    private NotifyIcon? _notifyIcon;
    private Icon? _icon;
    private ToolStripMenuItem? _gamingItem;
    private ToolStripMenuItem? _pauseItem;

    public event Action? OpenRequested;
    public event Action? ReplayRequested;
    public event Action? SaveIncidentRequested;
    public event Action? ToggleGamingModeRequested;
    public event Action? TogglePauseRequested;
    public event Action? SettingsRequested;
    public event Action? ExitRequested;

    public void Initialize()
    {
        try
        {
            var streamInfo = Application.GetResourceStream(new Uri("pack://application:,,,/Assets/LagLens.ico"));
            if (streamInfo is not null)
            {
                using Stream s = streamInfo.Stream;
                _icon = new Icon(s);
            }
        }
        catch
        {
            _icon = SystemIcons.Application;
        }

        var menu = new ContextMenuStrip();
        menu.Items.Add("Open LagLens", null, (_, _) => OpenRequested?.Invoke());
        menu.Items.Add("Replay Last 60 Seconds", null, (_, _) => ReplayRequested?.Invoke());
        menu.Items.Add("Save Incident", null, (_, _) => SaveIncidentRequested?.Invoke());
        menu.Items.Add(new ToolStripSeparator());
        _gamingItem = new ToolStripMenuItem("Enable Gaming Mode", null, (_, _) => ToggleGamingModeRequested?.Invoke());
        _pauseItem = new ToolStripMenuItem("Pause Monitoring", null, (_, _) => TogglePauseRequested?.Invoke());
        menu.Items.Add(_gamingItem);
        menu.Items.Add(_pauseItem);
        menu.Items.Add("Settings", null, (_, _) => SettingsRequested?.Invoke());
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Exit", null, (_, _) => ExitRequested?.Invoke());

        _notifyIcon = new NotifyIcon
        {
            Icon = _icon ?? SystemIcons.Application,
            Text = "LagLens — Rewind your PC's performance.",
            Visible = true,
            ContextMenuStrip = menu
        };

        _notifyIcon.DoubleClick += (_, _) => OpenRequested?.Invoke();
    }

    public void UpdateStates(bool gamingActive, bool paused, int historySec)
    {
        if (_gamingItem is not null)
            _gamingItem.Text = gamingActive ? "Disable Gaming Mode" : "Enable Gaming Mode";
        if (_pauseItem is not null)
            _pauseItem.Text = paused ? "Resume Monitoring" : "Pause Monitoring";
        if (_notifyIcon is not null)
        {
            _notifyIcon.Text = paused
                ? "LagLens — Paused"
                : gamingActive
                    ? "LagLens — Gaming Mode Active"
                    : $"LagLens — Rewind last {historySec}s";
        }
    }

    public void ShowBalloon(string title, string message, ToolTipIcon icon = ToolTipIcon.Info)
    {
        try
        {
            _notifyIcon?.ShowBalloonTip(3500, title, message, icon);
        }
        catch { }
    }

    public void Dispose()
    {
        if (_notifyIcon is not null)
        {
            _notifyIcon.Visible = false;
            _notifyIcon.ContextMenuStrip?.Dispose();
            _notifyIcon.Dispose();
            _notifyIcon = null;
        }
        _icon?.Dispose();
        _icon = null;
    }
}
