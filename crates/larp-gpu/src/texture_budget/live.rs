//! Live 1/3 texture streaming budget throttle for small cards under sustained
//! VRAM pressure (`ENGAGE_AFTER_S = 10s`), leaving 16+ GiB cards with ample
//! headroom untouched and unthrottled.

use std::sync::{Mutex, OnceLock};
use std::time::Instant;

pub(crate) const ENGAGE_AFTER_S: u64 = 10;
pub(crate) const RETIRE_AFTER_S: u64 = 30;
pub(crate) const DWELL_S: u64 = 60;

pub(crate) fn on() -> bool {
    static ON: OnceLock<bool> = OnceLock::new();
    *ON.get_or_init(|| asked(std::env::var("LARP_STREAM_THIRD_LIVE").ok().as_deref()))
}

fn asked(value: Option<&str>) -> bool {
    value.is_none_or(|v| {
        let t = v.trim();
        t != "0" && !t.eq_ignore_ascii_case("off") && !t.eq_ignore_ascii_case("false")
    })
}

#[derive(Clone, Copy, Debug)]
struct Held {
    fit: u64,
    refill: u64,
}

static HELD: OnceLock<Held> = OnceLock::new();

pub(super) fn hold(fit: u64, refill: u64) {
    let _ = HELD.set(Held { fit, refill });
}

#[derive(Clone, Copy, Debug, Default, PartialEq, Eq)]
pub(crate) struct Watch {
    pub(crate) holds: bool,
    over_since: Option<u64>,
    room_since: Option<u64>,
    changed_at: Option<u64>,
}

impl Watch {
    pub(crate) fn step(
        &mut self,
        at_ms: u64,
        used: u64,
        budget: u64,
        reserve: u64,
        refill: u64,
    ) -> Option<bool> {
        let dwelt = self
            .changed_at
            .is_none_or(|t| at_ms >= t.saturating_add(DWELL_S * 1000));
        let (holding, since, wait_s) = if self.holds {
            let room = budget != 0 && used.saturating_add(refill).saturating_add(reserve) <= budget;
            self.over_since = None;
            (room, &mut self.room_since, RETIRE_AFTER_S)
        } else {
            let over = budget != 0 && used > budget;
            self.room_since = None;
            (over, &mut self.over_since, ENGAGE_AFTER_S)
        };
        if !holding {
            *since = None;
            return None;
        }
        let from = *since.get_or_insert(at_ms);
        if at_ms.saturating_sub(from) < wait_s * 1000 || !dwelt {
            return None;
        }
        *since = None;
        self.holds = !self.holds;
        self.changed_at = Some(at_ms);
        Some(self.holds)
    }
}

static WATCH: Mutex<Watch> = Mutex::new(Watch {
    holds: false,
    over_since: None,
    room_since: None,
    changed_at: None,
});
static START: OnceLock<Instant> = OnceLock::new();

pub(crate) fn second() {
    let Some(held) = HELD.get().copied() else {
        return;
    };
    let Some(f) = crate::cardmem::figures() else {
        return;
    };
    let at = START.get_or_init(Instant::now).elapsed().as_millis() as u64;
    let reserve = crate::cardmem::Figures {
        budget: f.system,
        ..f
    }
    .reserve();
    let used = f.used;
    let mut w = WATCH
        .lock()
        .unwrap_or_else(std::sync::PoisonError::into_inner);
    let before = *w;
    let Some(holds) = w.step(at, used, f.system, reserve, held.refill) else {
        return;
    };
    if !crate::pager::set_third_fit(holds.then_some(held.fit)) {
        *w = before;
        return;
    }
    let mb = |b: u64| b >> 20;
    if holds {
        tracing::info!(
            "texture streaming: 1/3 target engaged after {} s over system budget ({} MB > {} MB); \
             categories held to {} MB (refill {} MB, LARP_STREAM_THIRD_LIVE)",
            ENGAGE_AFTER_S,
            mb(used),
            mb(f.system),
            mb(held.fit),
            mb(held.refill)
        );
    } else {
        tracing::info!(
            "texture streaming: 1/3 target retired after {} s of VRAM headroom ({} MB <= {} MB, LARP_STREAM_THIRD_LIVE)",
            RETIRE_AFTER_S,
            mb(used),
            mb(f.system)
        );
    }
}

#[cfg(test)]
mod tests {
    use super::{DWELL_S, ENGAGE_AFTER_S, RETIRE_AFTER_S, Watch, asked};

    #[test]
    fn engages_after_10s_pressure_and_retires_after_30s_headroom_with_60s_dwell() {
        let mut w = Watch::default();
        let gib = |n: u64| n << 30;
        let budget = gib(8);
        let reserve = 256 << 20;
        let refill = 512 << 20;

        // 16 GiB / ample headroom never triggers.
        assert_eq!(w.step(0, gib(9), gib(15), reserve, refill), None);
        assert_eq!(w.step(30_000, gib(9), gib(15), reserve, refill), None);
        assert!(!w.holds);

        // Over budget for < 10s does not engage yet.
        assert_eq!(w.step(1_000, gib(9), budget, reserve, refill), None);
        assert_eq!(w.step(10_999, gib(9), budget, reserve, refill), None);
        assert_eq!(w.step(1_000 + ENGAGE_AFTER_S * 1000, gib(9), budget, reserve, refill), Some(true));
        assert!(w.holds);

        // Headroom starts, must satisfy dwell (60s from 11_000) and RETIRE_AFTER_S (30s).
        let engage_at = 1_000 + ENGAGE_AFTER_S * 1000;
        assert_eq!(w.step(engage_at + 10_000, gib(6), budget, reserve, refill), None);
        assert_eq!(
            w.step(engage_at + RETIRE_AFTER_S * 1000, gib(6), budget, reserve, refill),
            None,
            "cannot retire before DWELL_S"
        );
        assert_eq!(
            w.step(engage_at + DWELL_S * 1000, gib(6), budget, reserve, refill),
            Some(false)
        );
        assert!(!w.holds);
    }

    #[test]
    fn live_toggle_defaults_on_and_honors_zero() {
        assert!(asked(None));
        assert!(asked(Some("1")));
        assert!(!asked(Some("0")));
        assert!(!asked(Some("off")));
    }
}
