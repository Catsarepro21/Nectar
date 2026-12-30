param([Parameter(Mandatory)][string]$Package, [Parameter(Mandatory)][string]$Sha256, [Parameter(Mandatory)][string]$ReportPath)
$ErrorActionPreference = 'Stop'
if ($env:GITHUB_ACTIONS -ne 'true' -or $env:RUNNER_ENVIRONMENT -ne 'github-hosted') { throw 'Hosted runner only.' }
$root = Join-Path $env:RUNNER_TEMP ('Nectar lifecycle ' + [guid]::NewGuid().ToString('N'))
$script = Join-Path $PSScriptRoot 'install-portable.ps1'
$report = [ordered]@{ CleanInstall = $false; BadHashRejected = $false; Upgrade = $false; ModifiedPayloadProtected = $false; Uninstall = $false; UserFilePreserved = $false }
try {
    & $script -Action Install -InstallDir $root -Package $Package -Sha256 $Sha256
    $exe = Join-Path $root 'app/Nectar.exe'
    $digest = (Get-FileHash -LiteralPath $exe).Hash
    $doc = Join-Path $root 'my-notes.txt'
    'user notes' | Set-Content -LiteralPath $doc
    $report.CleanInstall = $true
    $rejected = $false
    try { & $script -Action Upgrade -InstallDir $root -Package $Package -Sha256 ('0' * 64) } catch { $rejected = $_.Exception.Message -match 'checksum mismatch' }
    if (-not $rejected -or (Get-FileHash -LiteralPath $exe).Hash -ne $digest) { throw 'Bad package damaged installation' }
    $report.BadHashRejected = $true
    # Reinstall the real package through the transactional upgrade mechanism.
    & $script -Action Upgrade -InstallDir $root -Package $Package -Sha256 $Sha256
    if ((Get-FileHash -LiteralPath $exe).Hash -ne $digest) { throw 'Upgrade changed executable unexpectedly' }
    $report.Upgrade = $true
    $extra = Join-Path $root 'app/user-extra.txt'
    'preserve me' | Set-Content -LiteralPath $extra
    $rejected = $false
    try { & $script -Action Uninstall -InstallDir $root } catch { $rejected = $_.Exception.Message -match 'added or missing entries' }
    if (-not $rejected -or -not (Test-Path -LiteralPath $extra)) { throw 'Changed app folder was not protected' }
    $report.ModifiedPayloadProtected = $true
    Remove-Item -LiteralPath $extra
    & $script -Action Uninstall -InstallDir $root
    if ((Test-Path -LiteralPath (Join-Path $root 'app')) -or (Test-Path -LiteralPath (Join-Path $root '.nectar-portable.json'))) { throw 'Uninstall left managed payload' }
    $report.Uninstall = $true
    if ((Get-Content -LiteralPath $doc -Raw).Trim() -ne 'user notes') { throw 'User document changed' }
    $report.UserFilePreserved = $true
    Write-Host 'Lifecycle passed: clean install, bad checksum rejection, transactional reinstall, changed-folder protection, uninstall and user file preservation.'
} finally {
    $report | ConvertTo-Json | Set-Content -LiteralPath $ReportPath -Encoding UTF8
    if (Test-Path -LiteralPath $root) { Remove-Item -LiteralPath $root -Recurse -Force }
}
