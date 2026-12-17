//! Gate `D3D12_HEAP_TYPE_GPU_UPLOAD` on 12+ GiB dedicated VRAM and active Resizable BAR
//! in Auto mode (`LARP_GPU_UPLOAD_HEAPS=auto|on|off`), preventing 8 GiB or ReBAR-off
//! VRAM starvation.

use std::sync::OnceLock;

use windows::Win32::Graphics::Direct3D12::{
    D3D12_CPU_PAGE_PROPERTY_NOT_AVAILABLE, D3D12_FEATURE_D3D12_OPTIONS16,
    D3D12_FEATURE_DATA_D3D12_OPTIONS16, D3D12_HEAP_TYPE_GPU_UPLOAD, D3D12_MEMORY_POOL_L1,
    ID3D12Device,
};
use windows::Win32::Graphics::Dxgi::{
    CreateDXGIFactory2, DXGI_CREATE_FACTORY_FLAGS, IDXGIAdapter1, IDXGIFactory4,
};

pub(crate) const AUTO_DEDICATED: u64 = 12 << 30;

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub(crate) enum Setting {
    Off,
    On,
    Auto,
}

impl Setting {
    pub(crate) fn of(value: Option<&str>) -> Self {
        let Some(raw) = value.map(str::trim).filter(|v| !v.is_empty()) else {
            return Self::Auto;
        };
        if raw == "1"
            || raw.eq_ignore_ascii_case("on")
            || raw.eq_ignore_ascii_case("true")
            || raw.eq_ignore_ascii_case("yes")
        {
            Self::On
        } else if raw == "0"
            || raw.eq_ignore_ascii_case("off")
            || raw.eq_ignore_ascii_case("false")
            || raw.eq_ignore_ascii_case("no")
        {
            Self::Off
        } else {
            Self::Auto
        }
    }
}

#[derive(Clone, Copy, Debug, Default, PartialEq, Eq)]
pub(crate) struct Card {
    pub(crate) typed: bool,
    pub(crate) rebar: bool,
    pub(crate) dedicated: u64,
}

pub(crate) fn decide(setting: Setting, card: Card) -> bool {
    match setting {
        Setting::Off => false,
        Setting::On => card.typed,
        Setting::Auto => card.typed && card.rebar && card.dedicated >= AUTO_DEDICATED,
    }
}

fn card(device: &ID3D12Device) -> Card {
    let mut options = D3D12_FEATURE_DATA_D3D12_OPTIONS16::default();
    // SAFETY: plain device capability query with exact struct size.
    let typed = unsafe {
        device.CheckFeatureSupport(
            D3D12_FEATURE_D3D12_OPTIONS16,
            (&raw mut options).cast(),
            size_of_val(&options) as u32,
        )
    }
    .is_ok()
        && options.GPUUploadHeapSupported.as_bool();
    let rebar = typed && {
        // SAFETY: plain query on a live device for GPU_UPLOAD custom heap properties.
        let heap = unsafe { device.GetCustomHeapProperties(0, D3D12_HEAP_TYPE_GPU_UPLOAD) };
        heap.MemoryPoolPreference == D3D12_MEMORY_POOL_L1
            && heap.CPUPageProperty != D3D12_CPU_PAGE_PROPERTY_NOT_AVAILABLE
    };
    // SAFETY: plain DXGI adapter descriptor query by LUID.
    let dedicated = unsafe {
        CreateDXGIFactory2::<IDXGIFactory4>(DXGI_CREATE_FACTORY_FLAGS(0))
            .and_then(|f| f.EnumAdapterByLuid::<IDXGIAdapter1>(device.GetAdapterLuid()))
            .and_then(|adapter| adapter.GetDesc1())
    }
    .map_or(0, |desc| desc.DedicatedVideoMemory as u64);
    Card {
        typed,
        rebar,
        dedicated,
    }
}

static CHOSEN: OnceLock<bool> = OnceLock::new();

pub(crate) fn active() -> Option<bool> {
    CHOSEN.get().copied()
}

pub(crate) fn on(device: &ID3D12Device) -> bool {
    *CHOSEN.get_or_init(|| {
        let value = std::env::var("LARP_GPU_UPLOAD_HEAPS").ok();
        let setting = Setting::of(value.as_deref());
        if setting == Setting::Off {
            tracing::info!(
                "upload memory: in the PC's memory (LARP_GPU_UPLOAD_HEAPS={:?})",
                value.as_deref().unwrap_or("off")
            );
            return false;
        }
        let card = card(device);
        let on = decide(setting, card);
        tracing::info!(
            heap_type = card.typed,
            resizable_bar = card.rebar,
            dedicated_mb = card.dedicated >> 20,
            "upload memory: {} (LARP_GPU_UPLOAD_HEAPS={setting:?}; auto requires GPUUploadHeapSupported, \
             Resizable BAR, and >= {} MB dedicated VRAM)",
            if on { "in the card's memory (GPU_UPLOAD)" } else { "in the PC's memory" },
            AUTO_DEDICATED >> 20
        );
        on
    })
}

#[cfg(test)]
mod tests {
    use super::{AUTO_DEDICATED, Card, Setting, decide};

    #[test]
    fn env_parsing_supports_auto_on_off() {
        assert_eq!(Setting::of(None), Setting::Auto);
        assert_eq!(Setting::of(Some("")), Setting::Auto);
        assert_eq!(Setting::of(Some("auto")), Setting::Auto);
        assert_eq!(Setting::of(Some("AUTO")), Setting::Auto);
        assert_eq!(Setting::of(Some("on")), Setting::On);
        assert_eq!(Setting::of(Some("1")), Setting::On);
        assert_eq!(Setting::of(Some("true")), Setting::On);
        assert_eq!(Setting::of(Some("off")), Setting::Off);
        assert_eq!(Setting::of(Some("0")), Setting::Off);
        assert_eq!(Setting::of(Some("false")), Setting::Off);
    }

    #[test]
    fn auto_gate_requires_typed_rebar_and_12gib() {
        let gib = |n: u64| n << 30;
        let full_16g = Card { typed: true, rebar: true, dedicated: gib(16) };
        let exact_12g = Card { typed: true, rebar: true, dedicated: AUTO_DEDICATED };
        let small_8g = Card { typed: true, rebar: true, dedicated: gib(8) };
        let no_rebar = Card { typed: true, rebar: false, dedicated: gib(16) };
        let no_type = Card { typed: false, rebar: true, dedicated: gib(16) };

        assert!(decide(Setting::Auto, full_16g));
        assert!(decide(Setting::Auto, exact_12g));
        assert!(!decide(Setting::Auto, small_8g));
        assert!(!decide(Setting::Auto, no_rebar));
        assert!(!decide(Setting::Auto, no_type));

        assert!(!decide(Setting::Off, full_16g));
        assert!(decide(Setting::On, small_8g));
        assert!(decide(Setting::On, no_rebar));
        assert!(!decide(Setting::On, no_type));
    }
}
