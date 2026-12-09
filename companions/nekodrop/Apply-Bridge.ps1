[CmdletBinding()]
param([Parameter(Mandatory)][string]$Checkout)
$ErrorActionPreference = 'Stop'
$pin = 'd37d6bf3bba450afc4d8e314bdbd2ed65b9605ee'
$root = (Resolve-Path -LiteralPath $Checkout).Path
$head = (git -C $root rev-parse HEAD).Trim()
if ($LASTEXITCODE -ne 0 -or $head -ne $pin) { throw 'Unexpected NekoDrop revision' }
if (git -C $root status --porcelain) { throw 'Use a clean separate NekoDrop checkout' }
$client = Join-Path $root 'app/client'
$appPath = Join-Path $client 'App.cs'
$s = [IO.File]::ReadAllText($appPath)
$startup = '        HandleArgs(_startArgs, fromStart: true);'
$quit = '        _quitting = true;'
if (($s.Split([string[]]@($startup),[StringSplitOptions]::None).Length -ne 2) -or ($s.Split([string[]]@($quit),[StringSplitOptions]::None).Length -ne 2)) { throw 'Startup/shutdown anchors changed' }
$s = $s.Replace($startup, "$startup`n        StartNectarBridge();")
$s = $s.Replace($quit, "$quit`n        await StopNectarBridgeAsync();")
# Managed mode never forwards arguments to a running official client, registers shell
# associations, installs global shortcuts, or starts an independent updater.
$managedPatches = @(
    @('        if (!first && !args.Contains("--snapshot")', ('        if (!first && args.Contains("--nectar-managed-parent")) return 2;' + "`n" + '        if (!first && !args.Contains("--snapshot")')),
    @('        try { Shell.Register(Settings.StartWithWindows); } catch (Exception) { }', '        if (!NectarManaged) { try { Shell.Register(Settings.StartWithWindows); } catch (Exception) { } }'),
    @('        CreateTray();', '        if (!NectarManaged) CreateTray();'),
    @('        ApplyHotkey();', '        if (!NectarManaged) ApplyHotkey();'),
    @('        ApplyDragFloat();', '        if (!NectarManaged) ApplyDragFloat();'),
    @('        updates.Start();', '        if (!NectarManaged) updates.Start();')
)
foreach ($patch in $managedPatches) {
    if (-not $s.Contains($patch[0])) { throw "Managed mode anchor changed: $($patch[0])" }
    $s = $s.Replace($patch[0], $patch[1])
}
[IO.File]::WriteAllText($appPath, $s, [Text.UTF8Encoding]::new($false))
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'App.NectarBridge.cs') -Destination (Join-Path $client 'App.NectarBridge.cs')
Write-Host 'Applied opt-in user-session bridge. No driver, service or network changes performed.'
