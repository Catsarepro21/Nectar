use serde::Serialize;
use std::io::{BufRead, BufReader};
use std::path::{Path, PathBuf};
use std::process::{Command, Stdio};
use std::sync::atomic::{AtomicBool, Ordering};
use tauri::Emitter;

#[cfg(target_os = "windows")]
const CREATE_NO_WINDOW: u32 = 0x08000000;

static BUILD_IN_PROGRESS: AtomicBool = AtomicBool::new(false);

struct BuildGuard;

impl Drop for BuildGuard {
    fn drop(&mut self) {
        BUILD_IN_PROGRESS.store(false, Ordering::SeqCst);
    }
}

#[derive(Debug, Clone, Serialize, PartialEq, Eq)]
pub struct ToolchainStatus {
    pub git: bool,
    pub bun: bool,
    pub cargo: bool,
}

#[derive(Debug, Clone, Serialize, PartialEq, Eq)]
pub struct LocalUpdateStatus {
    pub repo_path: String,
    pub current_branch: String,
    pub local_sha: String,
    pub remote_sha: String,
    pub commits_behind: u32,
    pub latest_commit_message: String,
    pub latest_commit_date: String,
    pub is_dirty: bool,
    pub toolchain: ToolchainStatus,
}

#[derive(Debug, Clone, Serialize, PartialEq, Eq)]
pub struct LocalBuildResult {
    pub success: bool,
    pub built_exe_path: String,
    pub relaunching: bool,
    pub old_sha: String,
    pub new_sha: String,
}

fn new_hidden_command(program: &str) -> Command {
    let mut cmd = Command::new(program);
    #[cfg(target_os = "windows")]
    {
        use std::os::windows::process::CommandExt;
        cmd.creation_flags(CREATE_NO_WINDOW);
    }
    cmd
}

fn is_valid_nectar_repo(path: &Path) -> bool {
    path.join(".git").exists() && path.join("src-tauri").join("Cargo.toml").is_file()
}

fn saved_repo_config_path() -> Option<PathBuf> {
    std::env::var_os("LOCALAPPDATA")
        .map(PathBuf::from)
        .map(|base| base.join("Nectar").join("local-repo-path.txt"))
}

fn read_saved_repo_path() -> Option<String> {
    let cfg = saved_repo_config_path()?;
    let raw = std::fs::read_to_string(cfg).ok()?;
    let trimmed = raw.trim();
    if trimmed.is_empty() {
        None
    } else {
        Some(trimmed.to_string())
    }
}

fn persist_repo_path(repo_path: &str) {
    if let Some(cfg) = saved_repo_config_path() {
        if let Some(parent) = cfg.parent() {
            let _ = std::fs::create_dir_all(parent);
        }
        let _ = std::fs::write(cfg, repo_path.trim());
    }
}

fn tool_available(program: &str, version_arg: &str) -> bool {
    new_hidden_command(program)
        .arg(version_arg)
        .stdout(Stdio::null())
        .stderr(Stdio::null())
        .status()
        .map(|s| s.success())
        .unwrap_or(false)
}

fn probe_toolchain() -> ToolchainStatus {
    ToolchainStatus {
        git: tool_available("git", "--version"),
        bun: tool_available("bun", "--version"),
        cargo: tool_available("cargo", "--version"),
    }
}

fn run_git_capture(repo: &Path, args: &[&str]) -> Result<String, String> {
    let out = new_hidden_command("git")
        .args(args)
        .current_dir(repo)
        .output()
        .map_err(|e| format!("Failed to run git {}: {}", args.join(" "), e))?;

    if !out.status.success() {
        let stderr = String::from_utf8_lossy(&out.stderr).trim().to_string();
        let stdout = String::from_utf8_lossy(&out.stdout).trim().to_string();
        let detail = if !stderr.is_empty() { stderr } else { stdout };
        return Err(format!("git {} failed: {}", args.join(" "), detail));
    }

    Ok(String::from_utf8_lossy(&out.stdout).trim().to_string())
}

fn sanitize_branch(branch: Option<String>, repo: &Path) -> Result<String, String> {
    let candidate = match branch {
        Some(b) if !b.trim().is_empty() => b.trim().to_string(),
        _ => {
            let detected = run_git_capture(repo, &["rev-parse", "--abbrev-ref", "HEAD"])
                .unwrap_or_else(|_| "main".to_string());
            if detected.is_empty() || detected == "HEAD" {
                "main".to_string()
            } else {
                detected
            }
        }
    };

    if candidate.starts_with('-')
        || candidate.chars().any(|c| c.is_whitespace() || c.is_control())
    {
        return Err(format!("Invalid git branch name: {}", candidate));
    }

    Ok(candidate)
}

pub(crate) fn parse_commits_behind(raw: &str) -> u32 {
    raw.trim().parse::<u32>().unwrap_or(0)
}

pub(crate) fn parse_git_log_metadata(raw: &str) -> (String, String) {
    let trimmed = raw.trim();
    if trimmed.is_empty() {
        return (String::new(), String::new());
    }
    match trimmed.split_once('\x1f') {
        Some((msg, date)) => (msg.trim().to_string(), date.trim().to_string()),
        None => (trimmed.to_string(), String::new()),
    }
}

pub(crate) fn parse_is_dirty(porcelain_output: &str) -> bool {
    porcelain_output.lines().any(|line| !line.trim().is_empty())
}

pub(crate) fn needs_bun_install_from_diff(changed_files: &[&str]) -> bool {
    changed_files.iter().any(|path| {
        let normalized = path.trim().replace('\\', "/");
        normalized == "package.json"
            || normalized == "bun.lock"
            || normalized == "bun.lockb"
    })
}

fn ps_single_quote(value: &str) -> String {
    value.replace('\'', "''")
}

pub(crate) fn build_swap_script(
    current_pid: u32,
    current_exe: &str,
    built_exe: &str,
    script_path: &str,
) -> String {
    let cur = ps_single_quote(current_exe);
    let built = ps_single_quote(built_exe);
    let script = ps_single_quote(script_path);

    format!(
        r#"$ErrorActionPreference = 'SilentlyContinue'
$targetPid = {pid}
$currentExe = '{cur}'
$builtExe = '{built}'
$scriptPath = '{script}'

for ($i = 0; $i -lt 60; $i++) {{
    if (-not (Get-Process -Id $targetPid -ErrorAction SilentlyContinue)) {{
        break
    }}
    Start-Sleep -Milliseconds 250
}}

$launchExe = $builtExe
if ($currentExe.ToLowerInvariant() -ne $builtExe.ToLowerInvariant()) {{
    for ($attempt = 0; $attempt -lt 8; $attempt++) {{
        try {{
            Copy-Item -LiteralPath $builtExe -Destination $currentExe -Force -ErrorAction Stop
            $launchExe = $currentExe
            break
        }} catch {{
            Start-Sleep -Milliseconds 250
        }}
    }}
}}

if (Test-Path -LiteralPath $launchExe) {{
    Start-Process -FilePath $launchExe
}}

Remove-Item -LiteralPath $scriptPath -Force -ErrorAction SilentlyContinue
"#,
        pid = current_pid,
        cur = cur,
        built = built,
        script = script,
    )
}

fn copy_dir_recursive(src: &Path, dst: &Path) -> std::io::Result<()> {
    std::fs::create_dir_all(dst)?;
    for entry in std::fs::read_dir(src)? {
        let entry = entry?;
        let file_type = entry.file_type()?;
        let target = dst.join(entry.file_name());
        if file_type.is_dir() {
            copy_dir_recursive(&entry.path(), &target)?;
        } else if file_type.is_file() {
            std::fs::copy(entry.path(), target)?;
        }
    }
    Ok(())
}

fn emit_stage(app: &tauri::AppHandle, stage: &str) {
    let _ = app.emit("local-build-stage", stage.to_string());
}

fn emit_log(app: &tauri::AppHandle, line: impl Into<String>) {
    let _ = app.emit("local-build-log", line.into());
}

fn run_streaming_command(
    app: &tauri::AppHandle,
    program: &str,
    args: &[&str],
    cwd: &Path,
) -> Result<(), String> {
    emit_log(app, format!("$ {} {}", program, args.join(" ")));

    let mut child = new_hidden_command(program)
        .args(args)
        .current_dir(cwd)
        .stdout(Stdio::piped())
        .stderr(Stdio::piped())
        .spawn()
        .map_err(|e| format!("Failed to start '{}': {}", program, e))?;

    let stdout_handle = child.stdout.take().map(|stdout| {
        let app_clone = app.clone();
        std::thread::spawn(move || {
            let reader = BufReader::new(stdout);
            for line in reader.lines().map_while(Result::ok) {
                emit_log(&app_clone, line);
            }
        })
    });

    let stderr_handle = child.stderr.take().map(|stderr| {
        let app_clone = app.clone();
        std::thread::spawn(move || {
            let reader = BufReader::new(stderr);
            for line in reader.lines().map_while(Result::ok) {
                emit_log(&app_clone, line);
            }
        })
    });

    let status = child
        .wait()
        .map_err(|e| format!("Failed waiting for '{}': {}", program, e))?;

    if let Some(h) = stdout_handle {
        let _ = h.join();
    }
    if let Some(h) = stderr_handle {
        let _ = h.join();
    }

    if !status.success() {
        return Err(format!(
            "'{} {}' exited with status {}",
            program,
            args.join(" "),
            status.code().map(|c| c.to_string()).unwrap_or_else(|| "unknown".to_string())
        ));
    }

    Ok(())
}

#[tauri::command]
pub fn detect_local_repo_path(saved_path: Option<String>) -> Option<String> {
    if let Some(candidate) = saved_path {
        let trimmed = candidate.trim();
        if !trimmed.is_empty() && is_valid_nectar_repo(Path::new(trimmed)) {
            return Some(trimmed.to_string());
        }
    }

    if let Some(saved) = read_saved_repo_path() {
        if is_valid_nectar_repo(Path::new(&saved)) {
            return Some(saved);
        }
    }

    if let Ok(exe) = std::env::current_exe() {
        let mut cursor = exe.parent();
        for _ in 0..8 {
            if let Some(dir) = cursor {
                if is_valid_nectar_repo(dir) {
                    return Some(dir.to_string_lossy().to_string());
                }
                cursor = dir.parent();
            } else {
                break;
            }
        }
    }

    if let Some(profile) = std::env::var_os("USERPROFILE").map(PathBuf::from) {
        let candidates = [
            profile.join("Nectar"),
            profile.join("Projects").join("Nectar"),
            profile.join("source").join("repos").join("Nectar"),
        ];
        for candidate in candidates {
            if is_valid_nectar_repo(&candidate) {
                return Some(candidate.to_string_lossy().to_string());
            }
        }
    }

    None
}

#[tauri::command]
pub async fn check_local_updates(
    repo_path: String,
    branch: Option<String>,
) -> Result<LocalUpdateStatus, String> {
    tauri::async_runtime::spawn_blocking(move || {
        let trimmed = repo_path.trim().to_string();
        let repo = PathBuf::from(&trimmed);
        if !is_valid_nectar_repo(&repo) {
            return Err(format!(
                "Not a valid Nectar git checkout (missing .git or src-tauri/Cargo.toml): {}",
                trimmed
            ));
        }

        let toolchain = probe_toolchain();
        if !toolchain.git {
            return Err("Git is not installed or not available on PATH.".to_string());
        }

        let target_branch = sanitize_branch(branch, &repo)?;
        run_git_capture(&repo, &["fetch", "origin", &target_branch])?;

        let local_sha = run_git_capture(&repo, &["rev-parse", "--short", "HEAD"])?;
        let remote_ref = format!("origin/{}", target_branch);
        let remote_sha = run_git_capture(&repo, &["rev-parse", "--short", &remote_ref])?;

        let behind_range = format!("HEAD..{}", remote_ref);
        let behind_raw = run_git_capture(&repo, &["rev-list", "--count", &behind_range])?;
        let commits_behind = parse_commits_behind(&behind_raw);

        let log_raw = run_git_capture(&repo, &["log", "-1", "--format=%s%x1f%ci", &remote_ref])
            .unwrap_or_default();
        let (latest_commit_message, latest_commit_date) = parse_git_log_metadata(&log_raw);

        let porcelain = run_git_capture(&repo, &["status", "--porcelain"]).unwrap_or_default();
        let is_dirty = parse_is_dirty(&porcelain);

        persist_repo_path(&trimmed);

        Ok(LocalUpdateStatus {
            repo_path: trimmed,
            current_branch: target_branch,
            local_sha,
            remote_sha,
            commits_behind,
            latest_commit_message,
            latest_commit_date,
            is_dirty,
            toolchain,
        })
    })
    .await
    .map_err(|e| format!("Local update check failed: {}", e))?
}

#[tauri::command]
pub async fn run_local_build(
    app: tauri::AppHandle,
    repo_path: String,
    branch: Option<String>,
    auto_relaunch: bool,
) -> Result<LocalBuildResult, String> {
    if BUILD_IN_PROGRESS
        .compare_exchange(false, true, Ordering::SeqCst, Ordering::SeqCst)
        .is_err()
    {
        return Err("A local build is already in progress.".to_string());
    }

    tauri::async_runtime::spawn_blocking(move || {
        let _guard = BuildGuard;

        let trimmed = repo_path.trim().to_string();
        let repo = PathBuf::from(&trimmed);
        if !is_valid_nectar_repo(&repo) {
            let msg = format!(
                "Not a valid Nectar git checkout (missing .git or src-tauri/Cargo.toml): {}",
                trimmed
            );
            emit_stage(&app, "error");
            emit_log(&app, &msg);
            return Err(msg);
        }

        let toolchain = probe_toolchain();
        let mut missing = Vec::new();
        if !toolchain.git {
            missing.push("git");
        }
        if !toolchain.bun {
            missing.push("bun");
        }
        if !toolchain.cargo {
            missing.push("cargo");
        }
        if !missing.is_empty() {
            let msg = format!(
                "Missing required build toolchain on PATH: {}.",
                missing.join(", ")
            );
            emit_stage(&app, "error");
            emit_log(&app, &msg);
            return Err(msg);
        }

        emit_stage(&app, "fetching");
        let target_branch = match sanitize_branch(branch, &repo) {
            Ok(b) => b,
            Err(e) => {
                emit_stage(&app, "error");
                emit_log(&app, &e);
                return Err(e);
            }
        };

        let porcelain = run_git_capture(&repo, &["status", "--porcelain"]).unwrap_or_default();
        if parse_is_dirty(&porcelain) {
            let msg = "Working tree has uncommitted changes. Commit or stash your local edits before pulling and building.".to_string();
            emit_stage(&app, "error");
            emit_log(&app, &msg);
            return Err(msg);
        }

        let old_sha = run_git_capture(&repo, &["rev-parse", "--short", "HEAD"]).unwrap_or_default();
        let old_full_sha = run_git_capture(&repo, &["rev-parse", "HEAD"]).unwrap_or_default();

        if let Err(e) = run_streaming_command(&app, "git", &["fetch", "origin", &target_branch], &repo) {
            emit_stage(&app, "error");
            emit_log(&app, &e);
            return Err(e);
        }

        let remote_ref = format!("origin/{}", target_branch);
        let behind_range = format!("HEAD..{}", remote_ref);
        let commits_behind = run_git_capture(&repo, &["rev-list", "--count", &behind_range])
            .map(|raw| parse_commits_behind(&raw))
            .unwrap_or(0);

        emit_stage(&app, "pulling");
        if commits_behind > 0 {
            if let Err(e) = run_streaming_command(
                &app,
                "git",
                &["pull", "--ff-only", "origin", &target_branch],
                &repo,
            ) {
                emit_stage(&app, "error");
                emit_log(&app, &e);
                return Err(e);
            }
        } else {
            emit_log(&app, format!("Already up to date with origin/{}.", target_branch));
        }

        let new_sha = run_git_capture(&repo, &["rev-parse", "--short", "HEAD"]).unwrap_or_default();
        let new_full_sha = run_git_capture(&repo, &["rev-parse", "HEAD"]).unwrap_or_default();

        persist_repo_path(&trimmed);

        let diff_raw = if !old_full_sha.is_empty() && old_full_sha != new_full_sha {
            run_git_capture(&repo, &["diff", "--name-only", &old_full_sha, &new_full_sha])
                .unwrap_or_default()
        } else {
            String::new()
        };
        let changed_files: Vec<&str> = diff_raw.lines().collect();
        let should_install =
            !repo.join("node_modules").exists() || needs_bun_install_from_diff(&changed_files);

        if should_install {
            emit_stage(&app, "installing");
            if let Err(e) = run_streaming_command(&app, "bun", &["install", "--frozen-lockfile"], &repo) {
                emit_stage(&app, "error");
                emit_log(&app, &e);
                return Err(e);
            }
        } else {
            emit_log(&app, "Dependencies unchanged — skipping bun install.");
        }

        emit_stage(&app, "building");
        if let Err(e) = run_streaming_command(
            &app,
            "bun",
            &["run", "tauri", "build", "--no-bundle"],
            &repo,
        ) {
            emit_stage(&app, "error");
            emit_log(&app, &e);
            return Err(e);
        }

        let built_exe = repo
            .join("src-tauri")
            .join("target")
            .join("release")
            .join("nectar.exe");
        if !built_exe.is_file() {
            let msg = format!(
                "Build finished but {} was not found.",
                built_exe.to_string_lossy()
            );
            emit_stage(&app, "error");
            emit_log(&app, &msg);
            return Err(msg);
        }

        emit_stage(&app, "swapping");
        if let Ok(current_exe) = std::env::current_exe() {
            if let (Some(cur_dir), Some(built_dir)) = (current_exe.parent(), built_exe.parent()) {
                let cur_companion = cur_dir.join("companion");
                let built_companion = built_dir.join("companion");
                if cur_companion.join("nekodrop.exe").is_file()
                    && !built_companion.join("nekodrop.exe").is_file()
                {
                    match copy_dir_recursive(&cur_companion, &built_companion) {
                        Ok(()) => emit_log(&app, "Preserved companion/nekodrop.exe next to new build."),
                        Err(e) => emit_log(&app, format!("Warning: could not copy companion/: {}", e)),
                    }
                }
            }

            if auto_relaunch {
                let script_path = std::env::temp_dir().join("nectar-local-swap.ps1");
                let script_body = build_swap_script(
                    std::process::id(),
                    &current_exe.to_string_lossy(),
                    &built_exe.to_string_lossy(),
                    &script_path.to_string_lossy(),
                );
                if let Err(e) = std::fs::write(&script_path, script_body) {
                    let msg = format!("Failed to write swap script: {}", e);
                    emit_stage(&app, "error");
                    emit_log(&app, &msg);
                    return Err(msg);
                }

                let script_arg = script_path.to_string_lossy().to_string();
                if let Err(e) = new_hidden_command("powershell")
                    .args([
                        "-NoProfile",
                        "-NonInteractive",
                        "-ExecutionPolicy",
                        "Bypass",
                        "-WindowStyle",
                        "Hidden",
                        "-File",
                        &script_arg,
                    ])
                    .stdin(Stdio::null())
                    .stdout(Stdio::null())
                    .stderr(Stdio::null())
                    .spawn()
                {
                    let msg = format!("Failed to spawn swap script: {}", e);
                    emit_stage(&app, "error");
                    emit_log(&app, &msg);
                    return Err(msg);
                }

                emit_stage(&app, "done");
                emit_log(&app, "Build complete — relaunching Nectar...");

                let app_for_exit = app.clone();
                std::thread::spawn(move || {
                    std::thread::sleep(std::time::Duration::from_millis(250));
                    app_for_exit.exit(0);
                });

                return Ok(LocalBuildResult {
                    success: true,
                    built_exe_path: built_exe.to_string_lossy().to_string(),
                    relaunching: true,
                    old_sha,
                    new_sha,
                });
            }
        }

        emit_stage(&app, "done");
        emit_log(&app, format!("Build complete: {}", built_exe.to_string_lossy()));

        Ok(LocalBuildResult {
            success: true,
            built_exe_path: built_exe.to_string_lossy().to_string(),
            relaunching: false,
            old_sha,
            new_sha,
        })
    })
    .await
    .map_err(|e| format!("Local build task failed: {}", e))?
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn parses_commits_behind_counts() {
        assert_eq!(parse_commits_behind("3\n"), 3);
        assert_eq!(parse_commits_behind("0"), 0);
        assert_eq!(parse_commits_behind("  14 \r\n"), 14);
        assert_eq!(parse_commits_behind(""), 0);
        assert_eq!(parse_commits_behind("not-a-number"), 0);
    }

    #[test]
    fn parses_git_log_metadata() {
        let (msg, date) =
            parse_git_log_metadata("feat(notch): add local builder\x1f2026-12-13 14:32:00 -0500\n");
        assert_eq!(msg, "feat(notch): add local builder");
        assert_eq!(date, "2026-12-13 14:32:00 -0500");

        let (empty_msg, empty_date) = parse_git_log_metadata("   \n");
        assert!(empty_msg.is_empty());
        assert!(empty_date.is_empty());

        let (fallback_msg, fallback_date) = parse_git_log_metadata("plain subject");
        assert_eq!(fallback_msg, "plain subject");
        assert!(fallback_date.is_empty());
    }

    #[test]
    fn detects_dirty_git_status() {
        assert!(!parse_is_dirty(""));
        assert!(!parse_is_dirty("   \n\r\n"));
        assert!(parse_is_dirty(" M src/App.tsx\n"));
        assert!(parse_is_dirty("?? src-tauri/src/local_builder.rs\n"));
    }

    #[test]
    fn detects_dependency_manifest_changes() {
        assert!(!needs_bun_install_from_diff(&["src/App.tsx", "src-tauri/src/main.rs"]));
        assert!(needs_bun_install_from_diff(&["src/App.tsx", "package.json"]));
        assert!(needs_bun_install_from_diff(&["bun.lock"]));
        assert!(needs_bun_install_from_diff(&["bun.lockb"]));
    }

    #[test]
    fn generates_swap_script_with_pid_wait_copy_and_cleanup() {
        let script = build_swap_script(
            4242,
            r"C:\Users\Rehan's PC\AppData\Local\Nectar\nectar.exe",
            r"C:\Users\Rehan's PC\Nectar\src-tauri\target\release\nectar.exe",
            r"C:\Temp\nectar-local-swap.ps1",
        );
        assert!(script.contains("$targetPid = 4242"));
        assert!(script.contains("Get-Process -Id $targetPid"));
        assert!(script.contains("Rehan''s PC"));
        assert!(script.contains("Copy-Item -LiteralPath $builtExe -Destination $currentExe -Force"));
        assert!(script.contains("Start-Process -FilePath $launchExe"));
        assert!(script.contains("Remove-Item -LiteralPath $scriptPath -Force"));
    }
}
