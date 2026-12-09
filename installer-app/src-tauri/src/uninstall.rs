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

// Files Nectar itself puts in the install folder (the payload is just nectar.exe)
#[cfg(test)]
const APP_FILES: &[&str] = &["nectar.exe", "uninstall.exe", ".install-scope"];

// True when the folder belongs to Nectar alone and can be removed as a whole.
// The installer extracts straight into the picked folder, so it may be shared (e.g. D:\Apps).
fn is_dedicated_install_dir(dir: &Path) -> bool {
    let Some(name) = dir.file_name().map(|n| n.to_string_lossy().to_lowercase()) else {
        return false;
    };

    if !name.contains("nectar") {
        return false;
    }

    if dir.parent().is_none() {
        return false;
    }

    if let Ok(userprofile) = std::env::var("USERPROFILE") {
        let user_path = Path::new(&userprofile);
        if dir == user_path || dir == user_path.join("Desktop") || dir == user_path.join("Downloads") {
            return false;
        }
    }

    true
}

const REMOVE_DIR_SCRIPT: &str = "\
Wait-Process -Id ([int]$env:NECTAR_PID) -ErrorAction SilentlyContinue; \
$dir = $env:NECTAR_INSTALL_DIR; \
for ($i = 0; $i -lt 40 -and (Test-Path -LiteralPath $dir); $i++) { \
  Remove-Item -LiteralPath $dir -Recurse -Force -ErrorAction SilentlyContinue -ErrorVariable failed; \
  if (Test-Path -LiteralPath $dir) { Start-Sleep -Milliseconds 500 } \
}; \
if (Test-Path -LiteralPath $dir) { \
  Add-Content -LiteralPath ([IO.Path]::Combine($env:TEMP, 'nectar-uninstall.log')) ('Could not remove ' + $env:NECTAR_INSTALL_DIR + ': ' + ($failed | Out-String)); \
  $scheduled = $false; \
  try { \
    Add-Type -TypeDefinition 'using System; using System.Runtime.InteropServices; public static class NectarNative { [DllImport(\"kernel32.dll\", CharSet = CharSet.Unicode, SetLastError = true)] private static extern bool MoveFileExW(string lpExistingFileName, IntPtr lpNewFileName, uint dwFlags); public static bool DeleteOnReboot(string path) { return MoveFileExW(path, IntPtr.Zero, 4); } }' -ErrorAction Stop; \
    $targets = @(); \
    $targets += @(Get-ChildItem -LiteralPath $dir -Recurse -Force -File -ErrorAction SilentlyContinue | ForEach-Object { $_.FullName }); \
    $targets += @(Get-ChildItem -LiteralPath $dir -Recurse -Force -Directory -ErrorAction SilentlyContinue | Sort-Object { $_.FullName.Length } -Descending | ForEach-Object { $_.FullName }); \
    $targets += $dir; \
    $scheduled = $true; \
    foreach ($t in $targets) { if ($t -and -not [NectarNative]::DeleteOnReboot($t)) { $scheduled = $false } } \
  } catch { $scheduled = $false }; \
  if (-not $scheduled) { \
    $b64 = [Convert]::ToBase64String([Text.Encoding]::UTF8.GetBytes($dir)); \
    $inner = '$p = [Text.Encoding]::UTF8.GetString([Convert]::FromBase64String(''' + $b64 + ''')); Remove-Item -LiteralPath $p -Recurse -Force -ErrorAction SilentlyContinue'; \
    $enc = [Convert]::ToBase64String([Text.Encoding]::Unicode.GetBytes($inner)); \
    New-ItemProperty -Path $env:NECTAR_RUN_ONCE -Name 'NectarCleanup' -Value ('powershell.exe -NoProfile -WindowStyle Hidden -EncodedCommand ' + $enc) -Force -ErrorAction SilentlyContinue | Out-Null \
  } \
}";

const REMOVE_APP_FILES_SCRIPT: &str = "\
Wait-Process -Id ([int]$env:NECTAR_PID) -ErrorAction SilentlyContinue; \
$dir = $env:NECTAR_INSTALL_DIR; \
$files = @('nectar.exe', 'uninstall.exe', '.install-scope') | ForEach-Object { [IO.Path]::Combine($dir, $_) }; \
$left = { @($files | Where-Object { Test-Path -LiteralPath $_ }) }; \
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
    $b64 = [Convert]::ToBase64String([Text.Encoding]::UTF8.GetBytes($dir)); \
    $inner = '$d = [Text.Encoding]::UTF8.GetString([Convert]::FromBase64String(''' + $b64 + ''')); @(''nectar.exe'', ''uninstall.exe'', ''.install-scope'') | ForEach-Object { Remove-Item -LiteralPath ([IO.Path]::Combine($d, $_)) -Force -ErrorAction SilentlyContinue }'; \
    $enc = [Convert]::ToBase64String([Text.Encoding]::Unicode.GetBytes($inner)); \
    New-ItemProperty -Path $env:NECTAR_RUN_ONCE -Name 'NectarCleanup' -Value ('powershell.exe -NoProfile -WindowStyle Hidden -EncodedCommand ' + $enc) -Force -ErrorAction SilentlyContinue | Out-Null \
  } \
}";

fn cleanup_script(dedicated: bool) -> &'static str {
    if dedicated {
        REMOVE_DIR_SCRIPT
    } else {
        // Shared folder: remove only Nectar's own files, never the folder
        REMOVE_APP_FILES_SCRIPT
    }
}

fn build_cleanup_command(install_dir: &Path, all_users: bool, dedicated: bool, flags: u32) -> std::process::Command {
    let mut cmd = std::process::Command::new("powershell");
    cmd.args(["-NoProfile", "-WindowStyle", "Hidden", "-Command", cleanup_script(dedicated)])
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

    let dedicated = is_dedicated_install_dir(install_dir);
    let spawn = |flags: u32| build_cleanup_command(install_dir, all_users, dedicated, flags).spawn();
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
    fn dedicated_dir_needs_nectar_in_its_name() {
        assert!(is_dedicated_install_dir(Path::new(r"C:\Users\u\AppData\Local\Programs\Nectar")));
        assert!(is_dedicated_install_dir(Path::new(r"D:\Apps\nectar-beta")));
        assert!(!is_dedicated_install_dir(Path::new(r"D:\Apps")));
    }

    #[test]
    fn shared_folder_cleanup_only_targets_app_files() {
        let script = cleanup_script(false);
        for file in APP_FILES {
            assert!(script.contains(&format!("'{file}'")));
        }
        assert!(script.contains("$env:NECTAR_INSTALL_DIR"));
        assert!(!script.contains("-Recurse"));
        assert!(!script.contains("rd /s"));
        assert!(!script.contains("cmd /c"));
    }

    #[test]
    fn cleanup_commands_never_interpolate_install_dir_metacharacters() {
        let hostile_paths = [
            Path::new(r#"C:\Users\u\Nectar $(calc.exe) `whoami` 'quote' "dq""#),
            Path::new(r#"D:\Apps\$(Start-Process calc)`n'test'"#),
        ];

        for path in hostile_paths {
            for all_users in [false, true] {
                for dedicated in [true, false] {
                    let cmd = build_cleanup_command(path, all_users, dedicated, CREATE_NO_WINDOW);
                    let args: Vec<String> = cmd
                        .get_args()
                        .map(|a| a.to_string_lossy().into_owned())
                        .collect();
                    let script = args.last().expect("powershell -Command script");

                    assert_eq!(script, cleanup_script(dedicated));
                    assert!(!script.contains(&path.to_string_lossy().into_owned()));
                    assert!(!script.contains("calc.exe"));
                    assert!(!script.contains("Start-Process"));
                    assert!(!script.contains("whoami"));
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
}
