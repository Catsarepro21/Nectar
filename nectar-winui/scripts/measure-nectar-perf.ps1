param(
    [ValidateSet("quick", "30m", "2h", "8h")]
    [string]$Profile = "quick",
    [int]$DurationSeconds = 0,
    [int]$SampleIntervalSeconds = 5,
    [string]$OutJsonPath = ""
)

$ErrorActionPreference = "Stop"

if ($DurationSeconds -le 0) {
    $DurationSeconds = switch ($Profile) {
        "quick" { 30 }
        "30m"   { 1800 }
        "2h"    { 7200 }
        "8h"    { 28800 }
    }
}

$procs = Get-Process -Name "Nectar" -ErrorAction SilentlyContinue
if (-not $procs) {
    throw "Nectar.exe is not running. Launch Nectar before running measure-nectar-perf.ps1."
}

$mainProc = $procs | Sort-Object StartTime | Select-Object -First 1
$logicalCpus = [Environment]::ProcessorCount
$samples = [System.Collections.Generic.List[object]]::new()

Write-Host "Sampling Nectar (PID $($mainProc.Id)) for ${DurationSeconds}s every ${SampleIntervalSeconds}s (Profile=$Profile)..."

$prevCpu = $mainProc.TotalProcessorTime.TotalSeconds
$prevTime = Get-Date
$endTime = $prevTime.AddSeconds($DurationSeconds)

while ((Get-Date) -lt $endTime) {
    Start-Sleep -Seconds $SampleIntervalSeconds
    $mainProc.Refresh()
    if ($mainProc.HasExited) {
        Write-Warning "Nectar exited during sampling."
        break
    }

    $now = Get-Date
    $elapsedSec = ($now - $prevTime).TotalSeconds
    $curCpu = $mainProc.TotalProcessorTime.TotalSeconds
    $cpuPct = if ($elapsedSec -gt 0) { [Math]::Round((($curCpu - $prevCpu) / ($elapsedSec * $logicalCpus)) * 100.0, 3) } else { 0.0 }
    $prevCpu = $curCpu
    $prevTime = $now

    # Include child msedgewebview2 processes belonging to Nectar if present
    $childWsMb = 0.0
    try {
        $children = Get-CimInstance Win32_Process -Filter "ParentProcessId = $($mainProc.Id)" -ErrorAction SilentlyContinue
        foreach ($c in $children) {
            $childWsMb += ($c.WorkingSetSize / 1MB)
        }
    } catch { }

    $samples.Add([ordered]@{
        TimestampUtc     = $now.ToUniversalTime().ToString("o")
        CpuPercent       = $cpuPct
        WorkingSetMb     = [Math]::Round($mainProc.WorkingSet64 / 1MB, 2)
        PrivateMemoryMb  = [Math]::Round($mainProc.PrivateMemorySize64 / 1MB, 2)
        ChildWebViewWsMb = [Math]::Round($childWsMb, 2)
        Handles          = $mainProc.HandleCount
        Threads          = $mainProc.Threads.Count
    })
}

$avgCpu = if ($samples.Count -gt 0) { [Math]::Round(($samples | Measure-Object -Property CpuPercent -Average).Average, 3) } else { 0.0 }
$maxWs  = if ($samples.Count -gt 0) { [Math]::Round(($samples | Measure-Object -Property WorkingSetMb -Maximum).Maximum, 2) } else { 0.0 }
$maxHnd = if ($samples.Count -gt 0) { ($samples | Measure-Object -Property Handles -Maximum).Maximum } else { 0 }

$summary = [ordered]@{
    Profile            = $Profile
    DurationSeconds    = $DurationSeconds
    SampleCount        = $samples.Count
    AvgCpuPercent      = $avgCpu
    PeakWorkingSetMb   = $maxWs
    PeakHandles        = $maxHnd
    MeetsIdleCpuTarget = ($avgCpu -le 0.5)
    MeetsIdleMemTarget = ($maxWs -le 150.0)
    Samples            = $samples
}

if ([string]::IsNullOrWhiteSpace($OutJsonPath)) {
    $OutJsonPath = Join-Path (Join-Path $env:LOCALAPPDATA "Nectar") "nectar-perf-$Profile.json"
}
$dir = Split-Path -Parent $OutJsonPath
if ($dir) { New-Item -ItemType Directory -Force -Path $dir | Out-Null }
$summary | ConvertTo-Json -Depth 5 | Set-Content -Path $OutJsonPath -Encoding UTF8

Write-Host "Perf Summary ($Profile, $($samples.Count) samples): AvgCPU=$avgCpu%, PeakWS=${maxWs}MB, PeakHandles=$maxHnd"
Write-Host "Saved to $OutJsonPath"
