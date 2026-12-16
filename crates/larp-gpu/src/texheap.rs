//! Host textures for the textures the title places, cut from heaps that
//! stay.
//!
//! A committed texture is an allocation of the graphics kernel's on
//! Microsoft's runtime, and the title places textures by the thousand a
//! second while it streams: a capture of a drive had 171,774 of them in
//! 150 s at 0.31 ms each on the title's render thread, 72% of the time of
//! its long frames. A texture placed in a heap that
//! is there already asks the kernel for nothing.
//!
//! The heaps and their pieces are D3D12 Memory Allocator's (`d3d12ma/`,
//! built by `build.rs`), behind the functions here: heaps of [`BLOCK`]
//! bytes in two pools of the layer's, by what they may hold
//! (`d3d12ma/shim.cpp` has why the pools are the layer's and their heaps of
//! one size), and a piece taken back when the host destroys the texture
//! placed in it (the piece is the texture's private data).
//!
//! Whether a heap may be made for a texture is the budget's word
//! (`crate::cardmem::may_grow`): while the card's use with one more heap is
//! at or under the target, it may; from there a texture takes free space of
//! the heaps there are, which `crate::mips` holds free by dropping kept
//! textures. A texture that finds no room there has a heap made all the
//! same, counted: it is one the title shows. A texture larger than a heap
//! has a heap of its own, counted.
//!
//! A texture that takes 128 KiB or less at the default 64 KiB is placed
//! on 4 KiB instead where the host allows it and it then takes less
//! (`d3d12ma/shim.cpp` `on_4k`): the title streams tens of thousands of
//! textures smaller than 64 KiB, and at the default each takes that. They
//! have heaps of their own, so that their coming and going leaves the
//! larger textures' heaps whole spaces.
//! Counted with the budget's line (`crate::cardmem`).
//!
//! The layer lets a texture go only once the submissions that name
//! it have finished, so a piece is not taken again while the card may use
//! it. A piece holds what the texture before it held: the levels a
//! placement shows are uploaded before they are read
//! (`crate::texevents`).

use std::ffi::c_void;
use std::sync::{LazyLock, Mutex, OnceLock, RwLock};

use windows::Win32::Graphics::Direct3D12::{
    D3D12_RESOURCE_DESC, D3D12_RESOURCE_DIMENSION_BUFFER, D3D12_RESOURCE_FLAG_ALLOW_DEPTH_STENCIL,
    D3D12_RESOURCE_FLAG_ALLOW_RENDER_TARGET, D3D12_RESOURCE_STATES, D3D12_SMALL_RESOURCE_PLACEMENT_ALIGNMENT,
    D3D12_TEXTURE_LAYOUT_UNKNOWN, ID3D12Device, ID3D12Resource,
};
use windows::Win32::Graphics::Dxgi::{CreateDXGIFactory2, DXGI_CREATE_FACTORY_FLAGS, IDXGIAdapter, IDXGIFactory4};
use windows::core::{HRESULT, Interface};

mod ahead;

unsafe extern "C" {
    fn larp_d3d12ma_create(
        device: *mut c_void,
        adapter: *mut c_void,
        blocks: *const u64,
        low: i32,
        bound: Option<extern "C" fn(u64, u64, u64) -> i32>,
        heaps: *mut *mut c_void,
    ) -> HRESULT;
    fn larp_d3d12ma_texture(
        heaps: *mut c_void,
        device: *mut c_void,
        desc: *const D3D12_RESOURCE_DESC,
        whole_size: u64,
        whole_align: u64,
        small_size: u64,
        small_align: u64,
        state: i32,
        grow: i32,
        texture: *mut *mut c_void,
        bytes: *mut u64,
        how: *mut u32,
        saved: *mut u64,
    ) -> HRESULT;
    fn larp_d3d12ma_bytes(heaps: *mut c_void, all: *mut u64, taken: *mut u64);
    fn larp_d3d12ma_blocks(heaps: *mut c_void, count: *mut u64, bytes: *mut u64, spare: *mut u64);
    fn larp_d3d12ma_spare_bytes(heaps: *mut c_void) -> u64;
    fn larp_d3d12ma_spares(heaps: *mut c_void, count: u64, max_release: u64) -> i32;
    fn larp_d3d12ma_pool(
        heaps: *mut c_void,
        at: i32,
        block: *mut u64,
        held: *mut u64,
        taken: *mut u64,
        ahead: *mut i32,
    );
    fn larp_d3d12ma_make_ahead(heaps: *mut c_void, at: i32, made: *mut i32) -> HRESULT;
    fn larp_d3d12ma_drop_ahead(heaps: *mut c_void, at: i32) -> i32;
    fn larp_d3d12ma_pool_stats(
        heaps: *mut c_void,
        pool_count: u32,
        capacity: *mut u64,
        holes: *mut u64,
        spare: *mut u64,
    );
}

/// Active D3D12MA pool count matching `shim.cpp`'s 5-pool layout.
pub(crate) const POOL_COUNT: usize = 5;
pub(crate) const POOL_NAMES: [&str; POOL_COUNT] = ["tex", "rt", "tex4k", "tex1m", "tex4m"];
/// Per-pool `[capacity, holes, spare]` in bytes.
pub(crate) type PoolStats = [u64; 3];
const POOL_STATS_INTERVAL_MS: u64 = 5_000;

static POOL_STATS_START: std::sync::OnceLock<std::time::Instant> = std::sync::OnceLock::new();
static POOL_STATS_AT_MS: std::sync::atomic::AtomicU64 = std::sync::atomic::AtomicU64::new(0);
static POOL_STATS_LOCK: std::sync::Mutex<()> = std::sync::Mutex::new(());
static POOL_STATS_CACHE: [[std::sync::atomic::AtomicU64; 3]; POOL_COUNT] =
    [const { [const { std::sync::atomic::AtomicU64::new(0) }; 3] }; POOL_COUNT];

/// Default size of a heap of the pools' (`64 MiB`): used on adapters with
/// `>= 9 GiB` DXGI budget or when no card budget is reported.
pub(crate) const BLOCK_LARGE: u64 = 64 << 20;
/// Tighter heap size (`32 MiB`) used when live DXGI budget is `< 9 GiB` to
/// cut empty heap fragmentation nearly in half without visual loss.
pub(crate) const BLOCK_TIGHT: u64 = 32 << 20;
const BLOCK_TIGHT_UNDER: u64 = 9 << 30;

static BLOCK_SIZE: OnceLock<u64> = OnceLock::new();
static BLOCKS: OnceLock<[u64; POOL_COUNT]> = OnceLock::new();

fn streamed_low() -> bool {
    static ON: OnceLock<bool> = OnceLock::new();
    *ON.get_or_init(|| {
        let on = std::env::var("LARP_STREAMED_LOW").as_deref().map(str::trim) != Ok("0");
        tracing::info!(on, "streamed textures' pools: LOW residency priority on non-RT/DS pools (LARP_STREAMED_LOW)");
        on
    })
}

/// Chooses the pool heap block size (`32 MiB` when `0 < budget < 9 GiB`,
/// otherwise `64 MiB`).
pub(crate) fn choose_block_size(budget: u64) -> u64 {
    if budget > 0 && budget < BLOCK_TIGHT_UNDER {
        BLOCK_TIGHT
    } else {
        BLOCK_LARGE
    }
}

/// Active pool heap block size, initialized once from live DXGI budget when
/// creating the D3D12MA allocator (`32 MiB` under `9 GiB`, else `64 MiB`).
pub(crate) fn block_size() -> u64 {
    BLOCK_SIZE.get().copied().unwrap_or(BLOCK_LARGE)
}

pub(crate) fn status_short() -> String {
    if ALLOCATOR.get().is_some_and(Option::is_some) {
        format!("{}x{}M", POOL_COUNT, block_size() >> 20)
    } else {
        "Standby".to_owned()
    }
}

/// The allocator and its pools (the shim's `Heaps`), kept for the run.
struct Allocator(*mut c_void);
// SAFETY: D3D12 Memory Allocator's allocator is made for use from any
// thread (its own locks).
unsafe impl Send for Allocator {}
// SAFETY: as above.
unsafe impl Sync for Allocator {}

static ALLOCATOR: OnceLock<Option<Allocator>> = OnceLock::new();

/// Synchronizes desired vs. applied empty-heap retention across allocator
/// initialization and concurrent [`keep_spares`] calls.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
struct SpareState {
    desired: usize,
    applied: Option<usize>,
    has_excess: bool,
}

impl SpareState {
    const fn new(initial: usize) -> Self {
        Self {
            desired: initial,
            applied: None,
            has_excess: false,
        }
    }

    fn apply_initial<T>(&mut self, alloc: T, apply: impl FnOnce(T, usize) -> bool) {
        let count = self.desired;
        self.has_excess = apply(alloc, count);
        self.applied = Some(count);
    }

    fn update<T>(&mut self, count: usize, alloc: Option<T>, apply: impl FnOnce(T, usize) -> bool) -> bool {
        self.desired = count;
        let Some(alloc) = alloc else {
            return false;
        };
        if self.applied == Some(count) && !self.has_excess {
            return false;
        }
        self.has_excess = apply(alloc, count);
        self.applied = Some(count);
        true
    }
}

/// How many empty heaps each pool keeps and whether excess empty heaps
/// remain to shed; serialized so allocator creation and concurrent
/// [`keep_spares`] calls cannot race or apply counts out of order.
static SPARE_STATE: Mutex<SpareState> = Mutex::new(SpareState::new(crate::cardmem::SPARES_TIGHT));
/// Cached sum of empty pool heap bytes + pre-allocated `ahead` block bytes.
static SPARE_HEAP_BYTES: std::sync::atomic::AtomicU64 = std::sync::atomic::AtomicU64::new(0);
/// Maximum oldest empty heaps released across pools per tick.
const MAX_SHED_PER_TICK: u64 = 2;

fn allocator(host: &crate::host::Host) -> Option<&'static Allocator> {
    if let Some(a) = ALLOCATOR.get() {
        return a.as_ref();
    }
    let block = *BLOCK_SIZE.get_or_init(|| {
        let budget = crate::cardmem::figures().map_or(0, |f| f.budget);
        choose_block_size(budget)
    });
    let grain = crate::cardmem::small_grain();
    let blocks = *BLOCKS.get_or_init(|| crate::cardmem::pool_blocks(block, grain));
    let bound = grain.then_some(crate::cardmem::waste_bound as extern "C" fn(u64, u64, u64) -> i32);
    let low = i32::from(streamed_low()) | (i32::from(crate::residency::enabled()) << 1);
    ALLOCATOR
        .get_or_init(|| {
            // SAFETY: plain queries and object creation; the allocator
            // holds the device and the adapter it is given.
            let made = unsafe {
                (|| -> windows::core::Result<Allocator> {
                    let adapter: IDXGIAdapter = CreateDXGIFactory2::<IDXGIFactory4>(DXGI_CREATE_FACTORY_FLAGS(0))?
                        .EnumAdapterByLuid(host.device.GetAdapterLuid())?;
                    let mut allocator = std::ptr::null_mut();
                    larp_d3d12ma_create(
                        host.device.as_raw(),
                        adapter.as_raw(),
                        blocks.as_ptr(),
                        low,
                        bound,
                        &mut allocator,
                    )
                    .ok()?;
                    let mut state = SPARE_STATE.lock().unwrap_or_else(std::sync::PoisonError::into_inner);
                    state.apply_initial(allocator, |alloc, desired| {
                        larp_d3d12ma_spares(alloc, desired as u64, MAX_SHED_PER_TICK) != 0
                    });
                    Ok(Allocator(allocator))
                })()
            };
            match made {
                Ok(allocator) => {
                    ahead::start();
                    tracing::info!(
                        "placed textures: 5 D3D12MA pools (tex {} MB, rt {} MB, tex4k {} MB, tex1m {} MB, tex4m {} MB; small_grain={})",
                        blocks[0] >> 20,
                        blocks[1] >> 20,
                        blocks[2] >> 20,
                        blocks[3] >> 20,
                        blocks[4] >> 20,
                        grain
                    );
                    Some(allocator)
                }
                Err(e) => {
                    tracing::error!(error = %e, "placed textures: no allocator for their host textures: none is made");
                    None
                }
            }
        })
        .as_ref()
}

const SMALL_MOST: u64 = 128 << 10;
const ALLOC_CACHE_CAP: usize = 16_384;

/// Canonical value key of all fields in [`D3D12_RESOURCE_DESC`] that determine
/// `ID3D12Device::GetResourceAllocationInfo`.
#[derive(Clone, Copy, PartialEq, Eq, Hash, Debug)]
struct DescKey {
    dimension: i32,
    alignment: u64,
    width: u64,
    height: u32,
    depth_or_array: u16,
    mip_levels: u16,
    format: i32,
    sample_count: u32,
    sample_quality: u32,
    layout: i32,
    flags: i32,
}

impl DescKey {
    #[inline]
    fn from_desc(d: &D3D12_RESOURCE_DESC) -> Self {
        Self {
            dimension: d.Dimension.0,
            alignment: d.Alignment,
            width: d.Width,
            height: d.Height,
            depth_or_array: d.DepthOrArraySize,
            mip_levels: d.MipLevels,
            format: d.Format.0,
            sample_count: d.SampleDesc.Count,
            sample_quality: d.SampleDesc.Quality,
            layout: d.Layout.0,
            flags: d.Flags.0,
        }
    }
}

#[derive(Clone, Copy, PartialEq, Eq, Debug)]
struct CachedAlloc {
    whole_size: u64,
    whole_align: u64,
    /// Non-zero when 4 KiB placement is allowed and strictly smaller than `whole_size`.
    small_size: u64,
    small_align: u64,
}

/// Descriptor-keyed cache for `ID3D12Device::GetResourceAllocationInfo`
/// (default alignment + optional 4 KiB small-resource probe).
struct AllocCache {
    map: RwLock<crate::host::FastMap<DescKey, CachedAlloc>>,
}

static ALLOC_CACHE: LazyLock<AllocCache> = LazyLock::new(|| AllocCache {
    map: RwLock::new(crate::host::FastMap::default()),
});

impl AllocCache {
    fn get_or_query(&self, device: &ID3D12Device, desc: &D3D12_RESOURCE_DESC) -> Option<CachedAlloc> {
        let key = DescKey::from_desc(desc);
        if let Some(&cached) = self.map.read().unwrap_or_else(std::sync::PoisonError::into_inner).get(&key) {
            return Some(cached);
        }
        let queried = query_alloc_info(device, desc)?;
        let mut map = self.map.write().unwrap_or_else(std::sync::PoisonError::into_inner);
        if map.len() < ALLOC_CACHE_CAP {
            map.insert(key, queried);
        }
        Some(queried)
    }
}

fn query_alloc_info(device: &ID3D12Device, desc: &D3D12_RESOURCE_DESC) -> Option<CachedAlloc> {
    // SAFETY: plain device query with a valid single resource description.
    let whole = unsafe { device.GetResourceAllocationInfo(0, &[*desc]) };
    if whole.SizeInBytes == u64::MAX {
        return None;
    }
    let mut small_size = 0u64;
    let mut small_align = 0u64;
    let rt_or_ds = D3D12_RESOURCE_FLAG_ALLOW_RENDER_TARGET | D3D12_RESOURCE_FLAG_ALLOW_DEPTH_STENCIL;
    let eligible_4k = whole.SizeInBytes <= SMALL_MOST
        && desc.Alignment == 0
        && desc.SampleDesc.Count == 1
        && desc.Layout == D3D12_TEXTURE_LAYOUT_UNKNOWN
        && desc.Dimension != D3D12_RESOURCE_DIMENSION_BUFFER
        && (desc.Flags & rt_or_ds).0 == 0;
    if eligible_4k {
        let align_4k = u64::from(D3D12_SMALL_RESOURCE_PLACEMENT_ALIGNMENT);
        let mut desc_4k = *desc;
        desc_4k.Alignment = align_4k;
        // SAFETY: plain device query probing 4 KiB small-resource placement.
        let on = unsafe { device.GetResourceAllocationInfo(0, &[desc_4k]) };
        if on.SizeInBytes != u64::MAX && on.Alignment == align_4k && on.SizeInBytes < whole.SizeInBytes {
            small_size = on.SizeInBytes;
            small_align = align_4k;
        }
    }
    Some(CachedAlloc { whole_size: whole.SizeInBytes, whole_align: whole.Alignment, small_size, small_align })
}

/// Cached `ID3D12Device::GetResourceAllocationInfo` byte size for `desc`.
pub(crate) fn alloc_size(device: &ID3D12Device, desc: &D3D12_RESOURCE_DESC) -> u64 {
    ALLOC_CACHE.get_or_query(device, desc).map_or(0, |a| a.whole_size)
}

/// A host texture of `desc` (the host's layout) in `state`, placed in a
/// piece of a heap of the allocator's (module comment: whether one may be
/// made for it). `None`, said once, if the allocator or the host refuses
/// it.
#[track_caller]
pub(crate) fn texture(
    host: &crate::host::Host,
    desc: *const D3D12_RESOURCE_DESC,
    state: D3D12_RESOURCE_STATES,
) -> Option<ID3D12Resource> {
    let allocator = allocator(host)?;
    // SAFETY: `desc` is a whole description the caller holds.
    let info = ALLOC_CACHE.get_or_query(&host.device, unsafe { &*desc })?;
    let mut texture = std::ptr::null_mut();
    let (mut bytes, mut how, mut saved) = (0u64, 0u32, 0u64);
    let grow = crate::cardmem::may_grow(block_size());
    // SAFETY: the allocator and the device are live; `desc` is a whole
    // description the caller holds; the out pointers are ours.
    let mut made = unsafe {
        larp_d3d12ma_texture(
            allocator.0,
            host.device.as_raw(),
            desc,
            info.whole_size,
            info.whole_align,
            info.small_size,
            info.small_align,
            state.0,
            grow.into(),
            &mut texture,
            &mut bytes,
            &mut how,
            &mut saved,
        )
    };
    if made.is_err() || texture.is_null() {
        // Under acute VRAM pressure during world entry, flush spare empty heaps
        // down to the tight floor, flag emergency kept-mip trimming, and retry once.
        crate::mips::request_emergency_trim();
        keep_spares(crate::cardmem::SPARES_TIGHT);
        texture = std::ptr::null_mut();
        made = unsafe {
            larp_d3d12ma_texture(
                allocator.0,
                host.device.as_raw(),
                desc,
                info.whole_size,
                info.whole_align,
                info.small_size,
                info.small_align,
                state.0,
                0,
                &mut texture,
                &mut bytes,
                &mut how,
                &mut saved,
            )
        };
    }
    if made.is_err() || texture.is_null() {
        static SAID: std::sync::Once = std::sync::Once::new();
        SAID.call_once(|| {
            tracing::error!(
                error = %windows::core::Error::from(made),
                bytes,
                "placed textures: a host texture could not be placed in a heap: none is made (said once)"
            );
        });
        return None;
    }
    let pool = ((how >> 6) & 7) as usize;
    if how & 16 != 0 || (how & 3) == 2 {
        ahead::made_placing(pool);
    }
    if how & 32 != 0 {
        ahead::taken(pool);
    }
    match how & 3 {
        1 => crate::cardmem::add(crate::cardmem::PAST_TARGET, 1),
        2 => crate::cardmem::add(crate::cardmem::OWN_HEAP, 1),
        _ => {}
    }
    crate::cardmem::add(crate::cardmem::PLACED, 1);
    if how & 4 != 0 {
        crate::cardmem::add(crate::cardmem::PLACED_SMALL, 1);
        crate::cardmem::add(crate::cardmem::PLACED_SMALL_SAVED, saved);
    }
    crate::made::at("texture placed in a heap", bytes);
    // SAFETY: a reference the call gave us.
    Some(unsafe { ID3D12Resource::from_raw(texture) })
}

/// The bytes of the heaps on the card and, of them, those in pieces taken
/// (the allocator's own counts); `None` before the first texture. A piece
/// given back is free space of its heap, for the next texture: the heap
/// itself goes back to the system only when it is empty, so letting
/// textures go lowers the second figure and, as a rule, not the card's
/// memory in use.
pub(crate) fn bytes() -> Option<[u64; 2]> {
    let allocator = ALLOCATOR.get()?.as_ref()?;
    let (mut heaps, mut taken) = (0u64, 0u64);
    // SAFETY: the allocator is live for the run; the out pointers are ours.
    unsafe { larp_d3d12ma_bytes(allocator.0, &mut heaps, &mut taken) };
    Some([heaps, taken])
}

/// The pools' heaps, their count and bytes, the bytes of all the
/// allocator's heaps (the rest are heaps of one texture), and how many of
/// the pools' heaps are empty and kept; `None` before the first texture. A
/// pass over the heaps: for a line, not a frame.
pub(crate) fn blocks() -> Option<[u64; 4]> {
    let allocator = ALLOCATOR.get()?.as_ref()?;
    let (mut count, mut pooled, mut spare, mut all, mut taken) = (0u64, 0u64, 0u64, 0u64, 0u64);
    // SAFETY: the allocator is live for the run; the out pointers are ours.
    unsafe {
        larp_d3d12ma_blocks(allocator.0, &mut count, &mut pooled, &mut spare);
        larp_d3d12ma_bytes(allocator.0, &mut all, &mut taken);
    }
    Some([count, pooled, all, spare])
}

#[inline]
fn should_refresh_pool_stats(last_ms: u64, now_ms: u64, min_interval_ms: u64) -> bool {
    last_ms == 0 || now_ms.saturating_sub(last_ms) >= min_interval_ms
}

/// Lock-free cached `[capacity, holes, spare]` per D3D12MA pool for UI/overlay readers.
/// Never invokes `CalculateStatistics` on the caller thread.
pub(crate) fn cached_pool_occupancy() -> [PoolStats; POOL_COUNT] {
    std::array::from_fn(|i| [0, 1, 2].map(|j| POOL_STATS_CACHE[i][j].load(std::sync::atomic::Ordering::Relaxed)))
}

/// Refreshes per-pool `[capacity, holes, spare]` D3D12MA statistics at most once every 5 s
/// (off the render thread) and returns the cached snapshot.
pub(crate) fn pool_occupancy_throttled() -> Option<[PoolStats; POOL_COUNT]> {
    let allocator = ALLOCATOR.get()?.as_ref()?;
    let start = *POOL_STATS_START.get_or_init(std::time::Instant::now);
    let now_ms = (start.elapsed().as_millis() as u64).max(1);
    let last_ms = POOL_STATS_AT_MS.load(std::sync::atomic::Ordering::Relaxed);
    if should_refresh_pool_stats(last_ms, now_ms, POOL_STATS_INTERVAL_MS)
        && let Ok(guard) = POOL_STATS_LOCK.try_lock()
    {
        let last_checked = POOL_STATS_AT_MS.load(std::sync::atomic::Ordering::Relaxed);
        if should_refresh_pool_stats(last_checked, now_ms, POOL_STATS_INTERVAL_MS) {
            let mut cap = [0u64; POOL_COUNT];
            let mut holes = [0u64; POOL_COUNT];
            let mut spare = [0u64; POOL_COUNT];
            // SAFETY: `allocator` lives for the run and stack arrays match `POOL_COUNT`.
            unsafe {
                larp_d3d12ma_pool_stats(
                    allocator.0,
                    POOL_COUNT as u32,
                    cap.as_mut_ptr(),
                    holes.as_mut_ptr(),
                    spare.as_mut_ptr(),
                );
            }
            for i in 0..POOL_COUNT {
                POOL_STATS_CACHE[i][0].store(cap[i], std::sync::atomic::Ordering::Relaxed);
                POOL_STATS_CACHE[i][1].store(holes[i], std::sync::atomic::Ordering::Relaxed);
                POOL_STATS_CACHE[i][2].store(spare[i], std::sync::atomic::Ordering::Relaxed);
            }
            POOL_STATS_AT_MS.store(now_ms, std::sync::atomic::Ordering::Relaxed);
        }
        drop(guard);
    }
    Some(cached_pool_occupancy())
}

/// Cached bytes currently held in empty D3D12MA pool heaps and `ahead` spare blocks.
pub(crate) fn spare_heap_bytes() -> u64 {
    SPARE_HEAP_BYTES.load(std::sync::atomic::Ordering::Relaxed)
}

/// Refreshes and returns [`spare_heap_bytes`] from the live D3D12MA allocator.
pub(crate) fn refresh_spare_heap_bytes() -> u64 {
    let Some(allocator) = ALLOCATOR.get().and_then(Option::as_ref) else {
        return 0;
    };
    // SAFETY: `allocator` lives for the run.
    let bytes = unsafe { larp_d3d12ma_spare_bytes(allocator.0) };
    SPARE_HEAP_BYTES.store(bytes, std::sync::atomic::Ordering::Relaxed);
    bytes
}

/// Says how many empty heaps each of the pools keeps; up to
/// [`MAX_SHED_PER_TICK`] oldest empty heaps past `count` are released per
/// tick so VRAM never flushes all excess heaps in one frame. Said once a
/// frame, and passed to the pools only when `count` changes or excess empty
/// heaps remain to shed.
pub(crate) fn keep_spares(count: usize) {
    let updated = {
        let mut state = SPARE_STATE.lock().unwrap_or_else(std::sync::PoisonError::into_inner);
        state.update(count, ALLOCATOR.get().and_then(Option::as_ref), |alloc, target| {
            // SAFETY: the allocator is live for the run and `SPARE_STATE`
            // serializes every `larp_d3d12ma_spares` call.
            unsafe { larp_d3d12ma_spares(alloc.0, target as u64, MAX_SHED_PER_TICK) != 0 }
        })
    };
    if updated {
        refresh_spare_heap_bytes();
    }
}

#[cfg(test)]
mod tests {
    use super::{BLOCK_LARGE, BLOCK_TIGHT, MAX_SHED_PER_TICK, SpareState, choose_block_size};
    use std::sync::atomic::{AtomicUsize, Ordering};

    #[test]
    fn choose_block_size_uses_32mib_under_9gib_and_64mib_otherwise() {
        const GIB: u64 = 1 << 30;
        assert_eq!(choose_block_size(0), BLOCK_LARGE);
        assert_eq!(choose_block_size(8 * GIB), BLOCK_TIGHT);
        assert_eq!(choose_block_size((9 * GIB) - 1), BLOCK_TIGHT);
        assert_eq!(choose_block_size(9 * GIB), BLOCK_LARGE);
        assert_eq!(choose_block_size(16 * GIB), BLOCK_LARGE);
    }

    #[test]
    fn sheds_gradually_until_has_excess_clears_then_short_circuits() {
        let empty = AtomicUsize::new(6);
        let calls = AtomicUsize::new(0);
        let apply = |_: (), count: usize| {
            calls.fetch_add(1, Ordering::Relaxed);
            let cur = empty.load(Ordering::Relaxed);
            if cur > count {
                let release = (cur - count).min(MAX_SHED_PER_TICK as usize);
                empty.store(cur - release, Ordering::Relaxed);
                cur - release > count
            } else {
                false
            }
        };
        let mut state = SpareState::new(12);
        state.apply_initial((), apply);
        assert!(state.update(2, Some(()), apply));
        assert_eq!(empty.load(Ordering::Relaxed), 4);
        assert!(state.has_excess);
        assert!(state.update(2, Some(()), apply));
        assert_eq!(empty.load(Ordering::Relaxed), 2);
        assert!(!state.has_excess);
        let before = calls.load(Ordering::Relaxed);
        assert!(!state.update(2, Some(()), apply));
        assert_eq!(calls.load(Ordering::Relaxed), before);
    }

    #[test]
    fn pool_stats_cooldown_throttles_queries() {
        assert!(super::should_refresh_pool_stats(0, 1, 5_000));
        assert!(!super::should_refresh_pool_stats(1_000, 5_999, 5_000));
        assert!(super::should_refresh_pool_stats(1_000, 6_000, 5_000));
        assert_eq!(super::cached_pool_occupancy(), [[0; 3]; super::POOL_COUNT]);
    }

    #[test]
    fn five_pool_layout_and_waste_bound_match_abi() {
        assert_eq!(super::POOL_COUNT, 5);
        assert_eq!(super::POOL_NAMES, ["tex", "rt", "tex4k", "tex1m", "tex4m"]);
        assert_eq!(
            crate::cardmem::pool_blocks(64 << 20, false),
            [64 << 20, 64 << 20, 8 << 20, 16 << 20, 32 << 20]
        );
        assert_eq!(
            crate::cardmem::pool_blocks(32 << 20, true),
            [32 << 20, 32 << 20, 8 << 20, 8 << 20, 16 << 20]
        );
        assert!(crate::cardmem::waste_ok(0, 0, 8 << 20));
        assert!(!crate::cardmem::waste_ok(96 << 20, 16 << 20, 8 << 20));
        assert!(crate::cardmem::waste_ok(88 << 20, 16 << 20, 8 << 20));
    }
}
