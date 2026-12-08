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
$register = '        try { Shell.Register(Settings.StartWithWindows); } catch (Exception) { }'
$update = '        updates.Start();'
if (!$s.Contains($register) -or !$s.Contains($update)) { throw 'Expected startup anchors changed' }
$s = $s.Replace($register, '        if (!_startArgs.Contains("--nectar-bridge")) { try { Shell.Register(Settings.StartWithWindows); } catch (Exception) { } }')
$s = $s.Replace($update, '        if (!_startArgs.Contains("--nectar-bridge")) updates.Start();')
[IO.File]::WriteAllText($appPath, $s, [Text.UTF8Encoding]::new($false))
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'App.NectarBridge.cs') -Destination (Join-Path $client 'App.NectarBridge.cs')
Write-Host 'Applied opt-in user-session bridge. No driver, service or network changes performed.'
