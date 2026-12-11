use std::collections::HashMap;
use std::time::Instant;
use windows::core::Interface;
use windows::Graphics::Capture::{
    Direct3D11CaptureFramePool, GraphicsCaptureItem, GraphicsCaptureSession,
};
use windows::Graphics::DirectX::Direct3D11::IDirect3DDevice;
use windows::Graphics::DirectX::DirectXPixelFormat;
use windows::Graphics::SizeInt32;
use windows::Win32::Graphics::Direct3D11::{
    ID3D11Device, ID3D11DeviceContext, ID3D11ShaderResourceView, ID3D11Texture2D,
    D3D11_BIND_RENDER_TARGET, D3D11_BIND_SHADER_RESOURCE, D3D11_TEXTURE2D_DESC,
    D3D11_USAGE_DEFAULT,
};
use windows::Win32::Graphics::Dxgi::Common::{DXGI_FORMAT_B8G8R8A8_UNORM, DXGI_SAMPLE_DESC};
use windows::Win32::Graphics::Gdi::HMONITOR;
use windows::Win32::System::WinRT::Direct3D11::IDirect3DDxgiInterfaceAccess;
use windows::Win32::System::WinRT::Graphics::Capture::IGraphicsCaptureItemInterop;

pub struct MonitorCapture {
    pub hmonitor: isize,
    pub width: u32,
    pub height: u32,
    frame_pool: Direct3D11CaptureFramePool,
    session: GraphicsCaptureSession,
    pub gpu_texture: Option<ID3D11Texture2D>,
    pub gpu_srv: Option<ID3D11ShaderResourceView>,
    pub last_frame_at: Option<Instant>,
    pub frame_count: u64,
}

impl MonitorCapture {
    pub fn start(
        hmonitor: isize,
        d3d_device: &IDirect3DDevice,
    ) -> Result<Self, String> {
        let supported = GraphicsCaptureSession::IsSupported()
            .map_err(|e| format!("WGC IsSupported failed: {e}"))?;
        if !supported {
            return Err("Windows Graphics Capture is not supported on this OS".into());
        }

        let interop = windows::core::factory::<GraphicsCaptureItem, IGraphicsCaptureItemInterop>()
            .map_err(|e| format!("IGraphicsCaptureItemInterop failed: {e}"))?;
        let item: GraphicsCaptureItem = unsafe { interop.CreateForMonitor(HMONITOR(hmonitor as *mut _)) }
            .map_err(|e| format!("CreateForMonitor failed: {e}"))?;

        let size = item.Size().map_err(|e| format!("CaptureItem::Size failed: {e}"))?;
        let width = size.Width.max(1) as u32;
        let height = size.Height.max(1) as u32;

        let frame_pool = Direct3D11CaptureFramePool::CreateFreeThreaded(
            d3d_device,
            DirectXPixelFormat::B8G8R8A8UIntNormalized,
            2,
            SizeInt32 {
                Width: width as i32,
                Height: height as i32,
            },
        )
        .map_err(|e| format!("CreateFreeThreaded failed: {e}"))?;

        let session = frame_pool
            .CreateCaptureSession(&item)
            .map_err(|e| format!("CreateCaptureSession failed: {e}"))?;

        // Do not show the yellow capture border if Windows allows disabling it (Win11 22H2+ / Win10).
        let _ = session.SetIsBorderRequired(false);
        let _ = session.SetIsCursorCaptureEnabled(false);

        session
            .StartCapture()
            .map_err(|e| format!("StartCapture failed: {e}"))?;

        Ok(Self {
            hmonitor,
            width,
            height,
            frame_pool,
            session,
            gpu_texture: None,
            gpu_srv: None,
            last_frame_at: None,
            frame_count: 0,
        })
    }

    /// Drains queued frames and copies the newest frame into a GPU-resident ID3D11Texture2D.
    /// Returns `Ok(true)` if a new frame was copied to GPU memory.
    pub fn poll_latest_frame(
        &mut self,
        device: &ID3D11Device,
        context: &ID3D11DeviceContext,
        d3d_device: &IDirect3DDevice,
    ) -> Result<bool, String> {
        let mut latest = None;
        while let Ok(frame) = self.frame_pool.TryGetNextFrame() {
            latest = Some(frame);
        }
        let Some(frame) = latest else {
            return Ok(false);
        };

        let content_size = frame
            .ContentSize()
            .map_err(|e| format!("Frame ContentSize failed: {e}"))?;
        let fw = content_size.Width.max(1) as u32;
        let fh = content_size.Height.max(1) as u32;

        if fw != self.width || fh != self.height {
            self.width = fw;
            self.height = fh;
            let _ = self.frame_pool.Recreate(
                d3d_device,
                DirectXPixelFormat::B8G8R8A8UIntNormalized,
                2,
                SizeInt32 {
                    Width: fw as i32,
                    Height: fh as i32,
                },
            );
            self.gpu_texture = None;
            self.gpu_srv = None;
        }

        let surface = frame
            .Surface()
            .map_err(|e| format!("Frame Surface failed: {e}"))?;
        let access: IDirect3DDxgiInterfaceAccess = surface
            .cast()
            .map_err(|e| format!("IDirect3DDxgiInterfaceAccess failed: {e}"))?;
        let src_tex: ID3D11Texture2D = unsafe { access.GetInterface() }
            .map_err(|e| format!("GetInterface<ID3D11Texture2D> failed: {e}"))?;

        if self.gpu_texture.is_none() {
            let desc = D3D11_TEXTURE2D_DESC {
                Width: self.width,
                Height: self.height,
                MipLevels: 1,
                ArraySize: 1,
                Format: DXGI_FORMAT_B8G8R8A8_UNORM,
                SampleDesc: DXGI_SAMPLE_DESC {
                    Count: 1,
                    Quality: 0,
                },
                Usage: D3D11_USAGE_DEFAULT,
                BindFlags: (D3D11_BIND_SHADER_RESOURCE.0 | D3D11_BIND_RENDER_TARGET.0) as u32,
                CPUAccessFlags: 0,
                MiscFlags: 0,
            };
            let mut tex = None;
            unsafe { device.CreateTexture2D(&desc, None, Some(&mut tex)) }
                .map_err(|e| format!("CreateTexture2D failed: {e}"))?;
            let tex = tex.ok_or_else(|| "CreateTexture2D returned null".to_string())?;
            let mut srv = None;
            unsafe { device.CreateShaderResourceView(&tex, None, Some(&mut srv)) }
                .map_err(|e| format!("CreateShaderResourceView failed: {e}"))?;
            self.gpu_texture = Some(tex);
            self.gpu_srv = srv;
        }

        if let Some(dst_tex) = &self.gpu_texture {
            unsafe {
                context.CopyResource(dst_tex, &src_tex);
            }
        }

        let _ = frame.Close();
        self.last_frame_at = Some(Instant::now());
        self.frame_count += 1;
        Ok(true)
    }
}

impl Drop for MonitorCapture {
    fn drop(&mut self) {
        let _ = self.session.Close();
        let _ = self.frame_pool.Close();
    }
}

pub struct SharedCapturePool {
    captures: HashMap<isize, MonitorCapture>,
}

impl SharedCapturePool {
    pub fn new() -> Self {
        Self {
            captures: HashMap::new(),
        }
    }

    pub fn retain_monitors(&mut self, active_monitors: &[isize]) {
        self.captures.retain(|m, _| active_monitors.contains(m));
    }

    pub fn stop_all(&mut self) {
        self.captures.clear();
    }

    pub fn active_count(&self) -> usize {
        self.captures.len()
    }

    pub fn ensure_and_poll(
        &mut self,
        hmonitor: isize,
        device: &ID3D11Device,
        context: &ID3D11DeviceContext,
        d3d_device: &IDirect3DDevice,
    ) -> Result<(&MonitorCapture, bool), String> {
        if !self.captures.contains_key(&hmonitor) {
            let cap = MonitorCapture::start(hmonitor, d3d_device)?;
            self.captures.insert(hmonitor, cap);
        }
        let cap = self
            .captures
            .get_mut(&hmonitor)
            .ok_or_else(|| "Missing monitor capture".to_string())?;
        let updated = cap.poll_latest_frame(device, context, d3d_device)?;
        Ok((cap, updated))
    }
}
