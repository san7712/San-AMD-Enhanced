//! The generation of an AMD card, by its PCI device id rather than by what its driver offers.
//!
//! The RX 6000 workarounds (`LARP_HEAP_FIRST_LANE`, `LARP_HEAP_NONUNIFORM`) used to follow a
//! driver property alone: an AMD card whose driver offers no byte offset views
//! (`D3D12_OPTIONS22`) was taken for an RX 6000 card. An RX 9070 XT with the March 2026 driver
//! (Adrenalin 26.3.1, 32.0.23033.1002) offers none either, so it got the RX 6000 workarounds
//! (larp-amd #80). The card's device id says the generation whatever the driver: the id ranges
//! below are AMD's discrete Navi chips. An id outside them (an integrated GPU, a card this table
//! does not know) keeps the driver rule.

/// An AMD card generation the device id names.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub(crate) enum AmdGen {
    /// RX 5000 (Navi 10, 12, 14).
    Rdna1,
    /// RX 6000 (Navi 21, 22, 23, 24).
    Rdna2,
    /// RX 7000 (Navi 31, 32, 33).
    Rdna3,
    /// RX 9000 (Navi 48, 44).
    Rdna4,
}

impl AmdGen {
    /// The name for the log.
    pub(crate) fn name(self) -> &'static str {
        match self {
            AmdGen::Rdna1 => "RDNA 1 (RX 5000)",
            AmdGen::Rdna2 => "RDNA 2 (RX 6000)",
            AmdGen::Rdna3 => "RDNA 3 (RX 7000)",
            AmdGen::Rdna4 => "RDNA 4 (RX 9000)",
        }
    }
}

/// The generation of the discrete AMD card with PCI device id `device_id`, if the table knows it.
pub(crate) fn generation(device_id: u32) -> Option<AmdGen> {
    match device_id {
        // Navi 10 (0x731f: RX 5700 XT), Navi 14 (0x7340s: RX 5500), Navi 12 (0x7360).
        0x7310..=0x737f => Some(AmdGen::Rdna1),
        // Navi 21 (0x73bf: RX 6800, 6800 XT, 6900 XT; 0x73a5: RX 6950 XT), Navi 22 (0x73df:
        // RX 6700 XT, 6750 XT), Navi 23 (0x73ff, 0x73ef: RX 6600, 6600 XT, 6650 XT), Navi 24
        // (0x743f: RX 6400, 6500 XT).
        0x73a0..=0x73ff | 0x7420..=0x743f => Some(AmdGen::Rdna2),
        // Navi 31 (0x744c: RX 7900 XTX, XT, GRE), Navi 32 (0x747e: RX 7700 XT, 7800 XT),
        // Navi 33 (0x7480: RX 7600, 7600 XT).
        0x7440..=0x749f => Some(AmdGen::Rdna3),
        // Navi 48 (0x7550: RX 9070, 9070 XT), Navi 44 (0x7590: RX 9060 XT).
        0x7500..=0x75ff => Some(AmdGen::Rdna4),
        _ => None,
    }
}

/// Whether the RX 6000 workarounds go on: by the generation where the table knows the card, else
/// (an unknown id, RDNA 1) by the driver rule, no byte offset views.
pub(crate) fn rdna2_workarounds(generation: Option<AmdGen>, byte_offset_views: bool) -> bool {
    match generation {
        Some(AmdGen::Rdna2) => true,
        Some(AmdGen::Rdna3 | AmdGen::Rdna4) => false,
        Some(AmdGen::Rdna1) | None => !byte_offset_views,
    }
}

/// Whether the driver is older than those larp-amd is tested with: an RX 7000 or RX 9000 card
/// whose driver offers no byte offset views (every driver of 2026-11 offers them on these cards;
/// the 26.3.1 of #80 does not).
pub(crate) fn driver_too_old(generation: Option<AmdGen>, byte_offset_views: bool) -> bool {
    matches!(generation, Some(AmdGen::Rdna3 | AmdGen::Rdna4)) && !byte_offset_views
}

/// Host GPU vendor, generation, and RDNA 2 workaround flag captured once the D3D12 host device is created.
static HOST_GEN: std::sync::OnceLock<(bool, Option<AmdGen>, bool)> = std::sync::OnceLock::new();

pub(crate) fn set_host_generation(is_amd: bool, generation: Option<AmdGen>, rdna2: bool) {
    let _ = HOST_GEN.set((is_amd, generation, rdna2));
}

pub(crate) fn non_rdna4_amd(is_amd: bool, generation: Option<AmdGen>) -> bool {
    is_amd && !matches!(generation, Some(AmdGen::Rdna4))
}

/// True when the host GPU uses RDNA 2 workarounds (RX 6000 series or fallback AMD path without byte-offset views).
pub(crate) fn is_rdna2() -> bool {
    HOST_GEN.get().is_some_and(|&(_, _, rdna2)| rdna2)
}

/// True when the host GPU is an AMD adapter that is not RDNA 4 (RX 9000 series),
/// i.e. RDNA 1/2/3 or integrated/unknown AMD GPUs that must avoid RDNA 4 / FSR 4 paths.
pub(crate) fn is_non_rdna4_amd() -> bool {
    HOST_GEN.get().is_some_and(|&(is_amd, generation, _)| non_rdna4_amd(is_amd, generation))
}

/// True when the host GPU is an AMD adapter (`VendorId == 0x1002`).
pub(crate) fn is_amd() -> bool {
    HOST_GEN.get().is_some_and(|&(is_amd, _, _)| is_amd)
}

/// True when the host GPU is an AMD RDNA 4 adapter (RX 9000 series).
pub(crate) fn is_rdna4() -> bool {
    HOST_GEN
        .get()
        .is_some_and(|&(is_amd, generation, _)| is_amd && matches!(generation, Some(AmdGen::Rdna4)))
}

/// True when the host GPU is an AMD RDNA 3 adapter (RX 7000).
pub(crate) fn is_rdna3(vendor: u32, device: u32) -> bool {
    vendor == 0x1002 && matches!(generation(device), Some(AmdGen::Rdna3))
}

/// Navi 48 (RX 9070 / RX 9070 XT) PCI device id.
pub(crate) const NAVI_48: u32 = 0x7550;

/// Ray-tracing gather barrier policy `[regular, isolate]` by PCI vendor and device id:
/// - RDNA 2 & RDNA 3: both gather barriers and primary gather isolation
/// - RDNA 4: gather barriers, plus primary isolation on Navi 48 (`0x7550`)
/// - Intel: both
/// - Other AMD / other vendors: none
pub(crate) fn rt_gathers(vendor: u32, device: u32) -> [bool; 2] {
    if vendor == 0x8086 {
        return [true, true];
    }
    if vendor != 0x1002 {
        return [false, false];
    }
    match generation(device) {
        Some(AmdGen::Rdna2 | AmdGen::Rdna3) => [true, true],
        Some(AmdGen::Rdna4) => [true, device == NAVI_48],
        Some(AmdGen::Rdna1) | None => [false, false],
    }
}

/// The user-mode driver version `IDXGIAdapter::CheckInterfaceSupport` gives, as Windows writes
/// it (32.0.32029.2010).
pub(crate) fn driver_version(umd: i64) -> String {
    let v = umd as u64;
    format!("{}.{}.{}.{}", v >> 48, (v >> 32) & 0xffff, (v >> 16) & 0xffff, v & 0xffff)
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn generation_by_device_id() {
        // Cards of the reports.
        assert_eq!(generation(0x7550), Some(AmdGen::Rdna4)); // RX 9070 XT (#80: PCI 1002:7550)
        assert_eq!(generation(0x7590), Some(AmdGen::Rdna4)); // RX 9060 XT
        assert_eq!(generation(0x744c), Some(AmdGen::Rdna3)); // RX 7900 XTX
        assert_eq!(generation(0x747e), Some(AmdGen::Rdna3)); // RX 7800 XT
        assert_eq!(generation(0x7480), Some(AmdGen::Rdna3)); // RX 7600
        assert_eq!(generation(0x73bf), Some(AmdGen::Rdna2)); // RX 6800 XT, 6900 XT
        assert_eq!(generation(0x73a5), Some(AmdGen::Rdna2)); // RX 6950 XT
        assert_eq!(generation(0x73df), Some(AmdGen::Rdna2)); // RX 6700 XT, 6750 XT
        assert_eq!(generation(0x73ff), Some(AmdGen::Rdna2)); // RX 6600 XT
        assert_eq!(generation(0x73ef), Some(AmdGen::Rdna2)); // RX 6650 XT
        assert_eq!(generation(0x743f), Some(AmdGen::Rdna2)); // RX 6500 XT
        assert_eq!(generation(0x731f), Some(AmdGen::Rdna1)); // RX 5700 XT
        // Integrated GPUs and ids the table does not know keep the driver rule.
        assert_eq!(generation(0x15bf), None); // Radeon 780M
        assert_eq!(generation(0x164e), None); // Ryzen 7000 desktop graphics
        assert_eq!(generation(0x7380), None);
        assert_eq!(generation(0x0000), None);
    }

    #[test]
    fn rdna2_workarounds_by_card_then_driver() {
        // #80: an RX 9070 XT whose old driver offers no byte offset views keeps them off.
        assert!(!rdna2_workarounds(Some(AmdGen::Rdna4), false));
        assert!(!rdna2_workarounds(Some(AmdGen::Rdna4), true));
        assert!(!rdna2_workarounds(Some(AmdGen::Rdna3), false));
        // An RX 6000 card has them on, whatever its driver offers.
        assert!(rdna2_workarounds(Some(AmdGen::Rdna2), false));
        assert!(rdna2_workarounds(Some(AmdGen::Rdna2), true));
        // Unknown ids and RDNA 1: the driver rule, as before.
        assert!(rdna2_workarounds(None, false));
        assert!(!rdna2_workarounds(None, true));
        assert!(rdna2_workarounds(Some(AmdGen::Rdna1), false));
    }

    #[test]
    fn old_driver_warned_on_rx7000_and_rx9000_only() {
        assert!(driver_too_old(Some(AmdGen::Rdna4), false));
        assert!(driver_too_old(Some(AmdGen::Rdna3), false));
        assert!(!driver_too_old(Some(AmdGen::Rdna4), true));
        assert!(!driver_too_old(Some(AmdGen::Rdna2), false));
        assert!(!driver_too_old(None, false));
    }

    #[test]
    fn driver_version_as_windows_writes_it() {
        let v = |a: u64, b: u64, c: u64, d: u64| (a << 48 | b << 32 | c << 16 | d) as i64;
        assert_eq!(driver_version(v(32, 0, 32029, 2010)), "32.0.32029.2010");
        assert_eq!(driver_version(v(32, 0, 23033, 1002)), "32.0.23033.1002");
        assert_eq!(driver_version(v(32, 0, 21045, 29003)), "32.0.21045.29003");
    }

    #[test]
    fn non_rdna4_amd_guardrail_matches_rx6000_rx7000_only() {
        assert!(!non_rdna4_amd(false, None));
        assert!(!non_rdna4_amd(true, Some(AmdGen::Rdna4)));
        assert!(non_rdna4_amd(true, Some(AmdGen::Rdna3)));
        assert!(non_rdna4_amd(true, Some(AmdGen::Rdna2)));
        assert!(non_rdna4_amd(true, Some(AmdGen::Rdna1)));
        assert!(non_rdna4_amd(true, None));
    }
}
