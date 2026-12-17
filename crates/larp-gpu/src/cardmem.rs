//! The card's memory as one budget for the whole layer: what the system
//! allows, what the layer aims to stay under, and what each pool may be
//! asked to give up for it.
//!
//! The system accounts a budget of the card's own memory to the process and
//! does not refuse what goes past it: it moves the excess to the PC's
//! memory, the card then reads it from there, and frames take seconds until
//! the device is removed (two release runs on a card with a budget of
//! 7.1 GB, as a Series S: 11.8 and 13.6 GB in use at the removal). Nothing
//! of the title's sizes itself by the host's card (its budgets are constants
//! by console), so the bound is the layer's to keep. `crate::hostmem` is
//! the account of what each pool holds; this module is what is done with it.
//!
//! **The figures.** The system's budget and use ([`figures`]) are asked once
//! a frame and held: every reader in a frame goes by the same figures, and
//! a copy made on a title thread costs no call into the system. The launch
//! may name a lower budget (`larp run --card-budget`, [`ask`]): for a
//! card other programs share, and for a run on a large card that is to
//! behave as a small one.
//!
//! **The target** is the budget less a margin ([`Figures::target`]): the
//! system's budget moves by hundreds of MB while a title runs, and what no
//! pool names (the runtime's and the driver's own) grows with it. The layer
//! aims to keep the use at or under the target.
//!
//! **The classes.** A pool is of one class ([`Class`]), which says what is
//! done with it when the use nears the target, in this order:
//! - a cache is dropped (the kept mip textures, `crate::mips` `Store::trim`;
//!   free space of the layer's heaps);
//! - what can be placed in the PC's memory instead is placed there
//!   ([`may_place`], asked when a copy is made);
//! - the title's own demand is left to the title, which bounds it by its
//!   stream budget: that budget stepped down while the world ran had the
//!   title retry refused loads tens of thousands of times a frame and shed
//!   slowly, so nothing here moves it; the player can ask for coarser
//!   streamed textures (the texture detail, [`ask_texture_drop`]), which the
//!   title then streams by its own level choice;
//! - the rest is required and is never refused.
//!
//! What was given up is counted in every build and said with the account's
//! line ([`line`]).

use std::sync::{Mutex, OnceLock};
use std::sync::atomic::{AtomicBool, AtomicU32, AtomicU64, Ordering::Relaxed};
use std::time::{Duration, Instant};

use crate::hostmem::Pool;

/// What may be done with a pool's memory when the use nears the target
/// (module comment), in the order it is done.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
#[repr(usize)]
pub(crate) enum Class {
    /// Held to save work, made again from what the title or the layer still
    /// has: dropped first.
    Cache = 0,
    /// On the card for speed, with a variant in the PC's memory.
    Placeable,
    /// What the title streams, bounded by its own stream budget.
    TitleDemand,
    /// What the title's frame cannot do without.
    Required,
}

/// Every class, in [`Class`]'s order, with its name in the line.
pub(crate) const CLASSES: [(Class, &str); 4] = [
    (Class::Cache, "cache"),
    (Class::Placeable, "placeable"),
    (Class::TitleDemand, "the title's streaming"),
    (Class::Required, "required"),
];

/// The class of `pool`'s memory on the card. The streamed textures are two
/// classes in one pool: the kept ones are a cache, counted apart by the
/// caller (`crate::mips::kept_bytes`).
pub(crate) fn class(pool: Pool) -> Class {
    match pool {
        Pool::Streamed | Pool::Geometry => Class::TitleDemand,
        Pool::Copies | Pool::Bind => Class::Placeable,
        Pool::Textures
        | Pool::FedHeap
        | Pool::RayTracing
        | Pool::FrameGen
        | Pool::Sharpen
        | Pool::Upload
        | Pool::ReadBack
        | Pool::Diagnostics
        | Pool::AliasPool => Class::Required,
    }
}

/// The budget the launch asked for, in bytes; 0: the system's.
static ASKED: AtomicU64 = AtomicU64::new(0);

pub(crate) fn requested() -> u64 {
    ASKED.load(Relaxed)
}

/// The launch names a budget of the card's memory (`larp run
/// --card-budget`), in bytes: it takes the place of the system's where it
/// is lower. Call before the title runs.
pub fn ask(budget: Option<u64>) {
    ASKED.store(budget.unwrap_or(0), Relaxed);
    if let Some(b) = budget {
        tracing::info!("card memory: budget {} MB (--card-budget); the lower of it and the system's holds", b >> 20);
    }
}

/// Cards with at most this many GiB of dedicated VRAM keep [`SMALL_CARD_HEADROOM`] free.
const SMALL_CARD_GIB_MAX: u64 = 8;
/// Headroom reserved out of the DXGI budget on `<= 8 GB` cards to prevent spill/OOM.
pub(crate) const SMALL_CARD_HEADROOM: u64 = 512 << 20;

/// Returns the 512 MiB safety headroom to keep free on `<= 8 GiB` cards (`0` otherwise).
pub(crate) const fn kept_free(dedicated_vram: u64) -> u64 {
    if dedicated_vram > 0 && dedicated_vram.div_ceil(1 << 30) <= SMALL_CARD_GIB_MAX {
        SMALL_CARD_HEADROOM
    } else {
        0
    }
}

/// Computes `(effective_budget, headroom)` from the system DXGI budget, optional
/// `--card-budget` override (`0` if unset), and card dedicated VRAM size.
pub(crate) fn planned_budget(system: u64, asked: u64, dedicated_vram: u64) -> (u64, u64) {
    let headroom = kept_free(dedicated_vram);
    let after_headroom = system.saturating_sub(headroom);
    let budget = if asked == 0 {
        after_headroom
    } else {
        after_headroom.min(asked)
    };
    (budget, headroom)
}

/// The card's memory as the layer goes by it, in bytes.
#[derive(Debug, Clone, Copy)]
pub(crate) struct Figures {
    /// The budget: the system's (minus small-card headroom), or the launch's where lower.
    pub(crate) budget: u64,
    /// The system's own budget.
    pub(crate) system: u64,
    /// Headroom reserved out of the system budget for `<= 8 GiB` cards.
    pub(crate) headroom: u64,
    /// The card's own memory in use, by the system's count.
    pub(crate) used: u64,
}

impl Figures {
    /// What the layer aims to stay under: the budget less a sixteenth of
    /// it, at least [`MARGIN_LEAST`].
    pub(crate) fn target(&self) -> u64 {
        self.budget.saturating_sub((self.budget / 16).max(MARGIN_LEAST))
    }

    /// The free space the streamed textures' heaps are held at while the
    /// use is near the target (`crate::mips` `Store::trim`): what the
    /// textures of the next frames take with no heap made. A sixteenth of
    /// the budget, between [`RESERVE_LEAST`] and [`RESERVE_MOST`].
    pub(crate) fn reserve(&self) -> u64 {
        (self.budget / 16).clamp(RESERVE_LEAST, RESERVE_MOST)
    }

    /// Bytes over the target including reserve, used as a give-back target.
    pub(crate) fn kept_asked(&self) -> u64 {
        self.used.saturating_add(self.reserve()).saturating_sub(self.target())
    }

    /// Hysteresis-filtered pressure check against target (`was` stays sticky within `reserve`).
    pub(crate) fn pressed(&self, was: bool) -> bool {
        let target = self.target();
        if self.used > target {
            true
        } else if self.used.saturating_add(self.reserve()) < target {
            false
        } else {
            was
        }
    }
}

/// The least margin between the budget and the target.
const MARGIN_LEAST: u64 = 256 << 20;
/// The bounds of [`Figures::reserve`].
const RESERVE_LEAST: u64 = 256 << 20;
const RESERVE_MOST: u64 = 1 << 30;

/// How long figures are held when no frame begins (a load).
const HELD: Duration = Duration::from_millis(50);

/// The last look at the system: the frame and the time of it, what it
/// gave, and the bytes of the streamed textures' heaps then.
struct Look {
    frame: u64,
    at: Option<Instant>,
    figures: Option<Figures>,
    heaps: u64,
    spares: usize,
    last_watch_seq: u64,
    governor: DynamicGovernor,
}

static LOOK: Mutex<Look> = Mutex::new(Look {
    frame: 0,
    at: None,
    figures: None,
    heaps: 0,
    spares: SPARES_TIGHT,
    last_watch_seq: 0,
    governor: DynamicGovernor::new(),
});

/// The card's room under the target at the last look, in bytes: the
/// target less the use, 0 past it; `u64::MAX` before a look or where the
/// system reports no figures ([`room`]).
static ROOM: AtomicU64 = AtomicU64::new(u64::MAX);

/// The card's room under the target as of the last look ([`ROOM`]),
/// without taking this module's lock.
#[allow(dead_code)]
pub(crate) fn room() -> u64 {
    ROOM.load(Relaxed)
}

/// Lock-free 1 Hz DXGI `QueryVideoMemoryInfo` look-aside snapshot.
/// Readers never block or invoke DXGI; the `"larp-vram-watch"` thread updates
/// the four segment counters once per second at `THREAD_PRIORITY_BELOW_NORMAL`.
struct VramWatch {
    seq: AtomicU64,
    local_usage: AtomicU64,
    local_budget: AtomicU64,
    nonlocal_usage: AtomicU64,
    nonlocal_budget: AtomicU64,
}

impl VramWatch {
    const fn new() -> Self {
        Self {
            seq: AtomicU64::new(0),
            local_usage: AtomicU64::new(0),
            local_budget: AtomicU64::new(0),
            nonlocal_usage: AtomicU64::new(0),
            nonlocal_budget: AtomicU64::new(0),
        }
    }

    fn store(&self, local_usage: u64, local_budget: u64, nonlocal_usage: u64, nonlocal_budget: u64) {
        let s = self.seq.load(Relaxed);
        self.seq.store(s.wrapping_add(1), std::sync::atomic::Ordering::Release);
        self.local_usage.store(local_usage, Relaxed);
        self.local_budget.store(local_budget, Relaxed);
        self.nonlocal_usage.store(nonlocal_usage, Relaxed);
        self.nonlocal_budget.store(nonlocal_budget, Relaxed);
        self.seq.store(s.wrapping_add(2), std::sync::atomic::Ordering::Release);
    }

    #[inline]
    fn read_seq(&self) -> Option<(u64, [u64; 4])> {
        for _ in 0..8 {
            let s1 = self.seq.load(std::sync::atomic::Ordering::Acquire);
            if s1 == 0 {
                return None;
            }
            if (s1 & 1) != 0 {
                std::hint::spin_loop();
                continue;
            }
            let local_usage = self.local_usage.load(Relaxed);
            let local_budget = self.local_budget.load(Relaxed);
            let nonlocal_usage = self.nonlocal_usage.load(Relaxed);
            let nonlocal_budget = self.nonlocal_budget.load(Relaxed);
            std::sync::atomic::fence(std::sync::atomic::Ordering::Acquire);
            let s2 = self.seq.load(Relaxed);
            if s1 == s2 {
                return Some((s1, [local_usage, local_budget, nonlocal_usage, nonlocal_budget]));
            }
        }
        None
    }

    #[cfg(test)]
    #[inline]
    fn read(&self) -> Option<[u64; 4]> {
        self.read_seq().map(|(_, v)| v)
    }
}

static VRAM_WATCH: VramWatch = VramWatch::new();
static VRAM_WATCH_WRITE: Mutex<()> = Mutex::new(());
static VRAM_WATCH_INIT: OnceLock<()> = OnceLock::new();

fn refresh_vram_watch_now() -> Option<[u64; 4]> {
    let host = crate::host::host()?;
    let [local_budget, local_usage, nonlocal_budget, nonlocal_usage] = host.video_memory()?;
    let _guard = VRAM_WATCH_WRITE.lock().unwrap_or_else(std::sync::PoisonError::into_inner);
    VRAM_WATCH.store(local_usage, local_budget, nonlocal_usage, nonlocal_budget);
    Some([local_budget, local_usage, nonlocal_budget, nonlocal_usage])
}

fn ensure_vram_watch() {
    if crate::host::host().is_none() {
        return;
    }
    VRAM_WATCH_INIT.get_or_init(|| {
        let _ = refresh_vram_watch_now();
        let _ = std::thread::Builder::new()
            .name("larp-vram-watch".into())
            .spawn(|| {
                #[cfg(windows)]
                unsafe {
                    use windows::Win32::System::Threading::{
                        GetCurrentThread, SetThreadPriority, THREAD_PRIORITY_BELOW_NORMAL,
                    };
                    let _ = SetThreadPriority(GetCurrentThread(), THREAD_PRIORITY_BELOW_NORMAL);
                }
                loop {
                    std::thread::sleep(Duration::from_secs(1));
                    let _ = refresh_vram_watch_now();
                }
            });
    });
}

fn vram_watch_snapshot() -> Option<(u64, [u64; 4])> {
    ensure_vram_watch();
    if let Some((seq, [local_usage, local_budget, nonlocal_usage, nonlocal_budget])) =
        VRAM_WATCH.read_seq()
    {
        return Some((seq, [local_budget, local_usage, nonlocal_budget, nonlocal_usage]));
    }
    let _ = refresh_vram_watch_now()?;
    let (seq, [local_usage, local_budget, nonlocal_usage, nonlocal_budget]) =
        VRAM_WATCH.read_seq()?;
    Some((seq, [local_budget, local_usage, nonlocal_budget, nonlocal_usage]))
}

fn vram_watch_video_memory() -> Option<[u64; 4]> {
    vram_watch_snapshot().map(|(_, v)| v)
}

/// Safe force-refresh helper for OOM recovery paths when a fresh DXGI query
/// is explicitly required; updates the lock-free `VramWatch` snapshot too.
#[allow(dead_code)]
pub(crate) fn force_refresh_video_memory() -> Option<[u64; 4]> {
    refresh_vram_watch_now()
}

/// Lock-free `[local, nonlocal]` memory groups for UI/overlay readers when
/// `LARP_MEMORY_LOOK_ASIDE` is enabled; falls back to synchronous DXGI when disabled.
pub(crate) fn video_memory_groups() -> Option<[[u64; 4]; 2]> {
    if !crate::perf_flags::memory_look_aside() {
        return crate::host::host().and_then(|h| h.video_memory_groups());
    }
    let [local_budget, local_usage, nonlocal_budget, nonlocal_usage] = vram_watch_video_memory()?;
    Some([
        [local_budget, local_usage, 0, 0],
        [nonlocal_budget, nonlocal_usage, 0, 0],
    ])
}

/// The WDDM spill guard applies from 7 through 17 GiB of dedicated VRAM.
const SPILL_GUARD_MIN_DEDICATED: u64 = 7 << 30;
const SPILL_GUARD_MAX_DEDICATED: u64 = 17 << 30;
/// In `LARP_SPILL_TRIM=auto` (default), require actual shared-VRAM spill
/// (`nonlocal_usage > 1 GiB`) alongside `used > system` so cards with ample
/// VRAM headroom never churn pools/heaps on transient local budget spikes.
const SPILL_NONLOCAL_THRESHOLD: u64 = 1024 << 20;
const SPILL_SUSTAINED_LOOKS: u32 = 12;
const SPILL_TRIM_COOLDOWN_LOOKS: u32 = 30;
const SPILL_CARD_POOL_KEEP_EMPTY: usize = 2;

#[inline]
const fn spill_guard_eligible(dedicated: u64) -> bool {
    dedicated >= SPILL_GUARD_MIN_DEDICATED && dedicated <= SPILL_GUARD_MAX_DEDICATED
}

#[derive(Debug, Default, Clone, Copy, PartialEq, Eq)]
struct WddmSpillAction {
    warn: bool,
    trim: bool,
    sustained: u32,
}

#[derive(Default)]
struct WddmSpillGuard {
    over_streak: u32,
    cooldown: u32,
    warned: bool,
}

impl WddmSpillGuard {
    const fn new() -> Self {
        Self { over_streak: 0, cooldown: 0, warned: false }
    }

    fn observe(
        &mut self,
        dedicated: u64,
        figures: Figures,
        nonlocal_usage: u64,
        mode: crate::perf_flags::SpillTrimMode,
    ) -> WddmSpillAction {
        if mode == crate::perf_flags::SpillTrimMode::Off || !spill_guard_eligible(dedicated) {
            self.over_streak = 0;
            return WddmSpillAction::default();
        }
        let local_over = figures.system > 0 && figures.used > figures.system;
        let spilling = match mode {
            crate::perf_flags::SpillTrimMode::Off => false,
            crate::perf_flags::SpillTrimMode::On => local_over,
            crate::perf_flags::SpillTrimMode::Auto => {
                local_over && nonlocal_usage > SPILL_NONLOCAL_THRESHOLD
            }
        };
        if spilling {
            self.over_streak = self.over_streak.saturating_add(1);
            if self.over_streak >= SPILL_SUSTAINED_LOOKS {
                let warn = !self.warned;
                self.warned = true;
                let trim = self.cooldown == 0;
                if trim {
                    self.cooldown = SPILL_TRIM_COOLDOWN_LOOKS;
                } else {
                    self.cooldown -= 1;
                }
                return WddmSpillAction { warn, trim, sustained: self.over_streak };
            }
        } else {
            self.over_streak = 0;
            self.cooldown = self.cooldown.saturating_sub(1);
        }
        WddmSpillAction { warn: false, trim: false, sustained: self.over_streak }
    }
}

static WDDM_SPILL_GUARD: Mutex<WddmSpillGuard> = Mutex::new(WddmSpillGuard::new());
static SPILL_TRIM_RUNNING: AtomicBool = AtomicBool::new(false);

fn spill_dedicated() -> u64 {
    crate::host::host().map_or(0, |h| h.dedicated_video_memory())
}

fn check_wddm_spill_guard(
    figures: Option<Figures>,
    nonlocal_usage: u64,
    mode: crate::perf_flags::SpillTrimMode,
) {
    if mode == crate::perf_flags::SpillTrimMode::Off {
        return;
    }
    let Some(figures) = figures else { return };
    let dedicated = spill_dedicated();
    if !spill_guard_eligible(dedicated) {
        return;
    }
    let action = WDDM_SPILL_GUARD
        .lock()
        .unwrap_or_else(std::sync::PoisonError::into_inner)
        .observe(dedicated, figures, nonlocal_usage, mode);
    if action.warn {
        tracing::warn!(
            used_mb = figures.used >> 20,
            budget_mb = figures.system >> 20,
            nonlocal_mb = nonlocal_usage >> 20,
            dedicated_mb = dedicated >> 20,
            sustained_looks = action.sustained,
            "WDDM VRAM budget exceeded; consider lowering RT/GI/streaming settings"
        );
    }
    if action.trim {
        let _ = trim_spill_now();
    }
}

fn trim_spill_caches() {
    // Trim only non-required caches on the background thread; never block render/submit.
    crate::texheap::keep_spares(SPARES_TIGHT);
    crate::mips::trim_if_needed();
    crate::rt::prune_live();
    crate::card_pool::trim(SPILL_CARD_POOL_KEEP_EMPTY);
    crate::allocators::trim_free(8);
    let _ = refresh_vram_watch_now();
}

struct SpillTrimRunning;

impl Drop for SpillTrimRunning {
    fn drop(&mut self) {
        SPILL_TRIM_RUNNING.store(false, std::sync::atomic::Ordering::Release);
    }
}

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub(crate) enum SpillTrim {
    Started,
    StillRunning,
    NoThread,
}

pub(crate) fn trim_spill_now() -> SpillTrim {
    if SPILL_TRIM_RUNNING.swap(true, std::sync::atomic::Ordering::AcqRel) {
        return SpillTrim::StillRunning;
    }
    let running = SpillTrimRunning;
    let spawned = std::thread::Builder::new().name("larp-spill-trim".into()).spawn(move || {
        #[cfg(windows)]
        unsafe {
            use windows::Win32::System::Threading::{
                GetCurrentThread, SetThreadPriority, THREAD_PRIORITY_BELOW_NORMAL,
            };
            let _ = SetThreadPriority(GetCurrentThread(), THREAD_PRIORITY_BELOW_NORMAL);
        }
        let _running = running;
        let started = Instant::now();
        trim_spill_caches();
        tracing::info!("card memory: off-thread WDDM spill trim took {} ms", started.elapsed().as_millis());
    });
    if let Err(e) = spawned {
        tracing::warn!(error = %e, "card memory: no thread for off-thread WDDM spill trim");
        return SpillTrim::NoThread;
    }
    SpillTrim::Started
}

/// The figures of this frame and the streamed textures' heaps' bytes at the
/// look that gave them; the system is asked at the first call of a frame
/// (and after [`HELD`] where none begins). `None`: the system reports none.
fn look() -> (Option<Figures>, u64) {
    let frame = crate::frame::current();
    let mut l = LOOK.lock().unwrap_or_else(std::sync::PoisonError::into_inner);
    if l.at.is_some_and(|at| l.frame == frame && at.elapsed() < HELD) {
        return (l.figures, l.heaps);
    }
    let asked = ASKED.load(Relaxed);
    let look_aside = crate::perf_flags::memory_look_aside();
    let mut watch_seq = 0u64;
    let mut nonlocal_usage = 0u64;
    l.figures = crate::host::host().and_then(|h| {
        let [system, used, _, shared_used] = if look_aside {
            let (seq, vals) = vram_watch_snapshot()?;
            watch_seq = seq;
            vals
        } else {
            h.video_memory()?
        };
        nonlocal_usage = shared_used;
        let (budget, headroom) = planned_budget(system, asked, h.dedicated_video_memory());
        Some(Figures {
            budget,
            system,
            headroom,
            used,
        })
    });
    l.heaps = crate::texheap::bytes().map_or(0, |[heaps, _]| heaps);
    ROOM.store(l.figures.map_or(u64::MAX, |f| f.target().saturating_sub(f.used)), Relaxed);
    if !look_aside || (watch_seq != 0 && watch_seq != l.last_watch_seq) {
        PLACED_SINCE.store(0, Relaxed);
        l.last_watch_seq = watch_seq;
    }
    let now = Instant::now();
    (l.frame, l.at) = (frame, Some(now));
    add(LOOKS, 1);
    if l.figures.is_some_and(|f| f.used > f.target()) {
        add(LOOKS_OVER, 1);
    }
    let figures = l.figures;
    let heaps = l.heaps;
    let spare_bytes = crate::texheap::refresh_spare_heap_bytes();
    let mut next_spares = spare_blocks_with_hysteresis(figures, l.spares);
    if spare_bytes > (512 << 20)
        || figures.is_some_and(|f| {
            f.budget > 0 && u128::from(f.used).saturating_mul(100) > u128::from(f.budget).saturating_mul(80)
        })
    {
        next_spares = SPARES_TIGHT;
    }
    l.spares = next_spares;
    let gov_change = if dynamic_vram_enabled() {
        l.governor.step(figures, now)
    } else {
        None
    };
    drop(l);
    if let Some((old_stage, new_stage, reason)) = gov_change {
        let (max_dim, tex_drop) = stage_policy(new_stage);
        DYNAMIC_STAGE.store(new_stage, Relaxed);
        AUTO_MAX_TEX_DIM.store(max_dim, Relaxed);
        AUTO_TEXTURE_DROP.store(u64::from(tex_drop), Relaxed);
        tracing::info!(
            old_stage,
            new_stage,
            max_tex_dim = max_dim,
            auto_texture_drop = tex_drop,
            used_mb = figures.map_or(0, |f| f.used >> 20),
            target_mb = figures.map_or(0, |f| f.target() >> 20),
            budget_mb = figures.map_or(0, |f| f.budget >> 20),
            "card memory: dynamic VRAM stage {old_stage} -> {new_stage} (max_tex_dim={max_dim}, drop=-{tex_drop}; {reason})"
        );
    }
    crate::texheap::keep_spares(next_spares);
    let spill_mode = crate::perf_flags::spill_trim_mode();
    if spill_mode != crate::perf_flags::SpillTrimMode::Off {
        check_wddm_spill_guard(figures, nonlocal_usage, spill_mode);
    }
    (figures, heaps)
}

/// Maximum empty heaps kept per streamed-texture pool (`<= 12` blocks:
/// `<= 768 MiB` at `64 MiB` blocks, `<= 384 MiB` at `32 MiB` blocks), scaled
/// down dynamically as target headroom shrinks.
pub(crate) const SPARES_ROOM: usize = 4;
/// Minimum empty heaps kept per pool when use exceeds target, headroom is
/// tight, or the system reports no figures.
pub(crate) const SPARES_TIGHT: usize = 2;
/// Hysteresis band required before lowering an already-raised spare count.
const SPARE_HYSTERESIS_BYTES: u64 = 256 << 20;

/// Computes the unbuffered target spare count for `figures` and heap `block`
/// size by scaling linearly with half of available target headroom.
pub(crate) fn spare_blocks_for_block(figures: Option<Figures>, block: u64) -> usize {
    let block = block.max(1);
    match figures {
        Some(f) if f.used <= f.target() => {
            let headroom = f.target().saturating_sub(f.used);
            ((headroom / 2 / block) as usize).clamp(SPARES_TIGHT, SPARES_ROOM)
        }
        _ => SPARES_TIGHT,
    }
}

/// Updates the spare block target for `block` with a `256 MiB` hysteresis band
/// before lowering from `current`, while raising immediately when headroom grows.
pub(crate) fn spare_blocks_with_hysteresis_for_block(
    figures: Option<Figures>,
    current: usize,
    block: u64,
) -> usize {
    let block = block.max(1);
    let raw = spare_blocks_for_block(figures, block);
    if raw >= current {
        return raw;
    }
    let Some(f) = figures else {
        return SPARES_TIGHT;
    };
    if f.used > f.target() {
        return SPARES_TIGHT;
    }
    let headroom = f.target().saturating_sub(f.used);
    let padded = (((headroom + SPARE_HYSTERESIS_BYTES) / 2 / block) as usize)
        .clamp(SPARES_TIGHT, SPARES_ROOM);
    if padded < current { padded } else { current }
}

/// Updates the spare block target with a `256 MiB` hysteresis band before
/// lowering from `current`, while raising immediately when headroom grows.
pub(crate) fn spare_blocks_with_hysteresis(figures: Option<Figures>, current: usize) -> usize {
    spare_blocks_with_hysteresis_for_block(figures, current, crate::texheap::block_size())
}

/// The card's memory as the layer goes by it this frame; `None`: the
/// system reports no figures.
pub(crate) fn figures() -> Option<Figures> {
    look().0
}

/// The texture detail the player asked for (`larp_game` `settings.rs`
/// `Target::TextureDetail`): how many levels below the title's choice every
/// streamed texture is asked for, 0 to 2. The title's own band choice is
/// replaced whole by one that takes this many bands off its answer
/// (`apps/larp` `hooks.rs` `stream_band`); the title then drops the
/// levels through its own jobs and sets its own views. Textures loaded
/// whole with their resource have no bands and keep every level.
static USER_TEXTURE_DROP: AtomicU64 = AtomicU64::new(0);
static AUTO_TEXTURE_DROP: AtomicU64 = AtomicU64::new(0);
static AUTO_MAX_TEX_DIM: AtomicU32 = AtomicU32::new(0);
static DYNAMIC_STAGE: AtomicU32 = AtomicU32::new(0);

/// Whether the title's band choice is the layer's (`stream_band` placed).
static TEXTURE_DROP_PLACED: AtomicBool = AtomicBool::new(false);
static DYNAMIC_VRAM_ON: OnceLock<bool> = OnceLock::new();

const MAX_DYNAMIC_STAGE: u32 = 4;
const HARD_OVER_BUDGET_HOLD: Duration = Duration::from_secs(2);
const HARD_OVER_BUDGET_COOLDOWN: Duration = Duration::from_secs(4);
const SOFT_OVER_TARGET_HOLD: Duration = Duration::from_secs(5);
const SOFT_OVER_TARGET_COOLDOWN: Duration = Duration::from_secs(6);
const RECOVERY_HOLD: Duration = Duration::from_secs(15);
const RECOVERY_COOLDOWN: Duration = Duration::from_secs(10);
const RECOVERY_MARGIN_MIN: u64 = 512 << 20;
const RECOVERY_MARGIN_MAX: u64 = 1024 << 20;

pub(crate) const fn stage_policy(stage: u32) -> (u32, u32) {
    match stage {
        0 => (0, 0),
        1 => (2048, 1),
        2 => (1024, 1),
        3 => (1024, 2),
        _ => (512, 2),
    }
}

#[derive(Debug, Clone, Copy)]
struct DynamicGovernor {
    stage: u32,
    over_budget_since: Option<Instant>,
    over_target_since: Option<Instant>,
    under_recovery_since: Option<Instant>,
    last_change: Option<Instant>,
}

impl DynamicGovernor {
    const fn new() -> Self {
        Self {
            stage: 0,
            over_budget_since: None,
            over_target_since: None,
            under_recovery_since: None,
            last_change: None,
        }
    }

    fn reset_sustained(&mut self) {
        self.over_budget_since = None;
        self.over_target_since = None;
        self.under_recovery_since = None;
    }

    fn cooldown_elapsed(&self, now: Instant, cooldown: Duration) -> bool {
        self.last_change
            .is_none_or(|last| now.saturating_duration_since(last) >= cooldown)
    }

    fn step(
        &mut self,
        figures: Option<Figures>,
        now: Instant,
    ) -> Option<(u32, u32, &'static str)> {
        let Some(f) = figures.filter(|f| f.budget > 0) else {
            self.reset_sustained();
            return None;
        };

        let target = f.target();
        if f.used > f.budget {
            self.under_recovery_since = None;
            self.over_target_since.get_or_insert(now);
            let since = *self.over_budget_since.get_or_insert(now);
            if self.stage < MAX_DYNAMIC_STAGE
                && now.saturating_duration_since(since) >= HARD_OVER_BUDGET_HOLD
                && self.cooldown_elapsed(now, HARD_OVER_BUDGET_COOLDOWN)
            {
                let old = self.stage;
                self.stage += 1;
                self.reset_sustained();
                self.last_change = Some(now);
                return Some((old, self.stage, "over DXGI budget"));
            }
            return None;
        }

        if f.used > target {
            self.over_budget_since = None;
            self.under_recovery_since = None;
            let since = *self.over_target_since.get_or_insert(now);
            if self.stage < MAX_DYNAMIC_STAGE
                && now.saturating_duration_since(since) >= SOFT_OVER_TARGET_HOLD
                && self.cooldown_elapsed(now, SOFT_OVER_TARGET_COOLDOWN)
            {
                let old = self.stage;
                self.stage += 1;
                self.reset_sustained();
                self.last_change = Some(now);
                return Some((old, self.stage, "sustained over VRAM target"));
            }
            return None;
        }

        self.over_budget_since = None;
        self.over_target_since = None;
        let recovery_margin = (f.budget / 6).clamp(RECOVERY_MARGIN_MIN, RECOVERY_MARGIN_MAX);
        if f.used.saturating_add(recovery_margin) <= f.budget {
            if self.stage > 0 {
                let since = *self.under_recovery_since.get_or_insert(now);
                if now.saturating_duration_since(since) >= RECOVERY_HOLD
                    && self.cooldown_elapsed(now, RECOVERY_COOLDOWN)
                {
                    let old = self.stage;
                    self.stage -= 1;
                    self.under_recovery_since = None;
                    self.last_change = Some(now);
                    return Some((old, self.stage, "VRAM headroom recovered"));
                }
            } else {
                self.under_recovery_since = None;
            }
        } else {
            self.under_recovery_since = None;
        }
        None
    }
}

/// Whether the dynamic DXGI VRAM pressure governor (`LARP_DYNAMIC_VRAM`) is enabled.
/// Honors explicit `1/true/on/yes` or `0/false/off/no`. When unset,
/// automatically enables on tighter `<= 10.5 GiB` cards to avoid world-entry
/// OOM/Device Lost spikes while leaving 12â€“16+ GB cards untouched (1:1).
pub fn dynamic_vram_enabled() -> bool {
    *DYNAMIC_VRAM_ON.get_or_init(|| {
        let (on, auto_detected) = match std::env::var("LARP_DYNAMIC_VRAM").ok() {
            Some(v) => {
                let s = v.trim().to_ascii_lowercase();
                if matches!(s.as_str(), "1" | "true" | "on" | "yes") {
                    (true, false)
                } else {
                    (false, false)
                }
            }
            None => {
                let tight_vram = crate::host::host()
                    .and_then(|h| h.video_memory())
                    .is_some_and(|[system, ..]| system > 0 && system <= (10_752 << 20));
                (tight_vram, tight_vram)
            }
        };
        tracing::info!(on, auto_detected, "card memory: dynamic VRAM texture governor (LARP_DYNAMIC_VRAM)");
        on
    })
}

/// The player's texture detail: `levels` below the title's choice.
pub fn ask_texture_drop(levels: u32) {
    let levels = levels.min(MOST_TEXTURE_DROP);
    if USER_TEXTURE_DROP.swap(u64::from(levels), Relaxed) != u64::from(levels) {
        tracing::info!("card memory: streamed textures {levels} levels below the title's choice");
    }
}

/// The most levels [`ask_texture_drop`] takes: the bands are four, and the
/// coarsest stays.
const MOST_TEXTURE_DROP: u32 = 2;

fn combine_texture_drop(user: u64, auto: u64) -> u32 {
    user.max(auto).min(u64::from(MOST_TEXTURE_DROP)) as u32
}

/// The levels below the title's choice; read at every band the title
/// chooses (`max(user, auto)` clamped to `0..=2`).
pub fn texture_drop() -> u32 {
    combine_texture_drop(USER_TEXTURE_DROP.load(Relaxed), AUTO_TEXTURE_DROP.load(Relaxed))
}

pub fn auto_texture_drop() -> u32 {
    AUTO_TEXTURE_DROP.load(Relaxed).min(u64::from(MOST_TEXTURE_DROP)) as u32
}

pub fn dynamic_stage() -> u32 {
    DYNAMIC_STAGE.load(Relaxed).min(MAX_DYNAMIC_STAGE)
}

pub fn auto_max_tex_dim() -> u32 {
    AUTO_MAX_TEX_DIM.load(Relaxed)
}

/// The title's band choice is the layer's: [`ask_texture_drop`] reaches it.
pub fn texture_drop_placed() {
    TEXTURE_DROP_PLACED.store(true, Relaxed);
}

/// The texture detail's line for the menu: empty when it takes effect.
pub fn texture_drop_status() -> String {
    if TEXTURE_DROP_PLACED.load(Relaxed) {
        String::new()
    } else {
        larp_core::i18n::text("status.texture_drop_inactive").to_owned()
    }
}

/// Whether the streamed textures' heaps may grow by `bytes`: the use, with
/// what those heaps grew by since the frame's look, stays at or under the
/// target. With no figures, they may.
pub(crate) fn may_grow(bytes: u64) -> bool {
    let (Some(f), at_look) = look() else { return true };
    let grown = crate::texheap::bytes().map_or(0, |[heaps, _]| heaps.saturating_sub(at_look));
    f.used + grown + bytes <= f.target()
}

const PLACE_TIGHT_UNDER: u64 = 9 << 30;

pub(crate) fn may_place_cap(budget: u64) -> u64 {
    if budget > 0 && budget < PLACE_TIGHT_UNDER {
        ((u128::from(budget) * 72) / 100) as u64
    } else {
        (budget / 10) * 8
    }
}

pub(crate) fn room_short(bytes: u64) -> bool {
    figures().is_some_and(|f| {
        let limit = may_place_cap(f.budget).min(f.target());
        f.used
            .saturating_add(PLACED_SINCE.load(Relaxed))
            .saturating_add(bytes)
            > limit
    })
}

pub(crate) fn ahead_pressed() -> bool {
    figures().is_some_and(|f| f.used > f.target())
}

pub(crate) const CAP_UNDER: u64 = 10_240 << 20;
pub(crate) const GRAIN_BLOCKS: [u64; 5] = [32 << 20, 32 << 20, 8 << 20, 8 << 20, 16 << 20];
pub(crate) const WASTE_SLACK: u64 = 64 << 20;

/// Returns `[tex, rt, tex4k, tex1m, tex4m]` pool block sizes.
pub(crate) fn pool_blocks(block: u64, small_grain: bool) -> [u64; 5] {
    if small_grain {
        GRAIN_BLOCKS
    } else {
        [block, block, 8 << 20, 16 << 20, 32 << 20]
    }
}

pub(crate) fn small_grain() -> bool {
    static RULE: OnceLock<Option<bool>> = OnceLock::new();
    let asked = *RULE.get_or_init(|| {
        match std::env::var("LARP_CARD_SMALL_GRAIN").ok().as_deref().map(str::trim) {
            Some("1") => Some(true),
            Some("0") => Some(false),
            _ => None,
        }
    });
    static ON: OnceLock<bool> = OnceLock::new();
    if let Some(&on) = ON.get() {
        return on;
    }
    let on = match asked {
        Some(v) => v,
        None => match figures() {
            Some(f) => f.budget > 0 && f.budget < CAP_UNDER,
            None => return false,
        },
    };
    *ON.get_or_init(|| {
        tracing::info!(
            on,
            under_mb = CAP_UNDER >> 20,
            "card memory: 5-pool small-grain waste bound (LARP_CARD_SMALL_GRAIN)"
        );
        on
    })
}

pub(crate) fn waste_ok(held: u64, live: u64, block: u64) -> bool {
    held.saturating_add(block) <= live.saturating_mul(2).saturating_add(WASTE_SLACK)
}

static GRAIN_REFUSED: AtomicU64 = AtomicU64::new(0);

pub(crate) extern "C" fn waste_bound(held: u64, live: u64, block: u64) -> i32 {
    let ok = waste_ok(held, live, block);
    if !ok {
        GRAIN_REFUSED.fetch_add(1, Relaxed);
    }
    i32::from(ok)
}

fn vram_full_pct() -> u64 {
    static PCT: OnceLock<u64> = OnceLock::new();
    *PCT.get_or_init(|| {
        std::env::var("LARP_VRAM_FULL_PCT")
            .ok()
            .and_then(|v| v.trim().parse::<u64>().ok())
            .filter(|v| (70..=99).contains(v))
            .unwrap_or(92)
    })
}

pub(crate) const LARGE_CARD_DEDICATED: u64 = 12 << 30;
const LARGE_CARD_PRESSURE_PCT: u64 = 95;

pub(crate) fn is_large_card() -> bool {
    static LARGE: OnceLock<bool> = OnceLock::new();
    if let Some(&large) = LARGE.get() {
        return large;
    }
    let Some(host) = crate::host::host() else {
        return false;
    };
    let large = host.dedicated_video_memory() >= LARGE_CARD_DEDICATED;
    *LARGE.get_or_init(|| large)
}

#[inline]
pub(crate) fn effective_usage(used: u64, spare_heap_bytes: u64) -> u64 {
    used.saturating_sub(spare_heap_bytes)
}

#[inline]
pub(crate) fn large_card_pressed(f: &Figures, spare_heap_bytes: u64) -> bool {
    if f.budget == 0 {
        return false;
    }
    if f.used >= f.budget {
        return true;
    }
    let effective = effective_usage(f.used, spare_heap_bytes);
    u128::from(effective).saturating_mul(100)
        > u128::from(f.budget).saturating_mul(u128::from(LARGE_CARD_PRESSURE_PCT))
}

pub(crate) fn pressure_over(f: &Figures) -> bool {
    f.budget > 0 && f.used > f.budget
}

pub(crate) fn pressure_giving(f: &Figures) -> bool {
    if f.budget == 0 {
        return false;
    }
    let pct_line = ((u128::from(f.budget) * u128::from(vram_full_pct())) / 100) as u64;
    f.used >= pct_line || f.used > f.budget
}

pub(crate) fn pressure_give_goal(f: &Figures) -> u64 {
    let kept = crate::mips::kept_bytes();
    let demand = f.used.saturating_sub(kept);
    let pct_line = ((u128::from(f.budget) * u128::from(vram_full_pct())) / 100) as u64;
    let mut goal = demand.saturating_sub(pct_line);
    if f.used > f.budget {
        goal = goal.max(f.used.saturating_sub(f.target()));
    }
    goal
}

/// Whether a copy of title memory of `bytes` may be made in the card's
/// memory instead of the PC's (`crate::shadow`): with it the use stays
/// under `72%` of budget on `< 9 GiB` budgets (`80%` on `>= 9 GiB`).
pub(crate) fn may_place(bytes: u64) -> bool {
    let Some(f) = figures() else { return true };
    reserve_placement(&PLACED_SINCE, f.used, may_place_cap(f.budget), bytes)
}

fn reserve_placement(placed: &AtomicU64, used: u64, limit: u64, bytes: u64) -> bool {
    placed
        .fetch_update(Relaxed, Relaxed, |current| {
            let next = current.checked_add(bytes)?;
            (next <= limit.checked_sub(used)?).then_some(next)
        })
        .is_ok()
}

/// Whether the host copies of the title's alias pool share memory as the
/// title's resources share pages (`crate::poolheap`): on a card whose
/// budget is under [`SHARE_UNDER`]. Sharing saves memory and nothing else,
/// so a card with room keeps a host copy of its own for each resource.
/// `LARP_ALIAS_SHARE=1` or `0` says it for the run, whatever the card.
pub(crate) fn share_pool() -> bool {
    static ASKED: std::sync::LazyLock<Option<bool>> =
        std::sync::LazyLock::new(|| match std::env::var("LARP_ALIAS_SHARE").as_deref() {
            Ok("1") => Some(true),
            Ok("0") => Some(false),
            _ => None,
        });
    // By the first figures there are, and then for the run: the budget
    // moves while the title runs, and a pool laid out is not taken apart.
    static BY_BUDGET: std::sync::OnceLock<bool> = std::sync::OnceLock::new();
    ASKED.unwrap_or_else(|| match BY_BUDGET.get() {
        Some(&share) => share,
        None => figures().is_some_and(|f| *BY_BUDGET.get_or_init(|| f.budget < SHARE_UNDER)),
    })
}

/// Whether the small host copies are packed into heaps they share
/// (`crate::copyheaps`): on an AMD card whose budget is under
/// [`SHARE_UNDER`], on Windows ([`packs_on`]), where a committed buffer of
/// 64 KiB takes 256 KiB. Packing saves memory and nothing else, so other
/// cards make each copy committed. `LARP_PACK_COPIES=1` or `0` says it for
/// the run, whatever the card.
pub(crate) fn pack_copies() -> bool {
    static ASKED: std::sync::LazyLock<Option<bool>> =
        std::sync::LazyLock::new(|| match std::env::var("LARP_PACK_COPIES").as_deref() {
            Ok("1") => Some(true),
            Ok("0") => Some(false),
            _ => None,
        });
    // By the first figures there are, and then for the run, as
    // [`share_pool`].
    static BY_CARD: std::sync::OnceLock<bool> = std::sync::OnceLock::new();
    ASKED.unwrap_or_else(|| match BY_CARD.get() {
        Some(&pack) => pack,
        None => figures().is_some_and(|f| {
            *BY_CARD.get_or_init(|| {
                packs_on(crate::host::host().is_some_and(|h| h.is_amd()), crate::host::on_wine(), f.budget)
            })
        }),
    })
}

/// The budget under which small host copies are packed on AMD cards:
/// cards under 10 GiB (8 GB class) pack four copies into a 256 KiB heap.
const PACK_UNDER: u64 = 10 << 30;

/// [`pack_copies`]' rule by the card: an AMD card's, with a budget under
/// [`PACK_UNDER`], on Windows' own driver. Under Wine the calls go to
/// vkd3d-proton, whose small committed buffers were not measured, so there
/// each copy stays committed (`LARP_PACK_COPIES=1` still packs them).
fn packs_on(amd: bool, wine: bool, budget: u64) -> bool {
    amd && !wine && budget < PACK_UNDER
}

/// The budget under which the alias pool's host copies share memory
/// ([`share_pool`]): 10-12 GB cards (~10.5 GiB DXGI budget) share host
/// copies to reclaim ~600-1,170 MiB of duplicate VRAM while 16 GB+ cards
/// keep separate copies.
const SHARE_UNDER: u64 = 12 << 30;

/// The bytes [`may_place`] allowed since the last look at the system.
static PLACED_SINCE: AtomicU64 = AtomicU64::new(0);

// What was given up and what went past the target, since the last line.
const LOOKS: usize = 0;
const LOOKS_OVER: usize = 1;
/// Kept textures dropped for the target, and their bytes.
pub(crate) const KEPT_DROPPED: usize = 2;
pub(crate) const KEPT_DROPPED_BYTES: usize = 3;
/// Textures placed in a heap made past the target (no room in the heaps
/// there were), and textures larger than a heap, given one of their own.
pub(crate) const PAST_TARGET: usize = 4;
pub(crate) const OWN_HEAP: usize = 5;
/// Streamed textures placed; those of them placed on 4 KiB, and the bytes
/// that took less than the default alignment would have
/// (`crate::texheap`).
pub(crate) const PLACED: usize = 6;
pub(crate) const PLACED_SMALL: usize = 7;
pub(crate) const PLACED_SMALL_SAVED: usize = 8;
const COUNTS: usize = 9;

static COUNT: [AtomicU64; COUNTS] = [const { AtomicU64::new(0) }; COUNTS];

/// Counts `n` of `what` (one of the constants above).
pub(crate) fn add(what: usize, n: u64) {
    COUNT[what].fetch_add(n, Relaxed);
}

/// The budget's part of the account's line (`crate::hostmem` `line`), with
/// `kept` bytes of kept textures and the account `a`; the counts are since
/// the last call.
pub(crate) fn line(a: &crate::hostmem::Account, kept: u64) -> String {
    let c: [u64; COUNTS] = std::array::from_fn(|i| COUNT[i].swap(0, Relaxed));
    let mb = |b: u64| b >> 20;
    let Some(f) = figures() else {
        return "; the card's budget: the system reports no figures, so nothing is bounded".to_owned();
    };
    let mut by = [0u64; CLASSES.len()];
    for (pool, bytes) in a.largest(crate::hostmem::Place::Card) {
        by[class(pool) as usize] += bytes;
    }
    // The kept textures are the streamed pool's cache; the heaps' free
    // space is nobody's.
    let kept = kept.min(by[Class::TitleDemand as usize]);
    by[Class::TitleDemand as usize] -= kept;
    by[Class::Cache as usize] += kept + a.free[crate::hostmem::Place::Card as usize];
    let named: u64 = by.iter().sum();
    by[Class::Required as usize] += f.used.saturating_sub(named);
    let classes = CLASSES.iter().map(|&(class, name)| format!("{name} {}", mb(by[class as usize]))).collect::<Vec<_>>().join(", ");
    let heaps = crate::texheap::blocks().map_or(String::new(), |[blocks, pooled, all, spare]| {
        format!(
            "; the streamed textures' heaps: {blocks} of {} MB, {spare} of them empty and kept, {} MB in heaps of one texture",
            mb(crate::texheap::block_size()),
            mb(all.saturating_sub(pooled))
        )
    });
    let dyn_note = match dynamic_stage() {
        0 => String::new(),
        stage => format!(
            "; dynamic VRAM stage {stage} (auto_max_tex_dim={}, auto_texture_drop={})",
            auto_max_tex_dim(),
            auto_texture_drop()
        ),
    };
    let budget_note = match (
        ASKED.load(Relaxed) > 0 && f.budget < f.system.saturating_sub(f.headroom),
        f.headroom > 0,
    ) {
        (true, true) => format!(" (--card-budget, {} MB <=8GB headroom kept free)", mb(f.headroom)),
        (true, false) => " (--card-budget)".to_owned(),
        (false, true) => format!(" ({} MB <=8GB headroom kept free)", mb(f.headroom)),
        (false, false) => String::new(),
    };
    format!(
        "; the card's budget: target {} of a budget of {}{}, the use {} it by {}; by class: {classes} (what no pool names \
         is with the required){heaps}; since the last line: {} of {} looks over the target, {} kept textures dropped for \
         it ({} MB), {} textures placed in a heap made past it, {} given a heap of their own; of {} streamed textures \
         placed {} on 4 KiB, {} MB less than at 64 KiB{dyn_note}",
        mb(f.target()),
        mb(f.budget),
        budget_note,
        if f.used > f.target() { "over" } else { "under" },
        mb(f.used.abs_diff(f.target())),
        c[LOOKS_OVER],
        c[LOOKS],
        c[KEPT_DROPPED],
        mb(c[KEPT_DROPPED_BYTES]),
        c[PAST_TARGET],
        c[OWN_HEAP],
        c[PLACED],
        c[PLACED_SMALL],
        mb(c[PLACED_SMALL_SAVED]),
    )
}

#[cfg(test)]
mod tests {
    use super::packs_on;

    #[test]
    fn copies_are_packed_only_on_an_amd_card_short_of_memory() {
        let gb = |n: u64| n << 30;
        // An 8 GB AMD card (a budget of about 6.5 to 7.4 GB): packed.
        assert!(packs_on(true, false, gb(6) + (512 << 20)));
        assert!(packs_on(true, false, gb(10) - 1));
        // A larger AMD card, and any other vendor's: as before.
        assert!(!packs_on(true, false, gb(10)));
        assert!(!packs_on(true, false, gb(15)));
        assert!(!packs_on(false, false, gb(6)));
        assert!(!packs_on(false, false, gb(23)));
    }

    #[test]
    fn copies_are_not_packed_by_default_under_wine() {
        let gb = |n: u64| n << 30;
        // The same 8 GB AMD card under vkd3d-proton: not measured there, so
        // as before.
        assert!(!packs_on(true, true, gb(6) + (512 << 20)));
        assert!(!packs_on(true, true, gb(10) - 1));
        assert!(!packs_on(false, true, gb(6)));
    }
}

#[cfg(test)]
mod small_card_headroom_tests {
    use super::{SMALL_CARD_HEADROOM, kept_free, planned_budget};

    #[test]
    fn small_cards_reserve_512_mib_headroom() {
        for gib in [4u64, 6, 8] {
            assert_eq!(kept_free(gib << 30), SMALL_CARD_HEADROOM);
        }
        assert_eq!(kept_free((7 << 30) + (512 << 20)), SMALL_CARD_HEADROOM);
        assert_eq!(kept_free(0), 0);
        for gib in [9u64, 10, 12, 16, 24] {
            assert_eq!(kept_free(gib << 30), 0);
        }
    }

    #[test]
    fn planned_budget_applies_headroom_and_asked_cap() {
        let system = 7_300u64 << 20;
        let (budget, headroom) = planned_budget(system, 0, 8u64 << 30);
        assert_eq!(headroom, SMALL_CARD_HEADROOM);
        assert_eq!(budget, system - SMALL_CARD_HEADROOM);

        let (capped, _) = planned_budget(system, 5_000u64 << 20, 8u64 << 30);
        assert_eq!(capped, 5_000u64 << 20);

        let (big_card, big_headroom) = planned_budget(15_000u64 << 20, 0, 16u64 << 30);
        assert_eq!(big_headroom, 0);
        assert_eq!(big_card, 15_000u64 << 20);
    }
}

#[cfg(test)]
mod placement_budget_tests {
    use super::*;

    #[test]
    fn only_one_racing_request_can_take_the_last_bytes() {
        let placed = AtomicU64::new(0);
        let barrier = std::sync::Barrier::new(8);
        let winners = std::thread::scope(|s| {
            let workers: Vec<_> = (0..8)
                .map(|_| {
                    s.spawn(|| {
                        barrier.wait();
                        reserve_placement(&placed, 16, 24, 8)
                    })
                })
                .collect();
            workers.into_iter().map(|w| usize::from(w.join().unwrap())).sum::<usize>()
        });
        assert_eq!(winners, 1);
        assert_eq!(placed.load(Relaxed), 8);
        assert!(!reserve_placement(&placed, 25, 24, 0));
        assert!(!reserve_placement(&placed, 0, u64::MAX, u64::MAX));
        assert_eq!(placed.load(Relaxed), 8);
    }
}

#[cfg(test)]
mod large_card_pressure_tests {
    use super::*;

    #[test]
    fn large_card_subtracts_spare_heaps_and_gates_at_95_pct_or_budget() {
        let gib = |n: u64| n << 30;
        let f = Figures {
            budget: gib(15),
            system: gib(15),
            headroom: 0,
            used: gib(14) + (400 << 20), // ~96% raw OS usage
        };
        // With 1.8 GiB empty spares, effective usage (~12.6 GiB = 84%) is under 95%.
        assert!(!large_card_pressed(&f, 1_800 << 20));
        // With 0 spares, effective usage (~96%) exceeds 95%.
        assert!(large_card_pressed(&f, 0));
        // Raw usage >= budget always triggers even with large spares.
        let at_budget = Figures { used: gib(15), ..f };
        assert!(large_card_pressed(&at_budget, 2 << 30));
    }
}

#[cfg(test)]
mod vram_watch_and_spill_tests {
    use super::*;

    #[test]
    fn vram_watch_lock_free_snapshot_reads_and_updates_atomically() {
        let watch = VramWatch::new();
        assert_eq!(watch.read(), None);

        watch.store(4 << 30, 8 << 30, 512 << 20, 16 << 30);
        assert_eq!(watch.read(), Some([4 << 30, 8 << 30, 512 << 20, 16 << 30]));

        watch.store(6 << 30, 7 << 30, 1 << 30, 16 << 30);
        assert_eq!(watch.read(), Some([6 << 30, 7 << 30, 1 << 30, 16 << 30]));
    }

    #[test]
    fn wddm_spill_guard_triggers_after_sustained_over_budget_looks_and_cools_down() {
        use crate::perf_flags::{SpillTrimMode, parse_spill_trim_mode};
        assert_eq!(parse_spill_trim_mode(None), SpillTrimMode::Auto);
        assert_eq!(parse_spill_trim_mode(Some("auto")), SpillTrimMode::Auto);
        assert_eq!(parse_spill_trim_mode(Some("1")), SpillTrimMode::On);
        assert_eq!(parse_spill_trim_mode(Some("0")), SpillTrimMode::Off);

        let mut guard = WddmSpillGuard::new();
        let over = Figures {
            budget: 8 << 30,
            system: 8 << 30,
            headroom: 0,
            used: (8 << 30) + (128 << 20),
        };
        // Ineligible 24 GiB GPU never triggers.
        assert_eq!(
            guard.observe(24 << 30, over, 2 << 30, SpillTrimMode::On),
            WddmSpillAction::default()
        );
        // Auto mode stays inactive when nonlocal_usage is below real spill threshold (e.g. 750 MiB).
        for _ in 0..SPILL_SUSTAINED_LOOKS {
            assert_eq!(
                guard.observe(16 << 30, over, 750 << 20, SpillTrimMode::Auto),
                WddmSpillAction::default()
            );
        }

        // First 11 looks under 8 GiB dedicated GPU with real spill do not trigger yet.
        for streak in 1..SPILL_SUSTAINED_LOOKS {
            assert_eq!(
                guard.observe(8 << 30, over, 1500 << 20, SpillTrimMode::Auto),
                WddmSpillAction { warn: false, trim: false, sustained: streak }
            );
        }
        // 12th sustained look warns once and schedules off-thread trim.
        let hit = guard.observe(8 << 30, over, 1500 << 20, SpillTrimMode::Auto);
        assert!(hit.warn);
        assert!(hit.trim);
        assert_eq!(hit.sustained, SPILL_SUSTAINED_LOOKS);

        // Next look is in cooldown: no duplicate warn or trim.
        let cooled = guard.observe(8 << 30, over, 1500 << 20, SpillTrimMode::Auto);
        assert!(!cooled.warn);
        assert!(!cooled.trim);

        // Background trim launcher runs off-thread without panicking.
        assert_ne!(trim_spill_now(), SpillTrim::NoThread);
    }
}
