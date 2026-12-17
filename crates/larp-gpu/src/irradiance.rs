// Copyright (C) 2026 the Kelvaroq contributors.
// SPDX-License-Identifier: GPL-3.0-or-later

//! Ordering and primary-isolation global barriers around ray-tracing gather
//! dispatches (`3592426e3e9142d8` and `b58eb3ca6ee46427`) on affected AMD and
//! Intel GPUs.

use std::sync::OnceLock;

use crate::barriers::{FULL as ORDER_ALL, Global};

pub(crate) const GATHER_WITH_FAR: &str = "b58eb3ca6ee46427";
pub(crate) const PRIMARY_WITH_FAR: &str = "3592426e3e9142d8";

#[derive(Debug, Default, PartialEq, Eq)]
pub(crate) struct GatherBarriers {
    pub(crate) before: Option<Global>,
    pub(crate) after: Option<Global>,
}

fn affected_vendor(vendor: u32) -> bool {
    matches!(vendor, 0x1002 | 0x8086)
}

fn extend_ordering() -> bool {
    static ON: OnceLock<bool> = OnceLock::new();
    *ON.get_or_init(|| std::env::var_os("LARP_RT_GATHER_ALL").is_some_and(|v| v == "1"))
}

fn enabled(setting: Option<&str>, automatic: bool) -> bool {
    match setting.map(str::trim) {
        Some("0" | "off" | "false") => false,
        Some("1" | "on" | "true") => true,
        _ => automatic,
    }
}

pub(super) fn ordering(
    vendor: u32,
    device: u32,
    extend: bool,
    all: Option<&str>,
    gather: Option<&str>,
    primary: Option<&str>,
) -> [bool; 2] {
    if matches!(all.map(str::trim), Some("0" | "off" | "false")) {
        return [false, false];
    }
    let forced_all = matches!(all.map(str::trim), Some("1" | "on" | "true"));
    let both = forced_all || (extend && affected_vendor(vendor));
    let [by_chip, isolated_chip] = crate::amdgen::rt_gathers(vendor, device);
    let regular = enabled(gather, both || by_chip)
        || (gather.map(str::trim) == Some("auto+rdna3") && crate::amdgen::is_rdna3(vendor, device));
    let isolate = both || (regular && isolated_chip);
    [regular, enabled(primary, isolate)]
}

fn requested() -> [bool; 2] {
    static ON: OnceLock<[bool; 2]> = OnceLock::new();
    *ON.get_or_init(|| {
        let (vendor, device) = crate::host::host()
            .and_then(|h| h.adapter_ids())
            .unwrap_or((0, 0));
        let all = std::env::var("LARP_RT_GATHER_BARRIERS").ok();
        let gather = std::env::var("LARP_RT_GATHER_BARRIER").ok();
        let primary = std::env::var("LARP_RT_PRIMARY_ISOLATE").ok();
        let [regular, isolate] = ordering(
            vendor,
            device,
            extend_ordering(),
            all.as_deref(),
            gather.as_deref(),
            primary.as_deref(),
        );
        tracing::info!(
            on = regular,
            "host ray tracing: regular gather barriers on [{vendor:04x}:{device:04x}] \
             (LARP_RT_GATHER_BARRIERS / LARP_RT_GATHER_BARRIER)"
        );
        tracing::info!(
            on = isolate,
            "host ray tracing: primary gather isolation on [{vendor:04x}:{device:04x}] \
             (LARP_RT_PRIMARY_ISOLATE)"
        );
        [regular, isolate]
    })
}

fn live_gather(hash: &str, traces: bool) -> bool {
    traces && matches!(hash, PRIMARY_WITH_FAR | GATHER_WITH_FAR)
}

pub(crate) fn prepare(hash: &str, traces: bool) -> GatherBarriers {
    indirect_barriers(hash, traces, || requested()[0], || requested()[1])
}

pub(super) fn indirect_barriers(
    hash: &str,
    traces: bool,
    gather: impl FnOnce() -> bool,
    primary: impl FnOnce() -> bool,
) -> GatherBarriers {
    if traces && hash == PRIMARY_WITH_FAR && primary() {
        return GatherBarriers {
            before: Some(ORDER_ALL),
            after: Some(ORDER_ALL),
        };
    }
    gather_barriers(hash, traces, gather)
}

fn gather_barriers(hash: &str, traces: bool, on: impl FnOnce() -> bool) -> GatherBarriers {
    if !live_gather(hash, traces) || !on() {
        return GatherBarriers::default();
    }
    GatherBarriers {
        before: Some(ORDER_ALL),
        after: (hash == GATHER_WITH_FAR).then_some(ORDER_ALL),
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn amd_chips_select_gather_and_primary_isolation() {
        // RDNA 2 & RDNA 3: both gather barriers and primary isolation.
        assert_eq!(ordering(0x1002, 0x73bf, false, None, None, None), [true, true]);
        assert_eq!(ordering(0x1002, 0x744c, false, None, None, None), [true, true]);
        // RDNA 4 Navi 48 (0x7550): both; Navi 44 (0x7590): gather barriers only.
        assert_eq!(ordering(0x1002, 0x7550, false, None, None, None), [true, true]);
        assert_eq!(ordering(0x1002, 0x7590, false, None, None, None), [true, false]);
        // NVIDIA: off by default.
        assert_eq!(ordering(0x10de, 0x2684, false, None, None, None), [false, false]);
        // Escape hatch disables both.
        assert_eq!(ordering(0x1002, 0x7550, false, Some("0"), None, None), [false, false]);
    }

    #[test]
    fn primary_isolation_brackets_primary_gather_with_order_all() {
        let isolated = indirect_barriers(PRIMARY_WITH_FAR, true, || true, || true);
        assert_eq!(isolated, GatherBarriers { before: Some(ORDER_ALL), after: Some(ORDER_ALL) });

        let regular_only = indirect_barriers(PRIMARY_WITH_FAR, true, || true, || false);
        assert_eq!(regular_only, GatherBarriers { before: Some(ORDER_ALL), after: None });

        let gather = indirect_barriers(GATHER_WITH_FAR, true, || true, || true);
        assert_eq!(gather, GatherBarriers { before: Some(ORDER_ALL), after: Some(ORDER_ALL) });

        assert_eq!(indirect_barriers(PRIMARY_WITH_FAR, false, || true, || true), GatherBarriers::default());
    }
}
