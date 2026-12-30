param(
    [ValidateSet("quick", "30m", "2h", "8h")]
    [string]$Profile = "quick",
    [int]$DurationSeconds = 0,
    [int]$WarmupSeconds = 5,
    [int]$SampleIntervalSeconds = 5,
    [int]$ProcessId = 0,
    [string]$ExePath = "",
    [string]$OutJsonPath = ""
)

$ErrorActionPreference = "Stop"

if ($SampleIntervalSeconds -lt 1) { throw "SampleIntervalSeconds must be >= 1." }
if ($WarmupSeconds -lt 0) { throw "WarmupSeconds must be >= 0." }

if ($DurationSeconds -le 0) {
    $DurationSeconds = switch ($Profile) {
        "quick" { 30 }
        "30m"   { 1800 }
        "2h"    { 7200 }
        "8h"    { 28800 }
    }
}
$minRequiredSamples = 3
if ($DurationSeconds -lt ($minRequiredSamples * $SampleIntervalSeconds)) {
    throw "Choose a duration of at least three sample intervals ($($minRequiredSamples * $SampleIntervalSeconds) seconds)."
}

function Get-DescendantProcessMap {
    param([int]$RootPid)
    $all = Get-CimInstance Win32_Process -ErrorAction SilentlyContinue
    $byParent = @{}
    foreach ($p in $all) {
        $ppid = [int]$p.ParentProcessId
        if (-not $byParent.ContainsKey($ppid)) { $byParent[$ppid] = New-Object System.Collections.Generic.List[object] }
        $byParent[$ppid].Add($p)
    }
    $result = New-Object System.Collections.Generic.List[object]
    $queue = New-Object System.Collections.Generic.Queue[int]
    $visited = [System.Collections.Generic.HashSet[int]]::new()
    [void]$visited.Add($RootPid)
    $queue.Enqueue($RootPid)
    while ($queue.Count -gt 0) {
        $cur = $queue.Dequeue()
        if ($byParent.ContainsKey($cur)) {
            foreach ($child in $byParent[$cur]) {
                if (-not $visited.Add([int]$child.ProcessId)) { continue }
                $result.Add($child)
                $queue.Enqueue([int]$child.ProcessId)
            }
        }
    }
    return $result
}

function Get-Percentile {
    param([double[]]$Values, [double]$Pct)
    if (-not $Values -or $Values.Count -eq 0) { return $null }
    $sorted = @($Values | Sort-Object)
    $idx = [Math]::Ceiling(($Pct / 100.0) * $sorted.Count) - 1
    $idx = [Math]::Max(0, [Math]::Min($sorted.Count - 1, [int]$idx))
    return [Math]::Round($sorted[$idx], 3)
}

$mainProc = $null
if ($ProcessId -gt 0) {
    $mainProc = Get-Process -Id $ProcessId -ErrorAction SilentlyContinue
}
elseif (-not [string]::IsNullOrWhiteSpace($ExePath)) {
    $resolvedExe = (Resolve-Path $ExePath).Path
    $mainProc = Get-Process -Name "Nectar" -ErrorAction SilentlyContinue | Where-Object { $_.Path -eq $resolvedExe } | Select-Object -First 1
}
else {
    $mainProc = Get-Process -Name "Nectar" -ErrorAction SilentlyContinue | Sort-Object StartTime | Select-Object -First 1
}

if (-not $mainProc -or $mainProc.ProcessName -ne "Nectar") {
    throw "Target Nectar.exe process not found. Launch Nectar (or pass -ProcessId / -ExePath) before running measure-nectar-perf.ps1."
}

$logicalCpus = [Environment]::ProcessorCount
Write-Host "Target: Nectar (PID $($mainProc.Id)) | Profile=$Profile | Warmup=${WarmupSeconds}s | Duration=${DurationSeconds}s | Interval=${SampleIntervalSeconds}s"

if ($WarmupSeconds -gt 0) {
    Write-Host "Warming up for ${WarmupSeconds}s (excluded from metrics)..."
    Start-Sleep -Seconds $WarmupSeconds
}

$samples = New-Object System.Collections.Generic.List[object]
$mainProc.Refresh()
if ($mainProc.HasExited) {
    throw "Nectar exited during warm-up before any measurement samples could be collected."
}

$prevCpu = $mainProc.TotalProcessorTime.TotalSeconds
$prevDiskRead = 0L
$prevDiskWrite = 0L
$cimMain = Get-CimInstance Win32_Process -Filter "ProcessId = $($mainProc.Id)" -ErrorAction SilentlyContinue
if ($cimMain) {
    $prevDiskRead = [int64]$cimMain.ReadTransferCount
    $prevDiskWrite = [int64]$cimMain.WriteTransferCount
}

$startWall = Get-Date
$prevTime = $startWall
$clock = [System.Diagnostics.Stopwatch]::StartNew()
$exitedEarly = $false

for ($due = $SampleIntervalSeconds; $due -le $DurationSeconds; $due += $SampleIntervalSeconds) {
    $waitMs = [int][Math]::Ceiling(1000 * ($due - $clock.Elapsed.TotalSeconds))
    if ($waitMs -gt 0) { Start-Sleep -Milliseconds $waitMs }
    elseif ($clock.Elapsed.TotalSeconds -ge ($due + $SampleIntervalSeconds)) { continue }
    $mainProc.Refresh()
    if ($mainProc.HasExited) {
        $exitedEarly = $true
        Write-Warning "Nectar exited early during measurement."
        break
    }

    $now = Get-Date
    $elapsedSec = ($now - $prevTime).TotalSeconds
    $curCpu = $mainProc.TotalProcessorTime.TotalSeconds
    $cpuPct = if ($elapsedSec -gt 0) { [Math]::Round((($curCpu - $prevCpu) / ($elapsedSec * $logicalCpus)) * 100.0, 3) } else { 0.0 }
    $prevCpu = $curCpu
    $prevTime = $now

    # Disk I/O deltas for main process
    $diskReadDelta = $null
    $diskWriteDelta = $null
    $cimNow = Get-CimInstance Win32_Process -Filter "ProcessId = $($mainProc.Id)" -ErrorAction SilentlyContinue
    if ($cimNow) {
        $curRead = [int64]$cimNow.ReadTransferCount
        $curWrite = [int64]$cimNow.WriteTransferCount
        $diskReadDelta = [Math]::Max(0L, $curRead - $prevDiskRead)
        $diskWriteDelta = [Math]::Max(0L, $curWrite - $prevDiskWrite)
        $prevDiskRead = $curRead
        $prevDiskWrite = $curWrite
    }

    # Recursive process tree classification: WebView2 (including nested renderers) vs Other children
    $descendants = Get-DescendantProcessMap -RootPid $mainProc.Id
    $webViewWsMb = 0.0
    $webViewCount = 0
    $otherChildWsMb = 0.0
    $otherChildCount = 0
    foreach ($d in $descendants) {
        $wsMb = ($d.WorkingSetSize / 1MB)
        if ($d.Name -and $d.Name.ToLowerInvariant().Contains("webview2")) {
            $webViewWsMb += $wsMb
            $webViewCount++
        }
        else {
            $otherChildWsMb += $wsMb
            $otherChildCount++
        }
    }

    # Optional GPU utilization counter (best-effort; reported honestly as null if unavailable)
    $gpuPct = $null
    try {
        $gpuCounter = Get-Counter "\GPU Engine(pid_$($mainProc.Id)_*)\Utilization Percentage" -ErrorAction SilentlyContinue
        if ($gpuCounter -and $gpuCounter.CounterSamples.Count -gt 0) {
            $gpuPct = [Math]::Round(($gpuCounter.CounterSamples | Measure-Object -Property CookedValue -Maximum).Maximum, 2)
        }
    } catch { }

    $mainWsMb = [Math]::Round($mainProc.WorkingSet64 / 1MB, 2)
    $samples.Add([ordered]@{
        TimestampUtc        = $now.ToUniversalTime().ToString("o")
        ElapsedSeconds      = $clock.Elapsed.TotalSeconds
        MainCpuPercent      = $cpuPct
        MainWorkingSetMb    = $mainWsMb
        MainPrivateMemoryMb = [Math]::Round($mainProc.PrivateMemorySize64 / 1MB, 2)
        WebView2Count       = $webViewCount
        WebView2WorkingSetMb = [Math]::Round($webViewWsMb, 2)
        OtherChildCount     = $otherChildCount
        OtherChildWsMb      = [Math]::Round($otherChildWsMb, 2)
        AggregateWsMb       = [Math]::Round($mainWsMb + $webViewWsMb + $otherChildWsMb, 2)
        DiskReadBytesDelta  = $diskReadDelta
        DiskWriteBytesDelta = $diskWriteDelta
        GpuPercent          = $gpuPct
        Handles             = $mainProc.HandleCount
        Threads             = $mainProc.Threads.Count
    })
}

$actualElapsedSec = [Math]::Round(((Get-Date) - $startWall).TotalSeconds, 1)
$validRun = ($samples.Count -ge $minRequiredSamples) -and (-not $exitedEarly)

$cpuVals = @($samples | ForEach-Object { [double]$_.MainCpuPercent })
$wsVals  = @($samples | ForEach-Object { [double]$_.MainWorkingSetMb })
$aggVals = @($samples | ForEach-Object { [double]$_.AggregateWsMb })
$wrVals  = @($samples | Where-Object { $null -ne $_.DiskWriteBytesDelta } | ForEach-Object { [int64]$_.DiskWriteBytesDelta })

$gpuVals = @($samples | Where-Object { $null -ne $_.GpuPercent } | ForEach-Object { [double]$_.GpuPercent })
$avgCpu = if ($cpuVals.Count -gt 0) { [Math]::Round(($cpuVals | Measure-Object -Average).Average, 3) } else { $null }
$medCpu = Get-Percentile -Values $cpuVals -Pct 50
$p95Cpu = Get-Percentile -Values $cpuVals -Pct 95
$maxCpu = if ($cpuVals.Count -gt 0) { [Math]::Round(($cpuVals | Measure-Object -Maximum).Maximum, 3) } else { $null }

$peakMainWs = if ($wsVals.Count -gt 0) { [Math]::Round(($wsVals | Measure-Object -Maximum).Maximum, 2) } else { $null }
$peakAggWs  = if ($aggVals.Count -gt 0) { [Math]::Round(($aggVals | Measure-Object -Maximum).Maximum, 2) } else { $null }
$memGrowthMb = if ($wsVals.Count -ge 2) { [Math]::Round($wsVals[$wsVals.Count - 1] - $wsVals[0], 2) } else { $null }
$totalDiskWriteBytes = if ($wrVals.Count -gt 0) { ($wrVals | Measure-Object -Sum).Sum } else { $null }
$peakHandles = if ($samples.Count -gt 0) { ($samples | ForEach-Object { $_.Handles } | Measure-Object -Maximum).Maximum } else { $null }

function Get-HourlyTrend([string]$MetricName) {
    if (-not $validRun) { return $null }
    $sx = $sy = $sxx = $sxy = 0.0
    foreach ($sample in $samples) {
        $x = [double]$sample.ElapsedSeconds
        $y = [double]$sample[$MetricName]
        $sx += $x
        $sy += $y
        $sxx += $x * $x
        $sxy += $x * $y
    }
    $denominator = $samples.Count * $sxx - $sx * $sx
    if ($denominator -le 0) { return $null }
    return [Math]::Round(3600.0 * ($samples.Count * $sxy - $sx * $sy) / $denominator, 3)
}

$summary = [ordered]@{
    Profile                 = $Profile
    RequestedDurationSec    = $DurationSeconds
    ActualElapsedSec        = $actualElapsedSec
    WarmupExcludedSec       = $WarmupSeconds
    SampleCount             = $samples.Count
    ExitedEarly             = $exitedEarly
    ValidRun                = $validRun
    InvalidReason           = if ($validRun) { $null } elseif ($exitedEarly) { "Process exited early" } else { "Insufficient samples ($($samples.Count) < $minRequiredSamples)" }
    GpuSampleCount          = $gpuVals.Count
    BusiestGpuEngineAvgPct  = if ($gpuVals.Count) { [Math]::Round(($gpuVals | Measure-Object -Average).Average, 2) } else { $null }
    BusiestGpuEngineP95Pct  = Get-Percentile -Values $gpuVals -Pct 95
    MainPrivateMemoryPeakMb = if ($samples.Count) { ($samples | ForEach-Object { $_.MainPrivateMemoryMb } | Measure-Object -Maximum).Maximum } else { $null }
    MainCpuAvgPercent       = $avgCpu
    MainCpuMedianPercent    = $medCpu
    MainCpuP95Percent       = $p95Cpu
    MainCpuPeakPercent      = $maxCpu
    MainWorkingSetPeakMb    = $peakMainWs
    AggregateWsPeakMb       = $peakAggWs
    MemoryGrowthMb          = $memGrowthMb
    WorkingSetTrendMbPerHour = Get-HourlyTrend "MainWorkingSetMb"
    PrivateMemoryTrendMbPerHour = Get-HourlyTrend "MainPrivateMemoryMb"
    HandleTrendPerHour      = Get-HourlyTrend "Handles"
    TotalDiskWriteBytes     = $totalDiskWriteBytes
    PeakHandles             = $peakHandles
    WarmIdleTargets         = [ordered]@{ MaxAvgCpuPercent = 0.5; MaxMainWorkingSetMb = 150.0 }
    MeetsWarmIdleCpuTarget  = ($validRun -and $null -ne $avgCpu -and $avgCpu -le 0.5)
    MeetsWarmIdleMemTarget  = ($validRun -and $null -ne $peakMainWs -and $peakMainWs -le 150.0)
    Samples                 = $samples
}

if ([string]::IsNullOrWhiteSpace($OutJsonPath)) {
    $OutJsonPath = Join-Path (Join-Path $env:LOCALAPPDATA "Nectar") "nectar-perf-$Profile.json"
}
$dir = Split-Path -Parent $OutJsonPath
if ($dir) { New-Item -ItemType Directory -Force -Path $dir | Out-Null }
$summary | ConvertTo-Json -Depth 6 | Set-Content -Path $OutJsonPath -Encoding UTF8

Write-Host "Perf Summary ($Profile, valid=$validRun, samples=$($samples.Count), elapsed=${actualElapsedSec}s): AvgCPU=$avgCpu% (P95=$p95Cpu%), MainPeakWS=${peakMainWs}MB, AggPeakWS=${peakAggWs}MB, Growth=${memGrowthMb}MB, DiskWrite=${totalDiskWriteBytes}B"
Write-Host "Saved to $OutJsonPath"
if (-not $validRun) { exit 2 }
