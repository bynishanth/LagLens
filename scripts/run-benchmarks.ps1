param(
    [int]$DurationSeconds = 20,
    [string]$ExePath = ""
)

$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $PSScriptRoot
if ([string]::IsNullOrWhiteSpace($ExePath)) {
    $ExePath = Join-Path $root "src\LagLens.App\bin\Release\net10.0-windows\LagLens.exe"
}
if (-not (Test-Path $ExePath)) {
    throw "Executable not found at $ExePath. Build Release first."
}

$logicalCpus = [Environment]::ProcessorCount
Write-Host "Starting benchmark of $ExePath (--minimized) for ${DurationSeconds}s across $logicalCpus logical processors..."

$proc = Start-Process -FilePath $ExePath -ArgumentList "--minimized" -PassThru
try {
    Start-Sleep -Seconds 3 # allow startup & PDH priming
    $cpuSamples = @()
    $wsSamples = @()
    $privSamples = @()
    $prevCpu = $proc.TotalProcessorTime
    $sw = [System.Diagnostics.Stopwatch]::StartNew()
    $prevMs = $sw.Elapsed.TotalMilliseconds

    for ($i = 0; $i -lt $DurationSeconds; $i++) {
        Start-Sleep -Seconds 1
        $proc.Refresh()
        if ($proc.HasExited) { throw "LagLens exited unexpectedly during benchmark." }
        $nowCpu = $proc.TotalProcessorTime
        $nowMs = $sw.Elapsed.TotalMilliseconds
        $dMs = [Math]::Max(1, $nowMs - $prevMs)
        $cpuPct = 100.0 * ($nowCpu - $prevCpu).TotalMilliseconds / ($dMs * $logicalCpus)
        $cpuSamples += $cpuPct
        $wsSamples += ($proc.WorkingSet64 / 1MB)
        $privSamples += ($proc.PrivateMemorySize64 / 1MB)
        $prevCpu = $nowCpu
        $prevMs = $nowMs
    }

    $avgCpu = ($cpuSamples | Measure-Object -Average).Average
    $maxCpu = ($cpuSamples | Measure-Object -Maximum).Maximum
    $avgWs = ($wsSamples | Measure-Object -Average).Average
    $maxWs = ($wsSamples | Measure-Object -Maximum).Maximum
    $avgPriv = ($privSamples | Measure-Object -Average).Average

    Write-Host ""
    Write-Host "=== MEASURED BACKGROUND OVERHEAD (Release, --minimized) ===" -ForegroundColor Green
    Write-Host ("Average CPU:         {0:F3}%  (target < 1.0%)" -f $avgCpu)
    Write-Host ("Peak CPU:            {0:F3}%" -f $maxCpu)
    Write-Host ("Average Working Set: {0:F1} MB (target < 80 MB)" -f $avgWs)
    Write-Host ("Peak Working Set:    {0:F1} MB" -f $maxWs)
    Write-Host ("Average Private Mem: {0:F1} MB" -f $avgPriv)
    Write-Host ("Samples collected:   {0}" -f $cpuSamples.Count)
}
finally {
    if (-not $proc.HasExited) {
        Stop-Process -Id $proc.Id -Force -ErrorAction SilentlyContinue
    }
}
