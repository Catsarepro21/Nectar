use std::ffi::c_void;
use std::marker::PhantomData;
use windows::core::{HRESULT, PWSTR};
use windows::Win32::System::Com::StructuredStorage::{
    PropVariantClear, PropVariantToStringAlloc, PROPVARIANT,
};
use windows::Win32::System::Com::{
    CoInitializeEx, CoTaskMemFree, CoUninitialize, COINIT, COINIT_APARTMENTTHREADED,
    COINIT_MULTITHREADED,
};

unsafe fn co_uninitialize() {
    CoUninitialize();
}

unsafe fn co_task_mem_free(ptr: *mut c_void) {
    CoTaskMemFree(Some(ptr as *const c_void));
}

/// RAII guard for COM apartment initialization on the current thread.
///
/// Calls `CoUninitialize` on drop only when `CoInitializeEx` returned an `Ok`
/// HRESULT (`S_OK` or `S_FALSE`), avoiding premature teardown of an existing
/// apartment on `RPC_E_CHANGED_MODE`.
///
/// Strictly `!Send` and `!Sync` so it cannot cross thread boundaries.
pub struct ComGuard {
    initialized: bool,
    uninit: unsafe fn(),
    _not_send_sync: PhantomData<*mut ()>,
}

impl ComGuard {
    /// Initializes COM with `COINIT_MULTITHREADED` on the current thread.
    pub fn init_mta() -> Self {
        Self::init(COINIT_MULTITHREADED)
    }

    /// Initializes COM with `COINIT_APARTMENTTHREADED` on the current thread.
    #[allow(dead_code)]
    pub fn init_sta() -> Self {
        Self::init(COINIT_APARTMENTTHREADED)
    }

    fn init(coinit: COINIT) -> Self {
        let hr = unsafe { CoInitializeEx(None, coinit) };
        Self::from_hresult_with_uninit(hr, co_uninitialize)
    }

    fn from_hresult_with_uninit(hr: HRESULT, uninit: unsafe fn()) -> Self {
        Self {
            initialized: hr.is_ok(),
            uninit,
            _not_send_sync: PhantomData,
        }
    }
}

impl Drop for ComGuard {
    fn drop(&mut self) {
        if self.initialized {
            unsafe { (self.uninit)() };
        }
    }
}

/// RAII guard for memory allocated on the COM task allocator (`CoTaskMemAlloc`).
///
/// Frees the non-null pointer via `CoTaskMemFree` when dropped.
pub struct CoTaskMemGuard {
    ptr: *mut c_void,
    releaser: unsafe fn(*mut c_void),
    _not_send_sync: PhantomData<*mut ()>,
}

impl CoTaskMemGuard {
    /// Wraps a raw COM task-allocated pointer to be freed on drop.
    #[allow(dead_code)]
    pub fn from_raw(ptr: *mut c_void) -> Self {
        Self::with_releaser(ptr, co_task_mem_free)
    }

    /// Wraps a `PWSTR` returned by a COM/Shell API to be freed on drop.
    pub fn from_pwstr(pwstr: PWSTR) -> Self {
        Self::with_releaser(pwstr.0 as *mut c_void, co_task_mem_free)
    }

    fn with_releaser(ptr: *mut c_void, releaser: unsafe fn(*mut c_void)) -> Self {
        Self {
            ptr,
            releaser,
            _not_send_sync: PhantomData,
        }
    }

    /// Returns the wrapped pointer as a `PWSTR`.
    pub fn as_pwstr(&self) -> PWSTR {
        PWSTR(self.ptr as *mut u16)
    }
}

impl Drop for CoTaskMemGuard {
    fn drop(&mut self) {
        if !self.ptr.is_null() {
            unsafe { (self.releaser)(self.ptr) };
        }
    }
}

/// RAII guard for a Win32 `PROPVARIANT` value that calls `PropVariantClear` on drop.
pub struct PropVariantGuard {
    value: PROPVARIANT,
    _not_send_sync: PhantomData<*mut ()>,
}

impl PropVariantGuard {
    /// Takes ownership of `value` and clears it with `PropVariantClear` on drop.
    pub fn new(value: PROPVARIANT) -> Self {
        Self {
            value,
            _not_send_sync: PhantomData,
        }
    }

    /// Borrows the underlying `PROPVARIANT`.
    pub fn as_ref(&self) -> &PROPVARIANT {
        &self.value
    }
}

impl Drop for PropVariantGuard {
    fn drop(&mut self) {
        unsafe {
            let _ = PropVariantClear(&mut self.value);
        }
    }
}

/// Extracts a Rust `String` from a `PROPVARIANT` via `PropVariantToStringAlloc`,
/// guaranteeing both `CoTaskMemFree` on the allocated `PWSTR` and `PropVariantClear`
/// on the source `PROPVARIANT` across all exit paths.
pub fn prop_variant_to_string(value: PROPVARIANT) -> Option<String> {
    let prop_guard = PropVariantGuard::new(value);
    let pwstr = unsafe { PropVariantToStringAlloc(prop_guard.as_ref()) }.ok()?;
    let str_guard = CoTaskMemGuard::from_pwstr(pwstr);
    if str_guard.as_pwstr().is_null() {
        return None;
    }
    Some(unsafe { String::from_utf16_lossy(str_guard.as_pwstr().as_wide()) })
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::cell::Cell;
    use windows::Win32::Foundation::{RPC_E_CHANGED_MODE, S_FALSE, S_OK};

    thread_local! {
        static UNINIT_CALLS: Cell<usize> = const { Cell::new(0) };
        static RELEASE_CALLS: Cell<usize> = const { Cell::new(0) };
        static LAST_RELEASED_PTR: Cell<usize> = const { Cell::new(0) };
    }

    unsafe fn mock_uninit() {
        UNINIT_CALLS.with(|c| c.set(c.get() + 1));
    }

    unsafe fn mock_release(ptr: *mut c_void) {
        RELEASE_CALLS.with(|c| c.set(c.get() + 1));
        LAST_RELEASED_PTR.with(|p| p.set(ptr as usize));
    }

    // Compile-time static assertion that ComGuard implements neither Send nor Sync.
    // If ComGuard ever implements Send or Sync, method resolution becomes ambiguous
    // and fails to compile.
    trait AmbiguousIfSend<A> {
        fn assert_not_send() {}
    }
    impl<T: ?Sized> AmbiguousIfSend<()> for T {}
    impl<T: ?Sized + Send> AmbiguousIfSend<u8> for T {}

    trait AmbiguousIfSync<A> {
        fn assert_not_sync() {}
    }
    impl<T: ?Sized> AmbiguousIfSync<()> for T {}
    impl<T: ?Sized + Sync> AmbiguousIfSync<u8> for T {}

    const _: fn() = || {
        <ComGuard as AmbiguousIfSend<_>>::assert_not_send();
        <ComGuard as AmbiguousIfSync<_>>::assert_not_sync();
    };

    #[test]
    fn com_guard_skips_uninit_on_rpc_e_changed_mode() {
        UNINIT_CALLS.with(|c| c.set(0));
        {
            let _guard = ComGuard::from_hresult_with_uninit(RPC_E_CHANGED_MODE, mock_uninit);
        }
        assert_eq!(UNINIT_CALLS.with(|c| c.get()), 0);
    }

    #[test]
    fn com_guard_calls_uninit_once_on_s_ok() {
        UNINIT_CALLS.with(|c| c.set(0));
        {
            let _guard = ComGuard::from_hresult_with_uninit(S_OK, mock_uninit);
        }
        assert_eq!(UNINIT_CALLS.with(|c| c.get()), 1);
    }

    #[test]
    fn com_guard_calls_uninit_once_on_s_false() {
        UNINIT_CALLS.with(|c| c.set(0));
        {
            let _guard = ComGuard::from_hresult_with_uninit(S_FALSE, mock_uninit);
        }
        assert_eq!(UNINIT_CALLS.with(|c| c.get()), 1);
    }

    #[test]
    fn co_task_mem_guard_releases_on_normal_exit() {
        RELEASE_CALLS.with(|c| c.set(0));
        LAST_RELEASED_PTR.with(|p| p.set(0));
        let sentinel = 0x1234usize as *mut c_void;
        {
            let _guard = CoTaskMemGuard::with_releaser(sentinel, mock_release);
        }
        assert_eq!(RELEASE_CALLS.with(|c| c.get()), 1);
        assert_eq!(LAST_RELEASED_PTR.with(|p| p.get()), 0x1234usize);
    }

    #[test]
    fn co_task_mem_guard_releases_on_early_return() {
        RELEASE_CALLS.with(|c| c.set(0));
        LAST_RELEASED_PTR.with(|p| p.set(0));
        fn helper() -> Option<u32> {
            let _guard = CoTaskMemGuard::with_releaser(0x5678usize as *mut c_void, mock_release);
            let nothing: Option<u32> = None;
            let val = nothing?;
            Some(val)
        }
        assert_eq!(helper(), None);
        assert_eq!(RELEASE_CALLS.with(|c| c.get()), 1);
        assert_eq!(LAST_RELEASED_PTR.with(|p| p.get()), 0x5678usize);
    }

    #[test]
    fn co_task_mem_guard_releases_on_panic_unwind() {
        RELEASE_CALLS.with(|c| c.set(0));
        LAST_RELEASED_PTR.with(|p| p.set(0));
        let res = std::panic::catch_unwind(|| {
            let _guard = CoTaskMemGuard::with_releaser(0x9ABCusize as *mut c_void, mock_release);
            panic!("simulated failure");
        });
        assert!(res.is_err());
        assert_eq!(RELEASE_CALLS.with(|c| c.get()), 1);
        assert_eq!(LAST_RELEASED_PTR.with(|p| p.get()), 0x9ABCusize);
    }

    #[test]
    fn co_task_mem_guard_skips_null_pointer() {
        RELEASE_CALLS.with(|c| c.set(0));
        {
            let _guard = CoTaskMemGuard::with_releaser(std::ptr::null_mut(), mock_release);
        }
        assert_eq!(RELEASE_CALLS.with(|c| c.get()), 0);
    }
}
