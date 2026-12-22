using System.Diagnostics;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using LagLens.Core.Models;
using LagLens.Core.Monitoring;
using LagLens.Windows.Native;
using Microsoft.Win32;

namespace LagLens.Windows.Collectors;

/// <summary>
/// Language-neutral PDH collector using PdhAddEnglishCounterW so counters work across
/// localized Windows installs. Gracefully degrades when counters are missing or denied.
/// </summary>
public sealed class PdhMetricsCollector : IDisposable
{
    private IntPtr _query = IntPtr.Zero;
    private IntPtr _perCoreCounter = IntPtr.Zero;
    private IntPtr _pagesPerSecCounter = IntPtr.Zero;
    private IntPtr _pageReadsPerSecCounter = IntPtr.Zero;
    private IntPtr _diskIdleCounter = IntPtr.Zero;
    private IntPtr _diskReadBytesCounter = IntPtr.Zero;
    private IntPtr _diskWriteBytesCounter = IntPtr.Zero;
    private IntPtr _diskLatencyCounter = IntPtr.Zero;
    private IntPtr _diskReadLatencyCounter = IntPtr.Zero;
    private IntPtr _diskWriteLatencyCounter = IntPtr.Zero;
    private IntPtr _diskQueueCounter = IntPtr.Zero;
    private IntPtr _gpuUtilCounter = IntPtr.Zero;
    private IntPtr _gpuDedicatedCounter = IntPtr.Zero;
    private IntPtr _gpuSharedCounter = IntPtr.Zero;
    private IntPtr _gpuProcDedicatedCounter = IntPtr.Zero;
    private IntPtr _gpuProcSharedCounter = IntPtr.Zero;

    private bool _primed;
    private int _tickCount;
    private Dictionary<int, long> _cachedProcDed = [];
    private Dictionary<int, long> _cachedProcSh = [];
    private byte[] _arrayBuffer = new byte[16 * 1024]; // Reused across ticks to minimize GC churn.
    public bool IsInitialized { get; private set; }
    public bool GpuAvailable { get; private set; }
    public string Status { get; private set; } = "Uninitialized";

    public void Initialize()
    {
        try
        {
            uint rc = NativeMethods.PdhOpenQueryW(null, 0, out _query);
            if (rc != NativeMethods.ERROR_SUCCESS || _query == IntPtr.Zero)
            {
                Status = $"PDH open failed (0x{rc:X8}); using native CPU/RAM fallback.";
                return;
            }

            // Per-core CPU (Processor Information handles processor groups and hybrid CPUs).
            if (!TryAddCounter(@"\Processor Information(*)\% Processor Time", out _perCoreCounter))
            {
                TryAddCounter(@"\Processor(*)\% Processor Time", out _perCoreCounter);
            }

            // Memory paging
            TryAddCounter(@"\Memory\Pages/sec", out _pagesPerSecCounter);
            TryAddCounter(@"\Memory\Page Reads/sec", out _pageReadsPerSecCounter);

            // Physical disks
            TryAddCounter(@"\PhysicalDisk(*)\% Idle Time", out _diskIdleCounter);
            TryAddCounter(@"\PhysicalDisk(*)\Disk Read Bytes/sec", out _diskReadBytesCounter);
            TryAddCounter(@"\PhysicalDisk(*)\Disk Write Bytes/sec", out _diskWriteBytesCounter);
            TryAddCounter(@"\PhysicalDisk(*)\Avg. Disk sec/Transfer", out _diskLatencyCounter);
            TryAddCounter(@"\PhysicalDisk(*)\Avg. Disk sec/Read", out _diskReadLatencyCounter);
            TryAddCounter(@"\PhysicalDisk(*)\Avg. Disk sec/Write", out _diskWriteLatencyCounter);
            TryAddCounter(@"\PhysicalDisk(*)\Current Disk Queue Length", out _diskQueueCounter);

            // GPU (Windows 10/11 WDDM 2.0+)
            bool gpuUtilOk = TryAddCounter(@"\GPU Engine(*)\Utilization Percentage", out _gpuUtilCounter);
            bool gpuDedOk = TryAddCounter(@"\GPU Adapter Memory(*)\Dedicated Usage", out _gpuDedicatedCounter);
            bool gpuShOk = TryAddCounter(@"\GPU Adapter Memory(*)\Shared Usage", out _gpuSharedCounter);
            TryAddCounter(@"\GPU Process Memory(*)\Dedicated Usage", out _gpuProcDedicatedCounter);
            TryAddCounter(@"\GPU Process Memory(*)\Shared Usage", out _gpuProcSharedCounter);

            GpuAvailable = gpuUtilOk || gpuDedOk || gpuShOk;
            IsInitialized = true;
            Status = GpuAvailable
                ? "PDH active (per-core CPU, disk, paging, GPU engines & memory)."
                : "PDH active (GPU counters unavailable on this adapter/driver).";

            // Prime query so next call produces valid rate deltas.
            NativeMethods.PdhCollectQueryData(_query);
            _primed = true;
        }
        catch (Exception ex)
        {
            Status = $"PDH unavailable: {ex.Message}";
            IsInitialized = false;
        }
    }

    private bool TryAddCounter(string path, out IntPtr counter)
    {
        counter = IntPtr.Zero;
        if (_query == IntPtr.Zero) return false;
        return NativeMethods.PdhAddEnglishCounterW(_query, path, 0, out counter) == NativeMethods.ERROR_SUCCESS;
    }

    public PdhSnapshot Collect()
    {
        var result = new PdhSnapshot();
        if (!IsInitialized || _query == IntPtr.Zero)
        {
            return result;
        }

        uint rc = NativeMethods.PdhCollectQueryData(_query);
        if (rc != NativeMethods.ERROR_SUCCESS)
        {
            return result;
        }

        if (!_primed)
        {
            _primed = true;
            return result;
        }

        result.PagesPerSec = ReadScalar(_pagesPerSecCounter);
        result.PageReadsPerSec = ReadScalar(_pageReadsPerSecCounter);

        // Per-core CPU (skip _Total instances)
        var coreItems = ReadArray(_perCoreCounter);
        if (coreItems.Count > 0)
        {
            var cores = new List<double>(coreItems.Count);
            foreach (var (name, val) in coreItems)
            {
                if (name.Contains("_Total", StringComparison.OrdinalIgnoreCase)) continue;
                cores.Add(Math.Clamp(val, 0, 100));
            }
            if (cores.Count > 0)
            {
                result.PerCoreCpu = [.. cores];
                result.MaxCoreCpu = cores.Max();
            }
        }

        // PhysicalDisk breakdown
        var diskIdle = ToMap(ReadArray(_diskIdleCounter));
        var diskRead = ToMap(ReadArray(_diskReadBytesCounter));
        var diskWrite = ToMap(ReadArray(_diskWriteBytesCounter));
        var diskLat = ToMap(ReadArray(_diskLatencyCounter));
        var diskRLat = ToMap(ReadArray(_diskReadLatencyCounter));
        var diskWLat = ToMap(ReadArray(_diskWriteLatencyCounter));
        var diskQueue = ToMap(ReadArray(_diskQueueCounter));

        var diskNames = diskIdle.Keys
            .Union(diskRead.Keys)
            .Union(diskWrite.Keys)
            .Where(k => !k.Equals("_Total", StringComparison.OrdinalIgnoreCase))
            .OrderBy(k => k, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var disks = new List<DiskSample>(diskNames.Count);
        double totalRead = 0, totalWrite = 0;
        double? worstActive = null, worstLatMs = null, totalQueue = null;

        foreach (var d in diskNames)
        {
            double? activePct = diskIdle.TryGetValue(d, out double idle)
                ? Math.Clamp(100.0 - idle, 0, 100)
                : null;
            double? readBps = diskRead.TryGetValue(d, out double rb) ? Math.Max(0, rb) : null;
            double? writeBps = diskWrite.TryGetValue(d, out double wb) ? Math.Max(0, wb) : null;
            double? latMs = diskLat.TryGetValue(d, out double l) ? Math.Max(0, l * 1000.0) : null;
            double? rLatMs = diskRLat.TryGetValue(d, out double rl) ? Math.Max(0, rl * 1000.0) : null;
            double? wLatMs = diskWLat.TryGetValue(d, out double wl) ? Math.Max(0, wl * 1000.0) : null;
            double? qLen = diskQueue.TryGetValue(d, out double q) ? Math.Max(0, q) : null;

            disks.Add(new DiskSample
            {
                Name = d,
                ActivePercent = activePct,
                ReadBytesPerSec = readBps,
                WriteBytesPerSec = writeBps,
                LatencyMs = latMs,
                ReadLatencyMs = rLatMs,
                WriteLatencyMs = wLatMs,
                QueueLength = qLen
            });

            if (readBps.HasValue) totalRead += readBps.Value;
            if (writeBps.HasValue) totalWrite += writeBps.Value;
            if (activePct.HasValue && (!worstActive.HasValue || activePct > worstActive)) worstActive = activePct;
            if (latMs.HasValue && (!worstLatMs.HasValue || latMs > worstLatMs)) worstLatMs = latMs;
            if (qLen.HasValue) totalQueue = (totalQueue ?? 0) + qLen.Value;
        }

        if (disks.Count > 0)
        {
            result.Disks = disks;
            result.WorstDiskActivePercent = worstActive;
            result.TotalDiskReadBytesPerSec = diskRead.Count > 0 ? totalRead : null;
            result.TotalDiskWriteBytesPerSec = diskWrite.Count > 0 ? totalWrite : null;
            result.WorstDiskLatencyMs = worstLatMs;
            result.TotalDiskQueueLength = totalQueue;
        }

        // GPU Engine aggregation (by engine type and PID) — skip near-zero instances before string allocation!
        if (GpuAvailable)
        {
            _tickCount++;
            ReadGpuEnginesFast(result);

            var dedArr = ReadArray(_gpuDedicatedCounter, minPositiveValue: 0);
            if (dedArr.Count > 0)
            {
                result.GpuDedicatedUsedBytes = (long)Math.Max(0, dedArr.Sum(x => x.Value));
            }

            var shArr = ReadArray(_gpuSharedCounter, minPositiveValue: 0);
            if (shArr.Count > 0)
            {
                result.GpuSharedUsedBytes = (long)Math.Max(0, shArr.Sum(x => x.Value));
            }

            // Per-process GPU memory has hundreds of instances; poll every 3rd tick to stay <1% CPU.
            if (_tickCount % 3 == 1)
            {
                _cachedProcDed.Clear();
                foreach (var (name, val) in ReadArray(_gpuProcDedicatedCounter, minPositiveValue: 1_048_576))
                {
                    if (TryExtractPid(name, out int pid))
                    {
                        _cachedProcDed[pid] = _cachedProcDed.GetValueOrDefault(pid) + (long)val;
                    }
                }

                _cachedProcSh.Clear();
                foreach (var (name, val) in ReadArray(_gpuProcSharedCounter, minPositiveValue: 1_048_576))
                {
                    if (TryExtractPid(name, out int pid))
                    {
                        _cachedProcSh[pid] = _cachedProcSh.GetValueOrDefault(pid) + (long)val;
                    }
                }
            }

            foreach (var kv in _cachedProcDed) result.GpuDedicatedByPid[kv.Key] = kv.Value;
            foreach (var kv in _cachedProcSh) result.GpuSharedByPid[kv.Key] = kv.Value;
        }

        return result;
    }

    private static bool TryExtractPid(string instanceName, out int pid)
    {
        pid = 0;
        int idx = instanceName.IndexOf("pid_", StringComparison.OrdinalIgnoreCase);
        if (idx < 0) return false;
        int end = instanceName.IndexOf('_', idx + 4);
        if (end < 0) end = instanceName.Length;
        return int.TryParse(instanceName.AsSpan(idx + 4, end - idx - 4), out pid);
    }

    private static double? ReadScalar(IntPtr counter)
    {
        if (counter == IntPtr.Zero) return null;
        uint rc = NativeMethods.PdhGetFormattedCounterValue(
            counter, NativeMethods.PDH_FMT_DOUBLE | NativeMethods.PDH_FMT_NOCAP100, out _, out var val);
        if (rc != NativeMethods.ERROR_SUCCESS || val.CStatus > 1 || !double.IsFinite(val.DoubleValue))
        {
            return null;
        }
        return val.DoubleValue;
    }

    private void ReadGpuEnginesFast(PdhSnapshot result)
    {
        var activeEngines = ReadArray(_gpuUtilCounter, minPositiveValue: 0.05);
        double eng3D = 0, engVideo = 0, engCopy = 0, engOther = 0;
        var procGpu = result.GpuByPid;

        foreach (var (name, rawVal) in activeEngines)
        {
            double val = Math.Min(100, rawVal);
            if (name.Contains("engtype_3D", StringComparison.OrdinalIgnoreCase)) eng3D += val;
            else if (name.Contains("engtype_Video", StringComparison.OrdinalIgnoreCase)) engVideo += val;
            else if (name.Contains("engtype_Copy", StringComparison.OrdinalIgnoreCase)) engCopy += val;
            else engOther += val;

            if (TryExtractPid(name, out int pid))
            {
                procGpu[pid] = Math.Min(100, procGpu.GetValueOrDefault(pid) + val);
            }
        }

        result.Gpu3DPercent = Math.Clamp(eng3D, 0, 100);
        result.GpuVideoPercent = Math.Clamp(engVideo, 0, 100);
        result.GpuCopyPercent = Math.Clamp(engCopy, 0, 100);
        result.GpuTotalPercent = Math.Clamp(Math.Max(Math.Max(eng3D, engVideo), Math.Max(engCopy, engOther)), 0, 100);
    }

    private List<(string Name, double Value)> ReadArray(IntPtr counter, double minPositiveValue = double.MinValue)
    {
        var results = new List<(string, double)>();
        if (counter == IntPtr.Zero) return results;

        uint bufSize = (uint)_arrayBuffer.Length;
        uint itemCount = 0;

        unsafe
        {
            fixed (byte* pBuf = _arrayBuffer)
            {
                uint rc = NativeMethods.PdhGetFormattedCounterArrayW(
                    counter,
                    NativeMethods.PDH_FMT_DOUBLE | NativeMethods.PDH_FMT_NOCAP100,
                    ref bufSize,
                    out itemCount,
                    (IntPtr)pBuf);

                if (rc == NativeMethods.PDH_MORE_DATA && bufSize > 0 && bufSize < 8 * 1024 * 1024)
                {
                    _arrayBuffer = new byte[bufSize + 4096];
                    bufSize = (uint)_arrayBuffer.Length;
                    fixed (byte* pBuf2 = _arrayBuffer)
                    {
                        rc = NativeMethods.PdhGetFormattedCounterArrayW(
                            counter,
                            NativeMethods.PDH_FMT_DOUBLE | NativeMethods.PDH_FMT_NOCAP100,
                            ref bufSize,
                            out itemCount,
                            (IntPtr)pBuf2);
                        if (rc == NativeMethods.ERROR_SUCCESS)
                        {
                            ExtractItems((IntPtr)pBuf2, itemCount, results, minPositiveValue);
                        }
                    }
                }
                else if (rc == NativeMethods.ERROR_SUCCESS)
                {
                    ExtractItems((IntPtr)pBuf, itemCount, results, minPositiveValue);
                }
            }
        }

        return results;
    }

    private static unsafe void ExtractItems(IntPtr buffer, uint itemCount, List<(string, double)> results, double minPositiveValue)
    {
        var items = (NativeMethods.PdhFmtCounterValueItem*)buffer;
        for (uint i = 0; i < itemCount; i++)
        {
            var val = items[i].FmtValue;
            if (val.CStatus > 1 || !double.IsFinite(val.DoubleValue)) continue;
            if (minPositiveValue != double.MinValue && val.DoubleValue <= minPositiveValue) continue;
            string? name = Marshal.PtrToStringUni(items[i].SzName);
            if (!string.IsNullOrEmpty(name))
            {
                results.Add((name, val.DoubleValue));
            }
        }
    }

    private static Dictionary<string, double> ToMap(List<(string Name, double Value)> items)
    {
        var map = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, val) in items)
        {
            map[name] = val;
        }
        return map;
    }

    public void Dispose()
    {
        if (_query != IntPtr.Zero)
        {
            NativeMethods.PdhCloseQuery(_query);
            _query = IntPtr.Zero;
        }
        IsInitialized = false;
    }
}

public sealed class PdhSnapshot
{
    public double[]? PerCoreCpu { get; set; }
    public double? MaxCoreCpu { get; set; }
    public double? PagesPerSec { get; set; }
    public double? PageReadsPerSec { get; set; }
    public double? WorstDiskActivePercent { get; set; }
    public double? TotalDiskReadBytesPerSec { get; set; }
    public double? TotalDiskWriteBytesPerSec { get; set; }
    public double? WorstDiskLatencyMs { get; set; }
    public double? TotalDiskQueueLength { get; set; }
    public IReadOnlyList<DiskSample> Disks { get; set; } = [];
    public double? GpuTotalPercent { get; set; }
    public double? Gpu3DPercent { get; set; }
    public double? GpuVideoPercent { get; set; }
    public double? GpuCopyPercent { get; set; }
    public long? GpuDedicatedUsedBytes { get; set; }
    public long? GpuSharedUsedBytes { get; set; }
    public Dictionary<int, double> GpuByPid { get; set; } = [];
    public Dictionary<int, long> GpuDedicatedByPid { get; } = [];
    public Dictionary<int, long> GpuSharedByPid { get; } = [];
}

/// <summary>
/// Combines lightweight Win32 APIs (GetSystemTimes, GlobalMemoryStatusEx, GetPerformanceInfo,
/// GetSystemPowerStatus, NetworkInterface, Toolhelp32) with PdhMetricsCollector and self-monitoring.
/// Zero kernel drivers and zero continuous WMI queries.
/// </summary>
public sealed class CompositeMetricsCollector : IMetricsCollector
{
    private readonly PdhMetricsCollector _pdh = new();
    private readonly int _logicalProcessors = Math.Max(1, Environment.ProcessorCount);
    private readonly int _selfPid = Environment.ProcessId;
    private readonly long? _gpuDedicatedLimitBytes;
    private readonly long? _gpuSharedLimitBytes;

    // CPU delta state
    private long _prevIdle, _prevKernel, _prevUser;
    private bool _hasCpuPrev;

    // Network delta state (cache adapters for 30s to avoid enumerating NICs every second)
    private long _prevNetRx, _prevNetTx;
    private bool _hasNetPrev;
    private NetworkInterface[] _cachedNics = [];
    private DateTime _lastNicRefreshUtc = DateTime.MinValue;

    // Process delta state keyed by composite (PID, CreationTimeFileTime)
    private Dictionary<ProcessKey, (long CpuTicks, ulong IoBytes)> _prevProcs = [];
    private Dictionary<ProcessKey, (long CpuTicks, ulong IoBytes)> _nextProcs = [];
    private readonly Dictionary<string, string> _exeDisplayCache = new(StringComparer.OrdinalIgnoreCase);
    private Process? _selfProcess;
    private TimeSpan _prevSelfCpu;
    private long _prevSelfIoBytes;
    private DateTime _lastThermalProbeUtc = DateTime.MinValue;
    private double? _lastThermalCelsius;
    private bool _thermalUnavailable;

    public CompositeMetricsCollector()
    {
        _pdh.Initialize();

        // Read adapter memory limit once from registry (zero WMI overhead).
        _gpuDedicatedLimitBytes = TryReadAdapterMemoryBytes();
        var mem = ReadMemoryStatus();
        if (mem.HasValue)
        {
            // WDDM standard shared GPU memory budget = 50% of physical RAM.
            _gpuSharedLimitBytes = (long)(mem.Value.TotalPhys / 2);
        }

        try { _selfProcess = Process.GetProcessById(_selfPid); } catch { }
    }

    public bool GpuSupported => _pdh.GpuAvailable;
    public bool ThermalSupported => !_thermalUnavailable && _lastThermalCelsius.HasValue;
    public string CollectorStatus => _pdh.Status;

    public PerformanceSample Collect(double elapsedMs, bool enableThermalProbe)
    {
        long monoTicks = Stopwatch.GetTimestamp();
        DateTime nowUtc = DateTime.UtcNow;

        double? totalCpu = ReadTotalCpuPercent();
        var memStatus = ReadMemoryStatus();
        var perfInfo = ReadPerformanceInfo();
        var power = ReadPowerStatus();
        var (netDown, netUp) = ReadNetworkThroughput(elapsedMs);
        var pdhSnap = _pdh.Collect();

        long? ramTotal = memStatus.HasValue ? (long)memStatus.Value.TotalPhys : null;
        long? ramAvail = memStatus.HasValue ? (long)memStatus.Value.AvailPhys : null;
        long? ramUsed = ramTotal.HasValue && ramAvail.HasValue ? ramTotal - ramAvail : null;
        double? ramPct = ramTotal is > 0 && ramUsed.HasValue ? 100.0 * ramUsed.Value / ramTotal.Value : null;

        long? commitUsed = null, commitLimit = null, cacheBytes = null;
        double? commitPct = null;
        int? procCount = null, threadCount = null, handleCount = null;

        if (perfInfo.HasValue)
        {
            var pi = perfInfo.Value;
            long pageSize = (long)pi.PageSize;
            commitUsed = (long)pi.CommitTotal * pageSize;
            commitLimit = (long)pi.CommitLimit * pageSize;
            commitPct = commitLimit > 0 ? 100.0 * commitUsed.Value / commitLimit.Value : null;
            cacheBytes = (long)pi.SystemCache * pageSize;
            procCount = (int)pi.ProcessCount;
            threadCount = (int)pi.ThreadCount;
            handleCount = (int)pi.HandleCount;
        }

        var processes = CollectProcesses(elapsedMs, pdhSnap);
        var selfMetrics = CollectSelfMetrics(elapsedMs);

        // Optional low-frequency thermal check (only when explicitly enabled by user; never polls continuously).
        double? tempC = null;
        if (enableThermalProbe && !_thermalUnavailable && (nowUtc - _lastThermalProbeUtc).TotalSeconds >= 10)
        {
            _lastThermalProbeUtc = nowUtc;
            tempC = TryReadThermalCelsiusOnce();
            _lastThermalCelsius = tempC;
        }
        else if (enableThermalProbe && !_thermalUnavailable)
        {
            tempC = _lastThermalCelsius;
        }

        return new PerformanceSample
        {
            TimestampUtc = nowUtc,
            MonotonicTimestampTicks = monoTicks,
            ElapsedSincePreviousMs = elapsedMs,
            TotalCpuPercent = totalCpu,
            PerCoreCpuPercent = pdhSnap.PerCoreCpu,
            MaxCoreCpuPercent = pdhSnap.MaxCoreCpu,
            LogicalProcessorCount = _logicalProcessors,

            RamTotalBytes = ramTotal,
            RamAvailableBytes = ramAvail,
            RamUsedBytes = ramUsed,
            RamUsedPercent = ramPct,
            CommitUsedBytes = commitUsed,
            CommitLimitBytes = commitLimit,
            CommitUsedPercent = commitPct,
            PagesPerSec = pdhSnap.PagesPerSec,
            PageReadsPerSec = pdhSnap.PageReadsPerSec,
            SystemCacheBytes = cacheBytes,
            ProcessCount = procCount,
            ThreadCount = threadCount,
            HandleCount = handleCount,

            GpuAvailable = _pdh.GpuAvailable,
            GpuTotalPercent = pdhSnap.GpuTotalPercent,
            Gpu3DPercent = pdhSnap.Gpu3DPercent,
            GpuVideoPercent = pdhSnap.GpuVideoPercent,
            GpuCopyPercent = pdhSnap.GpuCopyPercent,
            GpuDedicatedUsedBytes = pdhSnap.GpuDedicatedUsedBytes,
            GpuDedicatedLimitBytes = _gpuDedicatedLimitBytes,
            GpuSharedUsedBytes = pdhSnap.GpuSharedUsedBytes,
            GpuSharedLimitBytes = _gpuSharedLimitBytes,

            DiskActivePercent = pdhSnap.WorstDiskActivePercent,
            DiskReadBytesPerSec = pdhSnap.TotalDiskReadBytesPerSec,
            DiskWriteBytesPerSec = pdhSnap.TotalDiskWriteBytesPerSec,
            DiskLatencyMs = pdhSnap.WorstDiskLatencyMs,
            DiskQueueLength = pdhSnap.TotalDiskQueueLength,
            Disks = pdhSnap.Disks,

            NetworkDownloadBytesPerSec = netDown,
            NetworkUploadBytesPerSec = netUp,
            IsOnAcPower = power.IsOnAc,
            BatteryPercent = power.BatteryPercent,
            CpuTemperatureCelsius = tempC,
            Processes = processes,
            Self = selfMetrics
        };
    }

    private double? ReadTotalCpuPercent()
    {
        if (!NativeMethods.GetSystemTimes(out var idleFt, out var kernelFt, out var userFt))
        {
            return null;
        }

        long idle = idleFt.ToInt64();
        long kernel = kernelFt.ToInt64();
        long user = userFt.ToInt64();

        if (!_hasCpuPrev)
        {
            _prevIdle = idle;
            _prevKernel = kernel;
            _prevUser = user;
            _hasCpuPrev = true;
            return null;
        }

        long dIdle = idle - _prevIdle;
        long dKernel = kernel - _prevKernel;
        long dUser = user - _prevUser;

        _prevIdle = idle;
        _prevKernel = kernel;
        _prevUser = user;

        long total = dKernel + dUser;
        if (total <= 0) return null;

        // Kernel time includes idle time per Win32 GetSystemTimes docs.
        double busy = total - dIdle;
        return Math.Clamp(100.0 * busy / total, 0, 100);
    }

    private static NativeMethods.MemoryStatusEx? ReadMemoryStatus()
    {
        var status = new NativeMethods.MemoryStatusEx
        {
            Length = (uint)Marshal.SizeOf<NativeMethods.MemoryStatusEx>()
        };
        return NativeMethods.GlobalMemoryStatusEx(ref status) ? status : null;
    }

    private static NativeMethods.PerformanceInformation? ReadPerformanceInfo()
    {
        uint size = (uint)Marshal.SizeOf<NativeMethods.PerformanceInformation>();
        return NativeMethods.GetPerformanceInfo(out var pi, size) ? pi : null;
    }

    private static (bool? IsOnAc, int? BatteryPercent) ReadPowerStatus()
    {
        if (!NativeMethods.GetSystemPowerStatus(out var s))
        {
            return (null, null);
        }
        bool? ac = s.ACLineStatus switch { 1 => true, 0 => false, _ => null };
        int? pct = s.BatteryLifePercent <= 100 ? s.BatteryLifePercent : null;
        return (ac, pct);
    }

    private (double? DownBps, double? UpBps) ReadNetworkThroughput(double elapsedMs)
    {
        try
        {
            long rx = 0, tx = 0;
            bool any = false;
            if ((DateTime.UtcNow - _lastNicRefreshUtc).TotalSeconds >= 30 || _cachedNics.Length == 0)
            {
                _lastNicRefreshUtc = DateTime.UtcNow;
                _cachedNics = NetworkInterface.GetAllNetworkInterfaces()
                    .Where(ni => ni.OperationalStatus == OperationalStatus.Up &&
                                 ni.NetworkInterfaceType is not NetworkInterfaceType.Loopback and not NetworkInterfaceType.Tunnel)
                    .ToArray();
            }

            foreach (var ni in _cachedNics)
            {
                var stats = ni.GetIPv4Statistics();
                rx += stats.BytesReceived;
                tx += stats.BytesSent;
                any = true;
            }

            if (!any) return (null, null);

            if (!_hasNetPrev)
            {
                _prevNetRx = rx;
                _prevNetTx = tx;
                _hasNetPrev = true;
                return (null, null);
            }

            double dSec = Math.Max(0.1, elapsedMs / 1000.0);
            double downBps = Math.Max(0, rx - _prevNetRx) / dSec;
            double upBps = Math.Max(0, tx - _prevNetTx) / dSec;
            _prevNetRx = rx;
            _prevNetTx = tx;
            return (downBps, upBps);
        }
        catch
        {
            return (null, null);
        }
    }

    private IReadOnlyList<ProcessSnapshot> CollectProcesses(double elapsedMs, PdhSnapshot pdhSnap)
    {
        var hungPids = FindHungWindowPids();
        _nextProcs.Clear();
        var nextPrev = _nextProcs;
        var list = new List<ProcessSnapshot>(128);
        double dSec = Math.Max(0.1, elapsedMs / 1000.0);
        double cpuDenom = dSec * 10_000_000.0 * _logicalProcessors;

        IntPtr snap = NativeMethods.CreateToolhelp32Snapshot(NativeMethods.TH32CS_SNAPPROCESS, 0);
        if (snap == NativeMethods.INVALID_HANDLE_VALUE)
        {
            return list;
        }

        try
        {
            var entry = new NativeMethods.ProcessEntry32W
            {
                Size = (uint)Marshal.SizeOf<NativeMethods.ProcessEntry32W>()
            };

            if (!NativeMethods.Process32FirstW(snap, ref entry))
            {
                return list;
            }

            do
            {
                int pid = (int)entry.ProcessID;
                if (pid == 0) continue; // System Idle Process

                string exeName = entry.ExeFile ?? $"PID {pid}";
                if (!_exeDisplayCache.TryGetValue(exeName, out string? displayName))
                {
                    displayName = exeName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
                        ? exeName[..^4]
                        : exeName;
                    if (_exeDisplayCache.Count < 512) _exeDisplayCache[exeName] = displayName;
                }

                IntPtr hProc = NativeMethods.OpenProcess(NativeMethods.PROCESS_QUERY_LIMITED_INFORMATION, false, entry.ProcessID);
                if (hProc == IntPtr.Zero)
                {
                    list.Add(new ProcessSnapshot
                    {
                        Key = new ProcessKey(pid, 0),
                        Name = displayName,
                        ExecutableName = exeName,
                        IsProtected = true,
                        IsResponding = !hungPids.Contains(pid),
                        GpuPercent = pdhSnap.GpuByPid.TryGetValue(pid, out double pg) ? pg : null
                    });
                    continue;
                }

                try
                {
                    long createFt = 0;
                    double? cpuPct = null;
                    long totalCpuTicks = 0;

                    if (NativeMethods.GetProcessTimes(hProc, out var cFt, out _, out var kFt, out var uFt))
                    {
                        createFt = cFt.ToInt64();
                        totalCpuTicks = kFt.ToInt64() + uFt.ToInt64();
                    }

                    var key = new ProcessKey(pid, createFt);
                    ulong ioRead = 0, ioWrite = 0, ioOther = 0;
                    bool hasIo = false;

                    if (NativeMethods.GetProcessIoCounters(hProc, out var io))
                    {
                        ioRead = io.ReadTransferCount;
                        ioWrite = io.WriteTransferCount;
                        ioOther = io.OtherTransferCount;
                        hasIo = true;
                    }

                    ulong totalIo = ioRead + ioWrite + ioOther;

                    double? readBps = null, writeBps = null, totalIoBps = null;
                    if (_prevProcs.TryGetValue(key, out var prev))
                    {
                        if (totalCpuTicks >= prev.CpuTicks)
                        {
                            cpuPct = Math.Clamp(100.0 * (totalCpuTicks - prev.CpuTicks) / cpuDenom, 0, 100);
                        }
                        if (hasIo && totalIo >= prev.IoBytes)
                        {
                            totalIoBps = (totalIo - prev.IoBytes) / dSec;
                            // Approximate read/write split isn't exposed without per-direction previous bytes;
                            // keep totalIoBps exact so we don't invent read/write ratios!
                        }
                    }

                    nextPrev[key] = (totalCpuTicks, totalIo);

                    long? wsBytes = null, privBytes = null;
                    var memCounters = new NativeMethods.ProcessMemoryCountersEx
                    {
                        cb = (uint)Marshal.SizeOf<NativeMethods.ProcessMemoryCountersEx>()
                    };
                    if (NativeMethods.K32GetProcessMemoryInfo(hProc, out memCounters, memCounters.cb))
                    {
                        wsBytes = (long)memCounters.WorkingSetSize;
                        privBytes = (long)memCounters.PrivateUsage;
                    }

                    list.Add(new ProcessSnapshot
                    {
                        Key = key,
                        Name = displayName,
                        ExecutableName = exeName,
                        CpuPercent = cpuPct,
                        WorkingSetBytes = wsBytes,
                        PrivateBytes = privBytes,
                        ReadBytesPerSec = readBps,
                        WriteBytesPerSec = writeBps,
                        TotalIoBytesPerSec = totalIoBps,
                        GpuPercent = pdhSnap.GpuByPid.TryGetValue(pid, out double gp) ? gp : null,
                        GpuDedicatedBytes = pdhSnap.GpuDedicatedByPid.TryGetValue(pid, out long gd) ? gd : null,
                        GpuSharedBytes = pdhSnap.GpuSharedByPid.TryGetValue(pid, out long gs) ? gs : null,
                        IsResponding = !hungPids.Contains(pid)
                    });
                }
                finally
                {
                    NativeMethods.CloseHandle(hProc);
                }
            }
            while (NativeMethods.Process32NextW(snap, ref entry));
        }
        finally
        {
            NativeMethods.CloseHandle(snap);
        }

        // Swap dictionaries to avoid reallocating process delta map every tick.
        (_prevProcs, _nextProcs) = (nextPrev, _prevProcs);

        // Keep top 45 most impactful processes per tick to keep circular buffer RAM minimal.
        return list
            .OrderByDescending(p =>
                (p.CpuPercent ?? 0) * 3.0 +
                (p.TotalIoBytesPerSec ?? 0) / 2_000_000.0 +
                (p.GpuPercent ?? 0) * 2.0 +
                (p.WorkingSetBytes ?? 0) / 500_000_000.0 +
                (p.IsResponding ? 0 : 1000))
            .Take(45)
            .ToList();
    }

    private static HashSet<int> FindHungWindowPids()
    {
        var hung = new HashSet<int>();
        try
        {
            NativeMethods.EnumWindows((hwnd, _) =>
            {
                if (NativeMethods.IsWindowVisible(hwnd) && NativeMethods.IsHungAppWindow(hwnd))
                {
                    NativeMethods.GetWindowThreadProcessId(hwnd, out uint pid);
                    if (pid > 0) hung.Add((int)pid);
                }
                return true;
            }, IntPtr.Zero);
        }
        catch
        {
            // Ignore window enumeration failures.
        }
        return hung;
    }

    private SelfMetrics CollectSelfMetrics(double elapsedMs)
    {
        try
        {
            _selfProcess?.Refresh();
            var cpu = _selfProcess?.TotalProcessorTime ?? TimeSpan.Zero;
            double? cpuPct = null;
            if (_prevSelfCpu != TimeSpan.Zero && cpu >= _prevSelfCpu)
            {
                cpuPct = Math.Clamp(
                    100.0 * (cpu - _prevSelfCpu).TotalMilliseconds / (Math.Max(100, elapsedMs) * _logicalProcessors),
                    0, 100);
            }
            _prevSelfCpu = cpu;

            long ws = _selfProcess?.WorkingSet64 ?? 0;
            long priv = _selfProcess?.PrivateMemorySize64 ?? 0;

            double? ioBps = null;
            IntPtr hSelf = NativeMethods.OpenProcess(NativeMethods.PROCESS_QUERY_LIMITED_INFORMATION, false, (uint)_selfPid);
            if (hSelf != IntPtr.Zero)
            {
                try
                {
                    if (NativeMethods.GetProcessIoCounters(hSelf, out var io))
                    {
                        long total = (long)(io.ReadTransferCount + io.WriteTransferCount);
                        if (_prevSelfIoBytes > 0 && total >= _prevSelfIoBytes)
                        {
                            ioBps = (total - _prevSelfIoBytes) / Math.Max(0.1, elapsedMs / 1000.0);
                        }
                        _prevSelfIoBytes = total;
                    }
                }
                finally
                {
                    NativeMethods.CloseHandle(hSelf);
                }
            }

            return new SelfMetrics
            {
                CpuPercent = cpuPct,
                WorkingSetBytes = ws,
                PrivateBytes = priv,
                IoBytesPerSec = ioBps
            };
        }
        catch
        {
            return new SelfMetrics();
        }
    }

    private static long? TryReadAdapterMemoryBytes()
    {
        try
        {
            using var baseKey = Registry.LocalMachine.OpenSubKey(
                @"SYSTEM\CurrentControlSet\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}");
            if (baseKey is null) return null;

            long best = 0;
            foreach (var subName in baseKey.GetSubKeyNames())
            {
                if (!subName.All(char.IsDigit)) continue;
                using var sub = baseKey.OpenSubKey(subName);
                if (sub?.GetValue("HardwareInformation.qwMemorySize") is long qw && qw > best)
                {
                    best = qw;
                }
                else if (sub?.GetValue("HardwareInformation.MemorySize") is byte[] bytes && bytes.Length >= 4)
                {
                    uint val = BitConverter.ToUInt32(bytes, 0);
                    if (val > best) best = val;
                }
            }

            return best > 0 ? best : null;
        }
        catch
        {
            return null;
        }
    }

    private double? TryReadThermalCelsiusOnce()
    {
        // Note: Standard Windows user tokens typically cannot access MSAcpi_ThermalZoneTemperature.
        // We intentionally do not run continuous WMI queries or spawn PowerShell background polls.
        // Mark unavailable honestly unless vendor driver support is added in a future release.
        _thermalUnavailable = true;
        return null;
    }

    public void Dispose()
    {
        _pdh.Dispose();
        _selfProcess?.Dispose();
    }
}
