# Test a private, unsigned candidate on an isolated Windows runner. Never touch a user's install.
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$BuildDir,
    [Parameter(Mandatory)][string]$OutDir,
    [ValidateRange(30,7200)][int]$IdleSeconds = 90
)
$ErrorActionPreference = 'Stop'
if ($env:GITHUB_ACTIONS -ne 'true' -or $env:RUNNER_ENVIRONMENT -ne 'github-hosted') {
    throw 'Run this on a GitHub-hosted Windows runner.'
}
$version = ([xml](Get-Content "$PSScriptRoot/../Nectar.WinUI.csproj" -Raw)).Project.PropertyGroup.Version |
    Where-Object { $_ } | Select-Object -First 1
$commit = git rev-parse HEAD
if ($LASTEXITCODE -ne 0) { throw 'Cannot identify the packaged revision.' }
& "$PSScriptRoot/build-winui-release.ps1" -Version $version -Channel dev-unsigned -AllowUnsignedDev -CommitSha $commit -BuildDir $BuildDir -OutDir $OutDir
$manifest = Get-Content (Join-Path $OutDir 'nectar-winui-manifest.json') -Raw | ConvertFrom-Json
$asset = $manifest.Assets[0]
$zip = Join-Path $OutDir $asset.AssetName
if ($manifest.Signed -or $manifest.Channel -ne 'dev-unsigned' -or (Get-FileHash -LiteralPath $zip).Hash -ne $asset.Sha256) {
    throw 'Unexpected package metadata or checksum.'
}
$install = Join-Path $env:RUNNER_TEMP ("Nectar portable " + [guid]::NewGuid().ToString('N'))
$process = $null
try {
    Expand-Archive -LiteralPath $zip -DestinationPath $install
    foreach ($file in Get-ChildItem -LiteralPath $BuildDir -File -Recurse -Force) {
        $relative = [IO.Path]::GetRelativePath((Resolve-Path $BuildDir).Path, $file.FullName)
        if ((Get-FileHash -LiteralPath (Join-Path $install $relative)).Hash -ne (Get-FileHash -LiteralPath $file.FullName).Hash) {
            throw "Extracted file differs from the build: $relative"
        }
    }
    # This second launch must be idle, with no automated screen captures.
    $start = [Diagnostics.ProcessStartInfo]::new((Join-Path $install 'Nectar.exe'))
    $start.WorkingDirectory = $install
    $start.UseShellExecute = $false
    $start.Environment.Remove('GITHUB_ACTIONS') | Out-Null
    $start.Environment.Remove('NECTAR_VISUAL_SMOKE') | Out-Null
    $process = [Diagnostics.Process]::Start($start)
    $report = Join-Path $OutDir 'hosted-idle.json'
    $interval = if ($IdleSeconds -ge 1800) { 30 } else { 5 }
    $sampleProfile = if ($IdleSeconds -eq 7200) { '2h' } elseif ($IdleSeconds -eq 1800) { '30m' } else { 'quick' }
    & (Join-Path $install 'scripts/measure-nectar-perf.ps1') -ProcessId $process.Id -Profile $sampleProfile -DurationSeconds $IdleSeconds -SampleIntervalSeconds $interval -WarmupSeconds 10 -OutJsonPath $report
    $perf = Get-Content -LiteralPath $report -Raw | ConvertFrom-Json
    if (-not $perf.ValidRun -or $process.HasExited) { throw 'Packaged app did not survive the idle check.' }
    Write-Host "Verified extracted payload and startup of $($asset.AssetName)"
    $process.Kill()
    $process.WaitForExit(5000) | Out-Null
    $process.Dispose()
    $process = $null
    & "$PSScriptRoot/test-crash-recovery.ps1" -InstallDir $install -ReportPath (Join-Path $OutDir 'crash-recovery.json')
    & "$PSScriptRoot/test-install-lifecycle.ps1" -Package $zip -Sha256 $asset.Sha256 -ReportPath (Join-Path $OutDir 'install-lifecycle.json')
    Copy-Item -LiteralPath "$PSScriptRoot/install-portable.ps1" -Destination $OutDir
} finally {
    if ($process) {
        if (-not $process.HasExited) { $process.Kill(); $process.WaitForExit(5000) | Out-Null }
        $process.Dispose()
    }
    if (Test-Path -LiteralPath $install) { Remove-Item -LiteralPath $install -Recurse -Force }
}
