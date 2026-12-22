using System.Diagnostics;
using System.Text;
using LagLens.Core.Buffers;
using LagLens.Core.Diagnostics;
using LagLens.Core.Export;
using LagLens.Core.Gaming;
using LagLens.Core.Models;
using LagLens.Core.Monitoring;
using LagLens.Core.Storage;
using LagLens.Windows.Collectors;
using LagLens.Windows.Infrastructure;
using LagLens.Windows.Interop;
using Xunit;

namespace LagLens.Tests;

public class RingBufferTests
{
    [Fact]
    public void Push_OverwritesOldestInChronologicalOrder()
    {
        var rb = new RingBuffer<int>(4);
        for (int i = 1; i <= 7; i++) rb.Push(i);

        Assert.Equal(4, rb.Count);
        Assert.Equal([4, 5, 6, 7], rb.Snapshot());
        Assert.True(rb.TryGetLatest(out int latest));
        Assert.Equal(7, latest);
    }

    [Fact]
    public void Resize_PreservesNewestItems()
    {
        var rb = new RingBuffer<int>(6);
        for (int i = 1; i <= 6; i++) rb.Push(i);
        rb.Resize(3);
        Assert.Equal([4, 5, 6], rb.Snapshot());

        rb.Resize(5);
        rb.Push(7);
        Assert.Equal([4, 5, 6, 7], rb.Snapshot());
    }

    [Fact]
    public async Task ThreadSafety_ConcurrentPushAndSnapshot()
    {
        var rb = new RingBuffer<int>(50);
        var writer = Task.Run(() => { for (int i = 0; i < 5000; i++) rb.Push(i); });
        var reader = Task.Run(() =>
        {
            for (int i = 0; i < 500; i++)
            {
                var snap = rb.Snapshot();
                Assert.True(snap.Length <= 50);
                for (int j = 1; j < snap.Length; j++) Assert.True(snap[j] > snap[j - 1]);
            }
        });
        await Task.WhenAll(writer, reader);
    }
}

public class GapAndDetectionTests
{
    private static readonly DateTime BaseTime = new(2026, 12, 22, 12, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void SampleGapTracker_DetectsResumeAndDelayedSample()
    {
        var tracker = new SampleGapTracker();
        long freq = Stopwatch.Frequency;

        var first = tracker.RecordTick(0, BaseTime, 1000, false);
        Assert.False(first.ShouldInsertGap);

        var normal = tracker.RecordTick(freq, BaseTime.AddSeconds(1), 1000, false);
        Assert.False(normal.ShouldInsertGap);

        var delayed = tracker.RecordTick(freq * 6, BaseTime.AddSeconds(6), 1000, false);
        Assert.True(delayed.ShouldInsertGap);
        Assert.Contains("gap", delayed.Reason, StringComparison.OrdinalIgnoreCase);

        var resumed = tracker.RecordTick(freq * 7, BaseTime.AddSeconds(7), 1000, systemResumedFlag: true);
        Assert.True(resumed.ShouldInsertGap);
        Assert.Contains("sleep", resumed.Reason, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void LagDetection_DistinguishesExitedProcessWithPidReuse()
    {
        var engine = new LagDetectionEngine();
        var samples = new List<PerformanceSample>();
        var culpritKey = new ProcessKey(4242, 133000000000000000);
        var reusedKey = new ProcessKey(4242, 133000000099999999);

        for (int i = 0; i < 20; i++)
        {
            bool spike = i is >= 5 and <= 8;
            bool afterExit = i >= 12;
            samples.Add(new PerformanceSample
            {
                TimestampUtc = BaseTime.AddSeconds(i),
                MonotonicTimestampTicks = i * Stopwatch.Frequency,
                LogicalProcessorCount = 8,
                TotalCpuPercent = spike ? 97 : 14,
                RamUsedPercent = 45,
                DiskActivePercent = 8,
                DiskLatencyMs = 2,
                Processes = spike
                    ? [new ProcessSnapshot { Key = culpritKey, Name = "ShortBurstBuild", CpuPercent = 82, WorkingSetBytes = 512_000_000 }]
                    : afterExit
                        ? [new ProcessSnapshot { Key = reusedKey, Name = "UnrelatedHelper", CpuPercent = 3, WorkingSetBytes = 40_000_000 }]
                        : []
            });
        }

        var found = engine.FindMostRelevantIncident(samples);
        Assert.NotNull(found);
        Assert.Equal(IncidentType.CpuSaturation, found!.Type);
        Assert.Equal(ConfidenceLevel.High, found.Confidence);
        var top = found.ActiveProcesses.First();
        Assert.Equal("ShortBurstBuild", top.Name);
        Assert.True(top.ExitedBeforeReplay); // PID 4242 reused by a different CreationTime!
        Assert.Contains("since closed", found.WhatHappened, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void LagDetection_DistinguishesHighRamWithoutPagingVsExcessivePaging()
    {
        var engine = new LagDetectionEngine();

        var benign = Enumerable.Range(0, 10).Select(i => new PerformanceSample
        {
            TimestampUtc = BaseTime.AddSeconds(i),
            MonotonicTimestampTicks = i * Stopwatch.Frequency,
            TotalCpuPercent = 20,
            RamUsedPercent = 93,
            PagesPerSec = 5,
            DiskActivePercent = 5
        }).ToList();

        var benignInc = engine.FindMostRelevantIncident(benign);
        Assert.NotNull(benignInc);
        Assert.Equal(IncidentType.MemoryPressure, benignInc!.Type);
        Assert.True(benignInc.Severity <= IncidentSeverity.Medium);

        var thrash = Enumerable.Range(0, 10).Select(i => new PerformanceSample
        {
            TimestampUtc = BaseTime.AddSeconds(i),
            MonotonicTimestampTicks = i * Stopwatch.Frequency,
            TotalCpuPercent = 30,
            RamUsedPercent = 93,
            PagesPerSec = 820,
            DiskActivePercent = 70
        }).ToList();

        var thrashInc = engine.FindMostRelevantIncident(thrash);
        Assert.NotNull(thrashInc);
        Assert.Equal(IncidentType.ExcessivePaging, thrashInc!.Type);
        Assert.Equal(IncidentSeverity.Critical, thrashInc.Severity);
    }

    [Fact]
    public void LagDetection_NeverReplacesUnavailableMetricsWithZero()
    {
        var engine = new LagDetectionEngine();
        var samples = Enumerable.Range(0, 10).Select(i => new PerformanceSample
        {
            TimestampUtc = BaseTime.AddSeconds(i),
            MonotonicTimestampTicks = i * Stopwatch.Frequency,
            TotalCpuPercent = i is >= 3 and <= 6 ? 98 : 10,
            GpuAvailable = false,
            GpuTotalPercent = null,
            DiskLatencyMs = null
        }).ToList();

        var inc = engine.FindMostRelevantIncident(samples);
        Assert.NotNull(inc);
        Assert.Null(inc!.PeakGpuPercent);
        Assert.Null(inc.PeakDiskLatencyMs);
    }

    [Fact]
    public void LagDetection_DetectsSingleCoreBottleneckAndDiskLatencySeverity()
    {
        var engine = new LagDetectionEngine();
        var singleCore = Enumerable.Range(0, 8).Select(i => new PerformanceSample
        {
            TimestampUtc = BaseTime.AddSeconds(i),
            MonotonicTimestampTicks = i * Stopwatch.Frequency,
            LogicalProcessorCount = 8,
            TotalCpuPercent = 24,
            MaxCoreCpuPercent = i is >= 2 and <= 4 ? 99 : 25
        }).ToList();

        var scInc = engine.FindMostRelevantIncident(singleCore);
        Assert.NotNull(scInc);
        Assert.Equal(IncidentType.SingleCoreBottleneck, scInc!.Type);

        var fastNvme = Enumerable.Range(0, 8).Select(i => new PerformanceSample
        {
            TimestampUtc = BaseTime.AddSeconds(i),
            MonotonicTimestampTicks = i * Stopwatch.Frequency,
            DiskActivePercent = i is >= 2 and <= 4 ? 98 : 5,
            DiskLatencyMs = 2.1,
            DiskQueueLength = 1
        }).ToList();
        var fastInc = engine.FindMostRelevantIncident(fastNvme);
        Assert.NotNull(fastInc);
        Assert.Equal(IncidentSeverity.Low, fastInc!.Severity);
    }

    [Fact]
    public void MemoryLeakWatcher_DetectsMonotonicGrowthAndIgnoresFlatUsage()
    {
        var watcher = new MemoryLeakWatcher();
        var leakKey = new ProcessKey(101, 1000);
        var flatKey = new ProcessKey(202, 2000);

        for (int min = 0; min < 45; min++)
        {
            watcher.Observe(new PerformanceSample
            {
                TimestampUtc = BaseTime.AddMinutes(min),
                MonotonicTimestampTicks = min,
                Processes =
                [
                    new ProcessSnapshot { Key = leakKey, Name = "LeakyApp", PrivateBytes = (200L + min * 10L) * 1_048_576L },
                    new ProcessSnapshot { Key = flatKey, Name = "StableApp", PrivateBytes = 300L * 1_048_576L }
                ]
            });
        }

        var alerts = watcher.GetAlerts();
        Assert.Single(alerts);
        Assert.Equal("LeakyApp", alerts[0].ProcessName);
        Assert.True(alerts[0].RSquared > 0.99);
    }
}

public class GamingAndAnalyticsTests
{
    private static readonly DateTime BaseTime = new(2026, 12, 22, 18, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void FrameSampleParser_ParsesBothV1AndV2CsvSchemas()
    {
        var p1 = new FrameSampleParser();
        Assert.False(p1.TryParseLine("Application,ProcessID,Runtime,MsBetweenPresents,MsUntilDisplayed", BaseTime, out _, out _, out _));
        Assert.True(p1.TryParseLine("cs2.exe,5512,DX11,16.67,22.4", BaseTime, out var app1, out var pid1, out var f1));
        Assert.Equal("cs2.exe", app1);
        Assert.Equal(5512, pid1);
        Assert.Equal(16.67, f1!.FrameTimeMs, 2);

        var p2 = new FrameSampleParser();
        Assert.False(p2.TryParseLine("Application,ProcessID,Runtime,FrameTime,CPUBusy,CPUWait,GPUBusy", BaseTime, out _, out _, out _));
        Assert.True(p2.TryParseLine("game.exe,9001,DX12,12.5,8.2,4.3,11.1", BaseTime, out var app2, out _, out var f2));
        Assert.Equal("game.exe", app2);
        Assert.Equal(12.5, f2!.FrameTimeMs, 2);
        Assert.Equal(11.1, f2.GpuBusyMs!.Value, 2);
    }

    [Fact]
    public void GamingMetricsCalculator_ComputesLowsAndCorrelatesDiskStutter()
    {
        var frames = new List<FrameSample>();
        for (int i = 0; i < 150; i++)
        {
            double ft = i == 80 ? 126.0 : 16.0;
            frames.Add(new FrameSample { TimestampUtc = BaseTime.AddMilliseconds(i * 100), FrameTimeMs = ft });
        }

        var sys = new List<PerformanceSample>
        {
            new()
            {
                TimestampUtc = BaseTime.AddMilliseconds(8000),
                MonotonicTimestampTicks = 1,
                DiskActivePercent = 99,
                DiskLatencyMs = 62,
                TotalCpuPercent = 45,
                Processes = [new ProcessSnapshot { Key = new ProcessKey(77, 1), Name = "Updater", TotalIoBytesPerSec = 55_000_000 }]
            }
        };

        var summary = GamingMetricsCalculator.BuildSessionSummary("MyGame", BaseTime, BaseTime.AddSeconds(15), "Intel PresentMon (ETW)", frames, sys);
        Assert.NotNull(summary.AverageFps);
        Assert.NotNull(summary.OnePercentLowFps);
        Assert.Null(summary.PointOnePercentLowFps); // < 1000 frames must stay null honestly!
        Assert.Equal(1, summary.MajorStutterCount);
        Assert.Contains("disk activity reached 99%", summary.Stutters[0].Explanation, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void SessionComparator_WarnsOnPowerSourceChangeAndDurationMismatch()
    {
        var comp = new SessionComparator();
        var before = new ComparisonSession { Name = "Before", CreatedUtc = BaseTime, DurationSeconds = 60, PowerState = "Battery", AvgCpuPercent = 40, AvgDiskLatencyMs = 20 };
        var after = new ComparisonSession { Name = "After", CreatedUtc = BaseTime.AddMinutes(5), DurationSeconds = 200, PowerState = "AC Power", AvgCpuPercent = 30, AvgDiskLatencyMs = 10 };

        var res = comp.Compare(before, after);
        Assert.True(res.Warnings.Count >= 2);
        Assert.Contains(res.Deltas, d => d.MetricName == "Avg Disk Latency" && d.IsImprovement == true);
    }

    [Fact]
    public void Exporters_ProtectCsvAndEmitValidPdfHeaderAndRedaction()
    {
        var inc = new IncidentRecord
        {
            StartedUtc = BaseTime,
            EndedUtc = BaseTime.AddSeconds(4),
            PeakUtc = BaseTime.AddSeconds(2),
            Severity = IncidentSeverity.High,
            Type = IncidentType.DiskSaturation,
            Confidence = ConfidenceLevel.Medium,
            Title = "=HYPERLINK(\"bad\") Disk Spike",
            Summary = "High",
            WhatHappened = $@"Activity in C:\Users\{Environment.UserName}\file.dat",
            PossibleCause = "Background I/O",
            RecommendedAction = "Wait",
            PeakDiskActivePercent = 99,
            PeakDiskLatencyMs = 55
        };

        string csv = CsvExporter.ExportIncidents([inc], redact: true);
        Assert.Contains("'=HYPERLINK", csv); // Formula injection neutralized

        string redacted = PrivacyRedactor.RedactText(inc.WhatHappened, true);
        Assert.DoesNotContain(Environment.UserName, redacted, StringComparison.OrdinalIgnoreCase);

        var report = new ReportGenerator().BuildReport(BaseTime.AddDays(-7), BaseTime, [], [inc], [], [], []);
        byte[] pdf = VectorPdfWriter.WriteWeeklyReportPdf(report, redact: true);
        string header = Encoding.ASCII.GetString(pdf, 0, 8);
        Assert.StartsWith("%PDF-1.4", header);
        Assert.Contains("%%EOF", Encoding.ASCII.GetString(pdf, Math.Max(0, pdf.Length - 16), Math.Min(16, pdf.Length)));
    }
}

public class PersistenceAndIntegrationTests
{
    [Fact]
    public async Task SqliteRepository_RoundTripsIncidentsBookmarksAndClearHistory()
    {
        string dbPath = Path.Combine(Path.GetTempPath(), $"laglens-test-{Guid.NewGuid():N}.db");
        try
        {
            using var repo = new SqliteIncidentRepository(dbPath);
            repo.Initialize();

            var sample = new PerformanceSample
            {
                TimestampUtc = DateTime.UtcNow,
                MonotonicTimestampTicks = Stopwatch.GetTimestamp(),
                TotalCpuPercent = 88,
                RamUsedPercent = 65,
                DiskActivePercent = 40
            };

            var inc = new IncidentRecord
            {
                StartedUtc = DateTime.UtcNow.AddSeconds(-10),
                EndedUtc = DateTime.UtcNow.AddSeconds(-6),
                PeakUtc = DateTime.UtcNow.AddSeconds(-8),
                Severity = IncidentSeverity.High,
                Type = IncidentType.CpuSaturation,
                Confidence = ConfidenceLevel.High,
                Title = "Test Spike",
                Summary = "Summary",
                WhatHappened = "Details",
                PossibleCause = "Cause",
                RecommendedAction = "Action",
                AffectedResources = ["CPU"],
                SupportingEvidence = ["CPU 95%"],
                ActiveProcesses = [new ActiveProcessEvidence { Key = new ProcessKey(123, 456), Name = "Worker", PeakCpuPercent = 70, ExitedBeforeReplay = true }],
                PeakCpuPercent = 95,
                IsUserSaved = true,
                ReplaySamples = [sample]
            };

            await repo.SaveIncidentAsync(inc);
            var list = await repo.GetIncidentsAsync(minSeverity: IncidentSeverity.Medium, processFilter: "Worker");
            Assert.Single(list);

            var full = await repo.GetIncidentByIdAsync(inc.Id);
            Assert.NotNull(full);
            Assert.Single(full!.ReplaySamples);
            Assert.True(full.ActiveProcesses[0].ExitedBeforeReplay);

            await repo.SaveBookmarkAsync(new BookmarkRecord { TimestampUtc = DateTime.UtcNow, Label = "Test Mark", Category = "Note" });
            Assert.Single(await repo.GetBookmarksAsync());

            await repo.ClearAllHistoryAsync();
            Assert.Empty(await repo.GetIncidentsAsync());
            Assert.Empty(await repo.GetBookmarksAsync());
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            foreach (var ext in new[] { "", "-wal", "-shm" })
            {
                if (File.Exists(dbPath + ext)) try { File.Delete(dbPath + ext); } catch { }
            }
        }
    }

    [Fact]
    public void HotkeyParsing_MatchesExpectedWin32ModifiersAndKeys()
    {
        uint mods = GlobalHotkeyService.ParseModifiers("Ctrl+Shift");
        Assert.Equal(0x0002u | 0x0004u, mods);
        Assert.Equal(0x20u, GlobalHotkeyService.ParseVirtualKey("Space"));
        Assert.Equal(0x78u, GlobalHotkeyService.ParseVirtualKey("F9"));
    }

    [Fact]
    public async Task LiveCollector_CapturesRealCpuRamDiskAndBoundedCpuWorkload()
    {
        using var collector = new CompositeMetricsCollector();
        // Prime delta counters
        _ = collector.Collect(500, false);

        // Run a safe bounded ~600ms multi-thread CPU workload while collecting.
        using var stopCts = new CancellationTokenSource(TimeSpan.FromMilliseconds(900));
        var workers = Enumerable.Range(0, Math.Max(2, Environment.ProcessorCount / 2)).Select(_ =>
            Task.Run(() =>
            {
                double x = 1.0001;
                while (!stopCts.IsCancellationRequested) x = Math.Sqrt(x * x + 1.234567);
                GC.KeepAlive(x);
            })).ToArray();

        await Task.Delay(700);
        var during = collector.Collect(700, false);
        await Task.WhenAll(workers);

        Assert.NotNull(during.TotalCpuPercent);
        Assert.InRange(during.TotalCpuPercent!.Value, 0, 100);
        Assert.True(during.RamTotalBytes > 1_000_000_000);
        Assert.True(during.Processes.Count > 5);
        Assert.NotNull(during.Self);
        Assert.True(during.Self!.WorkingSetBytes > 0);
    }
}
