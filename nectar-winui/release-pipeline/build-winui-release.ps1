param(
    [Parameter(Mandatory = $true)]
    [string]$Version,
    [ValidateSet("stable", "prerelease")]
    [string]$Channel = "prerelease",
    [Parameter(Mandatory = $true)]
    [string]$BuildDir,
    [Parameter(Mandatory = $true)]
    [string]$OutDir
)

$ErrorActionPreference = "Stop"

if (-not (Test-Path $BuildDir)) {
    throw "WinUI build directory not found: $BuildDir"
}

New-Item -ItemType Directory -Force -Path $OutDir | Out-Null
$stageDir = Join-Path $OutDir "stage-winui-x64"
if (Test-Path $stageDir) { Remove-Item -Recurse -Force $stageDir }
New-Item -ItemType Directory -Force -Path $stageDir | Out-Null

Copy-Item -Path (Join-Path $BuildDir "*") -Destination $stageDir -Recurse -Force

# Optional Authenticode signing when repository secrets are configured (never uses fake certs)
$signed = $false
if ($env:WINUI_SIGN_CERT_BASE64 -and $env:WINUI_SIGN_CERT_PASSWORD) {
    $certPath = Join-Path $env:TEMP "nectar-winui-sign.pfx"
    [IO.File]::WriteAllBytes($certPath, [Convert]::FromBase64String($env:WINUI_SIGN_CERT_BASE64))
    try {
        $signtool = Get-Command signtool.exe -ErrorAction SilentlyContinue
        if (-not $signtool) {
            $signtool = Get-ChildItem "C:\Program Files (x86)\Windows Kits\10\bin\*\x64\signtool.exe" -ErrorAction SilentlyContinue | Sort-Object FullName -Descending | Select-Object -First 1
        }
        if (-not $signtool) { throw "signtool.exe not found on runner." }
        $tsUrl = if ($env:WINUI_TIMESTAMP_URL) { $env:WINUI_TIMESTAMP_URL } else { "http://timestamp.digicert.com" }
        $exePath = Join-Path $stageDir "Nectar.exe"
        & $signtool.FullName sign /fd SHA256 /f $certPath /p $env:WINUI_SIGN_CERT_PASSWORD /tr $tsUrl /td SHA256 $exePath
        if ($LASTEXITCODE -ne 0) { throw "Authenticode signing failed with exit code $LASTEXITCODE" }
        $signed = $true
    }
    finally {
        if (Test-Path $certPath) { Remove-Item -Force $certPath }
    }
}

$zipName = "Nectar-$Version-winui3-x64-portable.zip"
$zipPath = Join-Path $OutDir $zipName
if (Test-Path $zipPath) { Remove-Item -Force $zipPath }
Compress-Archive -Path (Join-Path $stageDir "*") -DestinationPath $zipPath -CompressionLevel Optimal

$zipHash = (Get-FileHash -Path $zipPath -Algorithm SHA256).Hash.ToLowerInvariant()
$zipSize = (Get-Item $zipPath).Length

# Emit strict SHA256SUMS.txt
$sumsPath = Join-Path $OutDir "SHA256SUMS.txt"
"$zipHash  $zipName" | Set-Content -Path $sumsPath -Encoding UTF8

# Emit multi-asset nectar-winui-manifest.json matching ReliabilityHelpers.TryParseWinUiManifest
$manifest = [ordered]@{
    shell          = "winui3"
    arch           = "x64"
    version        = $Version
    channel        = $Channel
    signed         = $signed
    publishedAtUtc = (Get-Date).ToUniversalTime().ToString("o")
    assets         = @(
        [ordered]@{
            name   = $zipName
            kind   = "portable-zip"
            arch   = "x64"
            sha256 = $zipHash
            size   = $zipSize
        }
    )
}

$manifestPath = Join-Path $OutDir "nectar-winui-manifest.json"
$manifest | ConvertTo-Json -Depth 6 | Set-Content -Path $manifestPath -Encoding UTF8

Remove-Item -Recurse -Force $stageDir
Write-Host "Packaged $zipName ($zipSize bytes, sha256=$zipHash, signed=$signed)"
Write-Host "Generated $manifestPath and $sumsPath"
