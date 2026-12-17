// Copyright (C) 2026 the Kelvaroq contributors.
// SPDX-License-Identifier: GPL-3.0-or-later

//! Adaptive XMA decode-ahead target computation (`LARP_AUDIO_LEAD_MS`).

pub const DEFAULT_MS: u32 = 100;
pub const MOST_MS: u32 = 250;

pub fn lead_ms_of(value: Option<&str>) -> u32 {
    value
        .and_then(|v| v.trim().parse::<u32>().ok())
        .unwrap_or(DEFAULT_MS)
        .min(MOST_MS)
}

pub fn frames(lead_ms: u32, rate: u32, samples_per_frame: usize) -> usize {
    if samples_per_frame == 0 {
        return 0;
    }
    let samples = u64::from(lead_ms) * u64::from(rate);
    (samples.div_ceil(1000) as usize).div_ceil(samples_per_frame)
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn parses_and_clamps_lead_ms() {
        assert_eq!(lead_ms_of(None), DEFAULT_MS);
        assert_eq!(lead_ms_of(Some("")), DEFAULT_MS);
        assert_eq!(lead_ms_of(Some("bad")), DEFAULT_MS);
        assert_eq!(lead_ms_of(Some("0")), 0);
        assert_eq!(lead_ms_of(Some(" 120 ")), 120);
        assert_eq!(lead_ms_of(Some("999")), MOST_MS);
    }

    #[test]
    fn converts_lead_ms_to_xma_frames() {
        assert_eq!(frames(0, 48_000, 512), 0);
        assert_eq!(frames(100, 48_000, 0), 0);
        // 100 ms * 48 kHz = 4800 samples -> ceil(4800 / 512) = 10 frames.
        assert_eq!(frames(100, 48_000, 512), 10);
        // 100 ms * 24 kHz = 2400 samples -> ceil(2400 / 512) = 5 frames.
        assert_eq!(frames(100, 24_000, 512), 5);
        // 250 ms * 48 kHz = 12000 samples -> ceil(12000 / 512) = 24 frames.
        assert_eq!(frames(250, 48_000, 512), 24);
    }
}
