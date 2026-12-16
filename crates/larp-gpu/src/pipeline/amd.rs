// Copyright (C) 2026 the Kelvaroq contributors.
// SPDX-License-Identifier: GPL-3.0-or-later

use larp_shader::emit::AmdProfile;

/// Configures the AMD shader-translator dialect from vendor/device IDs and host switches.
pub(crate) fn configure(vendor: u32, device: u32) {
    let profile = select(vendor, device, |name| std::env::var(name).ok());
    larp_shader::emit::set_amd_profile(profile);
}

fn lever(value: Option<&str>, default: bool) -> bool {
    match value.map(str::trim).map(str::to_ascii_lowercase).as_deref() {
        Some("1" | "on" | "true" | "yes") => true,
        Some("0" | "off" | "false" | "no") => false,
        _ => default,
    }
}

fn select(vendor: u32, device: u32, value: impl Fn(&str) -> Option<String>) -> AmdProfile {
    // AmdHeapFirst=On, AmdKillExit=On (RDNA 2 only in AmdProfile::select), AmdUavCoherence=Off by default.
    AmdProfile::select(
        vendor,
        device,
        lever(value("LARP_AMD_HEAP_FIRST").as_deref(), true),
        lever(value("LARP_AMD_KILL_EXIT").as_deref(), true),
        lever(value("LARP_AMD_UAV_COHERENCE").as_deref(), false),
    )
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn amd_uav_coherence_is_off_by_default_and_rdna2_enables_kill_exit() {
        let rdna2 = select(0x1002, 0x73bf, |_| None);
        assert!(rdna2.scalar());
        assert!(rdna2.leave());
        assert!(!rdna2.coherent());

        let rdna4 = select(0x1002, 0x7550, |_| None);
        assert!(rdna4.scalar());
        assert!(!rdna4.leave());
        assert!(!rdna4.coherent());

        let coherent_on = select(0x1002, 0x7550, |k| {
            (k == "LARP_AMD_UAV_COHERENCE").then(|| "1".to_owned())
        });
        assert!(coherent_on.coherent());

        assert_eq!(select(0x10de, 0x2684, |_| Some("1".to_owned())).key(), 0);
    }
}
