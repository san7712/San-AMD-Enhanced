// Copyright (C) 2026 the Kelvaroq contributors.
// SPDX-License-Identifier: GPL-3.0-or-later

//! Vendor-agnostic pre-upscale temporal firefly filter (`lighting.hlsl`),
//! wired across FSR 3.1/4, Intel XeSS, and DLSS.

use std::sync::atomic::{AtomicBool, Ordering};
use std::sync::{Mutex, OnceLock};

use windows::Win32::Graphics::Direct3D12::*;
use windows::Win32::Graphics::Dxgi::Common::*;
use windows::core::Interface;

use crate::dlssfg::{Camera, Dispatched};
use crate::host::HostList;

mod pass;

pub(crate) const SWITCH: &str = "LARP_LIGHTING_FILTER";
const LEGACY_SWITCH: &str = "LARP_DLSS_LIGHTING_FILTER";
const MOTION_SWITCH: &str = "LARP_DLSS_MOTION_LIGHTING";
const RESERVE_BYTES: u64 = 512 << 20;
const MAX_RENDER_SIZE: [u32; 2] = [3840, 2160];

const FFX_HDR: u32 = 1 << 0;
const FFX_DEPTH_INVERTED: u32 = 1 << 3;

static CAMERA_SOURCE: OnceLock<fn() -> Option<Camera>> = OnceLock::new();

#[allow(dead_code)]
pub fn set_camera_source(source: fn() -> Option<Camera>) {
    let _ = CAMERA_SOURCE.set(source);
}

fn trace_enabled() -> bool {
    static TRACE: OnceLock<bool> = OnceLock::new();
    *TRACE.get_or_init(|| std::env::var("LARP_LIGHTING_TRACE").as_deref() == Ok("1"))
}

pub(crate) struct Filter(Option<Box<Mutex<State>>>);

#[derive(Default)]
struct State {
    pass: Option<pass::Pass>,
    previous: Option<Sample>,
    failed: bool,
    runs: u64,
    reused: u64,
}

#[derive(Clone, Copy, Debug)]
pub(super) struct Reprojection {
    pub jitter: [f32; 2],
    pub depth: [f32; 2],
    pub rows: [[f32; 4]; 3],
}

#[derive(Clone)]
struct Sample {
    frame: u64,
    resources: [usize; 4],
    render: [u32; 2],
    jitter: [f32; 2],
    camera: Option<Camera>,
}

impl Sample {
    fn new(
        frame: u64,
        resources: [usize; 4],
        d: &Dispatched,
        frame_ms: f32,
        camera: Option<Camera>,
    ) -> Option<Self> {
        if frame == 0
            || !(!frame_ms.is_finite() || (frame_ms > 0.0 && frame_ms <= 100.0))
            || !d.depth_inverted
            || d.vectors_at_output
            || d.vectors_jittered
            || (d.vectors_scale != [1.0; 2] && d.vectors_scale != [0.0; 2])
            || d.render.contains(&0)
        {
            return None;
        }
        Some(Self {
            frame,
            resources,
            render: d.render,
            jitter: d.jitter,
            camera,
        })
    }

    fn adjacent(&self, before: &Self) -> bool {
        if before.frame.checked_add(1) != Some(self.frame)
            || self.resources != before.resources
            || self.render != before.render
        {
            return false;
        }
        let (Some(a), Some(b)) = (&self.camera, &before.camera) else {
            return true;
        };
        if [a.near, a.far, a.fov_degrees, a.aspect] != [b.near, b.far, b.fov_degrees, b.aspect] {
            return false;
        }
        let distance_squared = |i: usize| {
            (0..3)
                .map(|j| (a.matrix[i][j] - b.matrix[i][j]).powi(2))
                .sum::<f32>()
        };
        let translation = distance_squared(3);
        let rotation = (0..3).map(distance_squared).sum::<f32>() * 0.5;
        let chord = 2.0 * 2.5_f32.to_radians().sin();
        translation <= 9.0 && rotation <= chord * chord
    }
}

static SETTING: AtomicBool = AtomicBool::new(true);

pub fn forced() -> Option<bool> {
    static FORCED: OnceLock<Option<bool>> = OnceLock::new();
    *FORCED.get_or_init(|| {
        let primary = std::env::var(SWITCH).ok();
        let legacy = std::env::var(LEGACY_SWITCH).ok();
        let chosen = primary.as_deref().or(legacy.as_deref()).map(str::trim);
        match chosen.map(str::to_ascii_lowercase).as_deref() {
            Some("0" | "off" | "false" | "no") => Some(false),
            Some("1" | "on" | "true" | "yes") => Some(true),
            _ => None,
        }
    })
}

pub fn set(on: Option<bool>) {
    SETTING.store(on.unwrap_or(true), Ordering::Relaxed);
}

pub fn is_enabled() -> bool {
    forced().unwrap_or_else(|| SETTING.load(Ordering::Relaxed))
}

pub fn status() -> String {
    let state = if is_enabled() { "on" } else { "off" };
    format!("Pre-upscale firefly filter: {state}.")
}

pub(crate) fn enabled_from(value: Option<&str>, legacy: Option<&str>, flags: u32, negated: bool) -> bool {
    let chosen = value.or(legacy).map(str::trim);
    let on = !matches!(
        chosen.map(str::to_ascii_lowercase).as_deref(),
        Some("0" | "off" | "false" | "no")
    );
    on && flags & FFX_HDR != 0 && flags & FFX_DEPTH_INVERTED != 0 && !negated
}

fn motion_on(value: Option<&str>) -> bool {
    !matches!(
        value.map(|v| v.trim().to_ascii_lowercase()).as_deref(),
        Some("0" | "off" | "false" | "no")
    )
}

fn keeps_spare(bytes: u64) -> bool {
    crate::cardmem::figures()
        .is_none_or(|f| f.budget.saturating_sub(f.used) >= bytes.saturating_add(RESERVE_BYTES))
}

pub(crate) struct Inputs<'a> {
    pub textures: [&'a ID3D12Resource; 3],
    pub title_resources: [usize; 4],
    pub dispatch: &'a Dispatched,
    pub flags: u32,
    pub frame_ms: f32,
    pub swapped: bool,
}

impl Filter {
    pub(crate) fn new(flags: u32, negated: bool) -> Self {
        static PRIMARY: OnceLock<Option<String>> = OnceLock::new();
        let primary = PRIMARY.get_or_init(|| std::env::var(SWITCH).ok());
        static LEGACY: OnceLock<Option<String>> = OnceLock::new();
        let legacy = LEGACY.get_or_init(|| std::env::var(LEGACY_SWITCH).ok());
        static MOTION: OnceLock<Option<String>> = OnceLock::new();
        let _motion = MOTION.get_or_init(|| std::env::var(MOTION_SWITCH).ok());
        let can_run = flags & FFX_HDR != 0
            && flags & FFX_DEPTH_INVERTED != 0
            && !negated
            && forced() != Some(false);
        let active = enabled_from(primary.as_deref(), legacy.as_deref(), flags, negated);
        tracing::info!(
            active,
            motion_checks = motion_on(_motion.as_deref()),
            "upscaler: pre-upscale temporal lighting filter ({SWITCH})"
        );
        Self(can_run.then(|| Box::new(Mutex::new(State::default()))))
    }

    pub(crate) fn evaluate<R>(
        &self,
        list: &HostList,
        inputs: &Inputs<'_>,
        discard: bool,
        succeeded: impl FnOnce(&R) -> bool,
        evaluate: impl FnOnce(&ID3D12Resource, bool) -> R,
    ) -> R {
        let original = inputs.textures[0];
        if !is_enabled() {
            return evaluate(original, false);
        }
        let Some(slot) = &self.0 else {
            return evaluate(original, false);
        };
        let mut state = slot.lock().unwrap_or_else(|e| e.into_inner());
        let Some(now) = (!state.failed && compatible(inputs))
            .then(|| {
                Sample::new(
                    crate::frame::current(),
                    inputs.title_resources,
                    inputs.dispatch,
                    inputs.frame_ms,
                    CAMERA_SOURCE.get().and_then(|read| read()),
                )
            })
            .flatten()
        else {
            state.previous = None;
            return evaluate(original, false);
        };
        let mut delta = history_delta(discard || inputs.swapped, &now, state.previous.as_ref());
        let size = inputs.dispatch.render;
        if state.pass.as_ref().is_none_or(|p| p.size != size) {
            delta = None;
            state.previous = None;
            let bytes = u64::from(size[0]) * u64::from(size[1]) * 24;
            if !keeps_spare(bytes) {
                return evaluate(original, false);
            }
            match pass::Pass::new(size) {
                Ok(p) => state.pass = Some(p),
                Err(error) => {
                    state.failed = true;
                    tracing::warn!(%error, "upscaler: pre-upscale lighting filter unavailable");
                    return evaluate(original, false);
                }
            }
        }
        let Some(pass) = state.pass.as_mut() else {
            return evaluate(original, false);
        };
        let filtered = match pass.record(list, inputs.textures, delta, None) {
            Ok(tex) => tex,
            Err(error) => {
                state.failed = true;
                state.previous = None;
                tracing::warn!(%error, "upscaler: pre-upscale lighting filter stopped");
                return evaluate(original, false);
            }
        };
        let result = evaluate(&filtered, delta.is_some());
        state.previous = succeeded(&result).then_some(now);
        state.runs += 1;
        state.reused += u64::from(delta.is_some());
        if state.runs == 1 || state.runs.is_multiple_of(120) {
            tracing::info!(
                runs = state.runs,
                reprojected = state.reused,
                ?size,
                "upscaler: pre-upscale lighting filter"
            );
        }
        if trace_enabled() && state.runs <= 8 {
            tracing::debug!(
                runs = state.runs,
                reprojected = delta.is_some(),
                ?size,
                "upscaler: lighting trace"
            );
        }
        result
    }
}

fn history_delta(
    discard: bool,
    now: &Sample,
    before: Option<&Sample>,
) -> Option<[f32; 2]> {
    let before = before?;
    if discard || !now.adjacent(before) {
        return None;
    }
    Some(std::array::from_fn(|i| now.jitter[i] - before.jitter[i]))
}

fn compatible(inputs: &Inputs<'_>) -> bool {
    let d = inputs.dispatch;
    inputs.flags & FFX_HDR != 0
        && !d.vectors_at_output
        && !d.vectors_jittered
        && d.depth_inverted
        && d.render[0] <= MAX_RENDER_SIZE[0]
        && d.render[1] <= MAX_RENDER_SIZE[1]
        && view_formats(inputs.textures.map(|t| unsafe { t.GetDesc() }), d.render).is_some()
}

pub(crate) fn view_formats(
    desc: [D3D12_RESOURCE_DESC; 3],
    size: [u32; 2],
) -> Option<[DXGI_FORMAT; 3]> {
    if size.contains(&0)
        || desc.iter().any(|d| {
            d.Dimension != D3D12_RESOURCE_DIMENSION_TEXTURE2D
                || d.DepthOrArraySize != 1
                || d.SampleDesc.Count != 1
                || d.Width != u64::from(size[0])
                || d.Height != size[1]
                || d.Flags.0 & D3D12_RESOURCE_FLAG_DENY_SHADER_RESOURCE.0 != 0
        })
    {
        return None;
    }
    let depth = match desc[1].Format {
        DXGI_FORMAT_R32G8X24_TYPELESS => DXGI_FORMAT_R32_FLOAT_X8X24_TYPELESS,
        DXGI_FORMAT_R32_TYPELESS | DXGI_FORMAT_R32_FLOAT => DXGI_FORMAT_R32_FLOAT,
        _ => return None,
    };
    if !matches!(
        desc[0].Format,
        DXGI_FORMAT_R16G16B16A16_FLOAT | DXGI_FORMAT_R16G16B16A16_TYPELESS
    ) || !matches!(
        desc[2].Format,
        DXGI_FORMAT_R16G16_FLOAT | DXGI_FORMAT_R16G16_TYPELESS
    ) {
        return None;
    }
    Some([
        DXGI_FORMAT_R16G16B16A16_FLOAT,
        depth,
        DXGI_FORMAT_R16G16_FLOAT,
    ])
}

#[cfg(test)]
mod tests {
    use super::*;

    const STD_FLAGS: u32 = FFX_HDR | FFX_DEPTH_INVERTED | (1 << 5);

    #[test]
    fn config_gating_defaults_on_for_hdr_inverted_depth_and_honors_env_override() {
        assert!(enabled_from(None, None, STD_FLAGS, false));
        assert!(enabled_from(Some("1"), None, STD_FLAGS, false));
        assert!(!enabled_from(Some("0"), None, STD_FLAGS, false));
        assert!(!enabled_from(Some("off"), None, STD_FLAGS, false));
        assert!(!enabled_from(None, Some("0"), STD_FLAGS, false));
        assert!(!enabled_from(None, None, FFX_DEPTH_INVERTED, false));
        assert!(!enabled_from(None, None, FFX_HDR, false));
        assert!(!enabled_from(None, None, STD_FLAGS, true));
        assert!(motion_on(None));
        assert!(!motion_on(Some("0")));
    }

    #[test]
    fn history_delta_requires_adjacent_frame_without_discard() {
        let d = Dispatched {
            depth: std::ptr::null_mut(),
            vectors: std::ptr::null_mut(),
            render: [1920, 1080],
            upscale: [3840, 2160],
            vectors_scale: [1.0, 1.0],
            jitter: [0.25, -0.25],
            reset: false,
            planes: [0.1, 1000.0],
            fov: 1.0,
            depth_inverted: true,
            vectors_jittered: false,
            vectors_at_output: false,
        };
        let s1 = Sample::new(10, [1, 2, 3, 4], &d, 16.6, None).unwrap();
        let mut d2 = d;
        d2.jitter = [-0.25, 0.25];
        let s2 = Sample::new(11, [1, 2, 3, 4], &d2, 16.6, None).unwrap();
        assert_eq!(history_delta(false, &s2, Some(&s1)), Some([-0.5, 0.5]));
        assert_eq!(history_delta(true, &s2, Some(&s1)), None);
        let s_gap = Sample::new(13, [1, 2, 3, 4], &d2, 16.6, None).unwrap();
        assert_eq!(history_delta(false, &s_gap, Some(&s1)), None);
    }
}
