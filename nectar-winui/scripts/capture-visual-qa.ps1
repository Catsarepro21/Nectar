param(
    [string]$OutDir = "",
    [int]$DelaySeconds = 2
)

$ErrorActionPreference = "Stop"

Add-Type -AssemblyName System.Windows.Forms
Add-Type -AssemblyName System.Drawing

if ([string]::IsNullOrWhiteSpace($OutDir)) {
    $OutDir = Join-Path (Join-Path $env:LOCALAPPDATA "Nectar") ("visual-qa-" + (Get-Date -Format "yyyyMMdd-HHmmss"))
}
New-Item -ItemType Directory -Force -Path $OutDir | Out-Null

function Capture-PrimaryScreen {
    param([string]$Name)
    $bounds = [System.Windows.Forms.Screen]::PrimaryScreen.Bounds
    $bmp = New-Object System.Drawing.Bitmap($bounds.Width, $bounds.Height)
    $gfx = [System.Drawing.Graphics]::FromImage($bmp)
    try {
        $gfx.CopyFromScreen($bounds.Location, [System.Drawing.Point]::Empty, $bounds.Size)
        $path = Join-Path $OutDir "$Name.png"
        $bmp.Save($path, [System.Drawing.Imaging.ImageFormat]::Png)
        Write-Host "Captured $path ($($bounds.Width)x$($bounds.Height))"
    }
    finally {
        $gfx.Dispose()
        $bmp.Dispose()
    }
}

$procs = Get-Process -Name "Nectar" -ErrorAction SilentlyContinue
if (-not $procs) {
    Write-Warning "Nectar.exe is not running. Launch Nectar first so live shell surfaces are visible."
}

Write-Host "Standalone Visual QA Harness -> $OutDir"
Capture-PrimaryScreen -Name "01-desktop-idle"
Start-Sleep -Seconds $DelaySeconds

$manifest = [ordered]@{
    CapturedAtUtc = (Get-Date).ToUniversalTime().ToString("o")
    ScreenWidth   = [System.Windows.Forms.Screen]::PrimaryScreen.Bounds.Width
    ScreenHeight  = [System.Windows.Forms.Screen]::PrimaryScreen.Bounds.Height
    NectarRunning = ($null -ne $procs)
    OutDir        = $OutDir
}
$manifest | ConvertTo-Json -Depth 4 | Set-Content -Path (Join-Path $OutDir "visual-qa-manifest.json") -Encoding UTF8
Write-Host "Visual QA capture complete: $OutDir"
