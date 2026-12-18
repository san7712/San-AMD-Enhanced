//! Environment-variable feature flags for GPU CPU-overhead optimizations.
//! Every optimization defaults to ON; set `<FLAG>=0` or `<FLAG>=off` to
//! disable it for A/B testing without rebuilding.

use std::sync::OnceLock;

#[inline]
pub(crate) fn flag_on(val: Option<&std::ffi::OsStr>) -> bool {
    val.is_none_or(|v| {
        let s = v.to_string_lossy();
        !matches!(
            s.trim().to_ascii_lowercase().as_str(),
            "0" | "off" | "false" | "no"
        )
    })
}

#[inline]
pub(crate) fn env_bool(cell: &OnceLock<bool>, var: &str, label: &str) -> bool {
    *cell.get_or_init(|| {
        let on = flag_on(std::env::var_os(var).as_deref());
        tracing::info!(on, "perf: {label} ({var})");
        on
    })
}

#[inline]
pub(crate) fn fast_heap_tables() -> bool {
    static ON: OnceLock<bool> = OnceLock::new();
    env_bool(&ON, "LARP_FAST_HEAP_TABLES", "fast heap table cache")
}

#[inline]
pub(crate) fn opt_copy_batch() -> bool {
    static ON: OnceLock<bool> = OnceLock::new();
    env_bool(&ON, "LARP_OPT_COPY_BATCH", "copy-upload batching & coalescing")
}

#[inline]
pub(crate) fn opt_view_mirror() -> bool {
    static ON: OnceLock<bool> = OnceLock::new();
    env_bool(&ON, "LARP_OPT_VIEW_MIRROR", "descriptor view mirror fast path")
}

#[inline]
pub(crate) fn opt_list_reuse() -> bool {
    static ON: OnceLock<bool> = OnceLock::new();
    env_bool(&ON, "LARP_OPT_LIST_REUSE", "command-list reset/recycle fast path")
}

#[inline]
pub(crate) fn opt_release_held() -> bool {
    static ON: OnceLock<bool> = OnceLock::new();
    env_bool(
        &ON,
        "LARP_OPT_RELEASE_HELD",
        "non-blocking release_held + bounded COM reaper",
    )
}

#[inline]
pub(crate) fn opt_copy_on_graphics() -> bool {
    static ON: OnceLock<bool> = OnceLock::new();
    *ON.get_or_init(|| {
        let on = std::env::var_os("LARP_COPY_ON_GRAPHICS")
            .is_some_and(|v| v == "1" || v.eq_ignore_ascii_case("on"));
        tracing::info!(
            on,
            "perf: inline buffer uploads on graphics queue (LARP_COPY_ON_GRAPHICS)"
        );
        on
    })
}

#[inline]
pub(crate) fn opt_skip_empty_lists() -> bool {
    static ON: OnceLock<bool> = OnceLock::new();
    *ON.get_or_init(|| {
        let on = std::env::var_os("LARP_SKIP_EMPTY_LISTS")
            .or_else(|| std::env::var_os("LARP_OPT_SKIP_UNTOUCHED_LISTS"))
            .is_none_or(|v| {
                let s = v.to_string_lossy();
                !matches!(s.trim().to_ascii_lowercase().as_str(), "0" | "off" | "false" | "no")
            });
        tracing::info!(
            on,
            "perf: skip submitting untouched empty command lists (LARP_SKIP_EMPTY_LISTS)"
        );
        on
    })
}

#[inline]
pub(crate) fn root_share() -> bool {
    static ON: OnceLock<bool> = OnceLock::new();
    env_bool(&ON, "LARP_ROOT_SHARE", "share host root signatures by serialized blob")
}

#[inline]
pub(crate) fn draw_dedup() -> bool {
    static ON: OnceLock<bool> = OnceLock::new();
    env_bool(&ON, "LARP_DRAW_DEDUP", "draw state, root-constant delta, and refresh deduplication")
}

#[inline]
pub(crate) fn picks_same() -> bool {
    static ON: OnceLock<bool> = OnceLock::new();
    env_bool(&ON, "LARP_PICKS_SAME", "leave unchanged buffer-view picks in place")
}

#[inline]
pub(crate) fn bind_fast() -> bool {
    static ON: OnceLock<bool> = OnceLock::new();
    env_bool(&ON, "LARP_BIND_FAST", "per-list pipeline note and COM-keep deduplication")
}

#[inline]
pub(crate) fn heap_pass_claim() -> bool {
    static ON: OnceLock<bool> = OnceLock::new();
    env_bool(
        &ON,
        "LARP_HEAP_PASS_CLAIM",
        "atomic heap-pass frame claim before HEAP_PICKS lock (#5664)",
    )
}

#[inline]
pub(crate) fn fast_heap_pass() -> bool {
    static ON: OnceLock<bool> = OnceLock::new();
    env_bool(
        &ON,
        "LARP_FAST_HEAP_PASS",
        "incremental Picks tracking (by_entry, WatchIndex, spans_vec)",
    )
}

#[inline]
#[cfg_attr(feature = "diagnostics", allow(dead_code))]
pub(crate) fn heap_held_snap() -> bool {
    static ON: OnceLock<bool> = OnceLock::new();
    env_bool(
        &ON,
        "LARP_HEAP_HELD_SNAP",
        "64-bucket COW HeapHeldSet snapshot in heap_buffers",
    )
}

#[inline]
pub(crate) fn wddm_batch() -> bool {
    static ON: OnceLock<bool> = OnceLock::new();
    env_bool(
        &ON,
        "LARP_WDDM_BATCH",
        "batch graphics prelude lists into ExecuteCommandLists (Loom C63)",
    )
}

#[inline]
pub(crate) fn upload_pool() -> bool {
    static ON: OnceLock<bool> = OnceLock::new();
    env_bool(
        &ON,
        "LARP_UPLOAD_POOL",
        "per-bucket pooled upload arenas (Loom C60)",
    )
}

#[inline]
pub(crate) fn rt_live_cache() -> bool {
    static ON: OnceLock<bool> = OnceLock::new();
    env_bool(
        &ON,
        "LARP_RT_LIVE_CACHE",
        "cached GPU_UPLOAD LiveBuffer for RT bottom-level tables (Wave 15G-57)",
    )
}

#[inline]
pub(crate) fn rt_parallel_blas() -> bool {
    static ON: OnceLock<bool> = OnceLock::new();
    env_bool(
        &ON,
        "LARP_RT_PARALLEL_BLAS",
        "parallel BLAS/TLAS batches & deferred RT barriers (Loom C50A/C66/C67A)",
    )
}

#[inline]
pub(crate) fn deep_barriers() -> bool {
    static ON: OnceLock<bool> = OnceLock::new();
    env_bool(
        &ON,
        "LARP_DEEP_BARRIERS",
        "narrowed Enhanced Barriers sync/access scopes (Loom C51/C67B)",
    )
}

#[inline]
pub(crate) fn copy_batch_barriers() -> bool {
    static ON: OnceLock<bool> = OnceLock::new();
    env_bool(
        &ON,
        "LARP_COPY_BATCH_BARRIERS",
        "collapsed copy-after batch barriers (Loom C56)",
    )
}

#[inline]
pub(crate) fn smart_split() -> bool {
    static ON: OnceLock<bool> = OnceLock::new();
    env_bool(
        &ON,
        "LARP_SMART_SPLIT",
        "resolution-aware indirect split & clamp elision (Loom C53)",
    )
}

#[inline]
pub(crate) fn rt_fast_read() -> bool {
    static ON: OnceLock<bool> = OnceLock::new();
    env_bool(
        &ON,
        "LARP_RT_FAST_READ",
        "VEH-protected in-place reads for RT build descriptors & packed indices",
    )
}

#[inline]
pub(crate) fn rt_transient_pool() -> bool {
    static ON: OnceLock<bool> = OnceLock::new();
    env_bool(
        &ON,
        "LARP_RT_TRANSIENT_POOL",
        "pooled transient UAV buffers for RT instances, decodes & scratch",
    )
}

#[inline]
pub(crate) fn rt_live_chunked() -> bool {
    static ON: OnceLock<bool> = OnceLock::new();
    env_bool(
        &ON,
        "LARP_RT_LIVE_CHUNKED",
        "incremental 4 MiB bucketed RT Live BLAS snapshot table",
    )
}

#[inline]
pub(crate) fn barriers_sorted_rt() -> bool {
    static ON: OnceLock<bool> = OnceLock::new();
    env_bool(
        &ON,
        "LARP_BARRIERS_SORTED_RT",
        "sorted/coalesced O(M log K) RT range overlap tracking",
    )
}

#[inline]
pub(crate) fn pieces_copy_unordered() -> bool {
    static ON: OnceLock<bool> = OnceLock::new();
    env_bool(
        &ON,
        "LARP_PIECES_COPY_UNORDERED",
        "unordered copy-queue piece uploads",
    )
}

#[inline]
pub(crate) fn memory_look_aside() -> bool {
    static ON: OnceLock<bool> = OnceLock::new();
    env_bool(
        &ON,
        "LARP_MEMORY_LOOK_ASIDE",
        "1 Hz background DXGI QueryVideoMemoryInfo look-aside",
    )
}

#[inline]
pub(crate) fn opt_pieces_size_index() -> bool {
    static ON: OnceLock<bool> = OnceLock::new();
    env_bool(
        &ON,
        "LARP_OPT_PIECES_SIZE_INDEX",
        "O(log N) best-fit size index for pieces free-list",
    )
}

#[inline]
pub(crate) fn opt_stage_fast() -> bool {
    static ON: OnceLock<bool> = OnceLock::new();
    env_bool(
        &ON,
        "LARP_OPT_STAGE_FAST",
        "stage_lists scratch reuse, 64 KiB Built keep cap, and standing-table fast path",
    )
}

#[inline]
pub(crate) fn opt_shadow_tls() -> bool {
    static ON: OnceLock<bool> = OnceLock::new();
    env_bool(
        &ON,
        "LARP_OPT_SHADOW_TLS",
        "frame-bounded TLS lookup cache for non-fed BUFFERS entries",
    )
}

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub(crate) enum SpillTrimMode {
    Auto,
    On,
    Off,
}

pub(crate) fn parse_spill_trim_mode(raw: Option<&str>) -> SpillTrimMode {
    match raw.map(str::trim).map(str::to_ascii_lowercase).as_deref() {
        None | Some("") | Some("auto") => SpillTrimMode::Auto,
        Some("1" | "on" | "true" | "yes") => SpillTrimMode::On,
        Some("0" | "off" | "false" | "no") => SpillTrimMode::Off,
        _ => SpillTrimMode::Auto,
    }
}

#[inline]
pub(crate) fn spill_trim_mode() -> SpillTrimMode {
    static MODE: OnceLock<SpillTrimMode> = OnceLock::new();
    *MODE.get_or_init(|| {
        let mode = parse_spill_trim_mode(std::env::var("LARP_SPILL_TRIM").ok().as_deref());
        tracing::info!(?mode, "perf: off-thread WDDM VRAM spill cache trim guard (LARP_SPILL_TRIM)");
        mode
    })
}

#[inline]
pub(crate) fn present_queue() -> bool {
    static ON: OnceLock<bool> = OnceLock::new();
    *ON.get_or_init(|| {
        if proxy_compat() {
            tracing::info!(
                on = false,
                "perf: dedicated high-priority present queue (LARP_PRESENT_QUEUE, disabled by proxy compat)"
            );
            return false;
        }
        let on = flag_on(std::env::var_os("LARP_PRESENT_QUEUE").as_deref());
        tracing::info!(on, "perf: dedicated high-priority present queue (LARP_PRESENT_QUEUE)");
        on
    })
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub(crate) enum ProxyCompatMode {
    Auto,
    ForceOn,
    ForceOff,
}

#[inline]
pub(crate) fn parse_proxy_compat(val: Option<&std::ffi::OsStr>) -> ProxyCompatMode {
    let Some(v) = val else {
        return ProxyCompatMode::Auto;
    };
    let s = v.to_string_lossy();
    let t = s.trim();
    if t.is_empty() || t.eq_ignore_ascii_case("auto") {
        ProxyCompatMode::Auto
    } else if matches!(t.to_ascii_lowercase().as_str(), "1" | "on" | "true" | "yes") {
        ProxyCompatMode::ForceOn
    } else if matches!(t.to_ascii_lowercase().as_str(), "0" | "off" | "false" | "no") {
        ProxyCompatMode::ForceOff
    } else {
        ProxyCompatMode::Auto
    }
}

#[inline]
fn normalize_win_path(p: &str) -> String {
    let s = p.trim().replace('/', "\\");
    s.strip_prefix("\\\\?\\").unwrap_or(&s).to_ascii_lowercase()
}

pub(crate) fn is_system32_path(path: &str, system_dir: Option<&str>) -> bool {
    let norm = normalize_win_path(path);
    if let Some(sys) = system_dir {
        let mut sys_norm = normalize_win_path(sys);
        if !sys_norm.ends_with('\\') {
            sys_norm.push('\\');
        }
        if norm.starts_with(&sys_norm) {
            return true;
        }
    }
    norm.contains(":\\windows\\system32\\")
}

pub(crate) fn is_non_system_dxgi_or_d3d12(path: &str, system_dir: Option<&str>) -> bool {
    let norm = normalize_win_path(path);
    let file = norm.rsplit('\\').next().unwrap_or("");
    matches!(file, "dxgi.dll" | "d3d12.dll") && !is_system32_path(&norm, system_dir)
}

pub(crate) fn is_proxy_module_name(name_or_path: &str) -> bool {
    let norm = normalize_win_path(name_or_path);
    let file = norm.rsplit('\\').next().unwrap_or("");
    matches!(file, "reshade64.dll" | "optiscaler.dll" | "amdhip64_7.dll")
        || (file.contains("nrruntime") && file.ends_with(".dll"))
}

pub(crate) fn is_proxy_sibling_name(file_name: &str) -> bool {
    let lower = file_name.trim().to_ascii_lowercase();
    matches!(lower.as_str(), "optiscaler.ini" | "reshade.ini" | "reshade64.dll")
        || lower.ends_with(".addon64")
}

#[cfg(windows)]
fn system32_dir() -> Option<String> {
    use windows_sys::Win32::System::SystemInformation::GetSystemDirectoryW;
    let mut buf = [0u16; 260];
    // SAFETY: valid buffer and length for GetSystemDirectoryW.
    let len = unsafe { GetSystemDirectoryW(buf.as_mut_ptr(), buf.len() as u32) } as usize;
    if len == 0 || len >= buf.len() {
        return None;
    }
    Some(String::from_utf16_lossy(&buf[..len]))
}

#[cfg(windows)]
fn detect_proxy_reason() -> Option<String> {
    use std::ffi::OsString;
    use std::os::windows::ffi::OsStringExt;
    use windows_sys::Win32::Foundation::HMODULE;
    use windows_sys::Win32::System::LibraryLoader::{GetModuleFileNameW, GetModuleHandleW};
    use windows_sys::Win32::System::ProcessStatus::EnumProcessModules;
    use windows_sys::Win32::System::Threading::GetCurrentProcess;

    let sys_dir = system32_dir();
    let module_path = |hmod: HMODULE| -> Option<String> {
        let mut buf = [0u16; 520];
        // SAFETY: valid module handle and buffer.
        let len = unsafe { GetModuleFileNameW(hmod, buf.as_mut_ptr(), buf.len() as u32) } as usize;
        if len == 0 || len >= buf.len() {
            return None;
        }
        Some(OsString::from_wide(&buf[..len]).to_string_lossy().into_owned())
    };

    for dll in ["dxgi.dll\0", "d3d12.dll\0"] {
        let wide: Vec<u16> = dll.encode_utf16().collect();
        // SAFETY: NUL-terminated UTF-16 module name.
        let hmod = unsafe { GetModuleHandleW(wide.as_ptr()) };
        if !hmod.is_null()
            && let Some(path) = module_path(hmod)
            && is_non_system_dxgi_or_d3d12(&path, sys_dir.as_deref())
        {
            return Some(format!("loaded non-system {}", path));
        }
    }

    // Scan loaded modules for ReShade64.dll / OptiScaler.dll / *NrRuntime*.dll / amdhip64_7.dll.
    let proc = unsafe { GetCurrentProcess() };
    let mut mods = [std::ptr::null_mut(); 512];
    let mut needed = 0u32;
    // SAFETY: valid process handle and module array.
    if unsafe {
        EnumProcessModules(
            proc,
            mods.as_mut_ptr(),
            std::mem::size_of_val(&mods) as u32,
            &mut needed,
        )
    } != 0
    {
        let count = (needed as usize / std::mem::size_of::<HMODULE>()).min(mods.len());
        for &hmod in &mods[..count] {
            if hmod.is_null() {
                continue;
            }
            if let Some(path) = module_path(hmod) {
                if is_non_system_dxgi_or_d3d12(&path, sys_dir.as_deref())
                    || is_proxy_module_name(&path)
                {
                    return Some(format!("loaded module {}", path));
                }
            }
        }
    }

    let mut dirs = Vec::with_capacity(2);
    if let Ok(exe) = std::env::current_exe()
        && let Some(parent) = exe.parent()
    {
        dirs.push(parent.to_path_buf());
    }
    if let Ok(cwd) = std::env::current_dir()
        && !dirs.iter().any(|d| d == &cwd)
    {
        dirs.push(cwd);
    }
    for dir in dirs {
        let Ok(entries) = std::fs::read_dir(&dir) else {
            continue;
        };
        for entry in entries.flatten() {
            let name = entry.file_name();
            let s = name.to_string_lossy();
            if is_proxy_sibling_name(&s) {
                return Some(format!("sibling {}", entry.path().display()));
            }
        }
    }

    None
}

#[cfg(not(windows))]
fn detect_proxy_reason() -> Option<String> {
    None
}

/// Returns whether OptiScaler / ReShade / OpenNR proxy compatibility guards are active.
/// Controlled by `LARP_PROXY_COMPAT=auto|1|0` (defaults to `auto`).
/// Adds zero overhead and changes nothing when unproxied.
#[inline]
pub(crate) fn proxy_compat() -> bool {
    static ACTIVE: OnceLock<bool> = OnceLock::new();
    *ACTIVE.get_or_init(|| match parse_proxy_compat(std::env::var_os("LARP_PROXY_COMPAT").as_deref()) {
        ProxyCompatMode::ForceOff => false,
        ProxyCompatMode::ForceOn => {
            tracing::info!(
                reason = "LARP_PROXY_COMPAT=1",
                "proxy: compatibility guards active (present_queue=off, pso_stack=4MB)"
            );
            true
        }
        ProxyCompatMode::Auto => {
            if let Some(reason) = detect_proxy_reason() {
                tracing::info!(
                    reason = %reason,
                    "proxy: compatibility guards active (present_queue=off, pso_stack=4MB)"
                );
                true
            } else {
                false
            }
        }
    })
}

/// Deferred command-list recording (`crate::list::thin`): title command lists
/// append calls into word streams and `larp-list-*` workers translate them onto
/// host command lists in parallel (`LARP_THIN_LISTS=0` disables it).
#[inline]
pub(crate) fn thin_lists() -> bool {
    static ON: OnceLock<bool> = OnceLock::new();
    env_bool(
        &ON,
        "LARP_THIN_LISTS",
        "deferred command-list recording on larp-list workers",
    )
}

/// Parses `LARP_THIN_PRIORITY`: default ON (`ABOVE_NORMAL` = 1), `0`/`off`/`normal`
/// disables priority boost, `2`/`highest` uses `HIGHEST` (2).
pub(crate) fn parse_thin_priority(raw: Option<&str>) -> Option<(i32, &'static str)> {
    match raw.map(str::trim).map(str::to_ascii_lowercase).as_deref() {
        None | Some("" | "1" | "on" | "true" | "yes" | "above" | "above_normal") => {
            Some((1, "above normal"))
        }
        Some("2" | "highest") => Some((2, "highest")),
        _ => None,
    }
}

/// Priority setting for `larp-list-*` translator workers during active drain waits (`LARP_THIN_PRIORITY`).
#[inline]
pub(crate) fn thin_priority_level() -> Option<(i32, &'static str)> {
    static LEVEL: OnceLock<Option<(i32, &'static str)>> = OnceLock::new();
    *LEVEL.get_or_init(|| {
        let level = parse_thin_priority(std::env::var("LARP_THIN_PRIORITY").ok().as_deref());
        tracing::info!(
            priority = level.map_or("normal", |p| p.1),
            "perf: deferred list worker drain-wait priority & EcoQoS opt-out (LARP_THIN_PRIORITY)"
        );
        level
    })
}

/// Post-hitch sawtooth rebound damping (`LARP_PACING_SMOOTH`, default ON).
#[inline]
pub(crate) fn pacing_smooth() -> bool {
    static ON: OnceLock<bool> = OnceLock::new();
    env_bool(
        &ON,
        "LARP_PACING_SMOOTH",
        "post-hitch rebound frame pacing smoothing",
    )
}

/// Safe VRAM over-budget relief in `give_back` (`LARP_OPT_GIVE_BACK_RELIEF`, default ON).
#[inline]
pub(crate) fn opt_give_back_relief() -> bool {
    static ON: OnceLock<bool> = OnceLock::new();
    env_bool(
        &ON,
        "LARP_OPT_GIVE_BACK_RELIEF",
        "safe VRAM over-budget give-back relief",
    )
}

/// `LARP_OPT_RECORD_PRIORITY` (default ON): 1 (unset, `1`, `on`, `true`,
/// `yes`) raises the title's recording threads to `THREAD_PRIORITY_HIGHEST`
/// (`crate::list`'s `recording_priority`); 2 (`ab`) switches that at every
/// frame-rate line, for a measurement in one run; 0 (`0`, `off`, `false`,
/// `no`) leaves them as the title made them.
///
/// Windows only: off Windows the setting is not read here at all and every
/// reader reports 0, so raising the threads and the `ab` line are silent
/// no-ops.
pub(crate) fn opt_record_priority() -> u8 {
    #[cfg(windows)]
    {
        *RECORD_PRIORITY.get_or_init(|| {
            let mode = record_priority_mode(std::env::var_os("LARP_OPT_RECORD_PRIORITY").as_deref());
            tracing::info!(
                mode,
                "perf: title recording threads at HIGHEST priority (LARP_OPT_RECORD_PRIORITY)"
            );
            mode
        })
    }
    #[cfg(not(windows))]
    {
        0
    }
}

/// [`opt_record_priority`]'s mode, read once.
#[cfg(windows)]
static RECORD_PRIORITY: OnceLock<u8> = OnceLock::new();

/// [`opt_record_priority`]'s mode if it has been read (at the first reset of
/// a title list), else 0, without reading it: a report line asks this and
/// says nothing of the setting before the title has recorded anything.
/// Off Windows this is 0 without reading, like [`opt_record_priority`].
pub(crate) fn record_priority_if_read() -> u8 {
    #[cfg(windows)]
    {
        RECORD_PRIORITY.get().copied().unwrap_or(0)
    }
    #[cfg(not(windows))]
    {
        0
    }
}

/// Parses `LARP_OPT_RECORD_PRIORITY` (default ON = `1`): `0`/`off`/`false`/`no`
/// maps to `0`, `ab` maps to `2`, and unset/empty/`1`/`on`/`true`/`yes`
/// (or unrecognized values, with a warning) maps to `1`.
#[cfg(any(windows, test))]
pub(crate) fn record_priority_mode(value: Option<&std::ffi::OsStr>) -> u8 {
    let Some(v) = value else {
        return 1;
    };
    let s = v.to_string_lossy();
    match s.trim().to_ascii_lowercase().as_str() {
        "0" | "off" | "false" | "no" => 0,
        "ab" => 2,
        "" | "1" | "on" | "true" | "yes" => 1,
        other => {
            tracing::warn!(
                value = other,
                "LARP_OPT_RECORD_PRIORITY={other:?} unrecognized; defaulting to ON (1)"
            );
            1
        }
    }
}

#[cfg(test)]
mod tests {
    use super::flag_on;
    use std::ffi::OsStr;

    #[test]
    fn unset_or_other_values_leave_the_optimization_on() {
        assert!(flag_on(None));
        assert!(flag_on(Some(OsStr::new("1"))));
        assert!(flag_on(Some(OsStr::new("on"))));
        assert!(flag_on(Some(OsStr::new(""))));
    }

    #[test]
    fn zero_or_off_turn_it_off_even_with_spaces() {
        for v in ["0", "off", "OFF", "Off", "0 ", " 0", "off ", "\t0\r\n"] {
            assert!(
                !flag_on(Some(OsStr::new(v))),
                "{v:?} should turn the flag off"
            );
        }
    }

    #[test]
    fn present_queue_flag_defaults_on_and_zero_disables() {
        assert!(flag_on(None));
        assert!(flag_on(Some(OsStr::new("1"))));
        assert!(!flag_on(Some(OsStr::new("0"))));
        assert!(!flag_on(Some(OsStr::new("off"))));
    }

    #[test]
    fn proxy_compat_env_overrides() {
        use super::{ProxyCompatMode, parse_proxy_compat};
        assert_eq!(parse_proxy_compat(None), ProxyCompatMode::Auto);
        assert_eq!(parse_proxy_compat(Some(OsStr::new(""))), ProxyCompatMode::Auto);
        assert_eq!(parse_proxy_compat(Some(OsStr::new("auto"))), ProxyCompatMode::Auto);
        assert_eq!(parse_proxy_compat(Some(OsStr::new("AUTO"))), ProxyCompatMode::Auto);
        assert_eq!(parse_proxy_compat(Some(OsStr::new("1"))), ProxyCompatMode::ForceOn);
        assert_eq!(parse_proxy_compat(Some(OsStr::new("on"))), ProxyCompatMode::ForceOn);
        assert_eq!(parse_proxy_compat(Some(OsStr::new("true"))), ProxyCompatMode::ForceOn);
        assert_eq!(parse_proxy_compat(Some(OsStr::new("0"))), ProxyCompatMode::ForceOff);
        assert_eq!(parse_proxy_compat(Some(OsStr::new("off"))), ProxyCompatMode::ForceOff);
        assert_eq!(parse_proxy_compat(Some(OsStr::new("false"))), ProxyCompatMode::ForceOff);
    }

    #[test]
    fn proxy_path_classification() {
        use super::{
            is_non_system_dxgi_or_d3d12, is_proxy_module_name, is_proxy_sibling_name,
        };
        let sys = Some("C:\\Windows\\System32");
        assert!(!is_non_system_dxgi_or_d3d12("C:\\Windows\\System32\\dxgi.dll", sys));
        assert!(!is_non_system_dxgi_or_d3d12("c:/windows/system32/D3D12.DLL", sys));
        assert!(!is_non_system_dxgi_or_d3d12("\\\\?\\C:\\Windows\\System32\\dxgi.dll", sys));
        assert!(is_non_system_dxgi_or_d3d12("C:\\Games\\Llama-Runtime\\dxgi.dll", sys));
        assert!(is_non_system_dxgi_or_d3d12("D:\\Mods\\d3d12.dll", sys));
        assert!(!is_non_system_dxgi_or_d3d12("C:\\Games\\Llama-Runtime\\other.dll", sys));

        assert!(is_proxy_module_name("C:\\Games\\ReShade64.dll"));
        assert!(is_proxy_module_name("C:\\Games\\OptiScaler.dll"));
        assert!(is_proxy_module_name("C:\\Games\\OpenNrRuntime.dll"));
        assert!(is_proxy_module_name("C:\\Games\\amdhip64_7.dll"));
        assert!(!is_proxy_module_name("C:\\Windows\\System32\\kernel32.dll"));

        assert!(is_proxy_sibling_name("OptiScaler.ini"));
        assert!(is_proxy_sibling_name("ReShade.ini"));
        assert!(is_proxy_sibling_name("ReShade64.dll"));
        assert!(is_proxy_sibling_name("shader_tuner.addon64"));
        assert!(!is_proxy_sibling_name("larp.exe"));
    }

    #[test]
    fn record_priority_defaults_on_and_supports_off_and_ab() {
        use super::record_priority_mode;
        for (v, mode) in [
            (None, 1),
            (Some(""), 1),
            (Some("1"), 1),
            (Some(" on "), 1),
            (Some("ON"), 1),
            (Some("true"), 1),
            (Some("yes"), 1),
            (Some("0"), 0),
            (Some(" 0\r\n"), 0),
            (Some("off"), 0),
            (Some("OFF"), 0),
            (Some("false"), 0),
            (Some("no"), 0),
            (Some("ab"), 2),
            (Some("AB\r\n"), 2),
            (Some("unexpected"), 1),
        ] {
            assert_eq!(record_priority_mode(v.map(OsStr::new)), mode, "{v:?}");
        }
    }
}
