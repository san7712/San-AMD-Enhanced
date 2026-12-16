//! Samplers as the host describes them, from the console's sampler
//! description (`CreateSamplerX`), which names the hardware's sampler
//! fields. (Immediate samplers in shader code come decoded with the
//! translation.)

use std::sync::OnceLock;
use std::sync::atomic::{AtomicU8, Ordering};

use windows::Win32::Graphics::Direct3D12::*;

pub const SWITCH: &str = "LARP_ANISOTROPY";
pub const WORDS: [&str; 5] = ["auto", "2", "4", "8", "16"];

#[derive(Clone, Copy, Debug, Default, PartialEq, Eq)]
pub enum Level {
    #[default]
    Auto,
    X2,
    X4,
    X8,
    X16,
}

impl Level {
    pub const ALL: [Level; 5] = [Level::Auto, Level::X2, Level::X4, Level::X8, Level::X16];

    pub fn index(self) -> usize {
        self as usize
    }

    pub fn word(self) -> &'static str {
        WORDS[self.index()]
    }

    pub fn of_word(word: &str) -> Option<Level> {
        Level::ALL
            .into_iter()
            .find(|l| l.word().eq_ignore_ascii_case(word.trim()))
    }

    pub fn taps(self) -> u32 {
        match self {
            Level::Auto => 0,
            Level::X2 => 2,
            Level::X4 => 4,
            Level::X8 => 8,
            Level::X16 => 16,
        }
    }

    fn of_index(i: u8) -> Level {
        Level::ALL.get(usize::from(i)).copied().unwrap_or_default()
    }
}

fn forced_of(value: Option<&str>) -> Option<Level> {
    let value = value?.trim();
    if value == "0" {
        return Some(Level::Auto);
    }
    Level::of_word(value)
}

pub fn forced() -> Option<Level> {
    static FORCED: OnceLock<Option<Level>> = OnceLock::new();
    *FORCED.get_or_init(|| {
        let value = std::env::var(SWITCH).ok().filter(|v| !v.trim().is_empty());
        let forced = forced_of(value.as_deref());
        match (&value, forced) {
            (Some(v), None) => {
                tracing::warn!("anisotropic filtering: {SWITCH}={v} is none of auto, 2, 4, 8, 16 or 0; the default choice is used");
            }
            (_, Some(level)) => {
                tracing::info!(level = level.word(), "anisotropic filtering: fixed by {SWITCH}");
            }
            _ => {}
        }
        forced
    })
}

static SETTING: AtomicU8 = AtomicU8::new(0);
static IN_FORCE: AtomicU8 = AtomicU8::new(0);

#[allow(dead_code)]
pub fn set(level: Level) {
    let before = Level::of_index(SETTING.swap(level.index() as u8, Ordering::SeqCst));
    if before != level {
        match forced() {
            Some(fixed) => tracing::info!(
                asked = level.word(),
                kept = fixed.word(),
                "anisotropic filtering: {SWITCH} fixes the level; the setting waits"
            ),
            None => tracing::info!(
                level = level.word(),
                "anisotropic filtering: updated, remaking samplers"
            ),
        }
    }
    if crate::host::host().is_some() {
        presented();
    }
}

pub fn status() -> String {
    let label = match in_force() {
        Level::Auto => "auto (title default)",
        Level::X2 => "2x",
        Level::X4 => "4x",
        Level::X8 => "8x",
        Level::X16 => "16x",
    };
    format!("Anisotropic filtering: {label}.")
}

pub fn setting() -> Level {
    Level::of_index(SETTING.load(Ordering::Relaxed))
}

pub fn wanted() -> Level {
    forced().unwrap_or_else(setting)
}

pub fn in_force() -> Level {
    Level::of_index(IN_FORCE.load(Ordering::SeqCst))
}

pub(crate) fn presented() {
    let wanted = wanted();
    if wanted == in_force() {
        return;
    }
    let before = Level::of_index(IN_FORCE.swap(wanted.index() as u8, Ordering::SeqCst));
    let remade = crate::descriptor::remake_samplers();
    tracing::info!(
        from = before.word(),
        to = wanted.word(),
        remade,
        "anisotropic filtering: in force from this frame, the title's sampler slots made again"
    );
}

pub(crate) fn host_sampler(desc: D3D12_SAMPLER_DESC) -> D3D12_SAMPLER_DESC {
    force(desc, in_force())
}

pub fn force(desc: D3D12_SAMPLER_DESC, level: Level) -> D3D12_SAMPLER_DESC {
    let taps = level.taps();
    let levels = desc.MaxLOD > desc.MinLOD;
    if taps == 0 || !levels {
        return desc;
    }
    let mut out = desc;
    if desc.Filter == D3D12_FILTER_ANISOTROPIC {
        out.MaxAnisotropy = desc.MaxAnisotropy.clamp(1, 16).max(taps);
    } else if desc.Filter == D3D12_FILTER_MIN_MAG_MIP_LINEAR {
        out.Filter = D3D12_FILTER_ANISOTROPIC;
        out.MaxAnisotropy = taps;
    }
    out
}

#[cfg(test)]
mod tests {
    use super::*;

    fn linear_sampler(bias: f32) -> D3D12_SAMPLER_DESC {
        D3D12_SAMPLER_DESC {
            Filter: D3D12_FILTER_MIN_MAG_MIP_LINEAR,
            MipLODBias: bias,
            MaxAnisotropy: 1,
            MinLOD: 0.0,
            MaxLOD: 12.0,
            ..Default::default()
        }
    }

    #[test]
    fn anisotropy_upgrades_linear_and_preserves_mip_bias() {
        assert_eq!(forced_of(Some("16")), Some(Level::X16));
        assert_eq!(forced_of(Some("8")), Some(Level::X8));
        assert_eq!(forced_of(Some("4")), Some(Level::X4));
        assert_eq!(forced_of(Some("2")), Some(Level::X2));
        assert_eq!(forced_of(Some("auto")), Some(Level::Auto));
        assert_eq!(forced_of(Some("0")), Some(Level::Auto));
        assert_eq!(forced_of(Some("bogus")), None);

        let biased = linear_sampler(-0.585);
        let out = force(biased, Level::X16);
        assert_eq!(out.Filter, D3D12_FILTER_ANISOTROPIC);
        assert_eq!(out.MaxAnisotropy, 16);
        assert_eq!(out.MipLODBias, -0.585);

        let aniso4 = D3D12_SAMPLER_DESC {
            Filter: D3D12_FILTER_ANISOTROPIC,
            MaxAnisotropy: 4,
            MipLODBias: -0.75,
            MinLOD: 0.0,
            MaxLOD: 8.0,
            ..Default::default()
        };
        let upgraded = force(aniso4, Level::X8);
        assert_eq!(upgraded.MaxAnisotropy, 8);
        assert_eq!(upgraded.MipLODBias, -0.75);
        assert_eq!(force(aniso4, Level::X2).MaxAnisotropy, 4);

        let point = D3D12_SAMPLER_DESC {
            Filter: D3D12_FILTER_MIN_MAG_MIP_POINT,
            MinLOD: 0.0,
            MaxLOD: 8.0,
            ..Default::default()
        };
        assert_eq!(force(point, Level::X16).Filter, D3D12_FILTER_MIN_MAG_MIP_POINT);
    }
}

/// The fields both forms share.
#[derive(Debug, Clone, Copy, PartialEq)]
struct Fields {
    /// Point 0, bilinear 1, anisotropic point 2, anisotropic bilinear 3.
    mag: u32,
    min: u32,
    /// None 0, point 1, linear 2.
    mip: u32,
    /// Plain 0, minimum 1, maximum 2.
    mode: u32,
    /// Host address modes.
    address: [u32; 3],
    anisotropy: u32,
    /// Host comparison function.
    compare: u32,
    min_lod: f32,
    max_lod: f32,
    bias: f32,
    border: [f32; 4],
}

impl Fields {
    fn host(&self) -> D3D12_SAMPLER_DESC {
        let linear = |f: u32| u32::from(f == 1 || f == 3);
        let aniso = self.mag >= 2 || self.min >= 2;
        // The console compares when the instruction says so, with the
        // sampler's function; the host needs a comparison sampler for that.
        // A sampler given a real test (less ... greater-or-equal) is one;
        // never, always and none are plain samplers.
        const LESS: u32 = 2;
        const GREATER_EQUAL: u32 = 7;
        let compares = (LESS..=GREATER_EQUAL).contains(&self.compare);
        let reduction = match self.mode {
            1 => 2,
            2 => 3,
            _ => u32::from(compares),
        };
        let filter = if aniso {
            0x55
        } else {
            linear(self.min) << 4 | linear(self.mag) << 2 | u32::from(self.mip == 2)
        };
        D3D12_SAMPLER_DESC {
            Filter: D3D12_FILTER((reduction << 7 | filter) as i32),
            AddressU: D3D12_TEXTURE_ADDRESS_MODE(self.address[0] as i32),
            AddressV: D3D12_TEXTURE_ADDRESS_MODE(self.address[1] as i32),
            AddressW: D3D12_TEXTURE_ADDRESS_MODE(self.address[2] as i32),
            MipLODBias: self.bias,
            MaxAnisotropy: if aniso {
                self.anisotropy.clamp(1, 16)
            } else {
                1
            },
            ComparisonFunc: D3D12_COMPARISON_FUNC(self.compare.max(1) as i32),
            BorderColor: self.border,
            MinLOD: self.min_lod,
            // Without a mip filter the console samples mip 0 only.
            MaxLOD: if self.mip == 0 {
                self.min_lod
            } else {
                self.max_lod
            },
        }
    }
}

/// The console's sampler description (27 words): flags, magnification,
/// minification, mip and depth filters, filter mode, three address modes,
/// minimum and maximum LOD, LOD bias, secondary bias, anisotropy, its bias
/// and threshold, comparison, border color, then tuning words.
pub(crate) fn console(words: &[u32; 27]) -> D3D12_SAMPLER_DESC {
    let f = |i: usize| f32::from_bits(words[i]);
    Fields {
        mag: words[1],
        min: words[2],
        mip: words[3],
        mode: words[5],
        address: [words[6], words[7], words[8]],
        min_lod: f(9),
        max_lod: f(10),
        bias: f(11),
        anisotropy: words[13],
        compare: words[16],
        border: [f(17), f(18), f(19), f(20)],
    }
    .host()
}
