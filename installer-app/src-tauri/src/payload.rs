use std::io::Cursor;
use std::path::{Path, PathBuf};

static PAYLOAD: &[u8] = include_bytes!("../payload.zip");

pub const MANIFEST_FILE: &str = ".nectar-manifest.txt";

pub fn payload_present() -> bool {
    !PAYLOAD.is_empty()
}

pub fn extract<F: FnMut(f32, &str)>(dest: &Path, mut on_progress: F) -> Result<Vec<String>, String> {
    let reader = Cursor::new(PAYLOAD);
    let mut archive = zip::ZipArchive::new(reader).map_err(|e| e.to_string())?;
    std::fs::create_dir_all(dest).map_err(|e| e.to_string())?;

    let mut installed_entries = Vec::new();
    let total = archive.len().max(1);
    for i in 0..archive.len() {
        let mut entry = archive.by_index(i).map_err(|e| e.to_string())?;
        let rel_path = match entry.enclosed_name() {
            Some(p) => p.to_path_buf(),
            None => continue,
        };
        let out_path = dest.join(&rel_path);

        if entry.is_dir() {
            std::fs::create_dir_all(&out_path).map_err(|e| e.to_string())?;
        } else {
            if let Some(parent) = out_path.parent() {
                std::fs::create_dir_all(parent).map_err(|e| e.to_string())?;
            }
            let mut out_file = std::fs::File::create(&out_path).map_err(|e| e.to_string())?;
            std::io::copy(&mut entry, &mut out_file).map_err(|e| e.to_string())?;
        }

        let normalized = rel_path.to_string_lossy().replace('/', "\\");
        if !normalized.is_empty() {
            installed_entries.push(normalized);
        }

        on_progress((i + 1) as f32 / total as f32, &out_path.to_string_lossy());
    }

    Ok(installed_entries)
}

pub fn write_install_manifest(install_dir: &Path, entries: &[String]) -> Result<(), String> {
    let mut unique = Vec::new();
    for entry in entries {
        let trimmed = entry.trim().replace('/', "\\");
        if trimmed.is_empty() || trimmed.contains("..") || Path::new(&trimmed).is_absolute() {
            continue;
        }
        if !unique.iter().any(|existing: &String| existing.eq_ignore_ascii_case(&trimmed)) {
            unique.push(trimmed);
        }
    }
    for extra in ["uninstall.exe", ".install-scope", MANIFEST_FILE] {
        if !unique.iter().any(|existing| existing.eq_ignore_ascii_case(extra)) {
            unique.push(extra.to_string());
        }
    }
    let content = unique.join("\r\n");
    std::fs::write(install_dir.join(MANIFEST_FILE), content).map_err(|e| e.to_string())
}

pub fn app_exe_path(install_dir: &Path) -> PathBuf {
    install_dir.join("nectar.exe")
}
