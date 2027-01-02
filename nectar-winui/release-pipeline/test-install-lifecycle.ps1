param([Parameter(Mandatory)][string]$Package, [Parameter(Mandatory)][string]$Sha256, [Parameter(Mandatory)][string]$ReportPath, [string]$PreviousPackage, [string]$PreviousSha256)
$ErrorActionPreference = 'Stop'
if ($env:GITHUB_ACTIONS -ne 'true' -or $env:RUNNER_ENVIRONMENT -ne 'github-hosted') { throw 'Hosted runner only.' }
$root = Join-Path $env:RUNNER_TEMP ('Nectar lifecycle ' + [guid]::NewGuid().ToString('N'))
$script = Join-Path $PSScriptRoot 'install-portable.ps1'
$report = [ordered]@{ CleanInstall = $false; BadHashRejected = $false; Upgrade = $false; DistinctVersionUpgrade = $null; PreviousVersion = $null; InstalledVersion = $null; ModifiedPayloadProtected = $false; Uninstall = $false; UserFilePreserved = $false }
try {
    if ($PreviousPackage -and -not $PreviousSha256) { throw 'Previous checksum required.' }
    $initialPackage = if ($PreviousPackage) { $PreviousPackage } else { $Package }
    $initialHash = if ($PreviousPackage) { $PreviousSha256 } else { $Sha256 }
    & $script -Action Install -InstallDir $root -Package $initialPackage -Sha256 $initialHash
    $exe = Join-Path $root 'app/Nectar.dll'
    $report.PreviousVersion = [Diagnostics.FileVersionInfo]::GetVersionInfo($exe).ProductVersion
    $digest = (Get-FileHash -LiteralPath $exe).Hash
    $doc = Join-Path $root 'my-notes.txt'
    'user notes' | Set-Content -LiteralPath $doc
    $report.CleanInstall = $true
    $rejected = $false
    try { & $script -Action Upgrade -InstallDir $root -Package $Package -Sha256 ('0' * 64) } catch { $rejected = $_.Exception.Message -match 'checksum mismatch' }
    if (-not $rejected -or (Get-FileHash -LiteralPath $exe).Hash -ne $digest) { throw 'Bad package damaged installation' }
    $report.BadHashRejected = $true
    # Verify the installed payload against the new archive, not the apphost stub.
    & $script -Action Upgrade -InstallDir $root -Package $Package -Sha256 $Sha256
    $archive = [IO.Compression.ZipFile]::OpenRead((Resolve-Path $Package).Path)
    try {
        $stream = $archive.GetEntry('Nectar.dll').Open()
        try { $expected = (Get-FileHash -InputStream $stream).Hash } finally { $stream.Dispose() }
    } finally { $archive.Dispose() }
    $actual = (Get-FileHash -LiteralPath $exe).Hash
    $report.InstalledVersion = [Diagnostics.FileVersionInfo]::GetVersionInfo($exe).ProductVersion
    if ($actual -ne $expected) { throw 'Installed DLL differs from candidate package.' }
    if ($PreviousPackage) {
        $report.DistinctVersionUpgrade = $false
        if ($actual -eq $digest -or $report.PreviousVersion -eq $report.InstalledVersion) { throw 'Expected a distinct version upgrade.' }
        $report.DistinctVersionUpgrade = $true
        Write-Host "Verified distinct upgrade $($report.PreviousVersion) -> $($report.InstalledVersion)"
    } elseif ($actual -ne $digest) { throw 'Reinstall changed DLL unexpectedly' }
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
    Write-Host 'Lifecycle passed: clean install, bad checksum rejection, transactional upgrade, changed-folder protection, uninstall and user file preservation.'
} finally {
    $report | ConvertTo-Json | Set-Content -LiteralPath $ReportPath -Encoding UTF8
    if (Test-Path -LiteralPath $root) { Remove-Item -LiteralPath $root -Recurse -Force }
}
