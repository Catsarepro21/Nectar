# Manual development install for the WinUI ZIP. No administrator rights, registry writes,
# startup hooks, silent downloads or production signing bypass.
[CmdletBinding()]
param(
    [Parameter(Mandatory)][ValidateSet('Install','Upgrade','Uninstall')][string]$Action,
    [Parameter(Mandatory)][string]$InstallDir,
    [string]$Package,
    [string]$Sha256
)
$ErrorActionPreference = 'Stop'
if ([Environment]::OSVersion.Platform -ne [PlatformID]::Win32NT) { throw 'Windows is required.' }
Add-Type -AssemblyName System.IO.Compression.FileSystem
Add-Type -AssemblyName System.IO.Compression
$root = [IO.Path]::GetFullPath($InstallDir).TrimEnd('\')
if ($root -eq [IO.Path]::GetPathRoot($root).TrimEnd('\')) { throw 'Choose a dedicated installation folder.' }

function Assert-NoLinks([string]$path) {
    for ($cur = $path; $cur; $cur = [IO.Path]::GetDirectoryName($cur)) {
        if (Test-Path -LiteralPath $cur) {
            if ((Get-Item -LiteralPath $cur -Force).Attributes -band [IO.FileAttributes]::ReparsePoint) {
                throw "Reparse point is not supported: $cur"
            }
        }
    }
}
function Get-Inventory([string]$dir) {
    Assert-NoLinks $dir
    $inventory = @{}
    $pending = [Collections.Generic.Queue[string]]::new()
    $pending.Enqueue($dir)
    while ($pending.Count) {
        $folder = $pending.Dequeue()
        foreach ($entry in Get-ChildItem -LiteralPath $folder -Force) {
            if ($entry.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw "Unexpected link: $($entry.FullName)" }
            $relative = $entry.FullName.Substring($dir.Length + 1)
            if ($entry.PSIsContainer) { $inventory[$relative] = 'directory'; $pending.Enqueue($entry.FullName) }
            else { $inventory[$relative] = (Get-FileHash -LiteralPath $entry.FullName -Algorithm SHA256).Hash }
        }
    }
    return $inventory
}
function Assert-Inventory([string]$dir, $expected) {
    $actual = Get-Inventory $dir
    $props = @($expected.PSObject.Properties)
    if ($actual.Count -ne $props.Count) { throw 'Managed folder contains added or missing entries. Preserve your files and try again.' }
    foreach ($prop in $props) {
        if (-not $actual.ContainsKey($prop.Name) -or $actual[$prop.Name] -ne $prop.Value) {
            throw "Managed entry changed: $($prop.Name). Preserve your files and try again."
        }
    }
}
function Assert-Compatible([string]$dir) {
    foreach ($file in 'Nectar.exe','Nectar.dll','Nectar.runtimeconfig.json','Restore-Taskbar.exe','Microsoft.ui.xaml.dll') {
        if (-not (Test-Path -LiteralPath (Join-Path $dir $file) -PathType Leaf)) { throw "Missing WinUI payload: $file" }
    }
}
function Expand-Checked([string]$archive, [string]$dest, [string]$checksum) {
    if ($checksum -notmatch '^[0-9A-Fa-f]{64}$') { throw 'A full SHA-256 checksum is required.' }
    $zipPath = (Resolve-Path -LiteralPath $archive).Path
    # Verify and extract using the same open handle to prevent substitution after verification.
    $stream = [IO.File]::Open($zipPath, [IO.FileMode]::Open, [IO.FileAccess]::Read, [IO.FileShare]::Read)
    try {
        if ((Get-FileHash -InputStream $stream -Algorithm SHA256).Hash -ne $checksum) { throw 'Archive checksum mismatch.' }
        $stream.Position = 0
        $zip = [IO.Compression.ZipArchive]::new($stream, [IO.Compression.ZipArchiveMode]::Read, $true)
        try {
            $seen = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
            if ($zip.Entries.Count -gt 10000) { throw 'Archive has too many entries.' }
            $expanded = 0L
            foreach ($entry in $zip.Entries) {
                $expanded += $entry.Length
                if ($expanded -gt 2GB) { throw 'Archive exceeds the unpacked size limit.' }
                $name = $entry.FullName.Replace('/', '\').TrimEnd('\')
                if (-not $name -or $name.StartsWith('\') -or $name -match '[:*?"<>|]' -or $name.Split('\') -contains '..' -or $name.Split('\') -contains '.') { throw "Unsafe archive entry: $name" }
                foreach ($part in $name.Split('\')) {
                    if (-not $part -or $part.EndsWith('.') -or $part.EndsWith(' ') -or
                        $part -match '^(?i:CON|PRN|AUX|NUL|COM[1-9]|LPT[1-9])(?:\.|$)') { throw "Invalid Windows archive component: $part" }
                }
                if (-not $seen.Add($name)) { throw "Duplicate archive entry: $name" }
                if (($entry.ExternalAttributes -shr 16 -band 0xF000) -eq 0xA000) { throw "Archive link: $name" }
                $target = [IO.Path]::GetFullPath((Join-Path $dest $name))
                if (-not $target.StartsWith($dest + '\', [StringComparison]::OrdinalIgnoreCase)) { throw 'Archive entry escaped destination.' }
                if ($entry.FullName.EndsWith('/') -or $entry.FullName.EndsWith('\')) {
                    [IO.Directory]::CreateDirectory($target) | Out-Null
                } else {
                    [IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($target)) | Out-Null
                    $output = [IO.File]::Open($target, [IO.FileMode]::CreateNew, [IO.FileAccess]::Write, [IO.FileShare]::None)
                    try { $entryStream = $entry.Open(); try { $entryStream.CopyTo($output) } finally { $entryStream.Dispose() } } finally { $output.Dispose() }
                }
            }
        } finally { $zip.Dispose() }
    } finally { $stream.Dispose() }
    Assert-Compatible $dest
}

Assert-NoLinks $root
$app = Join-Path $root 'app'
$marker = Join-Path $root '.nectar-portable.json'
if ($Action -eq 'Install') {
    if ((Test-Path -LiteralPath $app) -or (Test-Path -LiteralPath $marker)) { throw 'An app folder or installer marker already exists. Choose Upgrade or a fresh location.' }
    [IO.Directory]::CreateDirectory($root) | Out-Null
} else {
    Assert-NoLinks $marker
    if (-not (Test-Path -LiteralPath $marker -PathType Leaf) -or -not (Test-Path -LiteralPath $app -PathType Container)) { throw 'No managed WinUI installation at this location.' }
    $state = Get-Content -LiteralPath $marker -Raw | ConvertFrom-Json
    if ($state.Format -ne 'Nectar.WinUI.Portable.1' -or -not $state.Inventory) { throw 'Invalid installer marker.' }
    Assert-Compatible $app
    Assert-Inventory $app $state.Inventory
}
# Never terminate processes by name. Refuse while this installation is active.
foreach ($process in Get-Process -Name Nectar,Restore-Taskbar -ErrorAction SilentlyContinue) {
    try { if ($process.Path -and $process.Path.StartsWith($app + '\', [StringComparison]::OrdinalIgnoreCase)) { throw 'Close Nectar and its recovery helper first.' } }
    finally { $process.Dispose() }
}
if ($Action -eq 'Uninstall') {
    $retired = Join-Path $root ('.retired-' + [guid]::NewGuid().ToString('N'))
    [IO.Directory]::Move($app,$retired)
    try { Remove-Item -LiteralPath $retired -Recurse -Force; Remove-Item -LiteralPath $marker -Force }
    catch { throw "Cleanup incomplete. Review $retired and the installer marker. User files outside app were kept." }
    Write-Host 'Uninstalled managed application. Other files and profile settings were preserved.'
    return
}

$stage = Join-Path $root ('.stage-' + [guid]::NewGuid().ToString('N'))
$backup = Join-Path $root ('.backup-' + [guid]::NewGuid().ToString('N'))
$tempMarker = $marker + '.' + [guid]::NewGuid().ToString('N') + '.tmp'
$hadOld = $false
$newPlaced = $false
$committed = $false
try {
    [IO.Directory]::CreateDirectory($stage) | Out-Null
    Expand-Checked $Package $stage $Sha256
    $inv = Get-Inventory $stage
    @{ Format = 'Nectar.WinUI.Portable.1'; PackageSha256 = $Sha256.ToUpperInvariant(); Inventory = $inv } |
        ConvertTo-Json -Depth 5 | Set-Content -LiteralPath $tempMarker -Encoding UTF8
    if ($Action -eq 'Upgrade') { [IO.Directory]::Move($app,$backup); $hadOld = $true }
    [IO.Directory]::Move($stage,$app)
    $newPlaced = $true
    if ($hadOld) { [IO.File]::Replace($tempMarker,$marker,[System.Management.Automation.Language.NullString]::Value) }
    else { [IO.File]::Move($tempMarker,$marker) }
    $committed = $true
} finally {
    if (-not $committed) {
        if ($newPlaced -and (Test-Path -LiteralPath $app)) { [IO.Directory]::Move($app,$stage) }
        if ($hadOld -and (Test-Path -LiteralPath $backup)) { [IO.Directory]::Move($backup,$app) }
    }
    if (Test-Path -LiteralPath $stage) { Remove-Item -LiteralPath $stage -Recurse -Force }
    if (Test-Path -LiteralPath $tempMarker) { Remove-Item -LiteralPath $tempMarker -Force }
}
if ($hadOld -and (Test-Path -LiteralPath $backup)) {
    try { Remove-Item -LiteralPath $backup -Recurse -Force } catch { Write-Warning "Previous payload retained at $backup" }
}
Write-Host "$Action complete. Launch $(Join-Path $app 'Nectar.exe')."
