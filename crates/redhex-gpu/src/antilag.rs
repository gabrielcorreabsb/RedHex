//! AMD Radeon Anti-Lag 2 (`REDHEX_ANTILAG2=1`, off by default): asks the AMD
//! driver (`amdxc64.dll`, `AmdExtD3DCreateInterface`) to pace frame starts right
//! before input polling. Ported from `eikkapine/jaxe` snapshot `amd` `09023980`.
//! Automatically disabled when FidelityFX frame generation is active, and a
//! silent no-op (logged once) when the AMD driver extension is unavailable.

use std::ffi::c_void;
use std::sync::OnceLock;

use windows::core::{GUID, HRESULT, Interface};

/// `IAmdExtAntiLagApi` (`44085fbe-e839-40c5-bf38-0ebc5ab4d0a6`).
const IID_ANTI_LAG: GUID = GUID::from_u128(0x44085fbe_e839_40c5_bf38_0ebc5ab4d0a6);

/// SDK `APIData_v1`: 32 bytes.
#[repr(C)]
struct ApiDataV1 {
    size: u32,
    version: u32,
    /// 1: on, 2: off.
    mode: u32,
    control: *const u8,
    control_len: u32,
    max_fps: u32,
}
const _: () = assert!(size_of::<ApiDataV1>() == 32);

/// `IUnknown` + `Update`.
#[repr(C)]
struct Vtbl {
    _query: usize,
    _add_ref: usize,
    release: unsafe extern "system" fn(this: *mut c_void) -> u32,
    update: unsafe extern "system" fn(this: *mut c_void, data: *mut c_void) -> HRESULT,
}

struct Api(*mut c_void);
// SAFETY: driver interface is invoked serially at frame_start(), matching SDK rules.
unsafe impl Send for Api {}
// SAFETY: synchronized via OnceLock and single-frame-origin serialization.
unsafe impl Sync for Api {}

impl Api {
    fn update(&self, data: *mut c_void) -> HRESULT {
        // SAFETY: live interface returned by AmdExtD3DCreateInterface; first word is its vtable.
        unsafe {
            let vtbl = *(self.0 as *const *const Vtbl);
            ((*vtbl).update)(self.0, data)
        }
    }
}

impl Drop for Api {
    fn drop(&mut self) {
        // SAFETY: `Api` owns the one reference AmdExtD3DCreateInterface handed
        // out; releasing it once here frees an interface `create()` refused.
        unsafe {
            let vtbl = *(self.0 as *const *const Vtbl);
            ((*vtbl).release)(self.0);
        }
    }
}

pub(crate) fn parse_wanted(setting: Option<&str>) -> bool {
    setting.is_some_and(|v| v.trim() == "1")
}

pub(crate) fn should_run(wanted: bool, fg_enabled: bool) -> bool {
    wanted && !fg_enabled
}

fn wanted() -> bool {
    static ON: OnceLock<bool> = OnceLock::new();
    *ON.get_or_init(|| parse_wanted(std::env::var("REDHEX_ANTILAG2").ok().as_deref()))
}

/// Created once on the host device; `None` when FG is enabled or the driver lacks support.
fn api() -> Option<&'static Api> {
    static API: OnceLock<Option<Api>> = OnceLock::new();
    API.get_or_init(|| {
        if crate::framegen::enabled() {
            tracing::info!("Anti-Lag 2 skipped while frame generation is enabled (REDHEX_ANTILAG2=1 ignored)");
            return None;
        }
        let device = crate::host::host().map(|h| h.device.clone())?;
        let made = create(&device);
        match &made {
            Ok(_) => tracing::info!("Anti-Lag 2 active (REDHEX_ANTILAG2=1)"),
            Err(why) => tracing::info!("Anti-Lag 2 requested but unavailable: {why}"),
        }
        made.ok()
    })
    .as_ref()
}

fn create(device: &windows::Win32::Graphics::Direct3D12::ID3D12Device) -> Result<Api, String> {
    use windows::Win32::System::LibraryLoader::{GetModuleHandleA, GetProcAddress};
    use windows::core::s;
    type Create = unsafe extern "system" fn(
        outer: *mut c_void,
        riid: *const GUID,
        out: *mut *mut c_void,
    ) -> HRESULT;
    // SAFETY: queries already-loaded AMD D3D12 user-mode driver DLL.
    let module = unsafe { GetModuleHandleA(s!("amdxc64.dll")) }
        .map_err(|_| "amdxc64.dll not loaded".to_owned())?;
    // SAFETY: resolves documented AMD extension factory export.
    let proc = unsafe { GetProcAddress(module, s!("AmdExtD3DCreateInterface")) }
        .ok_or_else(|| "driver does not export AmdExtD3DCreateInterface".to_owned())?;
    // SAFETY: matches AMD Anti-Lag 2 SDK factory signature.
    let create_fn: Create = unsafe { std::mem::transmute(proc) };
    let mut out = std::ptr::null_mut();
    // SAFETY: host D3D12 device passed as outer IUnknown; out is local stack storage.
    let hr = unsafe { create_fn(device.as_raw(), &IID_ANTI_LAG, &mut out) };
    if hr.is_err() || out.is_null() {
        return Err(format!("driver returned no IAmdExtAntiLagApi ({hr:?})"));
    }
    let api = Api(out);
    let mut data = ApiDataV1 {
        size: 32,
        version: 1,
        mode: 1,
        control: std::ptr::null(),
        control_len: 0,
        max_fps: 0,
    };
    let hr = api.update((&raw mut data).cast());
    if hr.is_err() {
        return Err(format!("driver refused Anti-Lag 2 initialization ({hr:?})"));
    }
    Ok(api)
}

/// Per-frame update at the title's frame origin before input polling.
pub(crate) fn frame_start() {
    if !should_run(wanted(), crate::framegen::enabled()) {
        return;
    }
    if let Some(api) = api() {
        let _ = api.update(std::ptr::null_mut());
    }
}

#[cfg(test)]
mod tests {
    use super::{parse_wanted, should_run};

    #[test]
    fn antilag2_gating_defaults_off_and_yields_to_framegen() {
        assert!(!parse_wanted(None));
        assert!(!parse_wanted(Some("0")));
        assert!(!parse_wanted(Some("true")));
        assert!(parse_wanted(Some("1")));

        assert!(!should_run(false, false));
        assert!(!should_run(false, true));
        assert!(should_run(true, false));
        assert!(!should_run(true, true));
    }
}
