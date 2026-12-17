//! Windows 11 FSR Ray Regeneration runtime gate (`LARP_FSR_RAY_REGEN`, default `Off`).
//!
//! Gates FidelityFX Ray Regeneration on Windows 11 (build >= 22000) and
//! AMD RDNA 4 / supported AMD hardware with an available FSR 4 upscaler
//! runtime and active ray tracing, falling back cleanly to standard RT
//! denoising if unavailable.

use std::ffi::c_void;
use std::sync::OnceLock;
use std::sync::atomic::{AtomicBool, AtomicU8, AtomicU64, Ordering};

pub(crate) const SWITCH: &str = "LARP_FSR_RAY_REGEN";
const WIN11_BUILD: u32 = 22_000;
const ACTIVE_FRAME_WINDOW: u64 = 4;

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub(crate) enum Gate {
    Disabled,
    Enabled,
    Fallback(&'static str),
}

/// Lock-free snapshot of Ray Regeneration runtime status for overlays and diagnostics.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub struct RuntimeStatus {
    pub requested: bool,
    pub eligible: bool,
    pub active: bool,
    pub gate_reason: Option<&'static str>,
}

static SETTING: AtomicBool = AtomicBool::new(false);
static FSR4_LISTED: AtomicBool = AtomicBool::new(false);
static FSR4_CONTEXT: AtomicBool = AtomicBool::new(false);
static LAST_ACTIVE_STAMP: AtomicU64 = AtomicU64::new(0);
static LOGGED_GATE: AtomicU8 = AtomicU8::new(0);

pub(crate) fn parse_requested(raw: Option<&str>) -> bool {
    matches!(
        raw.map(str::trim).map(str::to_ascii_lowercase).as_deref(),
        Some("1" | "on" | "true" | "yes")
    )
}

pub fn forced() -> Option<bool> {
    static FORCED: OnceLock<Option<bool>> = OnceLock::new();
    *FORCED.get_or_init(|| {
        let raw = std::env::var(SWITCH).ok();
        match raw.as_deref().map(str::trim).map(str::to_ascii_lowercase).as_deref() {
            Some("0" | "off" | "false" | "no") => Some(false),
            Some("1" | "on" | "true" | "yes") => Some(true),
            _ => None,
        }
    })
}

pub fn set(on: Option<bool>) {
    let want = on.unwrap_or(false);
    let prev = SETTING.swap(want, Ordering::Relaxed);
    if !want && forced().is_none() {
        LAST_ACTIVE_STAMP.store(0, Ordering::Relaxed);
    }
    if prev != want {
        tracing::info!(
            requested = want,
            forced = ?forced(),
            "ray regeneration: live setting updated"
        );
    }
}

pub fn is_requested() -> bool {
    forced().unwrap_or_else(|| SETTING.load(Ordering::Relaxed))
}

pub(crate) fn decide(
    requested: bool,
    win11: bool,
    supported_amd_hw: bool,
    fsr_ready: bool,
) -> Gate {
    if !requested {
        return Gate::Disabled;
    }
    if !win11 {
        return Gate::Fallback("requires Windows 11 (build >= 22000)");
    }
    if !supported_amd_hw {
        return Gate::Fallback("requires AMD RDNA 4 / supported AMD hardware");
    }
    if !fsr_ready {
        return Gate::Fallback("FidelityFX FSR 4 runtime unavailable");
    }
    Gate::Enabled
}

pub(crate) fn has_denoiser_dll() -> bool {
    !crate::ffx::versions(crate::ffx::CREATE_DENOISER).is_empty()
}

pub(crate) fn compute_status(
    requested: bool,
    win11: bool,
    supported_amd_hw: bool,
    fsr4_ready: bool,
    rt_active: bool,
    denoiser_dispatched: bool,
    denoiser_dll_present: bool,
) -> RuntimeStatus {
    let gate_reason = if !win11 {
        Some("Win11")
    } else if !supported_amd_hw {
        Some("RDNA 4")
    } else if !fsr4_ready {
        Some("FSR 4")
    } else if !rt_active {
        Some("RT off")
    } else if !denoiser_dispatched {
        if denoiser_dll_present {
            Some("lighting.hlsl only (FFX denoiser unused)")
        } else {
            Some("lighting.hlsl only (no denoiser DLL)")
        }
    } else {
        None
    };
    let eligible = gate_reason.is_none();
    let active = requested && eligible && denoiser_dispatched;
    RuntimeStatus {
        requested,
        eligible,
        active,
        gate_reason,
    }
}

#[repr(C)]
struct OsVersionInfoW {
    dw_os_version_info_size: u32,
    dw_major_version: u32,
    dw_minor_version: u32,
    dw_build_number: u32,
    dw_platform_id: u32,
    sz_csd_version: [u16; 128],
}

/// Queries Windows OS build via `ntdll.dll!RtlGetVersion` (unshimmed by app manifests).
pub(crate) fn is_windows_11() -> bool {
    static WIN11: OnceLock<bool> = OnceLock::new();
    *WIN11.get_or_init(|| {
        use windows_sys::Win32::System::LibraryLoader::{GetModuleHandleW, GetProcAddress};
        // SAFETY: `ntdll.dll` is always loaded in Win32 processes and `RtlGetVersion`
        // accepts a sized `OSVERSIONINFOW` struct.
        unsafe {
            let ntdll: Vec<u16> = "ntdll.dll\0".encode_utf16().collect();
            let module = GetModuleHandleW(ntdll.as_ptr());
            if module.is_null() {
                return false;
            }
            let Some(proc) = GetProcAddress(module, c"RtlGetVersion".as_ptr().cast()) else {
                return false;
            };
            let rtl_get_version: unsafe extern "system" fn(*mut c_void) -> i32 =
                std::mem::transmute(proc);
            let mut info = OsVersionInfoW {
                dw_os_version_info_size: size_of::<OsVersionInfoW>() as u32,
                dw_major_version: 0,
                dw_minor_version: 0,
                dw_build_number: 0,
                dw_platform_id: 0,
                sz_csd_version: [0; 128],
            };
            if rtl_get_version((&raw mut info).cast()) != 0 {
                return false;
            }
            info.dw_major_version > 10
                || (info.dw_major_version == 10 && info.dw_build_number >= WIN11_BUILD)
        }
    })
}

fn has_fsr4_provider() -> bool {
    crate::ffx::versions(crate::ffx::CREATE_UPSCALE)
        .iter()
        .any(|(_, name)| name.starts_with("4."))
}

pub(crate) fn set_fsr4_context(is_fsr4: bool) {
    FSR4_CONTEXT.store(is_fsr4, Ordering::Relaxed);
}

/// Evaluates live F10/env request against OS, GPU architecture, and FidelityFX readiness.
/// Falls back safely to standard RT denoising if any requirement is unmet.
pub(crate) fn evaluate() -> bool {
    let requested = is_requested();
    let win11 = is_windows_11();
    let fsr4_listed = crate::fsr::ready() && has_fsr4_provider();
    FSR4_LISTED.store(fsr4_listed, Ordering::Relaxed);
    let supported_amd = crate::amdgen::is_rdna4() || (crate::amdgen::is_amd() && fsr4_listed);
    let fsr_ready = crate::fsr::ready() && (FSR4_CONTEXT.load(Ordering::Relaxed) || fsr4_listed);

    let gate = decide(requested, win11, supported_amd, fsr_ready);
    let enabled = gate == Gate::Enabled;
    let code = match gate {
        Gate::Disabled => 1,
        Gate::Enabled => 2,
        Gate::Fallback(_) => 3,
    };
    if LOGGED_GATE.swap(code, Ordering::Relaxed) != code {
        match gate {
            Gate::Disabled => {
                tracing::debug!("ray regeneration: off ({SWITCH} unset/off; standard RT denoising)");
            }
            Gate::Enabled => {
                tracing::info!("ray regeneration: enabled (Win11 + AMD RDNA 4 / FSR 4)");
            }
            Gate::Fallback(why) => {
                tracing::warn!(
                    reason = why,
                    "ray regeneration: unavailable ({why}); falling back to standard RT denoising"
                );
            }
        }
    }
    enabled
}

/// Per-frame hook invoked after an FSR dispatch.
/// `amd_fidelityfx_denoiser_dx12.dll` (`FFX_API_EFFECT_ID_DENOISER`) is not dispatched
/// in `ffx.rs`/`fsr.rs` (only the `lighting.hlsl` filter runs), so `LAST_ACTIVE_STAMP`
/// remains 0 rather than falsely reporting active FidelityFX Ray Regeneration.
pub(crate) fn on_fsr_dispatch() -> bool {
    LAST_ACTIVE_STAMP.store(0, Ordering::Relaxed);
    false
}

fn runtime_status_with_stamp(_frame_stamp: u64) -> RuntimeStatus {
    let requested = is_requested();
    let win11 = is_windows_11();
    let fsr4_listed = FSR4_LISTED.load(Ordering::Relaxed);
    let fsr4_context = FSR4_CONTEXT.load(Ordering::Relaxed);
    let supported_amd = crate::amdgen::is_rdna4() || (crate::amdgen::is_amd() && fsr4_listed);
    let fsr4_ready = crate::fsr::ready() && (fsr4_context || fsr4_listed);
    let (rt_builds, rt_ready) = crate::rt::activity();
    let rt_active = rt_ready && rt_builds > 0;
    let _ = ACTIVE_FRAME_WINDOW;
    let denoiser_dispatched = LAST_ACTIVE_STAMP.load(Ordering::Relaxed) != 0;
    compute_status(
        requested,
        win11,
        supported_amd,
        fsr4_ready,
        rt_active,
        denoiser_dispatched,
        has_denoiser_dll(),
    )
}

/// Lock-free runtime status query safe to call on the render thread and from F9 overlay.
pub fn runtime_status() -> RuntimeStatus {
    runtime_status_with_stamp(crate::queue::presented().saturating_add(1))
}

#[allow(dead_code)]
pub fn active() -> bool {
    runtime_status().active
}

#[allow(dead_code)]
pub fn status() -> String {
    let s = runtime_status();
    if !s.requested {
        "Ray Regeneration: off (standard RT denoising).".to_owned()
    } else if s.active {
        "Ray Regeneration: active (FidelityFX Denoiser DLL).".to_owned()
    } else {
        format!(
            "Ray Regeneration: inactive ({}; standard/lighting.hlsl filtering).",
            s.gate_reason.unwrap_or("denoiser not dispatched")
        )
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn defaults_off_and_gates_on_win11_rdna4_and_fsr4() {
        assert!(!parse_requested(None));
        assert!(!parse_requested(Some("")));
        assert!(!parse_requested(Some("0")));
        assert!(!parse_requested(Some("off")));
        assert!(parse_requested(Some("1")));
        assert!(parse_requested(Some("on")));
        assert!(parse_requested(Some("TRUE")));

        assert_eq!(decide(false, true, true, true), Gate::Disabled);
        assert!(matches!(decide(true, false, true, true), Gate::Fallback(_)));
        assert!(matches!(decide(true, true, false, true), Gate::Fallback(_)));
        assert!(matches!(decide(true, true, true, false), Gate::Fallback(_)));
        assert_eq!(decide(true, true, true, true), Gate::Enabled);
    }

    #[test]
    fn runtime_status_never_fakes_active_without_denoiser_dispatch() {
        let off = compute_status(false, true, true, true, true, false, false);
        assert_eq!(
            off,
            RuntimeStatus {
                requested: false,
                eligible: false,
                active: false,
                gate_reason: Some("lighting.hlsl only (no denoiser DLL)"),
            }
        );

        let gated_rt = compute_status(true, true, true, true, false, false, false);
        assert_eq!(
            gated_rt,
            RuntimeStatus {
                requested: true,
                eligible: false,
                active: false,
                gate_reason: Some("RT off"),
            }
        );

        let gated_hw = compute_status(true, true, false, true, true, false, false);
        assert_eq!(gated_hw.gate_reason, Some("RDNA 4"));
        assert!(!gated_hw.eligible);
        assert!(!gated_hw.active);

        let no_dispatch_dll = compute_status(true, true, true, true, true, false, true);
        assert!(!no_dispatch_dll.eligible);
        assert!(!no_dispatch_dll.active);
        assert_eq!(no_dispatch_dll.gate_reason, Some("lighting.hlsl only (FFX denoiser unused)"));

        let no_dispatch_no_dll = compute_status(true, true, true, true, true, false, false);
        assert!(!no_dispatch_no_dll.eligible);
        assert!(!no_dispatch_no_dll.active);
        assert_eq!(no_dispatch_no_dll.gate_reason, Some("lighting.hlsl only (no denoiser DLL)"));

        let active = compute_status(true, true, true, true, true, true, true);
        assert_eq!(
            active,
            RuntimeStatus {
                requested: true,
                eligible: true,
                active: true,
                gate_reason: None,
            }
        );
    }

    #[test]
    fn live_setting_toggles_requested_without_restart() {
        set(None);
        assert!(!is_requested());
        set(Some(true));
        assert!(is_requested());
        set(Some(false));
        assert!(!is_requested());
    }
}
