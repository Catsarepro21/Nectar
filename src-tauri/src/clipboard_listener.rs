//! Native passive clipboard capture is disabled pending memory-safety and lifecycle review.
//! The frontend supports explicitly enabled on-demand capture instead.
#[tauri::command]
pub fn set_clipboard_listener_enabled(_app: tauri::AppHandle, enabled: bool) -> Result<bool, String> {
    let _ = enabled;
    Ok(false)
}
