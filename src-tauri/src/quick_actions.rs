//! Documented native Control Center Quick Actions:
//! - FanControl profile switching via documented CLI (`FanControl.exe -c <profile.json>`),
//!   strictly preserving FanControl's own safety curves and cooling protections.
//! - Windows Power Plan listing and switching via documented `powercfg /list` and
//!   `powercfg /setactive <GUID>`.

use serde::Serialize;
use std::path::{Path, PathBuf};

#[derive(Debug, Clone, Serialize, PartialEq, Eq)]
pub struct PowerPlan {
    pub guid: String,
    pub name: String,
    pub active: bool,
}

/// Validates that a FanControl profile name is a plain `.json` filename without traversal.
pub fn is_safe_profile_filename(name: &str) -> bool {
    let trimmed = name.trim();
    if trimmed.is_empty() || trimmed.len() > 128 {
        return false;
    }
    if !trimmed.to_ascii_lowercase().ends_with(".json") {
        return false;
    }
    if trimmed.contains('/')
        || trimmed.contains('\\')
        || trimmed.contains("..")
        || trimmed.contains('\0')
    {
        return false;
    }
    !trimmed.chars().any(|c| c.is_control())
}

/// Validates a canonical Windows Power Plan GUID (`8-4-4-4-12` hex digits).
pub fn is_valid_guid(guid: &str) -> bool {
    let parts: Vec<&str> = guid.trim().split('-').collect();
    if parts.len() != 5 {
        return false;
    }
    let expected = [8, 4, 4, 4, 12];
    parts
        .iter()
        .zip(expected.iter())
        .all(|(p, &len)| p.len() == len && p.chars().all(|c| c.is_ascii_hexdigit()))
}

/// Parses `powercfg /list` output into structured power plan entries.
pub fn parse_powercfg_list(stdout: &str) -> Vec<PowerPlan> {
    let mut plans = Vec::new();
    for line in stdout.lines() {
        let trimmed = line.trim();
        let Some(colon_idx) = trimmed.find(':') else {
            continue;
        };
        let after_colon = trimmed[colon_idx + 1..].trim();
        let Some(space_idx) = after_colon.find(' ') else {
            continue;
        };
        let guid = after_colon[..space_idx].trim();
        if !is_valid_guid(guid) {
            continue;
        }
        let rest = after_colon[space_idx..].trim();
        let active = rest.ends_with('*');
        let name = rest
            .trim_end_matches('*')
            .trim()
            .trim_start_matches('(')
            .trim_end_matches(')')
            .trim()
            .to_string();
        if !name.is_empty() {
            plans.push(PowerPlan {
                guid: guid.to_string(),
                name,
                active,
            });
        }
    }
    plans
}

fn validate_fancontrol_exe(exe_path: &str) -> Result<PathBuf, String> {
    let trimmed = exe_path.trim();
    if trimmed.is_empty() {
        return Err("FanControl executable path is not configured".to_string());
    }
    let path = PathBuf::from(trimmed);
    let file_name = path.file_name().and_then(|n| n.to_str()).unwrap_or("");
    if !file_name.eq_ignore_ascii_case("FanControl.exe") {
        return Err("Executable must be FanControl.exe".to_string());
    }
    if !path.is_file() {
        return Err("FanControl.exe not found at configured path".to_string());
    }
    Ok(path)
}

fn fancontrol_configs_dir(exe: &Path) -> Result<PathBuf, String> {
    let parent = exe
        .parent()
        .ok_or_else(|| "Invalid FanControl directory".to_string())?;
    let dir = parent.join("Configurations");
    if !dir.is_dir() {
        return Err("FanControl Configurations folder not found".to_string());
    }
    Ok(dir)
}

#[tauri::command]
pub fn list_fancontrol_profiles(exe_path: String) -> Result<Vec<String>, String> {
    let exe = validate_fancontrol_exe(&exe_path)?;
    let configs = fancontrol_configs_dir(&exe)?;
    let mut profiles = Vec::new();
    let entries = std::fs::read_dir(&configs)
        .map_err(|_| "Could not read FanControl Configurations".to_string())?;
    for entry in entries.flatten() {
        let p = entry.path();
        if !p.is_file() {
            continue;
        }
        if let Some(name) = p.file_name().and_then(|n| n.to_str()) {
            if is_safe_profile_filename(name) {
                profiles.push(name.to_string());
            }
        }
    }
    profiles.sort();
    Ok(profiles)
}

#[tauri::command]
pub fn switch_fancontrol_profile(exe_path: String, profile_name: String) -> Result<(), String> {
    let exe = validate_fancontrol_exe(&exe_path)?;
    if !is_safe_profile_filename(&profile_name) {
        return Err("Invalid FanControl profile filename".to_string());
    }
    let configs = fancontrol_configs_dir(&exe)?;
    let target = configs.join(profile_name.trim());
    if !target.is_file() {
        return Err("Selected FanControl profile does not exist".to_string());
    }

    #[cfg(windows)]
    {
        use std::os::windows::process::CommandExt;
        const CREATE_NO_WINDOW: u32 = 0x08000000;
        std::process::Command::new(&exe)
            .args(["-c", profile_name.trim()])
            .creation_flags(CREATE_NO_WINDOW)
            .spawn()
            .map_err(|_| "Failed to invoke FanControl CLI".to_string())?;
        Ok(())
    }

    #[cfg(not(windows))]
    {
        let _ = target;
        Err("FanControl CLI is only available on Windows".to_string())
    }
}

#[tauri::command]
pub fn list_power_plans() -> Result<Vec<PowerPlan>, String> {
    #[cfg(windows)]
    {
        use std::os::windows::process::CommandExt;
        const CREATE_NO_WINDOW: u32 = 0x08000000;
        let out = std::process::Command::new("powercfg")
            .arg("/list")
            .creation_flags(CREATE_NO_WINDOW)
            .output()
            .map_err(|_| "Could not run powercfg /list".to_string())?;
        if !out.status.success() {
            return Err("powercfg /list failed".to_string());
        }
        let text = String::from_utf8_lossy(&out.stdout);
        Ok(parse_powercfg_list(&text))
    }

    #[cfg(not(windows))]
    {
        Ok(Vec::new())
    }
}

#[tauri::command]
pub fn set_power_plan(guid: String) -> Result<(), String> {
    let trimmed = guid.trim();
    if !is_valid_guid(trimmed) {
        return Err("Invalid power plan GUID".to_string());
    }

    #[cfg(windows)]
    {
        use std::os::windows::process::CommandExt;
        const CREATE_NO_WINDOW: u32 = 0x08000000;
        let status = std::process::Command::new("powercfg")
            .args(["/setactive", trimmed])
            .creation_flags(CREATE_NO_WINDOW)
            .status()
            .map_err(|_| "Could not run powercfg /setactive".to_string())?;
        if !status.success() {
            return Err("Failed to switch Windows power plan".to_string());
        }
        Ok(())
    }

    #[cfg(not(windows))]
    {
        let _ = trimmed;
        Err("Windows power plans are only available on Windows".to_string())
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn validates_fancontrol_profile_filenames() {
        assert!(is_safe_profile_filename("Gaming.json"));
        assert!(is_safe_profile_filename("Quiet Curve.json"));
        assert!(!is_safe_profile_filename("../evil.json"));
        assert!(!is_safe_profile_filename("sub\\profile.json"));
        assert!(!is_safe_profile_filename("script.exe"));
    }

    #[test]
    fn validates_power_plan_guids() {
        assert!(is_valid_guid("381b4222-f694-41f0-9685-ff5bb260df2e"));
        assert!(!is_valid_guid("381b4222-f694-41f0-9685-ff5bb260df2z"));
        assert!(!is_valid_guid("balanced"));
    }

    #[test]
    fn parses_powercfg_list_output() {
        let sample = "\
Existing Power Schemes (* Active)\n\
-----------------------------------\n\
Power Scheme GUID: 381b4222-f694-41f0-9685-ff5bb260df2e  (Balanced) *\n\
Power Scheme GUID: 8c5e7fda-e8bf-4a96-9a85-a6e23a8c635c  (High performance)\n";
        let plans = parse_powercfg_list(sample);
        assert_eq!(plans.len(), 2);
        assert_eq!(plans[0].name, "Balanced");
        assert!(plans[0].active);
        assert_eq!(plans[1].name, "High performance");
        assert!(!plans[1].active);
    }
}
