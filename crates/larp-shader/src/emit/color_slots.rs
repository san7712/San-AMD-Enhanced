// Copyright (C) 2026 the Kelvaroq contributors.
// SPDX-License-Identifier: GPL-3.0-or-later

use super::container::SigElement;

const SV_TARGET: u8 = 16;

pub(crate) const SLOTS: usize = 8;

pub(crate) fn compact_exports() -> bool {
    #[cfg(test)]
    if let Some(on) = TEST_COMPACT_EXPORTS.get() {
        return on;
    }
    static ON: std::sync::OnceLock<bool> = std::sync::OnceLock::new();
    *ON.get_or_init(|| std::env::var_os("LARP_COMPACT_EXPORTS").is_none_or(|v| v.to_str().map(str::trim) != Some("0")))
}

#[cfg(test)]
thread_local! {
    pub(crate) static TEST_COMPACT_EXPORTS: std::cell::Cell<Option<bool>> = const { std::cell::Cell::new(None) };
}

/// Returns true if `cb_shader_mask` enables a non-contiguous set of render targets.
pub(crate) fn spread(cb_shader_mask: u32) -> bool {
    let enabled = (0..SLOTS).filter(|t| cb_shader_mask >> (4 * t) & 0xF != 0).fold(0u32, |m, t| m | 1 << t);
    enabled & (enabled + 1) != 0
}

/// Maps hardware `SV_Target` export slots to DXIL output elements, compacting sparse `cb_shader_mask` slots when enabled.
pub(crate) fn elements(
    cb_shader_mask: u32,
    outputs: &[SigElement],
    exported: impl IntoIterator<Item = u8>,
) -> ([Option<usize>; SLOTS], bool) {
    let mut direct = [None; SLOTS];
    for (id, e) in outputs.iter().enumerate() {
        if e.kind == SV_TARGET
            && let Some(row) = e.row.and_then(|r| usize::try_from(r).ok()).filter(|&r| r < SLOTS)
        {
            direct[row].get_or_insert(id);
        }
    }
    if !compact_exports() {
        return (direct, false);
    }
    let mut dense = [None; SLOTS];
    let mut enabled = 0;
    for target in (0..SLOTS).filter(|t| cb_shader_mask >> (4 * t) & 0xF != 0) {
        let Some(id) = direct[target] else {
            return (direct, false);
        };
        dense[enabled] = Some(id);
        enabled += 1;
    }
    let written = exported.into_iter().filter(|&s| usize::from(s) < SLOTS).fold(0u16, |m, s| m | 1 << s);
    let moved = (0..enabled).any(|slot| dense[slot] != direct[slot]);
    if written == (1u16 << enabled) - 1 && moved { (dense, true) } else { (direct, false) }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn spread_detects_sparse_render_target_masks() {
        assert!(!spread(0x0));
        assert!(!spread(0xf));
        assert!(!spread(0xff));
        assert!(spread(0xf0));
        assert!(spread(0xf0f));
        assert!(spread(0xf000f0f));
    }

    #[test]
    fn compact_exports_switch_restores_direct_slots() {
        let outputs = [SigElement {
            name: "SV_Target".into(),
            index: 2,
            kind: SV_TARGET,
            comp: 9,
            interp: 0,
            row: Some(2),
            col: 0,
            cols: 4,
            usage: 0,
            half: false,
        }];
        TEST_COMPACT_EXPORTS.set(Some(true));
        assert_eq!(elements(0x500, &outputs, [0]), ([Some(0), None, None, None, None, None, None, None], true));
        TEST_COMPACT_EXPORTS.set(Some(false));
        assert_eq!(elements(0x500, &outputs, [0]), ([None, None, Some(0), None, None, None, None, None], false));
        TEST_COMPACT_EXPORTS.set(None);
    }
}
