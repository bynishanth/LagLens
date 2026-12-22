using System.IO;
using System.Threading;
using System.Windows;
using System.Windows.Interop;
using LagLens.App.Services;
using LagLens.App.ViewModels;
using LagLens.App.Views;
using LagLens.Core.Models;
using LagLens.Core.Monitoring;
using LagLens.Windows.Collectors;
using LagLens.Windows.Gaming;
using LagLens.Windows.Infrastructure;
using LagLens.Windows.Interop;

namespace LagLens.App;

public partial class App : Application
{
    private Mutex? _singleInstanceMutex;
    private JsonSettingsService? _settingsService;
    private SqliteIncidentRepository? _repository;
    private MonitoringEngine? _engine;
    private PresentMonCaptureService? _presentMon;
    private GlobalHotkeyService? _hotkeyService;
    private SystemPowerEventsWatcher? _powerWatcher;
    private SystemTrayService? _trayService;
    private HwndSource? _hotkeyHostSource;
    private MainWindow? _mainWindow;
    private ReplayOverlayWindow? _overlayWindow;
    private MainViewModel? _mainVm;
    private ReplayOverlayViewModel? _overlayVm;
    private bool _isExiting;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        _singleInstanceMutex = new Mutex(true, @"Local\LagLens_SingleInstance_Mutex", out bool createdNew);
        if (!createdNew)
        {
            MessageBox.Show(
                "LagLens is already running in the system tray. Press Ctrl+Shift+Space to rewind performance.",
                "LagLens", MessageBoxButton.OK, MessageBoxImage.Information);
            Shutdown();
            return;
        }

        DispatcherUnhandledException += (_, args) =>
        {
            LogCrash(args.Exception);
            args.Handled = true;
        };

        bool startMinimized = e.Args.Any(a => a.Equals("--minimized", StringComparison.OrdinalIgnoreCase));
        bool captureScreenshots = e.Args.Any(a => a.Equals("--capture-screenshots", StringComparison.OrdinalIgnoreCase));

        _settingsService = new JsonSettingsService();
        var settings = _settingsService.Load();
        ApplyTheme(settings.DarkTheme);

        _repository = new SqliteIncidentRepository();
        _repository.Initialize();
        _ = _repository.EnforceRetentionAsync(settings.RetentionDays);

        var collector = new CompositeMetricsCollector();
        _engine = new MonitoringEngine(collector, settings);
        _presentMon = new PresentMonCaptureService();
        _powerWatcher = new SystemPowerEventsWatcher();
        _powerWatcher.Resumed += () => _engine.NotifySystemResumed();

        _hotkeyService = new GlobalHotkeyService();
        _trayService = new SystemTrayService();

        _mainVm = new MainViewModel(
            _engine,
            _repository,
            _settingsService,
            _presentMon,
            ApplyTheme,
            RebindHotkey,
            OpenInstantReplayOverlay,
            SyncTrayState);
        _mainVm.CollectorStatus = collector.CollectorStatus;

        _overlayVm = new ReplayOverlayViewModel(
            saveIncident: async inc =>
            {
                await _repository.SaveIncidentAsync(inc);
                await _repository.RecordDailyRollupAsync(new DailyStatsRecord { DayUtc = inc.StartedUtc.ToString("yyyy-MM-dd") }, newIncidents: 1, topBottleneck: inc.Title);
                await Dispatcher.InvokeAsync(async () => await _mainVm.LoadIncidentsCommand.ExecuteAsync(null));
            },
            openFullReplay: inc =>
            {
                _overlayWindow?.Hide();
                ShowMainWindow();
                _mainVm.OpenInTimeMachine(inc);
            },
            dismiss: () => _overlayWindow?.Hide(),
            redactDefault: () => _settingsService.Current.RedactShareCardsByDefault);

        // Windows are lazily constructed on first display to keep minimized tray RAM minimal.
        // (No D3D/MILCore visual tree allocation until user opens UI or hits hotkey.)

        // Wire engine events — avoid waking the WPF UI thread when both windows are hidden in tray!
        _engine.SampleCollected += sample =>
        {
            if (_mainWindow is { IsVisible: true })
            {
                Dispatcher.BeginInvoke(() => _mainVm.OnSampleArrived(sample));
            }
        };

        _engine.AggregateRollupReady += rollup =>
        {
            _ = _repository.RecordDailyRollupAsync(rollup);
        };

        _engine.IncidentDetected += inc =>
        {
            _ = _repository.SaveIncidentAsync(inc);
            _ = _repository.RecordDailyRollupAsync(new DailyStatsRecord { DayUtc = inc.StartedUtc.ToString("yyyy-MM-dd") }, newIncidents: 1, topBottleneck: inc.Title);

            var cur = _settingsService.Current;
            bool suppressNotify = cur.SilentGamingMode && _presentMon.IsCapturing;
            if (cur.ShowNotifications && !suppressNotify && inc.Severity >= IncidentSeverity.High)
            {
                Dispatcher.BeginInvoke(() =>
                    _trayService.ShowBalloon(inc.Title, $"{inc.PossibleCause} Press {_hotkeyService.ActiveBindingText} to replay."));
            }
        };

        // Dedicated hidden message-only HWND so RegisterHotKey works reliably even when all UI windows are closed to tray.
        var hwndParams = new HwndSourceParameters("LagLensHotkeyHost")
        {
            Width = 0,
            Height = 0,
            WindowStyle = unchecked((int)0x80000000) // WS_POPUP (hidden)
        };
        _hotkeyHostSource = new HwndSource(hwndParams);
        _hotkeyHostSource.AddHook(HotkeyWndProc);
        _hotkeyService.HotkeyPressed += () => Dispatcher.BeginInvoke(OpenInstantReplayOverlay);

        var (hkOk, hkMsg) = RebindHotkey(settings.HotkeyModifiers, settings.HotkeyKey);
        _mainVm.HotkeyBadge = hkOk ? $"{settings.HotkeyModifiers}+{settings.HotkeyKey}" : "Conflict (use tray)";
        _mainVm.HotkeyWarning = hkOk ? "" : hkMsg;

        // System tray menu wiring
        _trayService.Initialize();
        _trayService.OpenRequested += () => Dispatcher.BeginInvoke(ShowMainWindow);
        _trayService.ReplayRequested += () => Dispatcher.BeginInvoke(OpenInstantReplayOverlay);
        _trayService.SaveIncidentRequested += () => Dispatcher.BeginInvoke(async () =>
        {
            var snap = _engine.CaptureSnapshot();
            var inc = _engine.AnalyzeRecentSnapshot(snap);
            if (inc is not null)
            {
                await _repository.SaveIncidentAsync(inc with { IsUserSaved = true, ReplaySamples = snap.ToList() });
                _trayService.ShowBalloon("LagLens", "Recent performance incident saved.");
            }
            else if (snap.Length > 0)
            {
                _trayService.ShowBalloon("LagLens", "No anomaly detected; open Instant Replay to save manually.");
            }
        });
        _trayService.ToggleGamingModeRequested += () => Dispatcher.BeginInvoke(async () => await _mainVm.ToggleGamingCaptureCommand.ExecuteAsync(null));
        _trayService.TogglePauseRequested += () => Dispatcher.BeginInvoke(() => _mainVm.TogglePauseCommand.Execute(null));
        _trayService.SettingsRequested += () => Dispatcher.BeginInvoke(async () =>
        {
            ShowMainWindow();
            await _mainVm.NavigateCommand.ExecuteAsync(NavPage.Settings);
        });
        _trayService.ExitRequested += () => Dispatcher.BeginInvoke(ExitApplication);
        SyncTrayState();

        _engine.Start();
        _ = _mainVm.RefreshAllDataAsync();

        if (!startMinimized)
        {
            ShowMainWindow();
        }
        else if (!hkOk)
        {
            _trayService.ShowBalloon("LagLens Hotkey Unavailable", hkMsg, System.Windows.Forms.ToolTipIcon.Warning);
        }

        if (captureScreenshots)
        {
            _ = RunLiveScreenshotCaptureAsync();
        }
    }

    private IntPtr HotkeyWndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (_hotkeyService is not null && _hotkeyService.HandleMessage(msg, wParam))
        {
            handled = true;
        }
        return IntPtr.Zero;
    }

    private (bool Ok, string Message) RebindHotkey(string modifiers, string key)
    {
        if (_hotkeyHostSource is null || _hotkeyService is null)
            return (false, "Hotkey host not initialized.");

        bool ok = _hotkeyService.Register(_hotkeyHostSource.Handle, modifiers, key);
        return (ok, _hotkeyService.LastError ?? string.Empty);
    }

    private void SyncTrayState()
    {
        if (_trayService is null || _engine is null || _presentMon is null) return;
        _trayService.UpdateStates(_presentMon.IsCapturing, _engine.IsPaused, _engine.HistoryDurationSeconds);
    }

    private void OpenInstantReplayOverlay()
    {
        if (_engine is null || _overlayVm is null) return;
        _overlayWindow ??= new ReplayOverlayWindow(_overlayVm);

        // Immediately preserve a snapshot copy while background monitoring keeps running.
        var snapshot = _engine.CaptureSnapshot();
        var detected = _engine.AnalyzeRecentSnapshot(snapshot);
        _overlayVm.LoadSnapshot(snapshot, detected);
        _overlayWindow.ShowOnCursorMonitor();
    }

    private void ShowMainWindow()
    {
        if (_mainVm is null || _settingsService is null) return;
        _mainWindow ??= new MainWindow(_mainVm, () => _settingsService.Current.MinimizeToTrayOnClose, ExitApplication);
        _mainVm.IsMonitoringVisible = true;
        _mainVm.HydrateLiveWindow();
        _mainWindow.Show();
        if (_mainWindow.WindowState == WindowState.Minimized)
            _mainWindow.WindowState = WindowState.Normal;
        _mainWindow.Activate();
    }

    private void ApplyTheme(bool dark)
    {
        var merged = Resources.MergedDictionaries;
        if (merged.Count == 0) return;
        string targetUri = dark ? "Themes/Dark.xaml" : "Themes/Light.xaml";
        merged[0] = new ResourceDictionary { Source = new Uri(targetUri, UriKind.Relative) };
    }

    private async Task RunLiveScreenshotCaptureAsync()
    {
        // Wait for real live samples to populate before capturing real UI screenshots.
        await Task.Delay(6500);
        string dir = Path.Combine(AppContext.BaseDirectory, "screenshots");
        Directory.CreateDirectory(dir);

        if (_mainVm is null) return;

        ShowMainWindow();
        await CaptureWindowAsync(_mainWindow!, Path.Combine(dir, "01-overview.png"));

        await _mainVm.NavigateCommand.ExecuteAsync(NavPage.InstantReplay);
        _mainVm.CaptureLiveReplayBufferCommand.Execute(null);
        await CaptureWindowAsync(_mainWindow!, Path.Combine(dir, "02-instant-replay.png"));

        await _mainVm.NavigateCommand.ExecuteAsync(NavPage.Gaming);
        await CaptureWindowAsync(_mainWindow!, Path.Combine(dir, "03-gaming.png"));

        await _mainVm.NavigateCommand.ExecuteAsync(NavPage.WeeklyReports);
        await CaptureWindowAsync(_mainWindow!, Path.Combine(dir, "04-reports.png"));

        OpenInstantReplayOverlay();
        await CaptureWindowAsync(_overlayWindow!, Path.Combine(dir, "05-overlay.png"));
        _overlayWindow!.Hide();

        await _mainVm.NavigateCommand.ExecuteAsync(NavPage.Settings);
        await CaptureWindowAsync(_mainWindow!, Path.Combine(dir, "06-settings.png"));

        ExitApplication();
    }

    private static async Task CaptureWindowAsync(Window win, string path)
    {
        win.UpdateLayout();
        await Task.Delay(400);
        var visual = win.Content as System.Windows.FrameworkElement ?? (System.Windows.FrameworkElement)win;
        int w = Math.Max(1, (int)Math.Ceiling(visual.ActualWidth));
        int h = Math.Max(1, (int)Math.Ceiling(visual.ActualHeight));

        var dv = new System.Windows.Media.DrawingVisual();
        using (var dc = dv.RenderOpen())
        {
            if (win is not Views.ReplayOverlayWindow)
            {
                dc.DrawRectangle(win.Background ?? System.Windows.Media.Brushes.Black, null, new Rect(0, 0, w, h));
            }
            dc.DrawRectangle(new System.Windows.Media.VisualBrush(visual) { Stretch = System.Windows.Media.Stretch.None, AlignmentX = System.Windows.Media.AlignmentX.Left, AlignmentY = System.Windows.Media.AlignmentY.Top }, null, new Rect(0, 0, w, h));
        }

        var rtb = new System.Windows.Media.Imaging.RenderTargetBitmap(w, h, 96, 96, System.Windows.Media.PixelFormats.Pbgra32);
        rtb.Render(dv);
        var enc = new System.Windows.Media.Imaging.PngBitmapEncoder();
        enc.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(rtb));
        await using var fs = File.Create(path);
        enc.Save(fs);
    }

    private void ExitApplication()
    {
        if (_isExiting) return;
        _isExiting = true;

        _trayService?.Dispose();
        _hotkeyService?.Dispose();
        if (_hotkeyHostSource is not null)
        {
            _hotkeyHostSource.RemoveHook(HotkeyWndProc);
            _hotkeyHostSource.Dispose();
        }
        _powerWatcher?.Dispose();
        _presentMon?.Dispose();
        _mainVm?.Dispose();
        _engine?.Dispose();
        _repository?.Dispose();
        _singleInstanceMutex?.Dispose();
        Shutdown();
    }

    private static void LogCrash(Exception ex)
    {
        try
        {
            string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "LagLens");
            Directory.CreateDirectory(dir);
            File.AppendAllText(Path.Combine(dir, "error.log"), $"[{DateTime.Now:O}] {ex}\n\n");
        }
        catch { }
    }
}
