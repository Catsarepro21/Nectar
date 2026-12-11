use std::collections::HashMap;
use std::ffi::CString;
use std::sync::OnceLock;

use windows::core::{w, Interface, PCSTR};
use windows::Graphics::DirectX::Direct3D11::IDirect3DDevice;
use windows::Win32::Foundation::{HMODULE, HWND, LPARAM, LRESULT, RECT, WPARAM};
use windows::Win32::Graphics::Direct3D::{
    D3D_DRIVER_TYPE_HARDWARE, D3D_PRIMITIVE_TOPOLOGY_TRIANGLELIST, ID3DBlob,
};
use windows::Win32::Graphics::Direct3D::Fxc::{D3DCompile, D3DCOMPILE_ENABLE_STRICTNESS};
use windows::Win32::Graphics::Direct3D11::{
    D3D11CreateDevice, ID3D11Buffer, ID3D11Device, ID3D11DeviceContext, ID3D11PixelShader,
    ID3D11RenderTargetView, ID3D11SamplerState, ID3D11ShaderResourceView, ID3D11Texture2D,
    ID3D11VertexShader, D3D11_BIND_CONSTANT_BUFFER, D3D11_BIND_RENDER_TARGET,
    D3D11_BIND_SHADER_RESOURCE, D3D11_BUFFER_DESC, D3D11_COMPARISON_ALWAYS,
    D3D11_CREATE_DEVICE_BGRA_SUPPORT, D3D11_FILTER_MIN_MAG_MIP_LINEAR, D3D11_SAMPLER_DESC,
    D3D11_SDK_VERSION, D3D11_TEXTURE2D_DESC, D3D11_TEXTURE_ADDRESS_CLAMP, D3D11_USAGE_DEFAULT,
    D3D11_VIEWPORT,
};
use windows::Win32::Graphics::DirectComposition::{
    DCompositionCreateDevice, IDCompositionDevice, IDCompositionTarget, IDCompositionVisual,
};
use windows::Win32::Graphics::Dxgi::Common::{
    DXGI_ALPHA_MODE_PREMULTIPLIED, DXGI_FORMAT_B8G8R8A8_UNORM, DXGI_SAMPLE_DESC,
};
use windows::Win32::Graphics::Dxgi::{
    IDXGIAdapter, IDXGIDevice, IDXGIFactory2, IDXGISwapChain1, DXGI_ERROR_DEVICE_REMOVED,
    DXGI_ERROR_DEVICE_RESET, DXGI_PRESENT_DO_NOT_WAIT, DXGI_SCALING_STRETCH,
    DXGI_SWAP_CHAIN_DESC1, DXGI_SWAP_CHAIN_FLAG, DXGI_SWAP_EFFECT_FLIP_SEQUENTIAL,
    DXGI_USAGE_RENDER_TARGET_OUTPUT,
};
use windows::Win32::Graphics::Gdi::{GetMonitorInfoW, HMONITOR, MONITORINFO};
use windows::Win32::System::LibraryLoader::GetModuleHandleW;
use windows::Win32::System::WinRT::Direct3D11::CreateDirect3D11DeviceFromDXGIDevice;
use windows::Win32::UI::WindowsAndMessaging::{
    CreateWindowExW, DefWindowProcW, DestroyWindow, RegisterClassExW, SetWindowDisplayAffinity,
    SetWindowPos, ShowWindow, HTTRANSPARENT, HWND_TOPMOST, SWP_NOACTIVATE, SWP_SHOWWINDOW,
    SW_HIDE, WDA_EXCLUDEFROMCAPTURE, WDA_NONE, WM_NCHITTEST, WNDCLASSEXW, WS_EX_LAYERED,
    WS_EX_NOACTIVATE, WS_EX_NOREDIRECTIONBITMAP, WS_EX_TOOLWINDOW, WS_EX_TRANSPARENT, WS_POPUP,
};

use super::capture::SharedCapturePool;
use super::shaders::{PS_KAWASE_DOWN, PS_KAWASE_UP, PS_LIQUID_GLASS, VS_FULLSCREEN};
use super::{NativeGlassConfig, NativeGlassSurfaceRect};

#[repr(C)]
#[derive(Clone, Copy)]
struct KawaseCBuffer {
    texel_size: [f32; 2],
    offset: f32,
    _pad: f32,
}

#[repr(C)]
#[derive(Clone, Copy)]
struct GlassCBuffer {
    surface_rect: [f32; 4],
    pixel_size: [f32; 2],
    corner_radius: f32,
    refraction: f32,
    dispersion: f32,
    tint_opacity: f32,
    edge_highlight: f32,
    light_mode: f32,
    texel_size: [f32; 2],
    _pad: [f32; 2],
}

struct BlurLevel {
    width: u32,
    height: u32,
    _tex: ID3D11Texture2D,
    srv: ID3D11ShaderResourceView,
    rtv: ID3D11RenderTargetView,
}

struct MonitorBlurPyramid {
    src_width: u32,
    src_height: u32,
    levels: Vec<BlurLevel>,
}

impl MonitorBlurPyramid {
    fn create(device: &ID3D11Device, src_w: u32, src_h: u32) -> Result<Self, String> {
        let mut levels = Vec::with_capacity(3);
        let mut w = (src_w / 2).max(4);
        let mut h = (src_h / 2).max(4);
        for _ in 0..3 {
            let desc = D3D11_TEXTURE2D_DESC {
                Width: w,
                Height: h,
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
                .map_err(|e| format!("Blur CreateTexture2D failed: {e}"))?;
            let tex = tex.ok_or_else(|| "Blur CreateTexture2D returned null".to_string())?;
            let mut srv = None;
            unsafe { device.CreateShaderResourceView(&tex, None, Some(&mut srv)) }
                .map_err(|e| format!("Blur SRV failed: {e}"))?;
            let mut rtv = None;
            unsafe { device.CreateRenderTargetView(&tex, None, Some(&mut rtv)) }
                .map_err(|e| format!("Blur RTV failed: {e}"))?;
            levels.push(BlurLevel {
                width: w,
                height: h,
                _tex: tex,
                srv: srv.ok_or_else(|| "Blur SRV null".to_string())?,
                rtv: rtv.ok_or_else(|| "Blur RTV null".to_string())?,
            });
            w = (w / 2).max(4);
            h = (h / 2).max(4);
        }
        Ok(Self {
            src_width: src_w,
            src_height: src_h,
            levels,
        })
    }
}

struct GlassSurfaceHost {
    hwnd: HWND,
    width: u32,
    height: u32,
    _target: IDCompositionTarget,
    _visual: IDCompositionVisual,
    swap_chain: IDXGISwapChain1,
    rtv: Option<ID3D11RenderTargetView>,
    visible: bool,
    excluded_from_capture: bool,
}

impl GlassSurfaceHost {
    fn create(
        dxgi_factory: &IDXGIFactory2,
        dcomp: &IDCompositionDevice,
        device: &ID3D11Device,
        w: u32,
        h: u32,
        exclude_from_capture: bool,
    ) -> Result<Self, String> {
        register_host_class();
        let hinstance = unsafe { GetModuleHandleW(None) }.unwrap_or_default();
        let ex_style = WS_EX_NOREDIRECTIONBITMAP
            | WS_EX_LAYERED
            | WS_EX_TRANSPARENT
            | WS_EX_NOACTIVATE
            | WS_EX_TOOLWINDOW;

        let hwnd = unsafe {
            CreateWindowExW(
                ex_style,
                w!("NectarLiquidGlassHost"),
                w!("NectarGlass"),
                WS_POPUP,
                0,
                0,
                w.max(2) as i32,
                h.max(2) as i32,
                None,
                None,
                Some(hinstance.into()),
                None,
            )
        }
        .map_err(|e| format!("CreateWindowExW failed: {e}"))?;

        let affinity = if exclude_from_capture {
            WDA_EXCLUDEFROMCAPTURE
        } else {
            WDA_NONE
        };
        let _ = unsafe { SetWindowDisplayAffinity(hwnd, affinity) };

        let desc = DXGI_SWAP_CHAIN_DESC1 {
            Width: w.max(2),
            Height: h.max(2),
            Format: DXGI_FORMAT_B8G8R8A8_UNORM,
            Stereo: false.into(),
            SampleDesc: DXGI_SAMPLE_DESC {
                Count: 1,
                Quality: 0,
            },
            BufferUsage: DXGI_USAGE_RENDER_TARGET_OUTPUT,
            BufferCount: 2,
            Scaling: DXGI_SCALING_STRETCH,
            SwapEffect: DXGI_SWAP_EFFECT_FLIP_SEQUENTIAL,
            AlphaMode: DXGI_ALPHA_MODE_PREMULTIPLIED,
            Flags: 0,
        };

        let swap_chain = unsafe { dxgi_factory.CreateSwapChainForComposition(device, &desc, None) }
            .map_err(|e| format!("CreateSwapChainForComposition failed: {e}"))?;

        let target = unsafe { dcomp.CreateTargetForHwnd(hwnd, true) }
            .map_err(|e| format!("CreateTargetForHwnd failed: {e}"))?;
        let visual = unsafe { dcomp.CreateVisual() }
            .map_err(|e| format!("CreateVisual failed: {e}"))?;
        unsafe { visual.SetContent(&swap_chain) }
            .map_err(|e| format!("Visual::SetContent failed: {e}"))?;
        unsafe { target.SetRoot(&visual) }
            .map_err(|e| format!("Target::SetRoot failed: {e}"))?;
        unsafe { dcomp.Commit() }.map_err(|e| format!("DComp Commit failed: {e}"))?;

        let mut host = Self {
            hwnd,
            width: w.max(2),
            height: h.max(2),
            _target: target,
            _visual: visual,
            swap_chain,
            rtv: None,
            visible: false,
            excluded_from_capture: exclude_from_capture,
        };
        host.rebuild_rtv(device)?;
        Ok(host)
    }

    fn rebuild_rtv(&mut self, device: &ID3D11Device) -> Result<(), String> {
        let back_buffer: ID3D11Texture2D = unsafe { self.swap_chain.GetBuffer(0) }
            .map_err(|e| format!("SwapChain::GetBuffer failed: {e}"))?;
        let mut rtv = None;
        unsafe { device.CreateRenderTargetView(&back_buffer, None, Some(&mut rtv)) }
            .map_err(|e| format!("SwapChain RTV failed: {e}"))?;
        self.rtv = rtv;
        Ok(())
    }

    fn resize_if_needed(&mut self, device: &ID3D11Device, w: u32, h: u32) -> Result<(), String> {
        let nw = w.max(2);
        let nh = h.max(2);
        if nw == self.width && nh == self.height {
            return Ok(());
        }
        self.rtv = None;
        unsafe {
            self.swap_chain
                .ResizeBuffers(2, nw, nh, DXGI_FORMAT_B8G8R8A8_UNORM, DXGI_SWAP_CHAIN_FLAG(0))
        }
        .map_err(|e| format!("SwapChain ResizeBuffers failed: {e}"))?;
        self.width = nw;
        self.height = nh;
        self.rebuild_rtv(device)
    }

    fn set_capture_exclusion(&mut self, exclude: bool) {
        if self.excluded_from_capture != exclude {
            let affinity = if exclude {
                WDA_EXCLUDEFROMCAPTURE
            } else {
                WDA_NONE
            };
            let _ = unsafe { SetWindowDisplayAffinity(self.hwnd, affinity) };
            self.excluded_from_capture = exclude;
        }
    }

    fn position_behind_or_topmost(
        &mut self,
        x: i32,
        y: i32,
        w: u32,
        h: u32,
        owner_hwnd: Option<isize>,
    ) {
        let insert_after = owner_hwnd
            .filter(|&h| h != 0)
            .map(|h| HWND(h as *mut _))
            .unwrap_or(HWND_TOPMOST);
        unsafe {
            let _ = SetWindowPos(
                self.hwnd,
                Some(insert_after),
                x,
                y,
                w.max(2) as i32,
                h.max(2) as i32,
                SWP_NOACTIVATE | SWP_SHOWWINDOW,
            );
        }
        self.visible = true;
    }

    fn hide(&mut self) {
        if self.visible {
            unsafe {
                let _ = ShowWindow(self.hwnd, SW_HIDE);
            }
            self.visible = false;
        }
    }
}

impl Drop for GlassSurfaceHost {
    fn drop(&mut self) {
        unsafe {
            let _ = DestroyWindow(self.hwnd);
        }
    }
}

unsafe extern "system" fn host_wnd_proc(
    hwnd: HWND,
    msg: u32,
    wparam: WPARAM,
    lparam: LPARAM,
) -> LRESULT {
    if msg == WM_NCHITTEST {
        return LRESULT(HTTRANSPARENT as isize);
    }
    DefWindowProcW(hwnd, msg, wparam, lparam)
}

fn register_host_class() {
    static REGISTERED: OnceLock<()> = OnceLock::new();
    REGISTERED.get_or_init(|| unsafe {
        let hinstance = GetModuleHandleW(None).unwrap_or_default();
        let wc = WNDCLASSEXW {
            cbSize: std::mem::size_of::<WNDCLASSEXW>() as u32,
            lpfnWndProc: Some(host_wnd_proc),
            hInstance: hinstance.into(),
            lpszClassName: w!("NectarLiquidGlassHost"),
            ..Default::default()
        };
        let _ = RegisterClassExW(&wc);
    });
}

fn compile_hlsl(source: &str, entry: &str, target: &str) -> Result<Vec<u8>, String> {
    let entry_c = CString::new(entry).map_err(|e| e.to_string())?;
    let target_c = CString::new(target).map_err(|e| e.to_string())?;
    let mut blob: Option<ID3DBlob> = None;
    let mut errs: Option<ID3DBlob> = None;
    let hr = unsafe {
        D3DCompile(
            source.as_ptr().cast(),
            source.len(),
            PCSTR::null(),
            None,
            None,
            PCSTR(entry_c.as_ptr() as _),
            PCSTR(target_c.as_ptr() as _),
            D3DCOMPILE_ENABLE_STRICTNESS,
            0,
            &mut blob,
            Some(&mut errs),
        )
    };
    if let Err(err) = hr {
        let msg = errs
            .map(|b| unsafe {
                let ptr = b.GetBufferPointer() as *const u8;
                let len = b.GetBufferSize();
                String::from_utf8_lossy(std::slice::from_raw_parts(ptr, len)).to_string()
            })
            .unwrap_or_else(|| err.to_string());
        return Err(format!("HLSL compile error ({entry}): {msg}"));
    }
    let blob = blob.ok_or_else(|| "D3DCompile returned null blob".to_string())?;
    let bytes = unsafe {
        std::slice::from_raw_parts(blob.GetBufferPointer() as *const u8, blob.GetBufferSize())
            .to_vec()
    };
    Ok(bytes)
}

pub struct NativeGlassRenderer {
    pub adapter_name: String,
    device: ID3D11Device,
    context: ID3D11DeviceContext,
    d3d_device: IDirect3DDevice,
    dxgi_factory: IDXGIFactory2,
    dcomp: IDCompositionDevice,
    vs_fullscreen: ID3D11VertexShader,
    ps_kawase_down: ID3D11PixelShader,
    ps_kawase_up: ID3D11PixelShader,
    ps_liquid_glass: ID3D11PixelShader,
    sampler: ID3D11SamplerState,
    cb_kawase: ID3D11Buffer,
    cb_glass: ID3D11Buffer,
    capture_pool: SharedCapturePool,
    blur_pyramids: HashMap<isize, MonitorBlurPyramid>,
    hosts: HashMap<String, GlassSurfaceHost>,
}

impl NativeGlassRenderer {
    pub fn create() -> Result<Self, String> {
        let mut device = None;
        let mut context = None;
        unsafe {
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
            )
        }
        .map_err(|e| format!("D3D11CreateDevice failed: {e}"))?;

        let device = device.ok_or_else(|| "D3D11CreateDevice returned null device".to_string())?;
        let context =
            context.ok_or_else(|| "D3D11CreateDevice returned null context".to_string())?;

        let dxgi_device: IDXGIDevice = device.cast().map_err(|e| e.to_string())?;
        let adapter: IDXGIAdapter = unsafe { dxgi_device.GetAdapter() }.map_err(|e| e.to_string())?;
        let adapter_name = unsafe {
            adapter
                .GetDesc()
                .map(|d| {
                    String::from_utf16_lossy(&d.Description)
                        .trim_matches(char::from(0))
                        .trim()
                        .to_string()
                })
                .unwrap_or_else(|_| "Direct3D 11 Hardware".to_string())
        };
        let dxgi_factory: IDXGIFactory2 =
            unsafe { adapter.GetParent() }.map_err(|e| format!("GetParent IDXGIFactory2: {e}"))?;

        let d3d_device: IDirect3DDevice =
            unsafe { CreateDirect3D11DeviceFromDXGIDevice(&dxgi_device) }
                .map_err(|e| format!("CreateDirect3D11DeviceFromDXGIDevice: {e}"))?
                .cast()
                .map_err(|e| e.to_string())?;

        let dcomp: IDCompositionDevice = unsafe { DCompositionCreateDevice(&dxgi_device) }
            .map_err(|e| format!("DCompositionCreateDevice failed: {e}"))?;

        let vs_bytes = compile_hlsl(VS_FULLSCREEN, "main", "vs_5_0")?;
        let ps_down_bytes = compile_hlsl(PS_KAWASE_DOWN, "main", "ps_5_0")?;
        let ps_up_bytes = compile_hlsl(PS_KAWASE_UP, "main", "ps_5_0")?;
        let ps_glass_bytes = compile_hlsl(PS_LIQUID_GLASS, "main", "ps_5_0")?;

        let mut vs_fullscreen = None;
        unsafe { device.CreateVertexShader(&vs_bytes, None, Some(&mut vs_fullscreen)) }
            .map_err(|e| format!("CreateVertexShader failed: {e}"))?;
        let mut ps_kawase_down = None;
        unsafe { device.CreatePixelShader(&ps_down_bytes, None, Some(&mut ps_kawase_down)) }
            .map_err(|e| format!("CreatePixelShader(down) failed: {e}"))?;
        let mut ps_kawase_up = None;
        unsafe { device.CreatePixelShader(&ps_up_bytes, None, Some(&mut ps_kawase_up)) }
            .map_err(|e| format!("CreatePixelShader(up) failed: {e}"))?;
        let mut ps_liquid_glass = None;
        unsafe { device.CreatePixelShader(&ps_glass_bytes, None, Some(&mut ps_liquid_glass)) }
            .map_err(|e| format!("CreatePixelShader(glass) failed: {e}"))?;

        let samp_desc = D3D11_SAMPLER_DESC {
            Filter: D3D11_FILTER_MIN_MAG_MIP_LINEAR,
            AddressU: D3D11_TEXTURE_ADDRESS_CLAMP,
            AddressV: D3D11_TEXTURE_ADDRESS_CLAMP,
            AddressW: D3D11_TEXTURE_ADDRESS_CLAMP,
            ComparisonFunc: D3D11_COMPARISON_ALWAYS,
            MaxLOD: f32::MAX,
            ..Default::default()
        };
        let mut sampler = None;
        unsafe { device.CreateSamplerState(&samp_desc, Some(&mut sampler)) }
            .map_err(|e| format!("CreateSamplerState failed: {e}"))?;

        let cb_kawase = create_cbuffer(&device, std::mem::size_of::<KawaseCBuffer>())?;
        let cb_glass = create_cbuffer(&device, std::mem::size_of::<GlassCBuffer>())?;

        Ok(Self {
            adapter_name,
            device,
            context,
            d3d_device,
            dxgi_factory,
            dcomp,
            vs_fullscreen: vs_fullscreen.ok_or("null vs")?,
            ps_kawase_down: ps_kawase_down.ok_or("null ps_down")?,
            ps_kawase_up: ps_kawase_up.ok_or("null ps_up")?,
            ps_liquid_glass: ps_liquid_glass.ok_or("null ps_glass")?,
            sampler: sampler.ok_or("null sampler")?,
            cb_kawase,
            cb_glass,
            capture_pool: SharedCapturePool::new(),
            blur_pyramids: HashMap::new(),
            hosts: HashMap::new(),
        })
    }

    pub fn is_device_lost(&self) -> bool {
        let reason = unsafe { self.device.GetDeviceRemovedReason() };
        reason == Err(DXGI_ERROR_DEVICE_REMOVED.into())
            || reason == Err(DXGI_ERROR_DEVICE_RESET.into())
            || reason.is_err()
    }

    pub fn stop_capture(&mut self) {
        self.capture_pool.stop_all();
        self.blur_pyramids.clear();
        for host in self.hosts.values_mut() {
            host.hide();
        }
    }

    pub fn active_monitor_count(&self) -> usize {
        self.capture_pool.active_count()
    }

    pub fn render_surfaces(
        &mut self,
        config: &NativeGlassConfig,
        surfaces: &[(&NativeGlassSurfaceRect, Option<isize>, isize, RECT)],
    ) -> Result<bool, String> {
        let mut active_monitors: Vec<isize> = Vec::new();
        let mut active_ids: Vec<String> = Vec::new();
        for (surf, _, hmon, _) in surfaces {
            if surf.visible && surf.width > 1.0 && surf.height > 1.0 {
                if !active_monitors.contains(hmon) {
                    active_monitors.push(*hmon);
                }
                active_ids.push(surf.id.clone());
            }
        }

        // Release hosts & monitors that are no longer visible
        self.hosts.retain(|id, _| active_ids.contains(id));
        self.capture_pool.retain_monitors(&active_monitors);
        self.blur_pyramids.retain(|m, _| active_monitors.contains(m));

        if active_ids.is_empty() {
            return Ok(false);
        }

        let mut any_rendered = false;

        // 1. Poll WGC per active monitor & run Dual-Kawase blur pyramid once per updated monitor
        for &hmon in &active_monitors {
            let (cap, updated) = self.capture_pool.ensure_and_poll(
                hmon,
                &self.device,
                &self.context,
                &self.d3d_device,
            )?;
            let Some(src_srv) = cap.gpu_srv.clone() else {
                continue;
            };
            let cap_w = cap.width;
            let cap_h = cap.height;

            let rebuild_pyramid = self
                .blur_pyramids
                .get(&hmon)
                .is_none_or(|p| p.src_width != cap_w || p.src_height != cap_h);
            if rebuild_pyramid {
                let pyr = MonitorBlurPyramid::create(&self.device, cap_w, cap_h)?;
                self.blur_pyramids.insert(hmon, pyr);
            }

            if updated || rebuild_pyramid {
                if let Some(pyr) = self.blur_pyramids.get(&hmon) {
                    self.run_kawase_blur(&src_srv, cap_w, cap_h, pyr, config.blur_radius);
                }
            }
        }

        // 2. Render each visible glass surface
        for (surf, owner_hwnd, hmon, mon_rect) in surfaces {
            if !surf.visible || surf.width <= 1.0 || surf.height <= 1.0 {
                if let Some(host) = self.hosts.get_mut(&surf.id) {
                    host.hide();
                }
                continue;
            }

            let Some(pyr) = self.blur_pyramids.get(hmon) else {
                continue;
            };
            let (cap, _) = self.capture_pool.ensure_and_poll(
                *hmon,
                &self.device,
                &self.context,
                &self.d3d_device,
            )?;
            let Some(sharp_srv) = cap.gpu_srv.as_ref() else {
                continue;
            };
            let blur_srv = &pyr.levels[0].srv;

            if !self.hosts.contains_key(&surf.id) {
                let host = GlassSurfaceHost::create(
                    &self.dxgi_factory,
                    &self.dcomp,
                    &self.device,
                    surf.width as u32,
                    surf.height as u32,
                    config.exclude_from_capture,
                )?;
                self.hosts.insert(surf.id.clone(), host);
            }

            let host = self.hosts.get_mut(&surf.id).unwrap();
            host.set_capture_exclusion(config.exclude_from_capture);
            host.resize_if_needed(&self.device, surf.width as u32, surf.height as u32)?;
            host.position_behind_or_topmost(
                surf.x.round() as i32,
                surf.y.round() as i32,
                surf.width.round() as u32,
                surf.height.round() as u32,
                *owner_hwnd,
            );

            let mon_w = (mon_rect.right - mon_rect.left).max(1) as f32;
            let mon_h = (mon_rect.bottom - mon_rect.top).max(1) as f32;
            let uv_x = (surf.x - mon_rect.left as f32) / mon_w;
            let uv_y = (surf.y - mon_rect.top as f32) / mon_h;
            let uv_w = surf.width / mon_w;
            let uv_h = surf.height / mon_h;

            let cdata = GlassCBuffer {
                surface_rect: [uv_x, uv_y, uv_w, uv_h],
                pixel_size: [surf.width as f32, surf.height as f32],
                corner_radius: if surf.is_pill {
                    (surf.height as f32) * 0.5
                } else {
                    surf.corner_radius
                },
                refraction: config.refraction_strength.clamp(0.0, 1.0),
                dispersion: config.chromatic_dispersion.clamp(0.0, 1.0),
                tint_opacity: config.tint_opacity.clamp(0.0, 1.0),
                edge_highlight: config.edge_highlight.clamp(0.0, 1.0),
                light_mode: if config.light_mode { 1.0 } else { 0.0 },
                texel_size: [1.0 / (cap.width.max(1) as f32), 1.0 / (cap.height.max(1) as f32)],
                _pad: [0.0, 0.0],
            };

            if let Some(rtv) = host.rtv.as_ref() {
                unsafe {
                    self.context.UpdateSubresource(
                        &self.cb_glass,
                        0,
                        None,
                        &cdata as *const _ as *const _,
                        0,
                        0,
                    );
                    let clear = [0.0f32, 0.0, 0.0, 0.0];
                    self.context.ClearRenderTargetView(rtv, &clear);
                    self.context.OMSetRenderTargets(Some(&[Some(rtv.clone())]), None);
                    let vp = D3D11_VIEWPORT {
                        TopLeftX: 0.0,
                        TopLeftY: 0.0,
                        Width: surf.width as f32,
                        Height: surf.height as f32,
                        MinDepth: 0.0,
                        MaxDepth: 1.0,
                    };
                    self.context.RSSetViewports(Some(&[vp]));
                    self.context
                        .IASetPrimitiveTopology(D3D_PRIMITIVE_TOPOLOGY_TRIANGLELIST);
                    self.context.VSSetShader(&self.vs_fullscreen, None);
                    self.context.PSSetShader(&self.ps_liquid_glass, None);
                    self.context
                        .PSSetConstantBuffers(0, Some(&[Some(self.cb_glass.clone())]));
                    self.context
                        .PSSetSamplers(0, Some(&[Some(self.sampler.clone())]));
                    self.context.PSSetShaderResources(
                        0,
                        Some(&[Some(sharp_srv.clone()), Some(blur_srv.clone())]),
                    );
                    self.context.Draw(3, 0);
                    let null_srvs: [Option<ID3D11ShaderResourceView>; 2] = [None, None];
                    self.context.PSSetShaderResources(0, Some(&null_srvs));
                    let _ = host.swap_chain.Present(0, DXGI_PRESENT_DO_NOT_WAIT);
                }
                any_rendered = true;
            }
        }

        if any_rendered {
            let _ = unsafe { self.dcomp.Commit() };
        }
        Ok(any_rendered)
    }

    fn run_kawase_blur(
        &self,
        src_srv: &ID3D11ShaderResourceView,
        src_w: u32,
        src_h: u32,
        pyr: &MonitorBlurPyramid,
        blur_radius: f32,
    ) {
        let offset = (blur_radius / 18.0).clamp(0.4, 3.0);
        unsafe {
            self.context
                .IASetPrimitiveTopology(D3D_PRIMITIVE_TOPOLOGY_TRIANGLELIST);
            self.context.VSSetShader(&self.vs_fullscreen, None);
            self.context
                .PSSetSamplers(0, Some(&[Some(self.sampler.clone())]));
            self.context
                .PSSetConstantBuffers(0, Some(&[Some(self.cb_kawase.clone())]));
            self.context.PSSetShader(&self.ps_kawase_down, None);

            // Downsample: src -> level 0 -> level 1 -> level 2
            let mut prev_srv = src_srv.clone();
            let mut prev_w = src_w;
            let mut prev_h = src_h;
            for lvl in &pyr.levels {
                let cdata = KawaseCBuffer {
                    texel_size: [1.0 / (prev_w.max(1) as f32), 1.0 / (prev_h.max(1) as f32)],
                    offset,
                    _pad: 0.0,
                };
                self.context.UpdateSubresource(
                    &self.cb_kawase,
                    0,
                    None,
                    &cdata as *const _ as *const _,
                    0,
                    0,
                );
                self.context
                    .OMSetRenderTargets(Some(&[Some(lvl.rtv.clone())]), None);
                let vp = D3D11_VIEWPORT {
                    TopLeftX: 0.0,
                    TopLeftY: 0.0,
                    Width: lvl.width as f32,
                    Height: lvl.height as f32,
                    MinDepth: 0.0,
                    MaxDepth: 1.0,
                };
                self.context.RSSetViewports(Some(&[vp]));
                self.context
                    .PSSetShaderResources(0, Some(&[Some(prev_srv.clone())]));
                self.context.Draw(3, 0);
                let null_srv: [Option<ID3D11ShaderResourceView>; 1] = [None];
                self.context.PSSetShaderResources(0, Some(&null_srv));
                prev_srv = lvl.srv.clone();
                prev_w = lvl.width;
                prev_h = lvl.height;
            }

            // Upsample: level 2 -> level 1 -> level 0
            self.context.PSSetShader(&self.ps_kawase_up, None);
            for i in (1..pyr.levels.len()).rev() {
                let src_lvl = &pyr.levels[i];
                let dst_lvl = &pyr.levels[i - 1];
                let cdata = KawaseCBuffer {
                    texel_size: [
                        1.0 / (src_lvl.width.max(1) as f32),
                        1.0 / (src_lvl.height.max(1) as f32),
                    ],
                    offset,
                    _pad: 0.0,
                };
                self.context.UpdateSubresource(
                    &self.cb_kawase,
                    0,
                    None,
                    &cdata as *const _ as *const _,
                    0,
                    0,
                );
                self.context
                    .OMSetRenderTargets(Some(&[Some(dst_lvl.rtv.clone())]), None);
                let vp = D3D11_VIEWPORT {
                    TopLeftX: 0.0,
                    TopLeftY: 0.0,
                    Width: dst_lvl.width as f32,
                    Height: dst_lvl.height as f32,
                    MinDepth: 0.0,
                    MaxDepth: 1.0,
                };
                self.context.RSSetViewports(Some(&[vp]));
                self.context
                    .PSSetShaderResources(0, Some(&[Some(src_lvl.srv.clone())]));
                self.context.Draw(3, 0);
                let null_srv: [Option<ID3D11ShaderResourceView>; 1] = [None];
                self.context.PSSetShaderResources(0, Some(&null_srv));
            }
        }
    }
}

fn create_cbuffer(device: &ID3D11Device, byte_width: usize) -> Result<ID3D11Buffer, String> {
    let aligned = ((byte_width + 15) / 16) * 16;
    let desc = D3D11_BUFFER_DESC {
        ByteWidth: aligned as u32,
        Usage: D3D11_USAGE_DEFAULT,
        BindFlags: D3D11_BIND_CONSTANT_BUFFER.0 as u32,
        ..Default::default()
    };
    let mut buf = None;
    unsafe { device.CreateBuffer(&desc, None, Some(&mut buf)) }
        .map_err(|e| format!("CreateBuffer(cbuffer) failed: {e}"))?;
    buf.ok_or_else(|| "CreateBuffer returned null".to_string())
}

pub fn monitor_rect_for_hmonitor(hmonitor: isize) -> RECT {
    let mut info = MONITORINFO {
        cbSize: std::mem::size_of::<MONITORINFO>() as u32,
        ..Default::default()
    };
    if unsafe { GetMonitorInfoW(HMONITOR(hmonitor as *mut _), &mut info) }.as_bool() {
        info.rcMonitor
    } else {
        RECT {
            left: 0,
            top: 0,
            right: 1920,
            bottom: 1080,
        }
    }
}
