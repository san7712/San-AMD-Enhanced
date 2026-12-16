//! Sharpening of the upscaled picture, one strength for whichever upscaler
//! answers the title's (the layer's settings, [`ask`]): FSR sharpens with
//! its own RCAS, given the strength in its dispatch (`crate::fsr`); DLSS
//! has no sharpening of its own, so an NVIDIA Image Scaling pass of ours in
//! its sharpen-only mode runs on DLSS's output, in the title's list where
//! the dispatch stands. With the title's own upscaler nothing is sharpened.
//!
//! The title sharpens neither: its FidelityFX dispatch asks for none (the
//! FSR object's sharpness, 0 from its constructor), and its own sharpening
//! pass runs only below upscaler mode 2, so never with TAA2 (6) or
//! FidelityFX (7). Off
//! by default, as on the console.
//!
//! # The pass ([`record`])
//!
//! NVIDIA's sources (Image Scaling SDK 1.0.3, MIT: `nis/LICENSE.txt`),
//! unchanged, `NVSharpen` with the options NVIDIA's `NISOptimizer` gives
//! sharpening alone on its own cards (DLSS runs on no other), compiled by
//! `D3DCompile` at the first pass (`crate::host::compile`, cs_5_1; NIS's
//! HLSL 5 path takes both compilers it may be, Microsoft's and Wine's
//! vkd3d-shader). NIS reads one texture and writes another; DLSS wrote the
//! title's output, so the output's first subresource is copied into a
//! texture of ours (made for its size and format, again when they change)
//! and NIS writes from that back into the output. The output stands in the
//! unordered access layout the title hands it in (`crate::dlss` `output`):
//! it is taken to the copy's layout and back around the copy, and NIS
//! writes it there. Our texture rests in the common layout, which holds
//! the shader's read, and is taken to the copy's layout and back around
//! the copy; those barriers order the copy after the previous pass's read
//! and before this one's. Root
//! signature, pipeline and the shader-visible heap of the two views are
//! ours; the title's next draw or dispatch sets its own again
//! (`crate::draw::State::after_foreign`, as after NGX).
//!
//! The mode follows the context's FFX_HDR. With it the upscaler's output
//! is linear and scene-referred (the title's tone mapping comes after it):
//! NIS's linear HDR mode, which sharpens the square root of the luminance
//! and scales the colour by the change, never below 0, and with no clamp
//! (its clamp, at 12.5, would cut the highlights the tone mapping has yet
//! to compress). Without it the input is in [0, 1], as FSR takes it: the
//! SDR mode, which adds the change to each channel, clamped to [0, 1].
//! Not known: where the title's unexposed values lie against the scale
//! NIS's linear mode is tuned for (1.0 is 80 nits, 12.5 is 1000); its edge
//! threshold and its luminance ramp are absolute, its correction relative.
//!
//! A failure (the compiler, the host's objects, a format the host cannot
//! sample or store) is said once and gives the pass up for the run: the
//! picture stays as DLSS made it.

use std::ffi::c_void;
use std::sync::atomic::{AtomicBool, AtomicU8, AtomicU32, AtomicU64, Ordering::Relaxed};
use std::sync::{Mutex, OnceLock};

use windows::Win32::Graphics::Direct3D12::*;
use windows::Win32::Graphics::Dxgi::Common::*;
use windows::core::Interface;

use crate::barriers::{
    ACCESS_COMMON, ACCESS_COPY_DEST, ACCESS_COPY_SOURCE, ACCESS_UNORDERED_ACCESS, LAYOUT_COMMON,
    LAYOUT_COPY_DEST, LAYOUT_COPY_SOURCE, LAYOUT_UNORDERED_ACCESS, SYNC_COMPUTE_SHADING, SYNC_COPY,
    record_textures7, texture_barrier,
};
use crate::host::HostList;

/// The strength asked for, 0 (off) to 1, as an `f32`'s bits.
static ASKED: AtomicU32 = AtomicU32::new(0);

/// Asks for a strength, 0 (off) to 1; taken at the next dispatch.
pub fn ask(strength: f64) {
    let s = if strength.is_finite() { strength.clamp(0.0, 1.0) as f32 } else { 0.0 };
    ASKED.store(s.to_bits(), Relaxed);
}

pub const SWITCH: &str = "LARP_SHARPEN_MODE";
pub const CAS_SWITCH: &str = "LARP_CAS";
pub const CAS_STRENGTH_SWITCH: &str = "LARP_CAS_SHARPNESS";
pub const WORDS: [&str; 2] = ["nis", "cas"];

#[derive(Clone, Copy, Debug, Default, PartialEq, Eq)]
pub enum Sharpener {
    #[default]
    Nis,
    Cas,
}

impl Sharpener {
    pub const ALL: [Sharpener; 2] = [Sharpener::Nis, Sharpener::Cas];

    pub fn index(self) -> usize {
        self as usize
    }

    pub fn word(self) -> &'static str {
        WORDS[self.index()]
    }

    pub fn of_word(word: &str) -> Option<Sharpener> {
        Sharpener::ALL
            .into_iter()
            .find(|s| s.word().eq_ignore_ascii_case(word.trim()))
    }

    fn name(self) -> &'static str {
        match self {
            Sharpener::Nis => "NVIDIA Image Scaling",
            Sharpener::Cas => "AMD FidelityFX CAS",
        }
    }

    fn of_index(i: u8) -> Sharpener {
        Sharpener::ALL.get(usize::from(i)).copied().unwrap_or_default()
    }
}

#[derive(Clone, Copy, Debug, Default, PartialEq, Eq)]
pub enum SharpenMode {
    #[default]
    Auto,
    Cas,
    Nis,
    Off,
}

impl SharpenMode {
    pub const ALL: [SharpenMode; 4] = [
        SharpenMode::Auto,
        SharpenMode::Cas,
        SharpenMode::Nis,
        SharpenMode::Off,
    ];

    pub fn index(self) -> usize {
        self as usize
    }

    pub fn word(self) -> &'static str {
        match self {
            SharpenMode::Auto => "auto",
            SharpenMode::Cas => "cas",
            SharpenMode::Nis => "nis",
            SharpenMode::Off => "off",
        }
    }

    fn of_index(i: u8) -> SharpenMode {
        SharpenMode::ALL.get(usize::from(i)).copied().unwrap_or_default()
    }
}

fn forced_mode_of(mode: Option<&str>, cas_env: Option<&str>) -> Option<SharpenMode> {
    if let Some(cas) = cas_env.map(str::trim).filter(|v| !v.is_empty()) {
        match cas.to_ascii_lowercase().as_str() {
            "1" | "on" | "true" | "yes" => return Some(SharpenMode::Cas),
            "0" | "off" | "false" | "no" => return Some(SharpenMode::Nis),
            _ => {}
        }
    }
    let value = mode?.trim();
    if value.eq_ignore_ascii_case("cas") {
        Some(SharpenMode::Cas)
    } else if value.eq_ignore_ascii_case("nis") || value == "0" {
        Some(SharpenMode::Nis)
    } else if value.eq_ignore_ascii_case("off") {
        Some(SharpenMode::Off)
    } else {
        None
    }
}

pub fn forced_mode() -> Option<SharpenMode> {
    static FORCED: OnceLock<Option<SharpenMode>> = OnceLock::new();
    *FORCED.get_or_init(|| {
        let mode = std::env::var(SWITCH).ok().filter(|v| !v.trim().is_empty());
        let cas = std::env::var(CAS_SWITCH).ok().filter(|v| !v.trim().is_empty());
        let forced = forced_mode_of(mode.as_deref(), cas.as_deref());
        match (&mode, &cas, forced) {
            (Some(v), None, None) if !v.eq_ignore_ascii_case("auto") => {
                tracing::warn!("sharpening: {SWITCH}={v} is none of auto, cas, nis, off or 0; auto is used");
            }
            (_, _, Some(m)) => {
                tracing::info!(mode = m.word(), "sharpening: mode fixed by env ({SWITCH}/{CAS_SWITCH})");
            }
            _ => {}
        }
        forced
    })
}

fn forced_of(mode: Option<&str>, cas_env: Option<&str>) -> Option<Sharpener> {
    match forced_mode_of(mode, cas_env) {
        Some(SharpenMode::Cas) => Some(Sharpener::Cas),
        Some(SharpenMode::Nis) => Some(Sharpener::Nis),
        _ => None,
    }
}

pub fn forced() -> Option<Sharpener> {
    match forced_mode() {
        Some(SharpenMode::Cas) => Some(Sharpener::Cas),
        Some(SharpenMode::Nis) => Some(Sharpener::Nis),
        _ => None,
    }
}

static SETTING: AtomicU8 = AtomicU8::new(0);
static MODE_SETTING: AtomicU8 = AtomicU8::new(0);
static CAS_SHARPNESS_SETTING: AtomicU32 = AtomicU32::new(0x3F00_0000); // 0.5f32

pub fn set_mode(mode: SharpenMode) {
    MODE_SETTING.store(mode.index() as u8, Relaxed);
    let legacy = match mode {
        SharpenMode::Cas => Sharpener::Cas,
        SharpenMode::Auto | SharpenMode::Nis | SharpenMode::Off => Sharpener::Nis,
    };
    SETTING.store(legacy.index() as u8, Relaxed);
}

pub fn active_mode() -> SharpenMode {
    forced_mode().unwrap_or_else(|| SharpenMode::of_index(MODE_SETTING.load(Relaxed)))
}

pub fn set_cas_sharpness(strength: f64) {
    let s = if strength.is_finite() { strength.clamp(0.0, 1.0) as f32 } else { 0.5 };
    CAS_SHARPNESS_SETTING.store(s.to_bits(), Relaxed);
}

#[allow(dead_code)]
pub fn set(sharpener: Sharpener) {
    let before = Sharpener::of_index(SETTING.swap(sharpener.index() as u8, Relaxed));
    if before == sharpener {
        return;
    }
    match forced() {
        Some(fixed) => tracing::info!(
            asked = sharpener.word(),
            kept = fixed.word(),
            "sharpening: env fixes the sharpener; the setting waits"
        ),
        None => tracing::info!(
            sharpener = sharpener.word(),
            "sharpening: sharpener changed from the next frame"
        ),
    }
}

pub fn setting() -> Sharpener {
    Sharpener::of_index(SETTING.load(Relaxed))
}

pub fn wanted() -> Sharpener {
    match active_mode() {
        SharpenMode::Cas => Sharpener::Cas,
        SharpenMode::Auto | SharpenMode::Nis | SharpenMode::Off => Sharpener::Nis,
    }
}

fn strength_override_of(val: Option<&str>) -> Option<f32> {
    let v = val?.trim().parse::<f32>().ok()?;
    v.is_finite().then(|| v.clamp(0.0, 1.0))
}

fn env_strength() -> Option<f32> {
    static ENV: OnceLock<Option<f32>> = OnceLock::new();
    *ENV.get_or_init(|| {
        let raw = std::env::var(CAS_STRENGTH_SWITCH).ok();
        let parsed = strength_override_of(raw.as_deref());
        if let Some(s) = parsed {
            tracing::info!(strength = s, "sharpening: strength overridden by {CAS_STRENGTH_SWITCH}");
        } else if let Some(raw) = raw.as_deref().map(str::trim).filter(|v| !v.is_empty()) {
            tracing::warn!("sharpening: {CAS_STRENGTH_SWITCH}={raw} is not a float in 0..=1; ignored");
        }
        parsed
    })
}

fn default_cas_strength(wanted: Sharpener, asked: f32) -> f32 {
    if let Some(s) = env_strength() {
        return s;
    }
    if asked <= 0.0 && wanted == Sharpener::Cas && forced().is_some() {
        return 0.5;
    }
    asked
}

/// The strength asked for, 0 (off) to 1.
pub fn strength() -> f32 {
    match active_mode() {
        SharpenMode::Off => 0.0,
        SharpenMode::Cas => env_strength().unwrap_or_else(|| f32::from_bits(CAS_SHARPNESS_SETTING.load(Relaxed))),
        SharpenMode::Auto | SharpenMode::Nis => {
            default_cas_strength(wanted(), f32::from_bits(ASKED.load(Relaxed)))
        }
    }
}

/// Whether FSR should run its built-in RCAS pass instead of post-upscale CAS.
pub(crate) fn fsr_uses_rcas() -> bool {
    matches!(active_mode(), SharpenMode::Auto | SharpenMode::Nis)
}

pub(crate) fn pass_for(by: u32, strength: f32, wanted: Sharpener) -> Option<Sharpener> {
    if strength.is_nan() || strength <= 0.0 {
        return None;
    }
    match by {
        crate::dlss::DLSS | crate::dlss::XESS => Some(wanted),
        crate::dlss::FSR | crate::dlss::OWN => (wanted == Sharpener::Cas).then_some(Sharpener::Cas),
        _ => None,
    }
}

const NIS_MAIN: &str = include_str!("nis/NIS_Main.hlsl");
const NIS_SCALER: &str = include_str!("nis/NIS_Scaler.h");

/// `NISOptimizer` (`NIS_Config.h`) for sharpening alone on NVIDIA's cards:
/// 32 by 32 pixels to a group of 128 threads.
const BLOCK: u32 = 32;
const THREADS: u32 = 128;

/// Views in our heap, used as a ring: a pass writes two (our texture's
/// shader view, the output's unordered access view), which last until its
/// list has run.
const VIEWS: u32 = 64;

/// The first subresource, as a barrier's range.
const FIRST: [u32; 6] = [0; 6];

/// Why the pass was given up for the run.
static GIVEN_UP: OnceLock<(Sharpener, String)> = OnceLock::new();
/// The frame of the last evaluation ([`record`]; 0: none yet) and
/// whether it was HDR.
static LAST_DLSS: AtomicU64 = AtomicU64::new(0);
static HDR: AtomicBool = AtomicBool::new(false);
/// Passes recorded since the last report; copies of the output made since
/// the start.
static PASSES: AtomicU64 = AtomicU64::new(0);
static MADE: AtomicU64 = AtomicU64::new(0);

fn give_up(sharpener: Sharpener, why: String) {
    if GIVEN_UP.set((sharpener, why.clone())).is_ok() {
        tracing::warn!("sharpening: {} given up for the run; the picture is not sharpened: {why}", sharpener.name());
    }
}

/// `NISConfig` (`NIS_Config.h`), the shader's constants in their order
/// (read by the shader alone, from the bytes).
#[repr(C)]
#[derive(Clone, Copy)]
#[allow(dead_code)]
struct Config {
    detect_ratio: f32,
    detect_thres: f32,
    min_contrast_ratio: f32,
    ratio_norm: f32,
    contrast_boost: f32,
    eps: f32,
    sharp_start_y: f32,
    sharp_scale_y: f32,
    sharp_strength_min: f32,
    sharp_strength_scale: f32,
    sharp_limit_min: f32,
    sharp_limit_scale: f32,
    scale: [f32; 2],
    dst_norm: [f32; 2],
    src_norm: [f32; 2],
    input_viewport: [u32; 4],
    output_viewport: [u32; 4],
    reserved: [f32; 2],
}

/// The constants' 32-bit values.
pub(crate) const CONSTANTS: u32 = (size_of::<Config>() / 4) as u32;
const _: () = assert!(CONSTANTS == 28);
pub(crate) type Words = [u32; CONSTANTS as usize];

impl Config {
    fn words(&self) -> Words {
        // SAFETY: `Config` is `#[repr(C)]` with 28 32-bit fields.
        unsafe { std::mem::transmute::<Config, Words>(*self) }
    }
}

/// `NVSharpenUpdateConfig` (`NIS_Config.h`) for the whole of a `width` x
/// `height` texture, sharpness `sharpness`, linear HDR (`hdr`) or SDR.
fn config(sharpness: f32, width: u32, height: u32, hdr: bool) -> Config {
    let slider = sharpness.clamp(0.0, 1.0) - 0.5;
    // Different scales below and above the middle: 0 sharpens nothing, 1
    // not too much.
    let (max_scale, min_scale, limit_scale) = if slider >= 0.0 { (1.25, 1.25, 1.25) } else { (1.75, 1.0, 1.0) };
    let (detect_thres, min_contrast, max_contrast, start_y, end_y) =
        if hdr { (32.0 / 1024.0, 1.5, 5.0, 0.3, 0.5) } else { (64.0 / 1024.0, 2.0, 10.0, 0.45, 0.9) };
    let (strength_min, strength_max, limit_min, limit_max) = if hdr {
        (
            (0.4 + slider * min_scale * 1.1f32).max(0.0),
            2.2 + slider * max_scale * 1.8,
            (0.10 + slider * limit_scale * 0.28f32).max(0.06),
            0.6 + slider * limit_scale * 0.6,
        )
    } else {
        (
            (0.4 + slider * min_scale * 1.2f32).max(0.0),
            1.6 + slider * max_scale * 1.8,
            (0.14 + slider * limit_scale * 0.32f32).max(0.1),
            0.5 + slider * limit_scale * 0.6,
        )
    };
    let norm = [1.0 / width as f32, 1.0 / height as f32];
    Config {
        detect_ratio: 2.0 * 1127.0 / 1024.0,
        detect_thres,
        min_contrast_ratio: min_contrast,
        ratio_norm: 1.0 / (max_contrast - min_contrast),
        contrast_boost: 1.0,
        eps: 1.0 / 255.0,
        sharp_start_y: start_y,
        sharp_scale_y: 1.0 / (end_y - start_y),
        sharp_strength_min: strength_min,
        sharp_strength_scale: strength_max - strength_min,
        sharp_limit_min: limit_min,
        sharp_limit_scale: limit_max - limit_min,
        scale: [1.0, 1.0],
        dst_norm: norm,
        src_norm: norm,
        input_viewport: [0, 0, width, height],
        output_viewport: [0, 0, width, height],
        reserved: [0.0; 2],
    }
}

/// The shader's source: NIS's options ahead of its main file, its header
/// in the place the main file includes it.
fn source(hdr: bool) -> String {
    let options = format!(
        "#define NIS_SCALER 0\n#define NIS_HDR_MODE {}\n#define NIS_CLAMP_OUTPUT {}\n#define NIS_BLOCK_WIDTH {BLOCK}\n\
         #define NIS_BLOCK_HEIGHT {BLOCK}\n#define NIS_THREAD_GROUP_SIZE {THREADS}\n",
        u8::from(hdr),
        u8::from(!hdr)
    );
    options + &NIS_MAIN.replacen("#include \"NIS_Scaler.h\"", NIS_SCALER, 1)
}

fn shader_source(sharpener: Sharpener, hdr: bool) -> String {
    match sharpener {
        Sharpener::Nis => source(hdr),
        Sharpener::Cas => crate::cas::source(hdr),
    }
}

fn constants_for(sharpener: Sharpener, strength: f32, width: u32, height: u32, hdr: bool) -> (Words, u32) {
    match sharpener {
        Sharpener::Nis => (config(strength, width, height, hdr).words(), BLOCK),
        Sharpener::Cas => (crate::cas::setup(strength, width, height), crate::cas::TILE),
    }
}

/// What the pass records with: the heap of its views, the root signature,
/// a pipeline for each `(sharpener, mode)` (NIS/CAS x SDR/linear HDR), and our texture.
struct SharpenPass {
    views: ID3D12DescriptorHeap,
    cpu: usize,
    gpu: u64,
    step: u32,
    next: AtomicU32,
    root: ID3D12RootSignature,
    pipelines: [OnceLock<Option<ID3D12PipelineState>>; 4],
    copy: Mutex<Option<ID3D12Resource>>,
}

// SAFETY: D3D12 objects are free-threaded.
unsafe impl Send for SharpenPass {}
// SAFETY: as above.
unsafe impl Sync for SharpenPass {}

fn pass(device: &ID3D12Device, sharpener: Sharpener) -> Option<&'static SharpenPass> {
    static PASS: OnceLock<Option<SharpenPass>> = OnceLock::new();
    PASS.get_or_init(|| {
        SharpenPass::new(device)
            .map_err(|e| give_up(sharpener, format!("its heap or root signature ({e})")))
            .ok()
    })
    .as_ref()
}

impl SharpenPass {
    fn new(device: &ID3D12Device) -> windows::core::Result<SharpenPass> {
        let kind = D3D12_DESCRIPTOR_HEAP_TYPE_CBV_SRV_UAV;
        let range = |kind, at| D3D12_DESCRIPTOR_RANGE {
            RangeType: kind,
            NumDescriptors: 1,
            BaseShaderRegister: 0,
            RegisterSpace: 0,
            OffsetInDescriptorsFromTableStart: at,
        };
        // t0, then u0.
        let ranges = [range(D3D12_DESCRIPTOR_RANGE_TYPE_SRV, 0), range(D3D12_DESCRIPTOR_RANGE_TYPE_UAV, 1)];
        let params = [
            crate::host::root_param_constants(0, CONSTANTS),
            D3D12_ROOT_PARAMETER {
                ParameterType: D3D12_ROOT_PARAMETER_TYPE_DESCRIPTOR_TABLE,
                Anonymous: D3D12_ROOT_PARAMETER_0 {
                    DescriptorTable: D3D12_ROOT_DESCRIPTOR_TABLE {
                        NumDescriptorRanges: ranges.len() as u32,
                        pDescriptorRanges: ranges.as_ptr(),
                    },
                },
                ShaderVisibility: D3D12_SHADER_VISIBILITY_ALL,
            },
        ];
        // s0: NIS's `samplerLinearClamp`.
        let sampler = D3D12_STATIC_SAMPLER_DESC {
            Filter: D3D12_FILTER_MIN_MAG_MIP_LINEAR,
            AddressU: D3D12_TEXTURE_ADDRESS_MODE_CLAMP,
            AddressV: D3D12_TEXTURE_ADDRESS_MODE_CLAMP,
            AddressW: D3D12_TEXTURE_ADDRESS_MODE_CLAMP,
            ComparisonFunc: D3D12_COMPARISON_FUNC_NEVER,
            MaxLOD: f32::MAX,
            ShaderRegister: 0,
            RegisterSpace: 0,
            ShaderVisibility: D3D12_SHADER_VISIBILITY_ALL,
            ..Default::default()
        };
        let desc = D3D12_ROOT_SIGNATURE_DESC {
            NumParameters: params.len() as u32,
            pParameters: params.as_ptr(),
            NumStaticSamplers: 1,
            pStaticSamplers: &sampler,
            Flags: D3D12_ROOT_SIGNATURE_FLAG_NONE,
        };
        // SAFETY: the description points at the live parameters, ranges and
        // sampler; the blob's bytes are used before it is dropped; plain
        // heap creation and queries.
        unsafe {
            let mut blob: Option<windows::Win32::Graphics::Direct3D::ID3DBlob> = None;
            D3D12SerializeRootSignature(&desc, D3D_ROOT_SIGNATURE_VERSION_1, &mut blob, None)?;
            let blob = blob.ok_or_else(windows::core::Error::empty)?;
            let bytes = std::slice::from_raw_parts(blob.GetBufferPointer().cast::<u8>(), blob.GetBufferSize());
            let root: ID3D12RootSignature = device.CreateRootSignature(0, bytes)?;
            let views: ID3D12DescriptorHeap = device.CreateDescriptorHeap(&D3D12_DESCRIPTOR_HEAP_DESC {
                Type: kind,
                NumDescriptors: VIEWS,
                Flags: D3D12_DESCRIPTOR_HEAP_FLAG_SHADER_VISIBLE,
                NodeMask: 0,
            })?;
            Ok(SharpenPass {
                cpu: views.GetCPUDescriptorHandleForHeapStart().ptr,
                gpu: views.GetGPUDescriptorHandleForHeapStart().ptr,
                step: device.GetDescriptorHandleIncrementSize(kind),
                views,
                next: AtomicU32::new(0),
                root,
                pipelines: [const { OnceLock::new() }; 4],
                copy: Mutex::new(None),
            })
        }
    }

    /// The pipeline of `sharpener` (NIS or CAS) and linear HDR (`hdr`) or SDR.
    fn pipeline(&self, device: &ID3D12Device, sharpener: Sharpener, hdr: bool) -> Option<&ID3D12PipelineState> {
        self.pipelines[sharpener.index() * 2 + usize::from(hdr)]
            .get_or_init(|| {
                let made = self.make(device, sharpener, hdr);
                made.map_err(|e| give_up(sharpener, format!("its pipeline, HDR {hdr} ({e})"))).ok()
            })
            .as_ref()
    }

    fn make(&self, device: &ID3D12Device, sharpener: Sharpener, hdr: bool) -> windows::core::Result<ID3D12PipelineState> {
        use windows::core::s;
        let code = crate::host::compile(&shader_source(sharpener, hdr), s!("main"), s!("cs_5_1"))?;
        // SAFETY: the description points at the live code and root
        // signature through the call.
        unsafe {
            device.CreateComputePipelineState(&D3D12_COMPUTE_PIPELINE_STATE_DESC {
                pRootSignature: std::mem::transmute_copy(&self.root),
                CS: D3D12_SHADER_BYTECODE { pShaderBytecode: code.as_ptr().cast(), BytecodeLength: code.len() },
                ..Default::default()
            })
        }
    }

    /// Our texture for an output of `desc`: the one there is if it has the
    /// output's size and format, else a new one in the common layout.
    fn copy(
        &self,
        device: &ID3D12Device,
        desc: &D3D12_RESOURCE_DESC,
        sharpener: Sharpener,
        hdr: bool,
    ) -> Option<ID3D12Resource> {
        let mut copy = self.copy.lock().unwrap_or_else(|e| e.into_inner());
        if let Some(c) = copy.as_ref() {
            // SAFETY: a live resource.
            let d = unsafe { c.GetDesc() };
            if (d.Width, d.Height, d.Format) == (desc.Width, desc.Height, desc.Format) {
                return Some(c.clone());
            }
        }
        if desc.Dimension != D3D12_RESOURCE_DIMENSION_TEXTURE2D || desc.DepthOrArraySize != 1 || desc.SampleDesc.Count != 1 {
            give_up(sharpener, format!("the output is no plain 2D texture ({desc:?})"));
            return None;
        }
        if !usable(device, desc.Format) {
            give_up(sharpener, format!("the output's format {} cannot be sampled and stored by shaders on this host", desc.Format.0));
            return None;
        }
        let made_desc = D3D12_RESOURCE_DESC {
            MipLevels: 1,
            Alignment: 0,
            Layout: D3D12_TEXTURE_LAYOUT_UNKNOWN,
            Flags: D3D12_RESOURCE_FLAG_NONE,
            ..*desc
        };
        let heap = D3D12_HEAP_PROPERTIES { Type: D3D12_HEAP_TYPE_DEFAULT, ..Default::default() };
        let mut made: Option<ID3D12Resource> = None;
        // SAFETY: plain creation of a texture; the common state is the
        // common layout.
        let result = unsafe {
            device.CreateCommittedResource(
                &heap,
                D3D12_HEAP_FLAG_NONE,
                &made_desc,
                D3D12_RESOURCE_STATE_COMMON,
                None,
                &mut made,
            )
        };
        let made = match (result, made) {
            (Ok(()), Some(t)) => t,
            (result, _) => {
                give_up(sharpener, format!("a copy of the output ({}x{}, format {}: {result:?})", desc.Width, desc.Height, desc.Format.0));
                return None;
            }
        };
        crate::hostmem::committed(crate::hostmem::Pool::Sharpen, &heap, &made);
        crate::residency::set_resource(device, &made, crate::residency::Priority::Critical);
        MADE.fetch_add(1, Relaxed);
        tracing::info!(
            sharpener = sharpener.word(),
            size = format_args!("{}x{}", desc.Width, desc.Height),
            format = desc.Format.0,
            mode = if hdr { "linear HDR" } else { "SDR" },
            strength = strength(),
            "sharpening: {} on upscaled picture; a copy of the output made for its size and format",
            sharpener.name()
        );
        *copy = Some(made.clone());
        Some(made)
    }
}

/// Whether shaders on the host can sample `format` and store to it through
/// a typed unordered access view.
fn usable(device: &ID3D12Device, format: DXGI_FORMAT) -> bool {
    let mut support = D3D12_FEATURE_DATA_FORMAT_SUPPORT { Format: format, ..Default::default() };
    // SAFETY: a plain query into a struct of its size.
    let asked = unsafe {
        device.CheckFeatureSupport(D3D12_FEATURE_FORMAT_SUPPORT, (&raw mut support).cast(), size_of_val(&support) as u32)
    };
    asked.is_ok()
        && support.Support1.0 & D3D12_FORMAT_SUPPORT1_SHADER_SAMPLE.0 != 0
        && support.Support1.0 & D3D12_FORMAT_SUPPORT1_TYPED_UNORDERED_ACCESS_VIEW.0 != 0
        && support.Support2.0 & D3D12_FORMAT_SUPPORT2_UAV_TYPED_STORE.0 != 0
}

/// An upscaler evaluation was recorded into `list`, writing `output` in
/// linear HDR (`hdr`) or SDR: where a strength is asked and `pass_for` picks
/// NIS or FidelityFX CAS, the pass is recorded behind it.
pub(crate) fn record(list: &HostList, state: &mut crate::draw::State, output: *mut c_void, hdr: bool, by: u32) {
    LAST_DLSS.store(crate::frame::current().max(1), Relaxed);
    HDR.store(hdr, Relaxed);
    let strength = strength();
    let Some(sharpener) = pass_for(by, strength, wanted()) else {
        return;
    };
    if GIVEN_UP.get().is_some() {
        return;
    }
    // SAFETY: the host texture of the title's output, alive while the
    // title's resource is, through this call.
    let Some(output) = (unsafe { ID3D12Resource::from_raw_borrowed(&output) }) else { return };
    let Some(host) = crate::host::host() else { return };
    let Some(pass) = pass(&host.device, sharpener) else { return };
    let Some(pipeline) = pass.pipeline(&host.device, sharpener, hdr) else { return };
    // SAFETY: a live resource.
    let desc = unsafe { output.GetDesc() };
    let Some(copy) = pass.copy(&host.device, &desc, sharpener, hdr) else { return };
    let (width, height) = (desc.Width as u32, desc.Height);
    let (constants, tile) = constants_for(sharpener, strength, width, height, hdr);
    let slot = pass.next.fetch_add(1, Relaxed) % (VIEWS / 2) * 2;
    let cpu = |at: u32| D3D12_CPU_DESCRIPTOR_HANDLE { ptr: pass.cpu + ((slot + at) * pass.step) as usize };
    let read = D3D12_SHADER_RESOURCE_VIEW_DESC {
        Format: desc.Format,
        ViewDimension: D3D12_SRV_DIMENSION_TEXTURE2D,
        Shader4ComponentMapping: D3D12_DEFAULT_SHADER_4_COMPONENT_MAPPING,
        Anonymous: D3D12_SHADER_RESOURCE_VIEW_DESC_0 {
            Texture2D: D3D12_TEX2D_SRV { MostDetailedMip: 0, MipLevels: 1, ..Default::default() },
        },
    };
    let write = D3D12_UNORDERED_ACCESS_VIEW_DESC {
        Format: desc.Format,
        ViewDimension: D3D12_UAV_DIMENSION_TEXTURE2D,
        Anonymous: D3D12_UNORDERED_ACCESS_VIEW_DESC_0 { Texture2D: D3D12_TEX2D_UAV { MipSlice: 0, PlaneSlice: 0 } },
    };
    let location = |texture: &ID3D12Resource| D3D12_TEXTURE_COPY_LOCATION {
        // SAFETY: a borrowed pointer the location never releases.
        pResource: unsafe { std::mem::transmute_copy(texture) },
        Type: D3D12_TEXTURE_COPY_TYPE_SUBRESOURCE_INDEX,
        Anonymous: D3D12_TEXTURE_COPY_LOCATION_0 { SubresourceIndex: 0 },
    };
    let out_raw = output.as_raw();
    let copy_raw = copy.as_raw();
    let output_there = texture_barrier(
        [SYNC_COMPUTE_SHADING, SYNC_COPY],
        [ACCESS_UNORDERED_ACCESS, ACCESS_COPY_SOURCE],
        [LAYOUT_UNORDERED_ACCESS, LAYOUT_COPY_SOURCE],
        out_raw,
        FIRST,
    );
    let output_back = texture_barrier(
        [SYNC_COPY, SYNC_COMPUTE_SHADING],
        [ACCESS_COPY_SOURCE, ACCESS_UNORDERED_ACCESS],
        [LAYOUT_COPY_SOURCE, LAYOUT_UNORDERED_ACCESS],
        out_raw,
        FIRST,
    );
    let copy_there = texture_barrier(
        [SYNC_COMPUTE_SHADING, SYNC_COPY],
        [ACCESS_COMMON, ACCESS_COPY_DEST],
        [LAYOUT_COMMON, LAYOUT_COPY_DEST],
        copy_raw,
        FIRST,
    );
    let copy_back = texture_barrier(
        [SYNC_COPY, SYNC_COMPUTE_SHADING],
        [ACCESS_COPY_DEST, ACCESS_COMMON],
        [LAYOUT_COPY_DEST, LAYOUT_COMMON],
        copy_raw,
        FIRST,
    );
    crate::cardzones::own(
        list,
        match sharpener {
            Sharpener::Nis => "layer: NIS sharpening of upscaled picture",
            Sharpener::Cas => "layer: CAS sharpening of upscaled picture",
        },
    );
    #[cfg(feature = "diagnostics")]
    list.note_op(|| format!("{} sharpening (ours): output copied, sharpened back into it", sharpener.name()));
    let l = &list.list;
    // SAFETY: an open list; slots of our heap; the output, live, and our
    // texture, which the list keeps; our heap, root signature and pipeline,
    // live as long as the process; constants of the root signature's count.
    unsafe {
        host.device.CreateShaderResourceView(&copy, Some(&read), cpu(0));
        crate::shows::wrote(cpu(0), Some(&copy), "as the sharpener's view of its copy of the upscaled picture");
        host.device.CreateUnorderedAccessView(output, None::<&ID3D12Resource>, Some(&write), cpu(1));
        crate::shows::wrote(cpu(1), Some(output), "as the sharpener's view of the upscaled picture");
        record_textures7(&list.list7, &[output_there, copy_there]);
        l.CopyTextureRegion(&location(&copy), 0, 0, 0, &location(output), None);
        record_textures7(&list.list7, &[output_back, copy_back]);
        l.SetDescriptorHeaps(&[Some(pass.views.clone())]);
        l.SetComputeRootSignature(&pass.root);
        l.SetPipelineState(pipeline);
        l.SetComputeRoot32BitConstants(0, CONSTANTS, constants.as_ptr().cast(), 0);
        l.SetComputeRootDescriptorTable(1, D3D12_GPU_DESCRIPTOR_HANDLE { ptr: pass.gpu + u64::from(slot * pass.step) });
        l.Dispatch(width.div_ceil(tile), height.div_ceil(tile), 1);
    }
    list.keep(&copy);
    state.after_foreign(list);
    PASSES.fetch_add(1, Relaxed);
}

/// For the settings menu: which sharpener runs, or why none.
pub fn status() -> String {
    if active_mode() == SharpenMode::Off {
        return "Sharpening disabled (Off).".to_owned();
    }
    let strength = strength();
    if strength <= 0.0 {
        return larp_core::i18n::text("status.sharpen_off").to_owned();
    }
    if let Some((sharpener, why)) = GIVEN_UP.get() {
        return format!("{} failed: {why}.", sharpener.name());
    }
    let upscaler = crate::dlss::upscaler();
    match (upscaler, pass_for(upscaler, strength, wanted())) {
        (crate::dlss::DLSS, Some(s)) if LAST_DLSS.load(Relaxed) != 0 => {
            let mode = if HDR.load(Relaxed) {
                larp_core::i18n::text("status.sharpen_mode_hdr")
            } else {
                "SDR"
            };
            format!("{} on DLSS's picture ({mode}).", s.name())
        }
        (crate::dlss::DLSS, Some(s)) => format!("{} on DLSS's picture.", s.name()),
        (crate::dlss::FSR, Some(s)) => format!("{} on FSR's picture.", s.name()),
        (crate::dlss::FSR, None) => larp_core::i18n::text("status.sharpen_fsr").to_owned(),
        (crate::dlss::XESS, Some(s)) => format!("{} on XeSS's picture.", s.name()),
        _ => larp_core::i18n::text("status.sharpen_title_unsupported").to_owned(),
    }
}

/// The report's line (diagnostics builds), once an evaluation has run.
#[cfg(feature = "diagnostics")]
pub(crate) fn report(frames: f64) {
    if LAST_DLSS.load(Relaxed) == 0 {
        return;
    }
    tracing::debug!(
        "  sharpening ({}) per frame: {:.2} passes; strength {:.2}; since the start {} copies of the output made{}",
        wanted().name(),
        PASSES.swap(0, Relaxed) as f64 / frames,
        strength(),
        MADE.load(Relaxed),
        GIVEN_UP.get().map_or(String::new(), |(_, why)| format!("; given up: {why}")),
    );
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn env_gating_and_pass_selection_for_cas_and_nis() {
        assert_eq!(forced_of(Some("cas"), None), Some(Sharpener::Cas));
        assert_eq!(forced_of(Some("nis"), None), Some(Sharpener::Nis));
        assert_eq!(forced_of(Some("0"), None), Some(Sharpener::Nis));
        assert_eq!(forced_of(None, Some("1")), Some(Sharpener::Cas));
        assert_eq!(forced_of(Some("cas"), Some("0")), Some(Sharpener::Nis));

        assert_eq!(strength_override_of(Some("0.65")), Some(0.65));
        assert_eq!(strength_override_of(Some("2.0")), Some(1.0));
        assert_eq!(strength_override_of(Some("bad")), None);

        // FSR uses RCAS when NIS is selected, and standalone CAS when CAS is selected.
        assert_eq!(pass_for(crate::dlss::FSR, 0.5, Sharpener::Nis), None);
        assert_eq!(pass_for(crate::dlss::FSR, 0.5, Sharpener::Cas), Some(Sharpener::Cas));
        // XeSS and DLSS support both NIS and CAS.
        assert_eq!(pass_for(crate::dlss::XESS, 0.5, Sharpener::Cas), Some(Sharpener::Cas));
        assert_eq!(pass_for(crate::dlss::XESS, 0.5, Sharpener::Nis), Some(Sharpener::Nis));
        assert_eq!(pass_for(crate::dlss::DLSS, 0.5, Sharpener::Cas), Some(Sharpener::Cas));
        assert_eq!(pass_for(crate::dlss::OWN, 0.5, Sharpener::Cas), Some(Sharpener::Cas));
        assert_eq!(pass_for(crate::dlss::DLSS, 0.0, Sharpener::Cas), None);

        assert_eq!(forced_mode_of(Some("off"), None), Some(SharpenMode::Off));
        assert_eq!(forced_mode_of(Some("auto"), None), None);
        assert_eq!(forced_mode_of(Some("CAS"), None), Some(SharpenMode::Cas));
        assert_eq!(forced_mode_of(Some("NIS"), None), Some(SharpenMode::Nis));

        set_mode(SharpenMode::Off);
        assert_eq!(strength(), 0.0);
        assert!(!fsr_uses_rcas());

        set_mode(SharpenMode::Cas);
        set_cas_sharpness(0.75);
        assert_eq!(wanted(), Sharpener::Cas);
        assert!(!fsr_uses_rcas());
        assert!((strength() - 0.75).abs() < 1e-6);

        set_cas_sharpness(0.5);
        set_mode(SharpenMode::Auto);
        assert!(fsr_uses_rcas());
    }
}
