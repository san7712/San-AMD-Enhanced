//! Hybrid zero-copy direct reads (`ID3D12Device13::OpenExistingHeapFromAddress1`)
//! for cold (`>= 64` frames idle, `>= 64 KiB`) buffer objects under `room_short`
//! over write-watched `MEM_PRIVATE` pages.

use std::sync::OnceLock;
use std::sync::atomic::{AtomicU64, Ordering::Relaxed};

use windows::Win32::Graphics::Direct3D12::{
    D3D12_RESOURCE_DESC, D3D12_RESOURCE_DIMENSION_BUFFER,
    D3D12_RESOURCE_FLAG_ALLOW_CROSS_ADAPTER, D3D12_RESOURCE_FLAG_ALLOW_UNORDERED_ACCESS,
    D3D12_RESOURCE_STATE_COMMON, D3D12_TEXTURE_LAYOUT_ROW_MAJOR, ID3D12Device13, ID3D12Heap,
    ID3D12Resource,
};
use windows::Win32::Graphics::Dxgi::Common::DXGI_SAMPLE_DESC;
use windows::core::Interface;

const K64: u64 = 64 << 10;

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub(crate) enum Mode {
    Off,
    Auto,
    On,
}

impl Mode {
    pub(crate) fn parse(value: Option<&str>) -> Self {
        let Some(raw) = value.map(str::trim).filter(|v| !v.is_empty()) else {
            return Self::Auto;
        };
        if raw == "0"
            || raw.eq_ignore_ascii_case("off")
            || raw.eq_ignore_ascii_case("false")
            || raw.eq_ignore_ascii_case("no")
        {
            Self::Off
        } else if raw == "1"
            || raw.eq_ignore_ascii_case("on")
            || raw.eq_ignore_ascii_case("true")
            || raw.eq_ignore_ascii_case("yes")
        {
            Self::On
        } else {
            Self::Auto
        }
    }
}

pub(crate) fn mode() -> Mode {
    static MODE: OnceLock<Mode> = OnceLock::new();
    *MODE.get_or_init(|| {
        let mode = Mode::parse(std::env::var("LARP_DIRECT_READS").ok().as_deref());
        if mode != Mode::Off {
            tracing::info!(
                ?mode,
                "direct reads: cold buffer objects (>= 64 frames idle, >= 64 KiB) read in place over write-watched \
                 MEM_PRIVATE pages (LARP_DIRECT_READS=auto|on|off)"
            );
        } else {
            tracing::info!("direct reads: off (LARP_DIRECT_READS=off)");
        }
        mode
    })
}

pub(crate) fn on() -> bool {
    mode() != Mode::Off
}

/// In `Auto` mode on `>= 12 GiB` dedicated VRAM cards, short-circuits completely
/// unless effective usage (`usage - spare_heap_bytes`) exceeds 95% of budget
/// or raw usage reaches budget.
pub(crate) fn auto_short_circuit() -> bool {
    if mode() != Mode::Auto || !crate::cardmem::is_large_card() {
        return false;
    }
    let Some(f) = crate::cardmem::figures() else {
        return true;
    };
    !crate::cardmem::large_card_pressed(&f, crate::texheap::spare_heap_bytes())
}

pub(crate) fn wanted(bytes: u64, demoted: bool) -> bool {
    match mode() {
        Mode::Off => false,
        Mode::On => demoted,
        Mode::Auto => !auto_short_circuit() && demoted && crate::cardmem::room_short(bytes),
    }
}

static STATS: [AtomicU64; 12] = [const { AtomicU64::new(0) }; 12];
const ALIVE: usize = 0;
const ALIVE_BYTES: usize = 1;
const OPENED: usize = 2;
const ARENA: usize = 3;
const GPU_OWNED: usize = 4;
const NOT_PRIVATE: usize = 5;
const HOST: usize = 6;
const WRITTEN: usize = 7;
const BYTES: usize = 5;

#[allow(dead_code)]
pub(crate) fn in_place_bytes() -> u64 {
    STATS[ALIVE_BYTES].load(Relaxed)
}

pub(crate) fn status_short() -> String {
    let mb = in_place_bytes() >> 20;
    match mode() {
        Mode::Off => "Off".to_owned(),
        Mode::Auto if mb > 0 => format!("Auto ({mb}M)"),
        Mode::Auto => "Auto".to_owned(),
        Mode::On if mb > 0 => format!("On ({mb}M)"),
        Mode::On => "On".to_owned(),
    }
}

fn refused(kind: usize, bytes: u64) {
    STATS[kind].fetch_add(1, Relaxed);
    STATS[kind + BYTES].fetch_add(bytes, Relaxed);
}

fn device13() -> Option<&'static ID3D12Device13> {
    static DEVICE13: OnceLock<Option<ID3D12Device13>> = OnceLock::new();
    if let Some(device) = DEVICE13.get() {
        return device.as_ref();
    }
    let host = crate::host::host()?;
    DEVICE13
        .get_or_init(|| {
            let device = host.device.cast::<ID3D12Device13>().ok();
            if device.is_none() {
                tracing::warn!(
                    "direct reads: ID3D12Device13 (OpenExistingHeapFromAddress1) unavailable; falling back to VRAM copies"
                );
            }
            device
        })
        .as_ref()
}

fn private_committed(start: usize, len: usize) -> bool {
    use windows_sys::Win32::System::Memory::{
        MEM_COMMIT, MEM_PRIVATE, MEMORY_BASIC_INFORMATION, PAGE_GUARD, PAGE_NOACCESS, VirtualQuery,
    };
    let Some(end) = start.checked_add(len) else {
        return false;
    };
    let (mut at, mut protect) = (start, None);
    while at < end {
        // SAFETY: zeroed output struct passed to `VirtualQuery`.
        let mut m: MEMORY_BASIC_INFORMATION = unsafe { std::mem::zeroed() };
        if unsafe { VirtualQuery(at as *const _, &mut m, size_of::<MEMORY_BASIC_INFORMATION>()) } == 0 {
            return false;
        }
        if m.State != MEM_COMMIT
            || m.Type != MEM_PRIVATE
            || m.Protect & (PAGE_GUARD | PAGE_NOACCESS) != 0
        {
            return false;
        }
        if *protect.get_or_insert(m.Protect) != m.Protect {
            return false;
        }
        let next = m.BaseAddress as usize + m.RegionSize;
        if next <= at {
            return false;
        }
        at = next;
    }
    true
}

/// Probes whether `[start, start + len)` is backed by `MEM_WRITE_WATCH` pages
/// without passing `WRITE_WATCH_FLAG_RESET` (never clears or drops dirty bits).
fn is_write_watched(start: usize, len: usize) -> bool {
    use windows_sys::Win32::System::Memory::GetWriteWatch;
    let mut addr: *mut std::ffi::c_void = std::ptr::null_mut();
    let mut count: usize = 1;
    let mut granularity: u32 = 0;
    // SAFETY: `dwFlags == 0` queries write-watch support on the span without resetting dirty bits.
    unsafe {
        GetWriteWatch(
            0,
            start as *const _,
            len,
            &mut addr,
            &mut count,
            &mut granularity,
        ) == 0
    }
}

pub(crate) struct Opened {
    pub(crate) buffer: ID3D12Resource,
    _heap: ID3D12Heap,
}

pub(crate) fn open(start: u64, len: u64, object: (u64, u64)) -> Option<Opened> {
    if !start.is_multiple_of(K64) || !len.is_multiple_of(K64) || len == 0 {
        return None;
    }
    let (at, n) = (start as usize, len as usize);
    let (own, own_len) = (object.0 as usize, object.1 as usize);
    if crate::pager::meets_window(object.0, object.1) {
        refused(ARENA, object.1);
        return None;
    }
    if crate::regions::touches_owned(own, own_len) || crate::regions::touches_taken(own, own_len) {
        refused(GPU_OWNED, object.1);
        return None;
    }
    if !private_committed(at, n) || !is_write_watched(at, n) {
        refused(NOT_PRIVATE, object.1);
        return None;
    }
    STATS[ALIVE_BYTES].fetch_add(len, Relaxed);
    let made = (|| -> windows::core::Result<Opened> {
        let device13 = device13().ok_or_else(windows::core::Error::empty)?;
        let host = crate::host::host().ok_or_else(windows::core::Error::empty)?;
        // SAFETY: `[at, at + n)` was verified as 64 KiB-aligned, committed `MEM_PRIVATE`,
        // and write-watched; the returned `ID3D12Heap` is owned inside `Opened`.
        let heap: ID3D12Heap = unsafe { device13.OpenExistingHeapFromAddress1(at as *const _, n)? };
        let desc = D3D12_RESOURCE_DESC {
            Dimension: D3D12_RESOURCE_DIMENSION_BUFFER,
            Width: len,
            Height: 1,
            DepthOrArraySize: 1,
            MipLevels: 1,
            SampleDesc: DXGI_SAMPLE_DESC { Count: 1, Quality: 0 },
            Layout: D3D12_TEXTURE_LAYOUT_ROW_MAJOR,
            Flags: D3D12_RESOURCE_FLAG_ALLOW_CROSS_ADAPTER | D3D12_RESOURCE_FLAG_ALLOW_UNORDERED_ACCESS,
            ..Default::default()
        };
        let mut buffer: Option<ID3D12Resource> = None;
        // SAFETY: `heap` covers `[0, len)` bytes and `buffer` receives the placed resource.
        unsafe {
            host.device.CreatePlacedResource(
                &heap,
                0,
                &desc,
                D3D12_RESOURCE_STATE_COMMON,
                None,
                &mut buffer,
            )?;
        }
        Ok(Opened {
            buffer: buffer.ok_or_else(windows::core::Error::empty)?,
            _heap: heap,
        })
    })();
    match made {
        Ok(opened) => {
            STATS[ALIVE].fetch_add(1, Relaxed);
            if STATS[OPENED].fetch_add(1, Relaxed) == 0 {
                tracing::info!(
                    start = format_args!("{start:#x}"),
                    len,
                    "direct reads: first cold buffer object mapped in place (LARP_DIRECT_READS)"
                );
            }
            Some(opened)
        }
        Err(e) => {
            STATS[ALIVE_BYTES].fetch_sub(len, Relaxed);
            STATS[HOST + BYTES].fetch_add(object.1, Relaxed);
            if STATS[HOST].fetch_add(1, Relaxed) < 4 {
                tracing::warn!(
                    start = format_args!("{start:#x}"),
                    len,
                    error = %e,
                    "direct reads: OpenExistingHeapFromAddress1 unavailable or refused; falling back to VRAM copy (said 4 times; counted)"
                );
            }
            None
        }
    }
}

pub(crate) fn closed(len: u64) {
    STATS[ALIVE].fetch_sub(1, Relaxed);
    STATS[ALIVE_BYTES].fetch_sub(len, Relaxed);
}

pub(crate) fn written(address: usize, len: usize) {
    if len == 0 {
        return;
    }
    STATS[WRITTEN].fetch_add(1, Relaxed);
    crate::watch::our_write(address, len, || {
        let Some(end) = address.checked_add(len) else {
            return;
        };
        let mut at = address;
        while at < end {
            // SAFETY: marks each 4 KiB page dirty in `MEM_WRITE_WATCH` without altering data.
            unsafe { std::sync::atomic::AtomicU8::from_ptr(at as *mut u8).fetch_or(0, Relaxed) };
            let next = (at & !0xFFF) + 0x1000;
            if next <= at {
                break;
            }
            at = next;
        }
    });
}

pub(crate) fn log_activity() {
    let s: [u64; 12] = std::array::from_fn(|i| STATS[i].load(Relaxed));
    let [demoted, promoted] = crate::shadow::direct_moves();
    tracing::info!(
        "direct reads: {} buffer objects in place ({} MB), {} opened since start; refused {} arena, {} gpu-owned, \
         {} not-private/unwatched, {} host; cold demoted {}, hot promoted {}",
        s[ALIVE],
        s[ALIVE_BYTES] >> 20,
        s[OPENED],
        s[ARENA],
        s[GPU_OWNED],
        s[NOT_PRIVATE],
        s[HOST],
        demoted,
        promoted,
    );
}

#[cfg(test)]
mod tests {
    use super::{Mode, is_write_watched, private_committed};

    #[test]
    fn env_toggle_supports_auto_on_off() {
        assert_eq!(Mode::parse(None), Mode::Auto);
        assert_eq!(Mode::parse(Some("")), Mode::Auto);
        assert_eq!(Mode::parse(Some("auto")), Mode::Auto);
        assert_eq!(Mode::parse(Some("on")), Mode::On);
        assert_eq!(Mode::parse(Some("1")), Mode::On);
        assert_eq!(Mode::parse(Some("off")), Mode::Off);
        assert_eq!(Mode::parse(Some("0")), Mode::Off);
    }

    #[test]
    fn private_committed_and_write_watch_probe_respects_mem_write_watch() {
        use windows_sys::Win32::System::Memory::{
            MEM_COMMIT, MEM_RELEASE, MEM_RESERVE, PAGE_READWRITE, VirtualAlloc, VirtualFree,
        };
        const MEM_WRITE_WATCH: u32 = 0x20_0000;
        let len = 64 << 10;
        // SAFETY: allocates a private write-watched 64 KiB page span for testing.
        let ptr = unsafe {
            VirtualAlloc(
                std::ptr::null(),
                len,
                MEM_RESERVE | MEM_COMMIT | MEM_WRITE_WATCH,
                PAGE_READWRITE,
            )
        };
        assert!(!ptr.is_null());
        let addr = ptr as usize;
        assert!(private_committed(addr, len));
        assert!(is_write_watched(addr, len));
        // SAFETY: frees the test allocation.
        unsafe { VirtualFree(ptr, 0, MEM_RELEASE) };

        // Plain non-write-watched allocation must be rejected by `is_write_watched`.
        let plain = unsafe { VirtualAlloc(std::ptr::null(), len, MEM_RESERVE | MEM_COMMIT, PAGE_READWRITE) };
        assert!(!plain.is_null());
        assert!(private_committed(plain as usize, len));
        assert!(!is_write_watched(plain as usize, len));
        unsafe { VirtualFree(plain, 0, MEM_RELEASE) };
    }
}
