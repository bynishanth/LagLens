using System.Runtime.InteropServices;
using LagLens.Windows.Native;
using Microsoft.Win32;

namespace LagLens.Windows.Interop;

/// <summary>
/// Registers a single system-wide hotkey via Win32 RegisterHotKey with MOD_NOREPEAT.
/// Handles conflicts gracefully and cleanly unregisters on disposal.
/// </summary>
public sealed class GlobalHotkeyService : IDisposable
{
    private const int HotkeyId = 0x4C4C; // "LL"
    private IntPtr _hwnd = IntPtr.Zero;
    private bool _registered;

    public bool IsRegistered => _registered;
    public string ActiveBindingText { get; private set; } = "Ctrl+Shift+Space";
    public string? LastError { get; private set; }

    public event Action? HotkeyPressed;

    public bool Register(IntPtr hwnd, string modifiersText, string keyText)
    {
        Unregister();
        _hwnd = hwnd;

        uint mods = ParseModifiers(modifiersText) | NativeMethods.MOD_NOREPEAT;
        uint vk = ParseVirtualKey(keyText);
        if (vk == 0)
        {
            LastError = $"Unsupported hotkey key '{keyText}'.";
            return false;
        }

        if (NativeMethods.RegisterHotKey(_hwnd, HotkeyId, mods, vk))
        {
            _registered = true;
            ActiveBindingText = $"{modifiersText}+{keyText}";
            LastError = null;
            return true;
        }

        int err = Marshal.GetLastWin32Error();
        _registered = false;
        LastError = err == 1409
            ? $"{modifiersText}+{keyText} is already registered by another app (e.g., IME switcher or PowerToys). Choose another shortcut or use the tray menu."
            : $"Could not register {modifiersText}+{keyText} (Win32 error {err}).";
        return false;
    }

    public bool HandleMessage(int msg, IntPtr wParam)
    {
        if (msg == NativeMethods.WM_HOTKEY && wParam.ToInt32() == HotkeyId)
        {
            HotkeyPressed?.Invoke();
            return true;
        }
        return false;
    }

    public void Unregister()
    {
        if (_registered && _hwnd != IntPtr.Zero)
        {
            NativeMethods.UnregisterHotKey(_hwnd, HotkeyId);
        }
        _registered = false;
    }

    public static uint ParseModifiers(string text)
    {
        uint mods = 0;
        foreach (var part in text.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (part.Equals("Ctrl", StringComparison.OrdinalIgnoreCase) || part.Equals("Control", StringComparison.OrdinalIgnoreCase))
                mods |= NativeMethods.MOD_CONTROL;
            else if (part.Equals("Shift", StringComparison.OrdinalIgnoreCase))
                mods |= NativeMethods.MOD_SHIFT;
            else if (part.Equals("Alt", StringComparison.OrdinalIgnoreCase))
                mods |= NativeMethods.MOD_ALT;
            else if (part.Equals("Win", StringComparison.OrdinalIgnoreCase))
                mods |= NativeMethods.MOD_WIN;
        }
        return mods;
    }

    public static uint ParseVirtualKey(string key)
    {
        string k = key.Trim().ToUpperInvariant();
        if (k.Length == 1 && k[0] is >= 'A' and <= 'Z') return k[0];
        if (k.Length == 1 && k[0] is >= '0' and <= '9') return k[0];
        return k switch
        {
            "SPACE" => 0x20,
            "F1" => 0x70, "F2" => 0x71, "F3" => 0x72, "F4" => 0x73,
            "F5" => 0x74, "F6" => 0x75, "F7" => 0x76, "F8" => 0x77,
            "F9" => 0x78, "F10" => 0x79, "F11" => 0x7A, "F12" => 0x7B,
            "PAUSE" => 0x13,
            "INSERT" => 0x2D,
            "`" or "OEM3" or "GRAVE" => 0xC0,
            _ => 0
        };
    }

    public void Dispose() => Unregister();
}

/// <summary>
/// Watches Windows suspend/resume power events so MonitoringEngine marks sleep gaps explicitly.
/// </summary>
public sealed class SystemPowerEventsWatcher : IDisposable
{
    public event Action? Resumed;

    public SystemPowerEventsWatcher()
    {
        SystemEvents.PowerModeChanged += OnPowerModeChanged;
    }

    private void OnPowerModeChanged(object sender, PowerModeChangedEventArgs e)
    {
        if (e.Mode == PowerModes.Resume)
        {
            Resumed?.Invoke();
        }
    }

    public void Dispose()
    {
        SystemEvents.PowerModeChanged -= OnPowerModeChanged;
    }
}
