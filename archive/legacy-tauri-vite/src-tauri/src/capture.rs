use std::cell::Cell;
use std::sync::Mutex;
use std::time::Duration;
use windows::core::{Error as WinError, Interface, HRESULT};
use windows::Graphics::Capture::{
    Direct3D11CaptureFrame, Direct3D11CaptureFramePool, GraphicsCaptureItem, GraphicsCaptureSession,
};
use windows::Graphics::DirectX::Direct3D11::IDirect3DDevice;
use windows::Graphics::DirectX::DirectXPixelFormat;
use windows::Win32::Foundation::{HMODULE, HWND, RPC_E_CHANGED_MODE, S_FALSE, S_OK};
use windows::Win32::Graphics::Direct3D::D3D_DRIVER_TYPE_HARDWARE;
use windows::Win32::Graphics::Direct3D11::{
    D3D11CreateDevice, ID3D11Device, ID3D11DeviceContext, ID3D11Texture2D, D3D11_CPU_ACCESS_READ,
    D3D11_CREATE_DEVICE_BGRA_SUPPORT, D3D11_MAPPED_SUBRESOURCE, D3D11_MAP_READ, D3D11_SDK_VERSION,
    D3D11_TEXTURE2D_DESC, D3D11_USAGE_STAGING,
};
use windows::Win32::Graphics::Dxgi::{
    IDXGIDevice, DXGI_ERROR_DEVICE_REMOVED, DXGI_ERROR_DEVICE_RESET,
};
use windows::Win32::System::Com::{CoInitializeEx, CoUninitialize, COINIT_MULTITHREADED};
use windows::Win32::System::WinRT::Direct3D11::{
    CreateDirect3D11DeviceFromDXGIDevice, IDirect3DDxgiInterfaceAccess,
};
use windows::Win32::System::WinRT::Graphics::Capture::IGraphicsCaptureItemInterop;

thread_local! {
    /// True while the persistent capture worker thread holds a thread-scoped COM apartment.
    static WORKER_COM_INITIALIZED: Cell<bool> = const { Cell::new(false) };
}

/// RAII guard for COM initialization on ad-hoc caller threads.
pub struct ComGuard {
    should_uninit: bool,
}

impl ComGuard {
    pub fn init_multithreaded() -> Result<Self, WinError> {
        let hr = unsafe { CoInitializeEx(None, COINIT_MULTITHREADED) };
        if hr == S_OK || hr == S_FALSE {
            Ok(Self { should_uninit: true })
        } else if hr == RPC_E_CHANGED_MODE {
            // Thread already initialized COM in another apartment model; do not call CoUninitialize.
            Ok(Self { should_uninit: false })
        } else {
            Err(WinError::from(hr))
        }
    }
}

impl Drop for ComGuard {
    fn drop(&mut self) {
        if self.should_uninit {
            unsafe { CoUninitialize(); }
        }
    }
}

/// RAII guard for the persistent capture worker thread so COM is initialized once per thread.
pub struct WorkerComGuard {
    _com: Option<ComGuard>,
}

impl Drop for WorkerComGuard {
    fn drop(&mut self) {
        WORKER_COM_INITIALIZED.with(|flag| flag.set(false));
    }
}

/// Initializes COM once on the capture worker thread.
pub fn init_worker_com() -> WorkerComGuard {
    let com = ComGuard::init_multithreaded().ok();
    if com.is_some() {
        WORKER_COM_INITIALIZED.with(|flag| flag.set(true));
    }
    WorkerComGuard { _com: com }
}

struct SharedD3DDevice {
    device: ID3D11Device,
    context: ID3D11DeviceContext,
    d3d: IDirect3DDevice,
}

// SAFETY: SharedD3DDevice is created in a multithreaded COM apartment (MTA) and all
// access to its ID3D11DeviceContext and WinRT IDirect3DDevice is serialized behind SHARED_DEVICE's Mutex.
unsafe impl Send for SharedD3DDevice {}

impl SharedD3DDevice {
    unsafe fn create() -> Result<Self, WinError> {
        let mut device = None;
        let mut context = None;
        D3D11CreateDevice(
            None,
            D3D_DRIVER_TYPE_HARDWARE,
            HMODULE::default(),
            D3D11_CREATE_DEVICE_BGRA_SUPPORT,
            None,
            D3D11_SDK_VERSION,
            Some(&mut device),
            None,
            Some(&mut context),
        )?;
        let device: ID3D11Device = device.ok_or_else(WinError::from_win32)?;
        let context: ID3D11DeviceContext = context.ok_or_else(WinError::from_win32)?;
        let dxgi: IDXGIDevice = device.cast()?;
        let d3d: IDirect3DDevice = CreateDirect3D11DeviceFromDXGIDevice(&dxgi)?.cast()?;
        Ok(Self { device, context, d3d })
    }

    fn is_healthy(&self) -> bool {
        unsafe { self.device.GetDeviceRemovedReason().is_ok() }
    }
}

impl Drop for SharedD3DDevice {
    fn drop(&mut self) {
        let _ = self.d3d.Close();
    }
}

static SHARED_DEVICE: Mutex<Option<SharedD3DDevice>> = Mutex::new(None);

/// Closes and releases the shared Direct3D11/WinRT capture device on reset or shutdown.
pub fn shutdown_shared_device() {
    if let Ok(mut guard) = SHARED_DEVICE.lock() {
        *guard = None;
    }
}

#[inline]
pub(crate) fn is_device_lost_hr(hr: HRESULT) -> bool {
    hr == DXGI_ERROR_DEVICE_REMOVED || hr == DXGI_ERROR_DEVICE_RESET
}

struct PoolGuard(Direct3D11CaptureFramePool);
impl Drop for PoolGuard {
    fn drop(&mut self) {
        let _ = self.0.Close();
    }
}

struct SessionGuard(GraphicsCaptureSession);
impl Drop for SessionGuard {
    fn drop(&mut self) {
        let _ = self.0.Close();
    }
}

struct FrameGuard(Direct3D11CaptureFrame);
impl Drop for FrameGuard {
    fn drop(&mut self) {
        let _ = self.0.Close();
    }
}

enum CaptureAttempt {
    Ok(Option<(Vec<u8>, u32, u32)>),
    DeviceLost,
}

unsafe fn capture_with_device(
    shared: &SharedD3DDevice,
    item: &GraphicsCaptureItem,
    size: windows::Graphics::SizeInt32,
) -> CaptureAttempt {
    let check_err = |err: WinError| -> CaptureAttempt {
        if is_device_lost_hr(err.code()) || !shared.is_healthy() {
            CaptureAttempt::DeviceLost
        } else {
            CaptureAttempt::Ok(None)
        }
    };

    let pool = match Direct3D11CaptureFramePool::CreateFreeThreaded(
        &shared.d3d,
        DirectXPixelFormat::B8G8R8A8UIntNormalized,
        1,
        size,
    ) {
        Ok(pool) => PoolGuard(pool),
        Err(err) => return check_err(err),
    };

    let session = match pool.0.CreateCaptureSession(item) {
        Ok(session) => SessionGuard(session),
        Err(err) => return check_err(err),
    };
    let _ = session.0.SetIsCursorCaptureEnabled(false);
    let _ = session.0.SetIsBorderRequired(false);
    if let Err(err) = session.0.StartCapture() {
        return check_err(err);
    }

    let mut frame = None;
    for _ in 0..25 {
        match pool.0.TryGetNextFrame() {
            Ok(f) => {
                frame = Some(FrameGuard(f));
                break;
            }
            Err(err) if is_device_lost_hr(err.code()) => return CaptureAttempt::DeviceLost,
            Err(_) => {}
        }
        std::thread::sleep(Duration::from_millis(20));
    }

    let Some(frame) = frame else {
        if !shared.is_healthy() {
            return CaptureAttempt::DeviceLost;
        }
        return CaptureAttempt::Ok(None);
    };

    let content = match frame.0.ContentSize() {
        Ok(c) => c,
        Err(err) => return check_err(err),
    };
    let surface = match frame.0.Surface() {
        Ok(s) => s,
        Err(err) => return check_err(err),
    };
    let access: IDirect3DDxgiInterfaceAccess = match surface.cast() {
        Ok(a) => a,
        Err(err) => return check_err(err),
    };
    let texture: ID3D11Texture2D = match access.GetInterface() {
        Ok(t) => t,
        Err(err) => return check_err(err),
    };

    let mut desc = D3D11_TEXTURE2D_DESC::default();
    texture.GetDesc(&mut desc);
    if desc.Width == 0 || desc.Height == 0 || desc.Width > 7680 || desc.Height > 4320 {
        return CaptureAttempt::Ok(None);
    }
    desc.Usage = D3D11_USAGE_STAGING;
    desc.BindFlags = 0;
    desc.CPUAccessFlags = D3D11_CPU_ACCESS_READ.0 as u32;
    desc.MiscFlags = 0;

    let mut staging = None;
    if let Err(err) = shared.device.CreateTexture2D(&desc, None, Some(&mut staging)) {
        return check_err(err);
    }
    let Some(staging) = staging else {
        return CaptureAttempt::Ok(None);
    };
    shared.context.CopyResource(&staging, &texture);

    let mut mapped = D3D11_MAPPED_SUBRESOURCE::default();
    if let Err(err) = shared.context.Map(&staging, 0, D3D11_MAP_READ, 0, Some(&mut mapped)) {
        return check_err(err);
    }

    let width = (content.Width.max(0) as u32).min(desc.Width);
    let height = (content.Height.max(0) as u32).min(desc.Height);
    let mut out = Vec::with_capacity((width * height * 4) as usize);
    for row in 0..height as usize {
        let src = std::slice::from_raw_parts(
            (mapped.pData as *const u8).add(row * mapped.RowPitch as usize),
            width as usize * 4,
        );
        out.extend_from_slice(src);
    }
    shared.context.Unmap(&staging, 0);

    CaptureAttempt::Ok(Some((out, width, height)))
}

pub fn capture_window_bgra(hwnd: HWND) -> Option<(Vec<u8>, u32, u32)> {
    // Worker thread initializes COM once; ad-hoc callers get an RAII CoUninitialize guard.
    let _ad_hoc_com = if WORKER_COM_INITIALIZED.with(|flag| flag.get()) {
        None
    } else {
        Some(ComGuard::init_multithreaded().ok()?)
    };

    unsafe {
        if !GraphicsCaptureSession::IsSupported().ok()? {
            return None;
        }
        let interop =
            windows::core::factory::<GraphicsCaptureItem, IGraphicsCaptureItemInterop>().ok()?;
        let item: GraphicsCaptureItem = interop.CreateForWindow(hwnd).ok()?;
        let size = item.Size().ok()?;
        if size.Width < 16 || size.Height < 16 || size.Width > 7680 || size.Height > 4320 {
            return None;
        }

        let mut guard = SHARED_DEVICE.lock().ok()?;
        // Try with the cached device first; if device was removed/reset, recreate and retry once.
        for attempt in 0..2 {
            if let Some(existing) = guard.as_ref() {
                if !existing.is_healthy() {
                    // Dropping SharedD3DDevice calls IDirect3DDevice::Close().
                    *guard = None;
                }
            }
            if guard.is_none() {
                *guard = Some(SharedD3DDevice::create().ok()?);
            }
            let shared = guard.as_ref()?;
            match capture_with_device(shared, &item, size) {
                CaptureAttempt::Ok(result) => return result,
                CaptureAttempt::DeviceLost => {
                    *guard = None;
                    if attempt == 0 {
                        crate::diagnostics::log(
                            "capture: Direct3D device lost/reset, recreating shared capture device",
                        );
                        continue;
                    }
                    return None;
                }
            }
        }
        None
    }
}

#[cfg(test)]
mod tests {
    use super::is_device_lost_hr;
    use windows::core::HRESULT;
    use windows::Win32::Foundation::{E_FAIL, S_OK};
    use windows::Win32::Graphics::Dxgi::{DXGI_ERROR_DEVICE_REMOVED, DXGI_ERROR_DEVICE_RESET};

    #[test]
    fn recognizes_device_removed_and_device_reset_errors() {
        assert!(is_device_lost_hr(DXGI_ERROR_DEVICE_REMOVED));
        assert!(is_device_lost_hr(DXGI_ERROR_DEVICE_RESET));
        assert!(!is_device_lost_hr(S_OK));
        assert!(!is_device_lost_hr(E_FAIL));
        assert!(!is_device_lost_hr(HRESULT(0)));
    }
}
