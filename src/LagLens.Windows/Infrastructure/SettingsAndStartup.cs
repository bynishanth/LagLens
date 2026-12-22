using System.Text.Json;
using LagLens.Core.Models;
using LagLens.Core.Storage;
using Microsoft.Win32;

namespace LagLens.Windows.Infrastructure;

public sealed class JsonSettingsService : ISettingsService
{
    private readonly string _settingsPath;
    private static readonly JsonSerializerOptions Opts = new() { WriteIndented = true };

    public AppSettings Current { get; private set; } = AppSettings.CreateDefault();

    public JsonSettingsService(string? customPath = null)
    {
        _settingsPath = customPath ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "LagLens", "settings.json");
        Directory.CreateDirectory(Path.GetDirectoryName(_settingsPath)!);
    }

    public string SettingsPath => _settingsPath;

    public AppSettings Load()
    {
        try
        {
            if (File.Exists(_settingsPath))
            {
                string json = File.ReadAllText(_settingsPath);
                var loaded = JsonSerializer.Deserialize<AppSettings>(json, Opts);
                if (loaded is not null)
                {
                    Current = loaded;
                    return Current;
                }
            }
        }
        catch
        {
            // Fall back cleanly to defaults if settings file is corrupted.
        }

        Current = AppSettings.CreateDefault();
        return Current;
    }

    public void Save(AppSettings settings)
    {
        Current = settings;
        string json = JsonSerializer.Serialize(settings, Opts);
        string tmp = _settingsPath + ".tmp";
        File.WriteAllText(tmp, json);
        File.Move(tmp, _settingsPath, overwrite: true);
    }

    public AppSettings ResetToDefaults()
    {
        var defaults = AppSettings.CreateDefault();
        Save(defaults);
        return defaults;
    }
}

/// <summary>
/// Manages opt-in launch-at-startup using HKCU\Software\Microsoft\Windows\CurrentVersion\Run.
/// Requires zero administrator privileges.
/// </summary>
public static class StartupManager
{
    private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ValueName = "LagLens";

    public static bool IsEnabled()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: false);
            return key?.GetValue(ValueName) is string s && !string.IsNullOrWhiteSpace(s);
        }
        catch
        {
            return false;
        }
    }

    public static void SetEnabled(bool enabled, string? executablePath = null)
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: true)
                            ?? Registry.CurrentUser.CreateSubKey(RunKeyPath);
            if (enabled)
            {
                string exe = executablePath ?? Environment.ProcessPath ?? string.Empty;
                if (!string.IsNullOrWhiteSpace(exe))
                {
                    key.SetValue(ValueName, $"\"{exe}\" --minimized");
                }
            }
            else
            {
                key.DeleteValue(ValueName, throwOnMissingValue: false);
            }
        }
        catch
        {
            // Surface gracefully without crashing if policy blocks HKCU Run writes.
        }
    }
}
