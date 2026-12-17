//! Periodic VRAM give-back eviction (`second`) for cold whole-reconstructible
//! textures and buffer shadows under memory pressure, leaving 16+ GiB cards
//! with ample headroom untouched.

use std::sync::OnceLock;
use std::sync::atomic::{AtomicBool, Ordering::Relaxed};

pub(crate) const UNDER: u64 = 10 << 30;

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

pub(crate) fn active() -> bool {
    ACTIVE.load(Relaxed)
}

pub(crate) fn second() {
    if auto_short_circuit() {
        if ACTIVE.load(Relaxed) {
            ACTIVE.store(false, Relaxed);
        }
        return;
    }
    let Some(f) = crate::cardmem::figures() else {
        return;
    };
    let was_active = ACTIVE.load(Relaxed);
    let by_pressure = pressed_to_give(&f);
    let active = (on_for(f.budget) && f.pressed(was_active)) || by_pressure;
    ACTIVE.store(active, Relaxed);
    let goal = if by_pressure {
        f.kept_asked().max(crate::cardmem::pressure_give_goal(&f))
    } else {
        f.kept_asked()
    };
    let [textures, textures_bytes, alike, alike_bytes, _cold_textures] = if active {
        crate::resource::give_back_pass(goal)
    } else {
        [0; 5]
    };
    let [moved, moved_bytes, lowered, _cold_buffers] = if active {
        crate::shadow::give_back_pass(goal.saturating_sub(textures_bytes))
    } else {
        [0; 4]
    };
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
        if crate::cardmem::pressure_over(&f) {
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
    use super::UNDER;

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
}
