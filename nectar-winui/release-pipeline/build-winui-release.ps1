param(
    [Parameter(Mandatory = $true)]
    [string]$Version,
    [ValidateSet("stable", "prerelease", "dev-unsigned")]
    [string]$Channel = "prerelease",
    [Parameter(Mandatory = $true)]
    [string]$BuildDir,
    [Parameter(Mandatory = $true)]
    [string]$OutDir,
    [switch]$AllowUnsignedDev,
    [string]$CommitSha = ""
)

$ErrorActionPreference = "Stop"

if ($Version -notmatch '^\d+\.\d+\.\d+(-[0-9A-Za-z.-]+)?$') {
    throw "Invalid semantic version '$Version'. Expected X.Y.Z or X.Y.Z-prerelease."
}

if ($Channel -eq "stable" -and $Version.Contains("-")) {
    throw "Stable channel cannot use a prerelease version '$Version'."
}

if ($Channel -eq "stable" -and $AllowUnsignedDev) {
    throw "Stable production releases MUST be Authenticode-signed. -AllowUnsignedDev is forbidden on stable."
}

if (-not (Test-Path $BuildDir)) {
    throw "WinUI build directory not found: $BuildDir"
}

$exeInBuild = Join-Path $BuildDir "Nectar.exe"
if (-not (Test-Path $exeInBuild)) {
    throw "Required WinUI entry binary missing from BuildDir: $exeInBuild"
}

New-Item -ItemType Directory -Force -Path $OutDir | Out-Null
$stageDir = Join-Path $OutDir "stage-winui-x64"
if (Test-Path $stageDir) { Remove-Item -Recurse -Force $stageDir }
New-Item -ItemType Directory -Force -Path $stageDir | Out-Null

Copy-Item -Path (Join-Path $BuildDir "*") -Destination $stageDir -Recurse -Force

# Authenticode signing is MANDATORY for production releases (stable/prerelease without -AllowUnsignedDev)
$requireSignature = ($Channel -ne "dev-unsigned") -and (-not $AllowUnsignedDev)
$signed = $false
$publisherSubject = ""

if ($env:WINUI_SIGN_CERT_BASE64 -and $env:WINUI_SIGN_CERT_PASSWORD) {
    $certPath = Join-Path $env:TEMP ("nectar-winui-sign-" + [Guid]::NewGuid().ToString("N") + ".pfx")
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

        & $signtool.FullName verify /pa /v $exePath | Out-Null
        if ($LASTEXITCODE -ne 0) { throw "Authenticode signature verification failed with exit code $LASTEXITCODE" }

        $sigInfo = Get-AuthenticodeSignature -FilePath $exePath
        if ($sigInfo.Status -ne "Valid") {
            throw "Authenticode signature status is '$($sigInfo.Status)', expected 'Valid'."
        }
        $publisherSubject = $sigInfo.SignerCertificate.Subject
        $signed = $true
    }
    finally {
        if (Test-Path $certPath) { Remove-Item -Force $certPath }
    }
}
elseif ($requireSignature) {
    Remove-Item -Recurse -Force $stageDir
    throw "Authenticode signing certificate secrets (WINUI_SIGN_CERT_BASE64 / WINUI_SIGN_CERT_PASSWORD) are required for '$Channel' releases. Use -Channel dev-unsigned -AllowUnsignedDev only for non-release development artifacts."
}

$suffix = if ($signed) { "portable" } else { "portable-unsigned-dev" }
$zipName = "Nectar-$Version-winui3-x64-$suffix.zip"
$zipPath = Join-Path $OutDir $zipName
if (Test-Path $zipPath) { Remove-Item -Force $zipPath }
Compress-Archive -Path (Join-Path $stageDir "*") -DestinationPath $zipPath -CompressionLevel Optimal

$sha256 = [System.Security.Cryptography.SHA256]::Create()
$zipStream = [System.IO.File]::OpenRead($zipPath)
try {
    $zipHash = ([BitConverter]::ToString($sha256.ComputeHash($zipStream))).Replace("-", "").ToLowerInvariant()
}
finally {
    $zipStream.Dispose()
    $sha256.Dispose()
}
$zipSize = (Get-Item $zipPath).Length

# Emit strict SHA256SUMS.txt
$sumsPath = Join-Path $OutDir "SHA256SUMS.txt"
"$zipHash  $zipName" | Set-Content -Path $sumsPath -Encoding UTF8

# Emit multi-asset nectar-winui-manifest.json matching ReliabilityHelpers.TryValidateWinUiManifest
# Schema contract: Shell, Arch, Version, Assets[].AssetName, Assets[].Sha256, Assets[].Kind
$manifest = [ordered]@{
    Shell            = "winui3"
    Arch             = "x64"
    Version          = $Version
    Channel          = $Channel
    Signed           = $signed
    PublisherSubject = $publisherSubject
    CommitSha        = $CommitSha
    PublishedAtUtc   = (Get-Date).ToUniversalTime().ToString("o")
    Assets           = @(
        [ordered]@{
            AssetName = $zipName
            Sha256    = $zipHash
            Kind      = "portable-zip"
            Arch      = "x64"
            Size      = $zipSize
        }
    )
}

$manifestPath = Join-Path $OutDir "nectar-winui-manifest.json"
$manifest | ConvertTo-Json -Depth 6 | Set-Content -Path $manifestPath -Encoding UTF8

Remove-Item -Recurse -Force $stageDir
Write-Host "Packaged $zipName ($zipSize bytes, sha256=$zipHash, signed=$signed, channel=$Channel)"
Write-Host "Generated $manifestPath and $sumsPath"
