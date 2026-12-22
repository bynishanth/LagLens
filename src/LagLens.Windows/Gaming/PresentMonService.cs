using System.Diagnostics;
using LagLens.Core.Gaming;
using LagLens.Core.Models;

namespace LagLens.Windows.Gaming;

/// <summary>
/// Discovers Intel PresentMon CLI across user-configured path, app folder, PATH, and Program Files.
/// Never injects into games or modifies game files.
/// </summary>
public static class PresentMonLocator
{
    public static string? FindExecutable(string? customPath = null)
    {
        if (!string.IsNullOrWhiteSpace(customPath) && File.Exists(customPath))
        {
            return customPath;
        }

        string appDir = AppContext.BaseDirectory;
        string[] candidates =
        [
            Path.Combine(appDir, "tools", "PresentMon.exe"),
            Path.Combine(appDir, "PresentMon.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Intel", "PresentMon", "PresentMon.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Intel", "PresentMon", "PresentMonConsole.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Microsoft", "WinGet", "Links", "PresentMon.exe")
        ];

        foreach (var path in candidates)
        {
            if (File.Exists(path)) return path;
        }

        string? pathEnv = Environment.GetEnvironmentVariable("PATH");
        if (!string.IsNullOrEmpty(pathEnv))
        {
            foreach (var dir in pathEnv.Split(';', StringSplitOptions.RemoveEmptyEntries))
            {
                foreach (var name in new[] { "PresentMon.exe", "PresentMonConsole.exe", "presentmon.exe" })
                {
                    try
                    {
                        string full = Path.Combine(dir.Trim(), name);
                        if (File.Exists(full)) return full;
                    }
                    catch { }
                }
            }
        }

        // Scan WinGet Packages folder for Intel.PresentMon.Console
        try
        {
            string wgPkg = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Microsoft", "WinGet", "Packages");
            if (Directory.Exists(wgPkg))
            {
                foreach (var dir in Directory.GetDirectories(wgPkg, "*PresentMon*"))
                {
                    var found = Directory.GetFiles(dir, "PresentMon*.exe", SearchOption.AllDirectories).FirstOrDefault();
                    if (found is not null) return found;
                }
            }
        }
        catch { }

        return null;
    }
}

public sealed record PresentMonStatus(
    bool IsAvailable,
    string? ExecutablePath,
    bool IsCapturing,
    string StatusMessage,
    bool RequiresPermissionHint);

/// <summary>
/// Manages non-injecting ETW frame-time capture using Intel PresentMon Console (--output_stdout).
/// Detects permission errors (Performance Log Users / admin) explicitly instead of fabricating FPS.
/// </summary>
public sealed class PresentMonCaptureService : IDisposable
{
    private Process? _process;
    private readonly FrameSampleParser _parser = new();
    private readonly List<FrameSample> _sessionFrames = [];
    private readonly object _gate = new();
    private CancellationTokenSource? _cts;

    public bool IsCapturing => _process is { HasExited: false };
    public string? TargetProcessName { get; private set; }
    public DateTime? SessionStartedUtc { get; private set; }
    public string LastStatusMessage { get; private set; } = "Idle";
    public bool LastErrorWasPermission { get; private set; }

    public event Action<FrameSample, string>? FrameCaptured;
    public event Action<string, bool>? StatusChanged;

    public bool TryStartCapture(string presentMonExe, string? targetProcessName = null)
    {
        StopCapture();
        LastErrorWasPermission = false;
        _parser.Reset();

        lock (_gate)
        {
            _sessionFrames.Clear();
        }

        string args = "--output_stdout --v1_metrics --stop_existing_session --no_console_stats --session_name LagLensPresentMon";
        if (!string.IsNullOrWhiteSpace(targetProcessName))
        {
            string cleaned = targetProcessName.Trim();
            if (!cleaned.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) cleaned += ".exe";
            args += $" --process_name \"{cleaned}\"";
        }

        var psi = new ProcessStartInfo
        {
            FileName = presentMonExe,
            Arguments = args,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };

        try
        {
            _process = Process.Start(psi);
            if (_process is null)
            {
                SetStatus("Failed to launch PresentMon process.", false);
                return false;
            }

            TargetProcessName = string.IsNullOrWhiteSpace(targetProcessName) ? "Active Game" : targetProcessName.Trim();
            SessionStartedUtc = DateTime.UtcNow;
            _cts = new CancellationTokenSource();
            var token = _cts.Token;

            _ = Task.Run(() => ReadStdoutLoop(_process, token), token);
            _ = Task.Run(() => ReadStderrLoop(_process, token), token);

            SetStatus($"Capturing frame times via Intel PresentMon ({TargetProcessName})...", false);
            return true;
        }
        catch (Exception ex)
        {
            SetStatus($"Could not start PresentMon: {ex.Message}", false);
            return false;
        }
    }

    public IReadOnlyList<FrameSample> StopAndCollectFrames()
    {
        StopCapture();
        lock (_gate)
        {
            return [.. _sessionFrames];
        }
    }

    public void StopCapture()
    {
        try
        {
            _cts?.Cancel();
            if (_process is { HasExited: false })
            {
                _process.Kill(entireProcessTree: true);
                _process.WaitForExit(1500);
            }
        }
        catch { }
        finally
        {
            _process?.Dispose();
            _process = null;
            _cts?.Dispose();
            _cts = null;
        }
    }

    private async Task ReadStdoutLoop(Process proc, CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested && !proc.HasExited)
            {
                string? line = await proc.StandardOutput.ReadLineAsync(ct).ConfigureAwait(false);
                if (line is null) break;

                if (_parser.TryParseLine(line, DateTime.UtcNow, out string app, out _, out var sample) && sample is not null)
                {
                    lock (_gate)
                    {
                        if (_sessionFrames.Count < 120_000)
                        {
                            _sessionFrames.Add(sample);
                        }
                    }

                    if (!string.IsNullOrWhiteSpace(app) && TargetProcessName == "Active Game")
                    {
                        TargetProcessName = app;
                    }
                    FrameCaptured?.Invoke(sample, app);
                }
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            SetStatus($"PresentMon stream ended: {ex.Message}", false);
        }
    }

    private async Task ReadStderrLoop(Process proc, CancellationToken ct)
    {
        var sb = new System.Text.StringBuilder();
        try
        {
            while (!ct.IsCancellationRequested && !proc.HasExited)
            {
                string? line = await proc.StandardError.ReadLineAsync(ct).ConfigureAwait(false);
                if (line is null) break;
                sb.AppendLine(line);
                if (line.Contains("access denied", StringComparison.OrdinalIgnoreCase) ||
                    line.Contains("Performance Log Users", StringComparison.OrdinalIgnoreCase) ||
                    line.Contains("administrator", StringComparison.OrdinalIgnoreCase) ||
                    line.Contains("failed to start trace", StringComparison.OrdinalIgnoreCase))
                {
                    LastErrorWasPermission = true;
                    SetStatus("PresentMon ETW capture requires either administrator launch or membership in 'Performance Log Users'. Standard system monitoring continues normally.", true);
                }
            }

            if (proc.HasExited && proc.ExitCode != 0 && !LastErrorWasPermission)
            {
                string err = sb.ToString().Trim();
                SetStatus(string.IsNullOrEmpty(err)
                    ? $"PresentMon exited with code {proc.ExitCode}. Note: ETW capture may require Performance Log Users permission."
                    : $"PresentMon error: {err}",
                    err.Contains("trace", StringComparison.OrdinalIgnoreCase));
            }
        }
        catch (OperationCanceledException) { }
        catch { }
    }

    private void SetStatus(string message, bool isPermissionIssue)
    {
        LastStatusMessage = message;
        LastErrorWasPermission = isPermissionIssue;
        StatusChanged?.Invoke(message, isPermissionIssue);
    }

    public void Dispose() => StopCapture();
}
