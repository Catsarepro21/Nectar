<#
.SYNOPSIS
  Repeatable Windows performance benchmark for Nectar and its WebView2 process tree.
.DESCRIPTION
  Measures true Private Committed Memory (PrivateMemorySize64), process-tree CPU %,
  cumulative Disk Write Bytes (WriteTransferCount), native Handle count, and Thread count.
  Does NOT trim the working set (never calls EmptyWorkingSet / SetProcessWorkingSetSize).
.EXAMPLE
  pwsh -File scripts/benchmark-windows.ps1 -DurationSeconds 60 -Label idle
#>
param(
  [string]$ProcessName = "nectar",
  [int]$DurationSeconds = 60,
  [int]$IntervalSeconds = 1,
  [string]$Label = "idle",
  [string]$OutCsv = ""
)

$ErrorActionPreference = "Stop"

function Get-ProcessTreeIds {
  param([int[]]$RootPids)
  $all = Get-CimInstance Win32_Process -Property ProcessId, ParentProcessId
  $byParent = @{}
  foreach ($p in $all) {
    $ppid = [int]$p.ParentProcessId
    if (-not $byParent.ContainsKey($ppid)) { $byParent[$ppid] = New-Object System.Collections.Generic.List[int] }
    $byParent[$ppid].Add([int]$p.ProcessId)
  }
  $visited = New-Object System.Collections.Generic.HashSet[int]
  $queue = New-Object System.Collections.Generic.Queue[int]
  foreach ($r in $RootPids) {
    if ($visited.Add($r)) { $queue.Enqueue($r) }
  }
  while ($queue.Count -gt 0) {
    $cur = $queue.Dequeue()
    if ($byParent.ContainsKey($cur)) {
      foreach ($child in $byParent[$cur]) {
        if ($visited.Add($child)) { $queue.Enqueue($child) }
      }
    }
  }
  return @($visited)
}

$roots = @(Get-Process -Name $ProcessName -ErrorAction SilentlyContinue)
if ($roots.Count -eq 0) {
  Write-Error "Process '$ProcessName' is not running. Launch Nectar first and re-run."
  exit 1
}

$logicalCores = [Environment]::ProcessorCount
if ([string]::IsNullOrWhiteSpace($OutCsv)) {
  $ts = Get-Date -Format "yyyyMMdd-HHmmss"
  $OutCsv = "nectar-benchmark-$Label-$ts.csv"
}

Write-Host "Benchmarking '$ProcessName' process tree ($Label) for ${DurationSeconds}s on $logicalCores logical cores..."

$rows = New-Object System.Collections.Generic.List[object]
$prevCpuSec = $null
$prevWall = $null
$startWriteBytes = $null

for ($i = 0; $i -lt $DurationSeconds; $i++) {
  $now = Get-Date
  $rootPids = @(Get-Process -Name $ProcessName -ErrorAction SilentlyContinue | ForEach-Object { $_.Id })
  if ($rootPids.Count -eq 0) {
    Write-Warning "Target process exited at sample $i."
    break
  }

  $treeIds = Get-ProcessTreeIds -RootPids $rootPids
  $procs = @(Get-Process -Id $treeIds -ErrorAction SilentlyContinue)
  $cimProcs = @(Get-CimInstance Win32_Process -Filter ("ProcessId=" + ($treeIds -join " OR ProcessId=")) -Property ProcessId, WriteTransferCount -ErrorAction SilentlyContinue)

  $privateBytes = ($procs | Measure-Object -Property PrivateMemorySize64 -Sum).Sum
  $handles = ($procs | Measure-Object -Property HandleCount -Sum).Sum
  $threads = ($procs | ForEach-Object { $_.Threads.Count } | Measure-Object -Sum).Sum
  $cpuSec = ($procs | Measure-Object -Property TotalProcessorTime -Sum).Sum
  $totalCpuSec = 0.0
  foreach ($p in $procs) {
    try { $totalCpuSec += $p.TotalProcessorTime.TotalSeconds } catch {}
  }
  $writeBytes = ($cimProcs | Measure-Object -Property WriteTransferCount -Sum).Sum
  if ($null -eq $startWriteBytes) { $startWriteBytes = [double]$writeBytes }

  $cpuPct = 0.0
  if ($null -ne $prevCpuSec -and $null -ne $prevWall) {
    $dt = ($now - $prevWall).TotalSeconds
    if ($dt -gt 0) {
      $dCpu = [Math]::Max(0.0, $totalCpuSec - $prevCpuSec)
      $cpuPct = [Math]::Round(($dCpu / ($dt * $logicalCores)) * 100.0, 2)
    }
  }
  $prevCpuSec = $totalCpuSec
  $prevWall = $now

  $row = [PSCustomObject]@{
    Timestamp         = $now.ToString("o")
    Sample            = $i + 1
    ProcessCount      = $procs.Count
    PrivateCommitMB   = [Math]::Round($privateBytes / 1MB, 2)
    CpuTreePercent    = $cpuPct
    DiskWriteDeltaKB  = [Math]::Round(([double]$writeBytes - $startWriteBytes) / 1KB, 2)
    Handles           = [int]$handles
    Threads           = [int]$threads
  }
  $rows.Add($row)
  Start-Sleep -Seconds $IntervalSeconds
}

$rows | Export-Csv -Path $OutCsv -NoTypeInformation -Encoding UTF8

function Summarize([double[]]$vals) {
  if ($vals.Count -eq 0) { return @{ Min = 0; Avg = 0; P95 = 0; Max = 0 } }
  $sorted = $vals | Sort-Object
  $p95Idx = [Math]::Min($sorted.Count - 1, [int][Math]::Floor($sorted.Count * 0.95))
  return @{
    Min = [Math]::Round($sorted[0], 2)
    Avg = [Math]::Round(($sorted | Measure-Object -Average).Average, 2)
    P95 = [Math]::Round($sorted[$p95Idx], 2)
    Max = [Math]::Round($sorted[-1], 2)
  }
}

$memS = Summarize ($rows | ForEach-Object { [double]$_.PrivateCommitMB })
$cpuS = Summarize ($rows | ForEach-Object { [double]$_.CpuTreePercent })
$hdlDelta = if ($rows.Count -gt 1) { $rows[-1].Handles - $rows[0].Handles } else { 0 }
$thrDelta = if ($rows.Count -gt 1) { $rows[-1].Threads - $rows[0].Threads } else { 0 }
$diskTotalKB = if ($rows.Count -gt 0) { $rows[-1].DiskWriteDeltaKB } else { 0 }

Write-Host ""
Write-Host "=== Nectar Performance Benchmark Summary ($Label) ==="
Write-Host ("Private Committed Memory (MB): min={0} avg={1} p95={2} max={3}" -f $memS.Min, $memS.Avg, $memS.P95, $memS.Max)
Write-Host ("Process-Tree CPU (%):          min={0} avg={1} p95={2} max={3}" -f $cpuS.Min, $cpuS.Avg, $cpuS.P95, $cpuS.Max)
Write-Host ("Disk Writes during run (KB):   {0}" -f $diskTotalKB)
Write-Host ("Handles (start -> end):        {0} -> {1} (delta {2})" -f $rows[0].Handles, $rows[-1].Handles, $hdlDelta)
Write-Host ("Threads (start -> end):        {0} -> {1} (delta {2})" -f $rows[0].Threads, $rows[-1].Threads, $thrDelta)
Write-Host ("CSV saved to:                  {0}" -f $OutCsv)
