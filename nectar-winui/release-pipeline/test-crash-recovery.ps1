# Only run on a disposable hosted Windows desktop. Exercise the real release executable.
param(
    [Parameter(Mandatory)][string]$InstallDir,
    [Parameter(Mandatory)][string]$ReportPath
)
$ErrorActionPreference = 'Stop'
if ($env:GITHUB_ACTIONS -ne 'true' -or $env:RUNNER_ENVIRONMENT -ne 'github-hosted') {
    throw 'Crash tests require a disposable GitHub-hosted desktop.'
}
Add-Type @"
using System;
using System.Runtime.InteropServices;
public static class NectarCrashWindows {
    [DllImport("user32.dll", CharSet=CharSet.Unicode)]
    public static extern IntPtr FindWindow(string cls, string title);
    [DllImport("user32.dll")]
    public static extern bool IsWindowVisible(IntPtr hwnd);
}
"@
function Wait-Until([scriptblock]$Condition, [string]$Description) {
    $deadline = [DateTime]::UtcNow.AddSeconds(20)
    while (-not (& $Condition)) {
        if ([DateTime]::UtcNow -gt $deadline) { throw "Timed out: $Description" }
        Start-Sleep -Milliseconds 200
    }
}
function Tray-Visible {
    $hwnd = [NectarCrashWindows]::FindWindow('Shell_TrayWnd', $null)
    return ($hwnd -ne [IntPtr]::Zero -and [NectarCrashWindows]::IsWindowVisible($hwnd))
}
function Start-Candidate {
    $start = [Diagnostics.ProcessStartInfo]::new((Join-Path $InstallDir 'Nectar.exe'))
    $start.WorkingDirectory = $InstallDir
    $start.UseShellExecute = $false
    $start.Environment.Remove('NECTAR_VISUAL_SMOKE') | Out-Null
    return [Diagnostics.Process]::Start($start)
}
$settings = Join-Path $env:LOCALAPPDATA 'Nectar/settings.json'
$wasPresent = Test-Path -LiteralPath $settings
$original = if ($wasPresent) { [IO.File]::ReadAllBytes($settings) } else { $null }
$app = $null
$duplicate = $null
$report = [ordered]@{ ForcedExitRestoredTaskbar = $false; RelaunchTookOwnership = $false; DuplicateExited = $false; ManualRecovery = $false }
try {
    Wait-Until { Tray-Visible } 'initial taskbar visibility'
    New-Item -ItemType Directory -Path (Split-Path -Parent $settings) -Force | Out-Null
    '{"HideTaskbar":true}' | Set-Content -LiteralPath $settings -Encoding UTF8
    $app = Start-Candidate
    Wait-Until { -not (Tray-Visible) -and -not $app.HasExited } 'taskbar takeover'
    $duplicate = Start-Candidate
    Wait-Until { $duplicate.HasExited } 'second instance exited'
    if ($app.HasExited -or (Tray-Visible)) { throw 'Second launch disrupted original session' }
    $report.DuplicateExited = $true
    $duplicate.Dispose()
    $duplicate = $null
    $app.Kill()
    $app.WaitForExit(5000) | Out-Null
    Wait-Until { Tray-Visible } 'watchdog restored taskbar after forced exit'
    $report.ForcedExitRestoredTaskbar = $true
    $app.Dispose()
    $app = Start-Candidate
    Wait-Until { -not (Tray-Visible) -and -not $app.HasExited } 'relaunch acquired mutex and taskbar'
    $report.RelaunchTookOwnership = $true
    $app.Kill()
    $app.WaitForExit(5000) | Out-Null
    Wait-Until { Tray-Visible } 'watchdog restored taskbar after second exit'
    $helper = Start-Process -FilePath (Join-Path $InstallDir 'Restore-Taskbar.exe') -Wait -PassThru
    try { if ($helper.ExitCode -ne 0) { throw "Manual recovery exit code $($helper.ExitCode)" } }
    finally { $helper.Dispose() }
    Wait-Until { Tray-Visible } 'manual recovery helper completed'
    $report.ManualRecovery = $true
    Write-Host 'Crash recovery passed: forced exit, duplicate launch, restart and manual helper.'
} finally {
    foreach ($proc in @($app,$duplicate)) {
        if ($null -ne $proc) {
            if (-not $proc.HasExited) { $proc.Kill(); $proc.WaitForExit(5000) | Out-Null }
            $proc.Dispose()
        }
    }
    Start-Process -FilePath (Join-Path $InstallDir 'Restore-Taskbar.exe') -Wait
    if ($wasPresent) { [IO.File]::WriteAllBytes($settings, [byte[]]$original) }
    elseif (Test-Path -LiteralPath $settings) { Remove-Item -LiteralPath $settings -Force }
    $report | ConvertTo-Json | Set-Content -LiteralPath $ReportPath -Encoding UTF8
}
