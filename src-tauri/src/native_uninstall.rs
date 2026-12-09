
use std::os::windows::ffi::OsStrExt;
use std::os::windows::process::CommandExt;
use std::path::{Path, PathBuf};
use windows::Win32::Foundation::{CloseHandle, HANDLE};
use windows::Win32::Security::{GetTokenInformation, TokenElevation, TOKEN_ELEVATION, TOKEN_QUERY};
use windows::Win32::System::Registry::{
    RegDeleteKeyValueW, RegDeleteTreeW, HKEY_CURRENT_USER, HKEY_LOCAL_MACHINE,
};
use windows::Win32::System::Threading::{GetCurrentProcess, OpenProcessToken};
use windows::Win32::UI::Shell::ShellExecuteW;
use windows::Win32::UI::WindowsAndMessaging::{
    MessageBoxW, IDYES, MB_ICONINFORMATION, MB_ICONQUESTION, MB_OK, MB_TOPMOST, MB_YESNO, SW_SHOWNORMAL,
};
use windows::core::PCWSTR;

use crate::uninstall_registry::{
    desktop_dir, legacy_start_menu_dir, start_menu_programs_dir, wide, UNINSTALL_SUBKEY,
};

const CREATE_NO_WINDOW: u32 = 0x0800_0000;
const TITLE: &str = "Nectar";

pub fn requested() -> bool {
    let by_arg = std::env::args().skip(1).any(|a| a == "--uninstall");
    let by_name = std::env::current_exe()
        .ok()
        .and_then(|p| p.file_name().map(|n| n.to_string_lossy().to_lowercase()))
        .is_some_and(|n| n == "uninstall.exe");
    by_arg || by_name
}

fn message(text: &str, flags: windows::Win32::UI::WindowsAndMessaging::MESSAGEBOX_STYLE) -> windows::Win32::UI::WindowsAndMessaging::MESSAGEBOX_RESULT {
    let text_w = wide(text);
    let title_w = wide(TITLE);
    unsafe { MessageBoxW(None, PCWSTR(text_w.as_ptr()), PCWSTR(title_w.as_ptr()), flags | MB_TOPMOST) }
}

pub fn is_elevated() -> bool {
    unsafe {
        let mut token = HANDLE::default();
        if OpenProcessToken(GetCurrentProcess(), TOKEN_QUERY, &mut token).is_err() {
            return false;
        }
        let mut elevation = TOKEN_ELEVATION::default();
        let mut size = 0u32;
        let ok = GetTokenInformation(
            token,
            TokenElevation,
            Some(&mut elevation as *mut _ as *mut _),
            std::mem::size_of::<TOKEN_ELEVATION>() as u32,
            &mut size,
        )
        .is_ok();
        let _ = CloseHandle(token);
        ok && elevation.TokenIsElevated != 0
    }
}

fn relaunch_elevated(exe: &Path) -> bool {
    let exe_w: Vec<u16> = exe.as_os_str().encode_wide().chain(std::iter::once(0)).collect();
    let verb_w = wide("runas");
    let args_w = wide("--uninstall");
    let result = unsafe {
        ShellExecuteW(None, PCWSTR(verb_w.as_ptr()), PCWSTR(exe_w.as_ptr()), PCWSTR(args_w.as_ptr()), None, SW_SHOWNORMAL)
    };
    (result.0 as isize) > 32
}

fn run_hidden(program: &str, args: &[&str]) -> Option<String> {
    std::process::Command::new(program)
        .args(args)
        .creation_flags(CREATE_NO_WINDOW)
        .output()
        .ok()
        .map(|o| String::from_utf8_lossy(&o.stdout).to_string())
}

fn remove_logon_task() {
    let _ = run_hidden("schtasks", &["/delete", "/tn", "Nectar", "/f"]);
}

fn stop_running_nectar() {
    let not_self = format!("PID ne {}", std::process::id());
    let filters = ["/FI", "IMAGENAME eq nectar.exe", "/FI", not_self.as_str()];

    let still_running = || {
        run_hidden("tasklist", &filters).is_some_and(|out| out.to_lowercase().contains("nectar.exe"))
    };

    let _ = run_hidden("taskkill", &filters);
    for _ in 0..16 {
        if !still_running() { return; }
        std::thread::sleep(std::time::Duration::from_millis(250));
    }

    let mut forced = vec!["/F"];
    forced.extend_from_slice(&filters);
    let _ = run_hidden("taskkill", &forced);
    for _ in 0..8 {
        if !still_running() { return; }
        std::thread::sleep(std::time::Duration::from_millis(250));
    }
}

fn restore_taskbar_if_left_hidden() {
    let Ok(appdata) = std::env::var("APPDATA") else { return };
    let flag: PathBuf = Path::new(&appdata).join("com.kua8.nectar").join("taskbar_hidden.flag");
    if flag.exists() {
        crate::utils::set_taskbar_visibility(true, true);
        let _ = std::fs::remove_file(&flag);
    }
}

fn remove_shortcuts(all_users: bool) {
    let mut lnks = Vec::new();
    if let Some(d) = start_menu_programs_dir(all_users) { lnks.push(d.join("Nectar.lnk")); }
    if let Some(d) = legacy_start_menu_dir(all_users) { lnks.push(d.join("Nectar.lnk")); }
    if let Some(d) = desktop_dir(all_users) { lnks.push(d.join("Nectar.lnk")); }
    for lnk in lnks {
        let _ = std::fs::remove_file(lnk);
    }
}

fn remove_registry(all_users: bool) {
    unsafe {
        let root = if all_users { HKEY_LOCAL_MACHINE } else { HKEY_CURRENT_USER };
        let subkey_w = wide(UNINSTALL_SUBKEY);
        let _ = RegDeleteTreeW(root, PCWSTR(subkey_w.as_ptr()));
        let install_key = wide(r"Software\kua8\nectar");
        let _ = RegDeleteTreeW(root, PCWSTR(install_key.as_ptr()));

        let run_key = wide(r"Software\Microsoft\Windows\CurrentVersion\Run");
        let approved_key = wide(r"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run");
        let value = wide("nectar");
        let _ = RegDeleteKeyValueW(HKEY_CURRENT_USER, PCWSTR(run_key.as_ptr()), PCWSTR(value.as_ptr()));
        let _ = RegDeleteKeyValueW(HKEY_CURRENT_USER, PCWSTR(approved_key.as_ptr()), PCWSTR(value.as_ptr()));
    }
}

// Files Nectar itself puts in the install folder (the payload is just nectar.exe)
const APP_FILES: &[&str] = &["nectar.exe", "uninstall.exe", ".install-scope"];

// True when the folder belongs to Nectar alone and can be removed as a whole
fn is_dedicated_install_dir(dir: &Path) -> bool {
    let Some(name) = dir.file_name().map(|n| n.to_string_lossy().to_lowercase()) else {
        return false;
    };

    // Folder name must identify a Nectar install
    if !name.contains("nectar") {
        return false;
    }

    // Never a drive root
    if dir.parent().is_none() {
        return false;
    }

    // Never the user profile, Desktop or Downloads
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
        // Shared folder (e.g. D:\Apps): remove only Nectar's own files, never the folder
        REMOVE_APP_FILES_SCRIPT
    }
}

fn build_cleanup_command(install_dir: &Path, run_once: &str, dedicated: bool, flags: u32) -> std::process::Command {
    let mut cmd = std::process::Command::new("powershell");
    cmd.args(["-NoProfile", "-WindowStyle", "Hidden", "-Command", cleanup_script(dedicated)])
        .env("NECTAR_INSTALL_DIR", install_dir)
        .env("NECTAR_RUN_ONCE", run_once)
        .env("NECTAR_PID", std::process::id().to_string())
        .current_dir(std::env::temp_dir())
        .creation_flags(flags);
    cmd
}

pub fn run() {
    let Ok(exe) = std::env::current_exe() else { return };
    let Some(install_dir) = exe.parent().map(Path::to_path_buf) else { return };

    let all_users = crate::uninstall_registry::install_scope(&install_dir).unwrap_or(false);

    if all_users && !is_elevated() {
        if !relaunch_elevated(&exe) {
            message("Nectar was installed for all users, so uninstalling it needs administrator permission.", MB_OK | MB_ICONINFORMATION);
        }
        return;
    }

    if message(
        "Uninstall Nectar?\n\nThis removes the app and its shortcuts. Your settings are kept in case you reinstall.",
        MB_YESNO | MB_ICONQUESTION,
    ) != IDYES
    {
        return;
    }

    stop_running_nectar();
    restore_taskbar_if_left_hidden();
    remove_logon_task();
    remove_shortcuts(all_users);
    remove_registry(all_users);

    let dedicated = is_dedicated_install_dir(&install_dir);
    let run_once = if all_users {
        r"HKLM:\Software\Microsoft\Windows\CurrentVersion\RunOnce"
    } else {
        r"HKCU:\Software\Microsoft\Windows\CurrentVersion\RunOnce"
    };
    let spawn = |flags: u32| build_cleanup_command(&install_dir, run_once, dedicated, flags).spawn();
    let spawned = spawn(CREATE_NO_WINDOW | 0x0100_0000).or_else(|_| spawn(CREATE_NO_WINDOW));

    if spawned.is_err() {
        let text = if dedicated {
            format!("Nectar was unregistered, but its folder couldn't be removed automatically. You can delete it yourself:\n\n{}", install_dir.display())
        } else {
            format!("Nectar was unregistered, but its files couldn't be removed automatically. You can delete {} yourself from:\n\n{}", APP_FILES.join(", "), install_dir.display())
        };
        message(&text, MB_OK | MB_ICONINFORMATION);
        return;
    }
    message("Nectar has been uninstalled.", MB_OK | MB_ICONINFORMATION);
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
    fn drive_root_is_never_dedicated() {
        assert!(!is_dedicated_install_dir(Path::new(r"D:\")));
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
        let run_once = r"HKCU:\Software\Microsoft\Windows\CurrentVersion\RunOnce";

        for path in hostile_paths {
            for dedicated in [true, false] {
                let cmd = build_cleanup_command(path, run_once, dedicated, CREATE_NO_WINDOW);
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
                assert!(envs.contains(&(OsStr::new("NECTAR_RUN_ONCE"), Some(OsStr::new(run_once)))));
                assert!(envs.iter().any(|(k, v)| *k == OsStr::new("NECTAR_PID") && v.is_some()));
            }
        }
    }
}
