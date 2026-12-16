//! Background pre-allocation of one spare heap block per streamed-texture pool
//! (`ahead[5]` in `d3d12ma/shim.cpp`), avoiding synchronous heap creation stalls
//! on texture placement threads.

use std::collections::VecDeque;
use std::sync::OnceLock;
use std::sync::atomic::{AtomicU64, Ordering::Relaxed};
use std::time::{Duration, Instant};

use super::{ALLOCATOR, POOL_COUNT, larp_d3d12ma_drop_ahead, larp_d3d12ma_make_ahead, larp_d3d12ma_pool};

const EVERY: Duration = Duration::from_millis(50);
const LEAST_FREE: u64 = 48 << 20;
const WINDOW: Duration = Duration::from_secs(2);
const POOLS: [usize; 4] = [0, 2, 3, 4];
const PAUSE_USAGE_PCT: u64 = 80;
const MAX_SPARE_BYTES: u64 = 512 << 20;

fn should_pause(used: u64, budget: u64, spare_bytes: u64) -> bool {
    spare_bytes > MAX_SPARE_BYTES
        || (budget > 0
            && u128::from(used).saturating_mul(100)
                > u128::from(budget).saturating_mul(u128::from(PAUSE_USAGE_PCT)))
}

fn enabled() -> bool {
    static ON: OnceLock<bool> = OnceLock::new();
    *ON.get_or_init(|| {
        let on = std::env::var("LARP_TEXTURE_HEAP_AHEAD").as_deref().map(str::trim) != Ok("0");
        tracing::info!(on, "texture heaps made ahead (LARP_TEXTURE_HEAP_AHEAD)");
        on
    })
}

#[derive(Default)]
struct Window {
    samples: VecDeque<(Duration, u64, u64)>,
}

impl Window {
    fn push(&mut self, at: Duration, taken: u64, placed: u64) -> (u64, bool) {
        while self
            .samples
            .front()
            .is_some_and(|s| at.saturating_sub(s.0) > WINDOW)
        {
            self.samples.pop_front();
        }
        self.samples.push_back((at, taken, placed));
        let first = self.samples.front().copied().unwrap_or((at, taken, placed));
        (taken.saturating_sub(first.1), placed > first.2)
    }
}

#[derive(Clone, Copy, Default)]
struct PoolInfo {
    block: u64,
    held: u64,
    taken: u64,
    ahead: bool,
}

impl PoolInfo {
    fn free(self) -> u64 {
        self.held
            .saturating_sub(self.taken)
            .saturating_sub(if self.ahead { self.block } else { 0 })
    }
}

static PLACED_BY_POOL: [AtomicU64; POOL_COUNT] = [const { AtomicU64::new(0) }; POOL_COUNT];
static TAKEN_AHEAD: AtomicU64 = AtomicU64::new(0);
static MADE_AHEAD: AtomicU64 = AtomicU64::new(0);
static DROPPED_AHEAD: AtomicU64 = AtomicU64::new(0);

pub(super) fn made_placing(pool: usize) {
    if let Some(c) = PLACED_BY_POOL.get(pool) {
        c.fetch_add(1, Relaxed);
    }
}

pub(super) fn taken(_pool: usize) {
    TAKEN_AHEAD.fetch_add(1, Relaxed);
}

#[allow(dead_code)]
pub(crate) fn totals() -> [u64; 3] {
    [
        MADE_AHEAD.load(Relaxed),
        TAKEN_AHEAD.load(Relaxed),
        DROPPED_AHEAD.load(Relaxed),
    ]
}

fn figures(at: usize) -> Option<PoolInfo> {
    let allocator = ALLOCATOR.get()?.as_ref()?;
    let (mut block, mut held, mut taken, mut ahead) = (0u64, 0u64, 0u64, 0i32);
    // SAFETY: `allocator` lives for the run and out pointers are stack locals.
    unsafe {
        larp_d3d12ma_pool(
            allocator.0,
            at as i32,
            &mut block,
            &mut held,
            &mut taken,
            &mut ahead,
        );
    }
    Some(PoolInfo {
        block,
        held,
        taken,
        ahead: ahead != 0,
    })
}

fn make(at: usize) -> bool {
    let Some(allocator) = ALLOCATOR.get().and_then(Option::as_ref) else {
        return false;
    };
    let mut made = 0i32;
    // SAFETY: `allocator` lives for the run.
    let hr = unsafe { larp_d3d12ma_make_ahead(allocator.0, at as i32, &mut made) };
    hr.is_ok() && hr.0 == 0
}

fn drop_ahead(at: usize) -> bool {
    let Some(allocator) = ALLOCATOR.get().and_then(Option::as_ref) else {
        return false;
    };
    // SAFETY: `allocator` lives for the run.
    unsafe { larp_d3d12ma_drop_ahead(allocator.0, at as i32) != 0 }
}

pub(super) fn start() {
    static STARTED: OnceLock<()> = OnceLock::new();
    if !enabled() {
        return;
    }
    STARTED.get_or_init(|| {
        let made = std::thread::Builder::new()
            .name("larp-heap-ahead".to_owned())
            .spawn(|| {
                use windows_sys::Win32::System::Threading::{
                    GetCurrentThread, SetThreadPriority, THREAD_PRIORITY_BELOW_NORMAL,
                };
                // SAFETY: sets priority of the current worker thread.
                unsafe { SetThreadPriority(GetCurrentThread(), THREAD_PRIORITY_BELOW_NORMAL) };
                run();
            });
        if let Err(e) = made {
            tracing::warn!(error = %e, "texture heaps made ahead: failed to spawn worker thread");
        }
    });
}

fn run() {
    let start = Instant::now();
    let mut history: [Window; POOL_COUNT] = std::array::from_fn(|_| Window::default());
    loop {
        std::thread::sleep(EVERY);
        let pressed = crate::cardmem::ahead_pressed();
        let mut spare_bytes = crate::texheap::refresh_spare_heap_bytes();
        let paused = pressed
            || spare_bytes > MAX_SPARE_BYTES
            || crate::cardmem::figures().is_some_and(|f| should_pause(f.used, f.budget, spare_bytes));
        if paused {
            crate::texheap::keep_spares(crate::cardmem::SPARES_TIGHT);
        }
        for at in POOLS {
            let Some(pool) = figures(at) else { continue };
            let (grew, placed) = history[at].push(
                start.elapsed(),
                pool.taken,
                PLACED_BY_POOL[at].load(Relaxed),
            );
            if pool.block == 0 {
                continue;
            }
            if paused {
                if pool.ahead && drop_ahead(at) {
                    DROPPED_AHEAD.fetch_add(1, Relaxed);
                    spare_bytes = spare_bytes.saturating_sub(pool.block);
                }
                continue;
            }
            if !pool.ahead
                && (placed || pool.free() < LEAST_FREE.max(grew))
                && crate::cardmem::may_grow(pool.block)
                && spare_bytes.saturating_add(pool.block) <= MAX_SPARE_BYTES
                && make(at)
            {
                MADE_AHEAD.fetch_add(1, Relaxed);
                spare_bytes = spare_bytes.saturating_add(pool.block);
            }
        }
        crate::texheap::refresh_spare_heap_bytes();
    }
}

#[cfg(test)]
mod tests {
    use super::{MAX_SPARE_BYTES, should_pause};

    #[test]
    fn pauses_when_usage_exceeds_80_pct_or_spares_exceed_512_mib() {
        let gib = |n: u64| n << 30;
        let budget = gib(15);
        assert!(!should_pause(gib(12), budget, 256 << 20));
        assert!(should_pause(gib(12) + 100, budget, 256 << 20));
        assert!(!should_pause(gib(8), budget, MAX_SPARE_BYTES));
        assert!(should_pause(gib(8), budget, MAX_SPARE_BYTES + 1));
    }
}
