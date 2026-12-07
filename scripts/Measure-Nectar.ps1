# Samples an already running Nectar process tree. Does not launch or modify it.
# Use a separate PowerShell window; the sampler itself is not counted.
[CmdletBinding()]
param(
    [Parameter(Mandatory)][ValidateRange(1,2147483647)][int]$RootProcessId,
    [ValidateRange(10,28800)][int]$DurationSeconds = 300,
    [ValidateRange(2,60)][int]$IntervalSeconds = 5,
    [string]$CsvPath
)
$ErrorActionPreference = 'Stop'
$logical = [Environment]::ProcessorCount
function Get-TreeSnapshot {
    param([int]$Root)
    $all = @(Get-CimInstance Win32_Process -Property ProcessId,ParentProcessId,CreationDate,KernelModeTime,UserModeTime,PrivatePageCount,WorkingSetSize,WriteTransferCount,ReadTransferCount,HandleCount,ThreadCount)
    $rootItem = $all | Where-Object ProcessId -eq $Root | Select-Object -First 1
    if (-not $rootItem) { throw 'Root process is no longer running.' }
    $ids = [System.Collections.Generic.HashSet[uint32]]::new()
    [void]$ids.Add([uint32]$Root)
    do {
        $changed = $false
        foreach ($p in $all) {
            if ($ids.Contains([uint32]$p.ParentProcessId) -and $ids.Add([uint32]$p.ProcessId)) { $changed = $true }
        }
    } while ($changed)
    $map = @{}
    foreach ($p in $all) {
        if (-not $ids.Contains([uint32]$p.ProcessId)) { continue }
        $key = '{0}:{1}' -f $p.ProcessId,$p.CreationDate
        $map[$key] = $p
    }
    [pscustomobject]@{ RootCreation = $rootItem.CreationDate; Processes = $map; Timestamp = [DateTime]::UtcNow }
}
$first = Get-TreeSnapshot $RootProcessId
$previous = $first
$rows = [System.Collections.Generic.List[object]]::new()
$timer = [Diagnostics.Stopwatch]::StartNew()
while ($timer.Elapsed.TotalSeconds -lt $DurationSeconds) {
    $remaining = $DurationSeconds - $timer.Elapsed.TotalSeconds
    if ($remaining -le 0) { break }
    Start-Sleep -Milliseconds ([int]([Math]::Min($IntervalSeconds,$remaining)*1000))
    try { $current = Get-TreeSnapshot $RootProcessId } catch { Write-Warning $_; break }
    if ($current.RootCreation -ne $first.RootCreation) { Write-Warning 'Root PID was reused; stopping.'; break }
    $elapsed = ($current.Timestamp - $previous.Timestamp).TotalSeconds
    if ($elapsed -le 0) { continue }
    $cpuTicks = 0.0; $writes = 0.0; $reads = 0.0
    $private = 0.0; $working = 0.0; $handles = 0; $threads = 0
    $newCount = 0
    foreach ($key in $current.Processes.Keys) {
        $p = $current.Processes[$key]
        $private += [double]$p.PrivatePageCount
        $working += [double]$p.WorkingSetSize
        $handles += [int]$p.HandleCount
        $threads += [int]$p.ThreadCount
        if (-not $previous.Processes.ContainsKey($key)) { $newCount++; continue }
        $q = $previous.Processes[$key]
        $cpuTicks += [Math]::Max(0,([double]$p.KernelModeTime+[double]$p.UserModeTime)-([double]$q.KernelModeTime+[double]$q.UserModeTime))
        $writes += [Math]::Max(0,([double]$p.WriteTransferCount-[double]$q.WriteTransferCount))
        $reads += [Math]::Max(0,([double]$p.ReadTransferCount-[double]$q.ReadTransferCount))
    }
    $exited = @($previous.Processes.Keys | Where-Object { -not $current.Processes.ContainsKey($_) }).Count
    $row = [pscustomobject]@{
        Seconds = [Math]::Round($timer.Elapsed.TotalSeconds,2)
        SampleSeconds = [Math]::Round($elapsed,3)
        CpuSystemPercent = [Math]::Round(100*$cpuTicks/1e7/$elapsed/$logical,3)
        PrivateMiB = [Math]::Round($private/1MB,2)
        WorkingSetMiB = [Math]::Round($working/1MB,2)
        WriteTransferBytesPerSecond = [Math]::Round($writes/$elapsed,1)
        ReadTransferBytesPerSecond = [Math]::Round($reads/$elapsed,1)
        Handles = $handles
        Threads = $threads
        Processes = $current.Processes.Count
        NewProcesses = $newCount
        ExitedProcesses = $exited
    }
    $rows.Add($row)
    $previous = $current
}
if ($rows.Count -eq 0) { Write-Warning 'No samples collected.'; return }
$start = $rows[0]; $end = $rows[$rows.Count-1]
$sumSeconds = ($rows | Measure-Object SampleSeconds -Sum).Sum
$weightedCpu = 0.0; $weightedWrite = 0.0
foreach ($row in $rows) {
    $weightedCpu += $row.CpuSystemPercent*$row.SampleSeconds
    $weightedWrite += $row.WriteTransferBytesPerSecond*$row.SampleSeconds
}
[pscustomobject]@{
    Samples = $rows.Count
    AverageCpuSystemPercent = [Math]::Round($weightedCpu/$sumSeconds,3)
    AverageWriteTransferBytesPerSecond = [Math]::Round($weightedWrite/$sumSeconds,1)
    InitialPrivateMiB = $start.PrivateMiB
    FinalPrivateMiB = $end.PrivateMiB
    PrivateDeltaMiB = [Math]::Round($end.PrivateMiB-$start.PrivateMiB,2)
    PeakPrivateMiB = ($rows | Measure-Object PrivateMiB -Maximum).Maximum
    HandleDelta = $end.Handles-$start.Handles
    ThreadDelta = $end.Threads-$start.Threads
    ProcessDelta = $end.Processes-$start.Processes
} | Format-List
if ($CsvPath) { $rows | Export-Csv -LiteralPath $CsvPath -NoTypeInformation }
Write-Host 'I/O transfer counters include non-disk I/O. Short-lived child processes may be missed; process churn makes CPU/I/O totals lower bounds. No GPU measurement. Use ETW/WPR for definitive disk-write and GPU traces.'
