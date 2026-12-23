use std::os::windows::process::CommandExt;
use std::path::{Path, PathBuf};

const CREATE_NO_WINDOW: u32 = 0x0800_0000;
const CREATE_BREAKAWAY_FROM_JOB: u32 = 0x0100_0000;

fn nectar_running() -> bool {
    std::process::Command::new("tasklist")
        .args(["/FI", "IMAGENAME eq nectar.exe"])
        .creation_flags(CREATE_NO_WINDOW)
        .output()
        .is_ok_and(|o| String::from_utf8_lossy(&o.stdout).contains("nectar.exe"))
}

fn stop_running_nectar() {
    let _ = std::process::Command::new("taskkill")
        .args(["/IM", "nectar.exe"])
        .creation_flags(CREATE_NO_WINDOW)
        .output();

    for _ in 0..12 {
        if !nectar_running() {
            return;
        }
        std::thread::sleep(std::time::Duration::from_millis(250));
    }

    let _ = std::process::Command::new("taskkill")
        .args(["/F", "/T", "/IM", "nectar.exe"])
        .creation_flags(CREATE_NO_WINDOW)
        .output();
    for _ in 0..12 {
        if !nectar_running() {
            return;
        }
        std::thread::sleep(std::time::Duration::from_millis(250));
    }
}

fn run_once_key(all_users: bool) -> &'static str {
    if all_users {
        r"HKLM:\Software\Microsoft\Windows\CurrentVersion\RunOnce"
    } else {
        r"HKCU:\Software\Microsoft\Windows\CurrentVersion\RunOnce"
    }
}

// Explicit fallback list for legacy installations that predate .nectar-manifest.txt
// (includes Nectar core binaries and NekoDrop companion binaries).
#[cfg(test)]
const LEGACY_APP_FILES: &[&str] = &[
    "nectar.exe",
    "uninstall.exe",
    ".install-scope",
    ".nectar-manifest.txt",
    "nekodrop.exe",
    "nekodrop-cli.exe",
    "NekoDrop.exe",
    "nectar-drop.exe",
];

// Manifest-driven cleanup: NEVER recursively deletes an install directory based on folder name.
// Removes only files listed in .nectar-manifest.txt (or explicit legacy Nectar/NekoDrop files),
// removes empty manifest subdirectories deepest-first, and removes the install directory itself
// ONLY if it is completely empty afterward (and not a root/profile/Desktop/Downloads folder).
const SAFE_MANIFEST_CLEANUP_SCRIPT: &str = "\
Wait-Process -Id ([int]$env:NECTAR_PID) -ErrorAction SilentlyContinue; \
$dir = $env:NECTAR_INSTALL_DIR; \
$dirFull = [IO.Path]::GetFullPath($dir).TrimEnd('\\'); \
$prefix = $dirFull + '\\'; \
$manifestPath = [IO.Path]::Combine($dirFull, '.nectar-manifest.txt'); \
$fallbackRel = @('nectar.exe', 'uninstall.exe', '.install-scope', '.nectar-manifest.txt', 'nekodrop.exe', 'nekodrop-cli.exe', 'NekoDrop.exe', 'nectar-drop.exe'); \
$relEntries = @(); \
if (Test-Path -LiteralPath $manifestPath) { \
  $relEntries = @(Get-Content -LiteralPath $manifestPath -ErrorAction SilentlyContinue | ForEach-Object { $_.Trim() } | Where-Object { $_ -and -not $_.Contains('..') -and -not [IO.Path]::IsPathRooted($_) }); \
}; \
if (-not $relEntries.Count) { $relEntries = $fallbackRel } else { \
  foreach ($f in $fallbackRel) { if ($relEntries -notcontains $f) { $relEntries += $f } } \
}; \
$targetFiles = @(); \
$targetDirs = @(); \
foreach ($rel in $relEntries) { \
  try { \
    $full = [IO.Path]::GetFullPath([IO.Path]::Combine($dirFull, $rel)); \
    if (-not $full.StartsWith($prefix, [StringComparison]::OrdinalIgnoreCase)) { continue }; \
    if (Test-Path -LiteralPath $full -PathType Container) { $targetDirs += $full } \
    elseif (Test-Path -LiteralPath $full -PathType Leaf) { \
      $targetFiles += $full; \
      $p = [IO.Path]::GetDirectoryName($full); \
      while ($p -and $p.StartsWith($prefix, [StringComparison]::OrdinalIgnoreCase) -and -not $p.Equals($dirFull, [StringComparison]::OrdinalIgnoreCase)) { \
        if ($targetDirs -notcontains $p) { $targetDirs += $p }; \
        $p = [IO.Path]::GetDirectoryName($p) \
      } \
    } \
  } catch {} \
}; \
$left = { @($targetFiles | Where-Object { Test-Path -LiteralPath $_ -PathType Leaf }) }; \
for ($i = 0; $i -lt 40 -and (& $left).Count; $i++) { \
  & $left | ForEach-Object { Remove-Item -LiteralPath $_ -Force -ErrorAction SilentlyContinue -ErrorVariable +failed }; \
  if ((& $left).Count) { Start-Sleep -Milliseconds 500 } \
}; \
$remaining = & $left; \
if ($remaining.Count) { \
  Add-Content -LiteralPath ([IO.Path]::Combine($env:TEMP, 'nectar-uninstall.log')) ('Could not remove Nectar files from ' + $env:NECTAR_INSTALL_DIR + ': ' + ($failed | Out-String)); \
  $scheduled = $false; \
  try { \
    Add-Type -TypeDefinition 'using System; using System.Runtime.InteropServices; public static class NectarNative { [DllImport(\"kernel32.dll\", CharSet = CharSet.Unicode, SetLastError = true)] private static extern bool MoveFileExW(string lpExistingFileName, IntPtr lpNewFileName, uint dwFlags); public static bool DeleteOnReboot(string path) { return MoveFileExW(path, IntPtr.Zero, 4); } }' -ErrorAction Stop; \
    $scheduled = $true; \
    foreach ($f in $remaining) { if ($f -and -not [NectarNative]::DeleteOnReboot($f)) { $scheduled = $false } } \
  } catch { $scheduled = $false }; \
  if (-not $scheduled) { \
    $b64 = [Convert]::ToBase64String([Text.Encoding]::UTF8.GetBytes(($remaining -join \"`n\"))); \
    $inner = '[Text.Encoding]::UTF8.GetString([Convert]::FromBase64String(''' + $b64 + ''')).Split(\"`n\") | Where-Object { $_ } | ForEach-Object { Remove-Item -LiteralPath $_ -Force -ErrorAction SilentlyContinue }'; \
    $enc = [Convert]::ToBase64String([Text.Encoding]::Unicode.GetBytes($inner)); \
    New-ItemProperty -Path $env:NECTAR_RUN_ONCE -Name 'NectarCleanup' -Value ('powershell.exe -NoProfile -WindowStyle Hidden -EncodedCommand ' + $enc) -Force -ErrorAction SilentlyContinue | Out-Null \
  } \
}; \
foreach ($sub in ($targetDirs | Sort-Object Length -Descending)) { \
  if ((Test-Path -LiteralPath $sub -PathType Container) -and ((Get-ChildItem -LiteralPath $sub -Force -ErrorAction SilentlyContinue | Measure-Object).Count -eq 0)) { \
    Remove-Item -LiteralPath $sub -Force -ErrorAction SilentlyContinue \
  } \
}; \
$protected = @(); \
if ($env:USERPROFILE) { \
  $up = [IO.Path]::GetFullPath($env:USERPROFILE).TrimEnd('\\'); \
  $protected = @($up, [IO.Path]::Combine($up, 'Desktop'), [IO.Path]::Combine($up, 'Downloads')) \
}; \
$isRoot = ([IO.Path]::GetPathRoot($dirFull).TrimEnd('\\').Equals($dirFull, [StringComparison]::OrdinalIgnoreCase)); \
if (-not $isRoot -and ($protected -notcontains $dirFull) -and (Test-Path -LiteralPath $dirFull -PathType Container) -and ((Get-ChildItem -LiteralPath $dirFull -Force -ErrorAction SilentlyContinue | Measure-Object).Count -eq 0)) { \
  Remove-Item -LiteralPath $dirFull -Force -ErrorAction SilentlyContinue \
}";

fn cleanup_script() -> &'static str {
    SAFE_MANIFEST_CLEANUP_SCRIPT
}

fn build_cleanup_command(install_dir: &Path, all_users: bool, flags: u32) -> std::process::Command {
    let mut cmd = std::process::Command::new("powershell");
    cmd.args(["-NoProfile", "-WindowStyle", "Hidden", "-Command", cleanup_script()])
        .env("NECTAR_INSTALL_DIR", install_dir)
        .env("NECTAR_RUN_ONCE", run_once_key(all_users))
        .env("NECTAR_PID", std::process::id().to_string())
        .current_dir(std::env::temp_dir())
        .creation_flags(flags);
    cmd
}

fn remove_logon_task() {
    let _ = std::process::Command::new("schtasks")
        .args(["/delete", "/tn", "Nectar", "/f"])
        .creation_flags(CREATE_NO_WINDOW)
        .output();
}

pub fn uninstall(install_dir: &Path, all_users: bool, shortcuts: &[PathBuf]) -> Result<(), String> {
    stop_running_nectar();
    remove_logon_task();

    let exe = crate::payload::app_exe_path(install_dir);
    if exe.is_file() {
        crate::commands::run_agent_hooks(&exe, "remove-hooks");
    }

    for s in shortcuts {
        let _ = std::fs::remove_file(s);
    }

    let _ = crate::registry::remove_uninstall_entry(all_users);

    let spawn = |flags: u32| build_cleanup_command(install_dir, all_users, flags).spawn();
    spawn(CREATE_NO_WINDOW | CREATE_BREAKAWAY_FROM_JOB)
        .or_else(|_| spawn(CREATE_NO_WINDOW))
        .map_err(|e| e.to_string())?;

    Ok(())
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::ffi::OsStr;

    #[test]
    fn cleanup_uses_manifest_and_never_recursively_deletes_install_dir() {
        let script = cleanup_script();
        assert!(script.contains(".nectar-manifest.txt"));
        for file in LEGACY_APP_FILES {
            assert!(script.contains(&format!("'{file}'")));
        }
        assert!(script.contains("$env:NECTAR_INSTALL_DIR"));
        assert!(!script.contains("-Recurse"));
        assert!(!script.contains("rd /s"));
        assert!(!script.contains("cmd /c"));
        assert!(script.contains("Measure-Object).Count -eq 0"));
    }

    #[test]
    fn cleanup_commands_never_interpolate_install_dir_metacharacters() {
        let paths_with_punctuation = [
            Path::new(r"C:\Apps\Nectar (portable) & tools"),
            Path::new(r"D:\Apps\Nectar %USER% 'build' `notes` $folder"),
        ];

        for path in paths_with_punctuation {
            for all_users in [false, true] {
                let cmd = build_cleanup_command(path, all_users, CREATE_NO_WINDOW);
                let args: Vec<String> = cmd
                    .get_args()
                    .map(|a| a.to_string_lossy().into_owned())
                    .collect();
                let script = args.last().expect("powershell -Command script");

                assert_eq!(script, cleanup_script());
                assert!(!script.contains(&path.to_string_lossy().into_owned()));
                assert!(!script.contains("cmd /c"));
                assert!(script.contains("$env:NECTAR_INSTALL_DIR"));
                assert!(script.contains("$env:NECTAR_RUN_ONCE"));
                assert!(script.contains("$env:NECTAR_PID"));
                assert!(script.contains("MoveFileExW"));

                let envs: Vec<(&OsStr, Option<&OsStr>)> = cmd.get_envs().collect();
                assert!(envs.contains(&(OsStr::new("NECTAR_INSTALL_DIR"), Some(path.as_os_str()))));
                assert!(envs.contains(&(
                    OsStr::new("NECTAR_RUN_ONCE"),
                    Some(OsStr::new(run_once_key(all_users))),
                )));
                assert!(envs.iter().any(|(k, v)| *k == OsStr::new("NECTAR_PID") && v.is_some()));
            }
        }
    }
}
