//! Periodic VRAM give-back eviction (`second`) for cold whole-reconstructible
//! textures and buffer shadows under memory pressure, leaving 16+ GiB cards
//! with ample headroom untouched.

use std::sync::atomic::{AtomicBool, AtomicU64, Ordering::Relaxed};
use std::sync::{Mutex, OnceLock};
use std::time::{Duration, Instant};

pub(crate) const UNDER: u64 = 10 << 30;

const MIP_STAGE1_OVER_SECS: u32 = 3;
const MIP_STAGE2_OVER_SECS: u32 = 10;
const MIP_RESTORE_CLEAR_SECS: u32 = 5;
const MIP_STAGE1_LIMIT_BYTES: u64 = 64 << 20;
const MIP_STAGE2_LIMIT_BYTES: u64 = 0;
const DIAG_INTERVAL: Duration = Duration::from_secs(60);

#[derive(Clone, Copy, Debug, Default, PartialEq, Eq)]
pub(crate) struct Bucket {
    pub(crate) count: u64,
    pub(crate) bytes: u64,
}

impl Bucket {
    pub(crate) fn add(&mut self, bytes: u64) {
        self.count += 1;
        self.bytes += bytes;
    }

    pub(crate) fn merge(&mut self, other: Self) {
        self.count += other.count;
        self.bytes += other.bytes;
    }
}

#[derive(Clone, Copy, Debug, Default, PartialEq, Eq)]
pub(crate) struct Audit {
    pub(crate) eligible: Bucket,
    pub(crate) placed: Bucket,
    pub(crate) uav_rt: Bucket,
    pub(crate) uploaded: Bucket,
    pub(crate) direct: Bucket,
    pub(crate) pool: Bucket,
    pub(crate) handle: Bucket,
}

impl Audit {
    pub(crate) fn merge(&mut self, other: Self) {
        self.eligible.merge(other.eligible);
        self.placed.merge(other.placed);
        self.uav_rt.merge(other.uav_rt);
        self.uploaded.merge(other.uploaded);
        self.direct.merge(other.direct);
        self.pool.merge(other.pool);
        self.handle.merge(other.handle);
    }
}

#[derive(Clone, Copy, Debug, Default, PartialEq, Eq)]
struct MipRelief {
    over_secs: u32,
    clear_secs: u32,
    stage: u8,
}

impl MipRelief {
    const fn new() -> Self {
        Self { over_secs: 0, clear_secs: 0, stage: 0 }
    }

    const fn limit_for_stage(stage: u8) -> Option<u64> {
        match stage {
            0 => None,
            1 => Some(MIP_STAGE1_LIMIT_BYTES),
            _ => Some(MIP_STAGE2_LIMIT_BYTES),
        }
    }

    /// Advances sustained over-budget mip-budget relief at 1 Hz.
    /// Returns `Some((new_limit, over_secs))` only when the relief stage changes.
    fn step(&mut self, over_budget: bool, under_target: bool) -> Option<(Option<u64>, u32)> {
        if over_budget {
            self.clear_secs = 0;
            self.over_secs = self.over_secs.saturating_add(1);
            let next_stage = if self.over_secs >= MIP_STAGE2_OVER_SECS {
                2
            } else if self.over_secs >= MIP_STAGE1_OVER_SECS {
                1
            } else {
                self.stage
            };
            if next_stage > self.stage {
                self.stage = next_stage;
                return Some((Self::limit_for_stage(self.stage), self.over_secs));
            }
            return None;
        }
        self.over_secs = 0;
        if self.stage > 0 {
            if under_target {
                self.clear_secs = self.clear_secs.saturating_add(1);
                if self.clear_secs >= MIP_RESTORE_CLEAR_SECS {
                    self.stage = 0;
                    self.clear_secs = 0;
                    return Some((None, 0));
                }
            } else {
                self.clear_secs = 0;
            }
        } else {
            self.clear_secs = 0;
        }
        None
    }

    /// Resets state immediately (e.g. when ample headroom short-circuits give-back).
    /// Returns `true` if a lowered mip limit was active and must be restored.
    fn reset(&mut self) -> bool {
        let was_active = self.stage > 0;
        self.over_secs = 0;
        self.clear_secs = 0;
        self.stage = 0;
        was_active
    }

    const fn is_active(&self) -> bool {
        self.stage > 0
    }
}

fn should_log_diag(last: Option<Instant>, now: Instant) -> bool {
    last.is_none_or(|t| now.saturating_duration_since(t) >= DIAG_INTERVAL)
}

fn switch() -> Option<bool> {
    static ASKED: OnceLock<Option<bool>> = OnceLock::new();
    *ASKED.get_or_init(|| {
        let raw = std::env::var("LARP_CARD_GIVE_BACK").ok();
        let asked = match raw.as_deref().map(str::trim) {
            Some("1") => Some(true),
            Some(v) if v.eq_ignore_ascii_case("on") || v.eq_ignore_ascii_case("true") => Some(true),
            Some("0") => Some(false),
            Some(v) if v.eq_ignore_ascii_case("off") || v.eq_ignore_ascii_case("false") => Some(false),
            _ => None,
        };
        tracing::info!(
            under_mb = UNDER >> 20,
            "card give-back: {} (LARP_CARD_GIVE_BACK)",
            match asked {
                Some(true) => "on for the run",
                Some(false) => "off for the run",
                None => "auto (active under 10 GiB or elevated VRAM pressure)",
            }
        );
        asked
    })
}

pub(crate) fn allowed() -> bool {
    switch() != Some(false)
}

fn on_for(budget: u64) -> bool {
    match switch() {
        Some(true) => true,
        Some(false) => false,
        None => budget < UNDER,
    }
}

fn pressed_to_give(f: &crate::cardmem::Figures) -> bool {
    match switch() {
        Some(false) => false,
        Some(true) => crate::cardmem::pressure_giving(f),
        None if crate::cardmem::is_large_card() => {
            crate::cardmem::large_card_pressed(f, crate::texheap::spare_heap_bytes())
        }
        None => crate::cardmem::pressure_giving(f),
    }
}

/// In `Auto` mode on `>= 12 GiB` dedicated VRAM cards, short-circuits completely
/// unless effective usage (`usage - spare_heap_bytes`) exceeds 95% of budget
/// or raw usage reaches budget.
pub(crate) fn auto_short_circuit() -> bool {
    if switch().is_some() || !crate::cardmem::is_large_card() {
        return false;
    }
    let Some(f) = crate::cardmem::figures() else {
        return true;
    };
    !crate::cardmem::large_card_pressed(&f, crate::texheap::spare_heap_bytes())
}

static ACTIVE: AtomicBool = AtomicBool::new(false);
static RELIEF_ACTIVE: AtomicBool = AtomicBool::new(false);
static MIP_RELIEF: Mutex<MipRelief> = Mutex::new(MipRelief::new());
static DIAG_LAST: Mutex<Option<Instant>> = Mutex::new(None);
static RELIEF_SPARE_FREED_BYTES: AtomicU64 = AtomicU64::new(0);
static RELIEF_MIP_TRIMMED_BYTES: AtomicU64 = AtomicU64::new(0);

pub(crate) fn active() -> bool {
    ACTIVE.load(Relaxed)
}

pub(crate) fn relief_active() -> bool {
    RELIEF_ACTIVE.load(Relaxed)
}

fn clear_mip_relief() {
    let was_active = {
        let mut state = MIP_RELIEF.lock().unwrap_or_else(std::sync::PoisonError::into_inner);
        let was = state.reset();
        RELIEF_ACTIVE.store(state.is_active(), Relaxed);
        was
    };
    if was_active {
        let _ = crate::mips::set_relief_limit(None);
        tracing::info!("card give-back relief: restoring normal kept mip budget after VRAM headroom recovered");
    }
}

const fn should_run_direct_relief(over_budget: bool, traditional_insufficient: bool, direct_short_ran: bool) -> bool {
    over_budget && traditional_insufficient && !direct_short_ran
}

fn step_over_budget_relief(
    f: &crate::cardmem::Figures,
    over_budget: bool,
    traditional_insufficient: bool,
    direct_short_ran: bool,
) {
    if should_run_direct_relief(over_budget, traditional_insufficient, direct_short_ran) {
        // (a) Demote cold `uploaded` buffers (>= 64 frames idle, >= 64 KiB) via the
        //     existing `OpenExistingHeapFromAddress1` zero-copy path.
        let _ = crate::shadow::direct_pass_relief();
    }
    if over_budget && traditional_insufficient {
        // (b) Shed empty spare D3D12MA heaps down to `SPARES_TIGHT` and refresh spare accounting.
        let spare_before = crate::texheap::refresh_spare_heap_bytes();
        crate::texheap::keep_spares(crate::cardmem::SPARES_TIGHT);
        let spare_after = crate::texheap::refresh_spare_heap_bytes();
        let spare_freed = spare_before.saturating_sub(spare_after);
        if spare_freed > 0 {
            RELIEF_SPARE_FREED_BYTES.fetch_add(spare_freed, Relaxed);
        }
    }

    // (c) Lower kept texture mip budget under sustained over-budget pressure,
    //     restoring cleanly when pressure clears.
    let under_target = f.used <= f.target();
    let change = {
        let mut state = MIP_RELIEF.lock().unwrap_or_else(std::sync::PoisonError::into_inner);
        let change = state.step(over_budget, under_target);
        RELIEF_ACTIVE.store(state.is_active(), Relaxed);
        change
    };
    if let Some((next_limit, over_secs)) = change {
        let trimmed = crate::mips::set_relief_limit(next_limit);
        if trimmed > 0 {
            RELIEF_MIP_TRIMMED_BYTES.fetch_add(trimmed, Relaxed);
        }
        match next_limit {
            Some(cap) => {
                tracing::info!(
                    "card give-back relief: lowering kept mip budget to {} MB after {} s over budget (trimmed {} MB)",
                    cap >> 20,
                    over_secs,
                    trimmed >> 20,
                );
            }
            None => {
                tracing::info!(
                    "card give-back relief: restoring normal kept mip budget after VRAM pressure cleared"
                );
            }
        }
    }
}

fn maybe_log_over_budget_diag(f: &crate::cardmem::Figures) {
    let now = Instant::now();
    {
        let mut last = DIAG_LAST.lock().unwrap_or_else(std::sync::PoisonError::into_inner);
        if !should_log_diag(*last, now) {
            return;
        }
        *last = Some(now);
    }
    let mut audit = crate::resource::give_back_audit();
    audit.merge(crate::shadow::give_back_audit());
    let [demoted_count, demoted_bytes] = crate::shadow::direct_demoted_totals();
    let spare_freed_bytes = RELIEF_SPARE_FREED_BYTES.load(Relaxed);
    let mip_trimmed_bytes = RELIEF_MIP_TRIMMED_BYTES.load(Relaxed);
    let spare_now_bytes = crate::texheap::spare_heap_bytes();
    let kept_mips_bytes = crate::mips::kept_bytes();
    let mb = |b: u64| b >> 20;
    tracing::info!(
        "card give-back diag (over budget {} / {} MB): eligible {} ({} MB); \
         rejected: placed {} ({} MB), uav_rt {} ({} MB), uploaded {} ({} MB), \
         direct {} ({} MB), pool {} ({} MB), handle {} ({} MB); \
         relief totals: demoted {} ({} MB), spare-freed {} MB (spare now {} MB), mip-trimmed {} MB (kept {} MB)",
        mb(f.used),
        mb(f.budget),
        audit.eligible.count,
        mb(audit.eligible.bytes),
        audit.placed.count,
        mb(audit.placed.bytes),
        audit.uav_rt.count,
        mb(audit.uav_rt.bytes),
        audit.uploaded.count,
        mb(audit.uploaded.bytes),
        audit.direct.count,
        mb(audit.direct.bytes),
        audit.pool.count,
        mb(audit.pool.bytes),
        audit.handle.count,
        mb(audit.handle.bytes),
        demoted_count,
        mb(demoted_bytes),
        mb(spare_freed_bytes),
        mb(spare_now_bytes),
        mb(mip_trimmed_bytes),
        mb(kept_mips_bytes),
    );
}

pub(crate) fn second(direct_short_ran: bool) {
    let relief_on = crate::perf_flags::opt_give_back_relief();
    if auto_short_circuit() {
        if ACTIVE.load(Relaxed) {
            ACTIVE.store(false, Relaxed);
        }
        if relief_on {
            clear_mip_relief();
        }
        return;
    }
    let Some(f) = crate::cardmem::figures() else {
        return;
    };
    let was_active = ACTIVE.load(Relaxed);
    let by_pressure = pressed_to_give(&f);
    let over_budget = crate::cardmem::pressure_over(&f);
    let active = (on_for(f.budget) && f.pressed(was_active)) || by_pressure;
    ACTIVE.store(active, Relaxed);
    let goal = if by_pressure {
        f.kept_asked().max(crate::cardmem::pressure_give_goal(&f))
    } else {
        f.kept_asked()
    };
    let [textures, textures_bytes, alike, alike_bytes, cold_textures] = if active {
        crate::resource::give_back_pass(goal)
    } else {
        [0; 5]
    };
    let [moved, moved_bytes, lowered, cold_buffers] = if active {
        crate::shadow::give_back_pass(goal.saturating_sub(textures_bytes))
    } else {
        [0; 4]
    };
    if relief_on {
        let traditional_insufficient =
            cold_textures + cold_buffers == 0 || textures_bytes.saturating_add(moved_bytes) < goal;
        step_over_budget_relief(&f, over_budget, traditional_insufficient, direct_short_ran);
    }
    if over_budget {
        maybe_log_over_budget_diag(&f);
    }
    if !(active || was_active) {
        return;
    }
    let mb = |b: u64| b >> 20;
    let [textures_total, textures_total_bytes] = crate::resource::given_back();
    let [total, total_bytes] = crate::shadow::given_back();
    tracing::info!(
        "card give-back: use {} MB / target {} MB / budget {} MB ({}); textures evicted {} ({} MB) of {} ({} MB), \
         total {} ({} MB); buffers evicted {} ({} MB), total {} ({} MB); cold lowered {}",
        mb(f.used),
        mb(f.target()),
        mb(f.budget),
        if over_budget {
            "over budget"
        } else if by_pressure {
            "VRAM pressure high"
        } else if active {
            "past target"
        } else {
            "under target"
        },
        textures,
        mb(textures_bytes),
        alike,
        mb(alike_bytes),
        textures_total,
        mb(textures_total_bytes),
        moved,
        mb(moved_bytes),
        total,
        mb(total_bytes),
        lowered,
    );
}

#[cfg(test)]
mod tests {
    use std::time::{Duration, Instant};

    use super::{
        Audit, DIAG_INTERVAL, MIP_RESTORE_CLEAR_SECS, MIP_STAGE1_LIMIT_BYTES, MIP_STAGE1_OVER_SECS,
        MIP_STAGE2_LIMIT_BYTES, MIP_STAGE2_OVER_SECS, MipRelief, UNDER, should_log_diag, should_run_direct_relief,
    };

    #[test]
    fn ample_headroom_large_card_is_never_pressed_or_under_cap() {
        let gib = |n: u64| n << 30;
        let f = crate::cardmem::Figures {
            budget: gib(15),
            system: gib(15),
            headroom: 0,
            used: gib(9),
        };
        assert!(f.budget >= UNDER);
        assert!(!f.pressed(false));
        assert!(!crate::cardmem::pressure_giving(&f));
        assert!(!crate::cardmem::pressure_over(&f));
    }

    #[test]
    fn mip_relief_ramps_under_sustained_over_budget_and_restores_cleanly() {
        let mut r = MipRelief::new();
        assert!(!r.is_active());

        // Transient over-budget (< MIP_STAGE1_OVER_SECS) does not trigger.
        for _ in 1..MIP_STAGE1_OVER_SECS {
            assert_eq!(r.step(true, false), None);
        }
        assert!(!r.is_active());

        // Reaching stage 1 lowers kept mip budget to 64 MiB.
        assert_eq!(
            r.step(true, false),
            Some((Some(MIP_STAGE1_LIMIT_BYTES), MIP_STAGE1_OVER_SECS))
        );
        assert!(r.is_active());

        // Sustained over-budget reaches stage 2 (0 MiB).
        for _ in (MIP_STAGE1_OVER_SECS + 1)..MIP_STAGE2_OVER_SECS {
            assert_eq!(r.step(true, false), None);
        }
        assert_eq!(
            r.step(true, false),
            Some((Some(MIP_STAGE2_LIMIT_BYTES), MIP_STAGE2_OVER_SECS))
        );
        assert!(r.is_active());

        // Under budget but still over target holds the lowered budget.
        assert_eq!(r.step(false, false), None);
        assert!(r.is_active());

        // Cleanly under target for MIP_RESTORE_CLEAR_SECS restores normal budget.
        for _ in 1..MIP_RESTORE_CLEAR_SECS {
            assert_eq!(r.step(false, true), None);
            assert!(r.is_active());
        }
        assert_eq!(r.step(false, true), Some((None, 0)));
        assert!(!r.is_active());
        assert_eq!(r.step(false, true), None);

        // Immediate reset (e.g. auto_short_circuit) reports active state and clears cleanly.
        for _ in 0..MIP_STAGE1_OVER_SECS {
            let _ = r.step(true, false);
        }
        assert!(r.is_active());
        assert!(r.reset());
        assert!(!r.is_active());
        assert!(!r.reset());
    }

    #[test]
    fn over_budget_diag_throttle_logs_immediately_then_once_per_minute() {
        let t0 = Instant::now();
        assert!(should_log_diag(None, t0));
        assert!(!should_log_diag(Some(t0), t0 + Duration::from_secs(59)));
        assert!(should_log_diag(Some(t0), t0 + DIAG_INTERVAL));
    }

    #[test]
    fn audit_merges_all_categories_without_loss() {
        let mut a = Audit::default();
        a.eligible.add(10);
        a.placed.add(20);
        a.uav_rt.add(30);
        a.pool.add(40);
        a.handle.add(50);

        let mut b = Audit::default();
        b.eligible.add(100);
        b.uploaded.add(200);
        b.direct.add(300);
        b.uav_rt.add(400);
        b.pool.add(500);

        a.merge(b);
        assert_eq!((a.eligible.count, a.eligible.bytes), (2, 110));
        assert_eq!((a.placed.count, a.placed.bytes), (1, 20));
        assert_eq!((a.uav_rt.count, a.uav_rt.bytes), (2, 430));
        assert_eq!((a.uploaded.count, a.uploaded.bytes), (1, 200));
        assert_eq!((a.direct.count, a.direct.bytes), (1, 300));
        assert_eq!((a.pool.count, a.pool.bytes), (2, 540));
        assert_eq!((a.handle.count, a.handle.bytes), (1, 50));
    }

    #[test]
    fn direct_relief_skips_duplicate_scan_when_direct_pass_already_ran_short() {
        assert!(!should_run_direct_relief(true, true, true));
        assert!(should_run_direct_relief(true, true, false));
        assert!(!should_run_direct_relief(false, true, false));
        assert!(!should_run_direct_relief(true, false, false));
    }
}
