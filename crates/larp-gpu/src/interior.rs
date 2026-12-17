// SPDX-License-Identifier: GPL-3.0-or-later

//! Diffuse resolve `34fb51b8a0312e82` peak limiter (`R32_UINT` RGB9E5 UAV),
//! suppressing unsupported single-frame bright peaks ahead of temporal history
//! accumulation to eliminate night/interior orange-dot artifacts.

use std::sync::OnceLock;
use std::sync::atomic::{AtomicBool, Ordering};

use larp_shader::{ResourceType, RootType};
use windows::Win32::Graphics::Direct3D12::*;
use windows::Win32::Graphics::Dxgi::Common::*;

use crate::descriptor::{self, View};
use crate::draw::State;
use crate::host::{self, HostList};
use crate::object::This;
use crate::pipeline::host::Stage;

mod pass;

pub(crate) const RESOLVE: &str = "34fb51b8a0312e82";
pub(crate) const SWITCH: &str = "LARP_NORT_INTERIOR_FIX";
type Entry = (u8, u32);
const UNPACKED: Entry = (1, 176);
const PACKED: Entry = (1, 184);
const DEPTH: Entry = (0, 688);
const PARAMETERS: Entry = (1, 224);

pub(crate) fn requested(value: Option<&str>, rt_fallback_on: bool) -> bool {
    match value.map(str::trim).map(str::to_ascii_lowercase).as_deref() {
        Some("0" | "off" | "false" | "no") => false,
        Some("1" | "on" | "true" | "yes") => true,
        _ => !rt_fallback_on,
    }
}

static SETTING: AtomicBool = AtomicBool::new(true);

pub fn forced() -> Option<bool> {
    static FORCED: OnceLock<Option<bool>> = OnceLock::new();
    *FORCED.get_or_init(|| {
        let raw = std::env::var(SWITCH).ok();
        let forced = match raw.as_deref().map(str::trim).map(str::to_ascii_lowercase).as_deref() {
            Some("0" | "off" | "false" | "no") => Some(false),
            Some("1" | "on" | "true" | "yes") => Some(true),
            _ => None,
        };
        tracing::info!(
            on = forced.unwrap_or(true),
            override_env = raw.as_deref().unwrap_or("auto"),
            "interior: diffuse resolve peak limiter ({SWITCH})"
        );
        forced
    })
}

pub fn set(on: Option<bool>) {
    SETTING.store(on.unwrap_or(true), Ordering::Relaxed);
}

pub fn status() -> String {
    let state = if enabled() { "on" } else { "off" };
    format!("Interior peak limiter: {state}.")
}

fn enabled() -> bool {
    forced().unwrap_or_else(|| SETTING.load(Ordering::Relaxed))
}

fn eligible(hash: &str, replaced: bool) -> bool {
    hash == RESOLVE && !replaced
}

fn signature(kind: impl Fn(Entry) -> Option<ResourceType>) -> bool {
    kind(PACKED) == Some(ResourceType::Uav)
        && kind(UNPACKED) == Some(ResourceType::Uav)
        && kind(DEPTH) == Some(ResourceType::Srv)
        && kind(PARAMETERS) == Some(ResourceType::Cbv)
}

fn covers([w, h]: [u32; 2], groups: [u32; 3]) -> bool {
    (1..=pass::MAX_SIDE).contains(&w)
        && (1..=pass::MAX_SIDE).contains(&h)
        && groups == [w.div_ceil(8), h.div_ceil(4), 1]
}

fn texture_size(desc: &D3D12_RESOURCE_DESC, format: DXGI_FORMAT) -> Option<[u32; 2]> {
    if desc.Dimension != D3D12_RESOURCE_DIMENSION_TEXTURE2D
        || desc.Format != format
        || desc.SampleDesc.Count != 1
        || desc.DepthOrArraySize != 1
    {
        return None;
    }
    Some([desc.Width.try_into().ok()?, desc.Height])
}

fn diffuse(view: View) -> Option<usize> {
    let View::Unordered(id, 0, words) = view else {
        return None;
    };
    if let Some(w) = words
        && ((w[0] != 0 && w[0] != DXGI_FORMAT_R32_UINT.0 as u32)
            || w[1] != D3D12_UAV_DIMENSION_TEXTURE2D.0 as u32
            || w[2] != 0
            || w[3] != 0)
    {
        return None;
    }
    (id != 0).then_some(id)
}

fn depth(view: View) -> Option<usize> {
    let View::Shader(id, Some(w)) = view else {
        return None;
    };
    (id != 0
        && w[0] == DXGI_FORMAT_R32_FLOAT_X8X24_TYPELESS.0 as u32
        && w[1] == D3D12_SRV_DIMENSION_TEXTURE2D.0 as u32
        && w[4] == 0
        && w[6] == 0)
        .then_some(id)
}

fn parameters(word: u32, heap_slot: u32) -> Option<(u32, u32)> {
    use larp_shader::emit::{CONSTANTS_IN_HEAP, CONSTANTS_REACH};
    if word & CONSTANTS_IN_HEAP == 0 {
        return Some((word, 0));
    }
    let offset = (word ^ CONSTANTS_IN_HEAP).checked_mul(16)?;
    (u64::from(offset) + 48 <= CONSTANTS_REACH).then_some((heap_slot, offset))
}

impl State {
    fn resolve_views(&self, groups: [u32; 3]) -> Option<pass::Bindings> {
        let table = |slot: u8| self.compute_table(slot);
        let heap = self.bound_heap_of(table(1)?)?;
        if heap.samplers() || !std::ptr::eq(heap, self.bound_heap_of(table(0)?)?) {
            return None;
        }
        let view = |(slot, dword): Entry| {
            let at = table(slot)?.checked_add(u64::from(dword) * 4)?;
            heap.index(at)?;
            descriptor::view(at)
        };
        let output = diffuse(view(PACKED)?)?;
        if diffuse(view(UNPACKED)?)? != output {
            return None;
        }
        let z = depth(view(DEPTH)?)?;
        let copy = crate::resource::host_copy_made(output as This)?;
        let plane = crate::resource::host_copy_made(z as This)?;
        let (color_desc, z_desc) = unsafe { (copy.texture.GetDesc(), plane.texture.GetDesc()) };
        let size = texture_size(&color_desc, DXGI_FORMAT_R32_UINT)?;
        if !covers(size, groups)
            || texture_size(&z_desc, DXGI_FORMAT_R32G8X24_TYPELESS)? != size
            || !matches!(view(PARAMETERS)?, View::Constant(1.., 48..))
        {
            return None;
        }
        let host = heap.host()?;
        let limit = larp_shader::emit::view_heap_limit();
        let handle = |slot: u32| (slot < limit && slot != host.title_null()).then(|| host.gpu_handle(slot));
        let word = |(slot, dword): Entry| self.listed_word(true, slot, dword / 8);
        let (constants, offset) = parameters(word(PARAMETERS)?, larp_shader::emit::heap_view_slot())?;
        Some(pass::Bindings {
            size,
            offset,
            parameters: handle(constants)?,
            depth: handle(word(DEPTH)?)?,
            diffuse: handle(word(PACKED)?)?,
        })
    }

    pub(crate) fn limit_diffuse(&mut self, list: &HostList, stage: &Stage, groups: [u32; 3]) {
        let hash = &stage.shader.hash;
        if hash != RESOLVE || !stage.plan.lists || !enabled() {
            return;
        }
        let t = stage.translated();
        if !eligible(hash, t.replaced)
            || !signature(|(slot, offset)| {
                t.used
                    .iter()
                    .find(|u| u.root == RootType::Table && u.slot == slot && u.table_offset_dwords == offset)
                    .map(|u| u.kind)
            })
        {
            return;
        }
        let Some(bindings) = self.resolve_views(groups) else {
            return;
        };
        static PASS: OnceLock<Option<pass::Pass>> = OnceLock::new();
        let Some(pass) = PASS.get_or_init(|| {
            pass::Pass::new(&host::host()?.device)
                .inspect_err(|error| tracing::warn!(%error, "diffuse history filter unavailable"))
                .ok()
        }) else {
            return;
        };
        pass.record(list, bindings);
        self.invalidate_compute_state();
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn gating_defaults_on_when_rt_fallback_off_and_honors_override() {
        assert!(requested(None, false));
        assert!(requested(Some("auto"), false));
        assert!(!requested(None, true));
        assert!(!requested(Some("0"), false));
        assert!(!requested(Some("off"), false));
        assert!(requested(Some("1"), true));
        assert!(requested(Some("on"), true));
    }

    #[test]
    fn covers_and_parameters_validate_resolve_bounds() {
        assert!(covers([2560, 1440], [320, 360, 1]));
        assert!(!covers([0, 1440], [0, 360, 1]));
        assert!(!covers([2560, 1440], [320, 361, 1]));
        assert_eq!(parameters(42, 99), Some((42, 0)));
        assert_eq!(parameters(larp_shader::emit::CONSTANTS_IN_HEAP | 2, 99), Some((99, 32)));
        assert!(eligible(RESOLVE, false));
        assert!(!eligible(RESOLVE, true));
        assert!(!eligible("0000000000000000", false));
    }
}
