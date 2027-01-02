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
    [string]$ExpectedPublisher = "Nectar",
    [string]$CommitSha = ""
)

$ErrorActionPreference = "Stop"

if ($Version -notmatch '^\d+\.\d+\.\d+(-[0-9A-Za-z.-]+)?$') {
    throw "Invalid semantic version '$Version'. Expected X.Y.Z or X.Y.Z-prerelease."
}

if ($Channel -eq "stable" -and $Version.Contains("-")) {
    throw "Stable channel cannot use a prerelease version '$Version'."
}

if ($AllowUnsignedDev -and $Channel -ne "dev-unsigned") {
    throw "-AllowUnsignedDev is strictly forbidden on '$Channel'. Unsigned packages are permitted ONLY with -Channel dev-unsigned."
}

if ($Channel -eq "dev-unsigned" -and -not $AllowUnsignedDev) {
    throw "Unsigned test packages require explicit -AllowUnsignedDev."
}

if (-not (Test-Path $BuildDir)) {
    throw "WinUI build directory not found: $BuildDir"
}

$requiredFiles = @(
    "Nectar.exe", "Nectar.dll", "Nectar.deps.json", "Nectar.runtimeconfig.json",
    "Restore-Taskbar.exe", "hostfxr.dll", "coreclr.dll", "Microsoft.ui.xaml.dll", "WebView2Loader.dll",
    "scripts\measure-nectar-perf.ps1",
    "Assets\Map\leaflet.css",
    "Assets\Map\map.html",
    "Assets\Map\leaflet.js"
)
foreach ($rel in $requiredFiles) {
    $full = Join-Path $BuildDir $rel
    if (-not (Test-Path -LiteralPath $full -PathType Leaf)) {
        throw "Required WinUI release file missing from BuildDir: $rel"
    }
}

New-Item -ItemType Directory -Force -Path $OutDir | Out-Null
$stageDir = Join-Path $OutDir "stage-winui-x64"
if (Test-Path $stageDir) { Remove-Item -Recurse -Force $stageDir }
New-Item -ItemType Directory -Force -Path $stageDir | Out-Null

Copy-Item -Path (Join-Path $BuildDir "*") -Destination $stageDir -Recurse -Force

# Strictly separate dev-unsigned (NEVER signs even if secrets exist) from production channels (MUST sign & verify publisher)
$isDevUnsigned = ($Channel -eq "dev-unsigned")
$signed = $false
$publisherSubject = ""

if (-not $isDevUnsigned) {
    if (-not $env:WINUI_SIGN_CERT_BASE64 -or -not $env:WINUI_SIGN_CERT_PASSWORD) {
        Remove-Item -Recurse -Force $stageDir
        throw "Authenticode signing certificate secrets (WINUI_SIGN_CERT_BASE64 / WINUI_SIGN_CERT_PASSWORD) are required for '$Channel' releases."
    }

    $certPath = Join-Path $env:TEMP ("nectar-winui-sign-" + [Guid]::NewGuid().ToString("N") + ".pfx")
    [IO.File]::WriteAllBytes($certPath, [Convert]::FromBase64String($env:WINUI_SIGN_CERT_BASE64))
    try {
        $signtoolCmd = Get-Command signtool.exe -ErrorAction SilentlyContinue
        $signtoolPath = if ($signtoolCmd) { $signtoolCmd.Source } else { $null }
        if (-not $signtoolPath) {
            $kitTool = Get-ChildItem "C:\Program Files (x86)\Windows Kits\10\bin\*\x64\signtool.exe" -ErrorAction SilentlyContinue | Sort-Object FullName -Descending | Select-Object -First 1
            if ($kitTool) { $signtoolPath = $kitTool.FullName }
        }
        if (-not $signtoolPath) { throw "signtool.exe not found on runner." }

        $tsUrl = if ($env:WINUI_TIMESTAMP_URL) { $env:WINUI_TIMESTAMP_URL } else { "http://timestamp.digicert.com" }
        foreach ($binary in @("Restore-Taskbar.exe", "Nectar.exe")) {
            $exePath = Join-Path $stageDir $binary
            & $signtoolPath sign /fd SHA256 /f $certPath /p $env:WINUI_SIGN_CERT_PASSWORD /tr $tsUrl /td SHA256 $exePath
            if ($LASTEXITCODE -ne 0) { throw "Authenticode signing failed with exit code $LASTEXITCODE" }

            & $signtoolPath verify /pa /v $exePath | Out-Null
            if ($LASTEXITCODE -ne 0) { throw "Authenticode signature verification failed with exit code $LASTEXITCODE" }

            $sigInfo = Get-AuthenticodeSignature -FilePath $exePath
            if ($sigInfo.Status -ne "Valid") {
                throw "Authenticode signature status is '$($sigInfo.Status)', expected 'Valid'."
            }
            $publisherSubject = $sigInfo.SignerCertificate.Subject
            $cn = $sigInfo.SignerCertificate.GetNameInfo([System.Security.Cryptography.X509Certificates.X509NameType]::SimpleName, $false)
            $cnFields = [Regex]::Matches($publisherSubject, '(?i)(?:^|,\s*)CN=')
            if ($cnFields.Count -ne 1 -or $cn -ne $ExpectedPublisher -or $cn -notin @("Nectar", "Nectar Desktop", "Catsarepro21")) {
                throw "Signing certificate publisher '$publisherSubject' does not match required updater publisher '$ExpectedPublisher'."
            }
        }
        $signed = $true
    }
    finally {
        if (Test-Path $certPath) { Remove-Item -Force $certPath }
    }
}

$suffix = if ($signed) { "portable" } else { "portable-unsigned-dev" }
$zipName = "Nectar-$Version-winui3-x64-$suffix.zip"
$zipPath = Join-Path $OutDir $zipName
if (Test-Path $zipPath) { Remove-Item -Force $zipPath }
Compress-Archive -Path (Join-Path $stageDir "*") -DestinationPath $zipPath -CompressionLevel Optimal

# Check the same payload contract after compression.
Add-Type -AssemblyName System.IO.Compression.FileSystem
$archive = [System.IO.Compression.ZipFile]::OpenRead($zipPath)
try {
    $entries = $archive.Entries | ForEach-Object { $_.FullName.Replace('\', '/') }
    foreach ($rel in $requiredFiles) {
        if ($entries -notcontains $rel.Replace('\', '/')) { throw "Packaged archive missing $rel" }
    }
}
finally {
    $archive.Dispose()
}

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

$sumsPath = Join-Path $OutDir "SHA256SUMS.txt"
$utf8 = [System.Text.UTF8Encoding]::new($false)
[IO.File]::WriteAllText($sumsPath, "$zipHash  $zipName" + [Environment]::NewLine, $utf8)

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
[IO.File]::WriteAllText($manifestPath, ($manifest | ConvertTo-Json -Depth 6), $utf8)

Remove-Item -Recurse -Force $stageDir
Write-Host "Packaged $zipName ($zipSize bytes, sha256=$zipHash, signed=$signed, channel=$Channel)"
Write-Host "Generated $manifestPath and $sumsPath"
