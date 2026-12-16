//! Contention-free command-recording counters and piece toggles (`LARP_RECORD_LEAN*`).

use std::sync::atomic::{AtomicU64, Ordering};
use std::sync::{Mutex, OnceLock};
use std::time::{Duration, Instant};

/// Independent contention-free optimizations guarded by `LARP_RECORD_LEAN*`.
#[repr(usize)]
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum Piece {
    Subrender = 0,
    Constants = 1,
    Flights = 2,
    Mesh = 3,
    Heap = 4,
    State = 5,
}

pub const PIECES: usize = 6;

impl Piece {
    const ALL: [Self; PIECES] = [
        Self::Subrender,
        Self::Constants,
        Self::Flights,
        Self::Mesh,
        Self::Heap,
        Self::State,
    ];

    const fn env(self) -> &'static str {
        match self {
            Self::Subrender => "LARP_RECORD_LEAN_SUBRENDER",
            Self::Constants => "LARP_RECORD_LEAN_CONSTANTS",
            Self::Flights => "LARP_RECORD_LEAN_FLIGHTS",
            Self::Mesh => "LARP_RECORD_LEAN_MESH",
            Self::Heap => "LARP_RECORD_LEAN_HEAP",
            Self::State => "LARP_RECORD_LEAN_STATE",
        }
    }
}

fn parse_toggle(raw: Option<&str>, default: bool) -> bool {
    match raw.map(str::trim) {
        Some("0") | Some("false") | Some("FALSE") | Some("no") | Some("NO") => false,
        Some("1") | Some("true") | Some("TRUE") | Some("yes") | Some("YES") => true,
        _ => default,
    }
}

fn resolve_pieces(master: Option<&str>, per_piece: [Option<&str>; PIECES]) -> [bool; PIECES] {
    let base = parse_toggle(master, true);
    let mut out = [base; PIECES];
    for i in 0..PIECES {
        out[i] = parse_toggle(per_piece[i], base);
    }
    out
}

/// Whether `piece`'s lock-free recording optimization is enabled (`LARP_RECORD_LEAN*`).
#[inline]
pub fn on(piece: Piece) -> bool {
    static ENABLED: OnceLock<[bool; PIECES]> = OnceLock::new();
    let flags = ENABLED.get_or_init(|| {
        let master = std::env::var("LARP_RECORD_LEAN").ok();
        let per = Piece::ALL.map(|p| std::env::var(p.env()).ok());
        let refs = per.each_ref().map(|o| o.as_deref());
        resolve_pieces(master.as_deref(), refs)
    });
    flags[piece as usize]
}

/// Lock-free per-event telemetry counters accumulated across recording threads.
#[repr(usize)]
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum Count {
    SubrenderHit = 0,
    SubrenderMiss = 1,
    ConstantsFree = 2,
    ConstantsLock = 3,
    FlightsFree = 4,
    FlightsLocked = 5,
    MeshSent = 6,
    MeshFiltered = 7,
    MeshReplays = 8,
    HeapSame = 9,
    HeapChanged = 10,
    HeapSpansKept = 11,
    HeapSpansMade = 12,
    StateSent = 13,
    StateFiltered = 14,
    StateReplays = 15,
}

pub const COUNTS: usize = 16;

#[repr(align(64))]
struct PaddedCounter(AtomicU64);

impl PaddedCounter {
    const fn new() -> Self {
        Self(AtomicU64::new(0))
    }
}

static COUNTERS: [PaddedCounter; COUNTS] = [
    PaddedCounter::new(),
    PaddedCounter::new(),
    PaddedCounter::new(),
    PaddedCounter::new(),
    PaddedCounter::new(),
    PaddedCounter::new(),
    PaddedCounter::new(),
    PaddedCounter::new(),
    PaddedCounter::new(),
    PaddedCounter::new(),
    PaddedCounter::new(),
    PaddedCounter::new(),
    PaddedCounter::new(),
    PaddedCounter::new(),
    PaddedCounter::new(),
    PaddedCounter::new(),
];

/// Increment a contention-free counter by 1.
#[inline]
pub fn count(c: Count) {
    COUNTERS[c as usize].0.fetch_add(1, Ordering::Relaxed);
}

/// Increment a contention-free counter by `n`.
#[inline]
pub fn add(c: Count, n: u64) {
    if n != 0 {
        COUNTERS[c as usize].0.fetch_add(n, Ordering::Relaxed);
    }
}

fn take_counters() -> [u64; COUNTS] {
    let mut out = [0u64; COUNTS];
    for (dst, src) in out.iter_mut().zip(&COUNTERS) {
        *dst = src.0.swap(0, Ordering::Relaxed);
    }
    out
}

#[derive(Default)]
struct Summed {
    since: Option<Instant>,
    frames: f64,
    counts: [u64; COUNTS],
}

static SUMMED: Mutex<Summed> = Mutex::new(Summed {
    since: None,
    frames: 0.0,
    counts: [0; COUNTS],
});

const LOG_INTERVAL: Duration = Duration::from_secs(5);

/// Accumulate recent frame count and emit a 5-second `record_lean` summary line.
pub fn line(frames: f64) {
    let delta = take_counters();
    let mut sum = SUMMED.lock().unwrap_or_else(|e| e.into_inner());
    let now = Instant::now();
    if sum.since.is_none() {
        sum.since = Some(now);
    }
    sum.frames += frames.max(0.0);
    for (acc, &v) in sum.counts.iter_mut().zip(&delta) {
        *acc = acc.saturating_add(v);
    }
    let Some(started) = sum.since else {
        return;
    };
    if now.duration_since(started) < LOG_INTERVAL {
        return;
    }
    let window_frames = sum.frames;
    let c = sum.counts;
    sum.since = Some(now);
    sum.frames = 0.0;
    sum.counts = [0; COUNTS];
    drop(sum);

    let total: u64 = c.iter().sum();
    if total == 0 {
        return;
    }
    let per_frame = |v: u64| -> f64 {
        if window_frames > 0.0 {
            v as f64 / window_frames
        } else {
            0.0
        }
    };
    tracing::info!(
        target: "larp_gpu",
        frames = window_frames as u64,
        subrender_hit = c[Count::SubrenderHit as usize],
        subrender_miss = c[Count::SubrenderMiss as usize],
        constants_free = c[Count::ConstantsFree as usize],
        constants_lock = c[Count::ConstantsLock as usize],
        flights_free = c[Count::FlightsFree as usize],
        flights_locked = c[Count::FlightsLocked as usize],
        heap_same = c[Count::HeapSame as usize],
        heap_changed = c[Count::HeapChanged as usize],
        heap_spans_kept = c[Count::HeapSpansKept as usize],
        heap_spans_made = c[Count::HeapSpansMade as usize],
        state_sent = c[Count::StateSent as usize],
        state_filtered = c[Count::StateFiltered as usize],
        state_replays = c[Count::StateReplays as usize],
        state_per_frame = format_args!("{:.1}", per_frame(c[Count::StateSent as usize])),
        "record_lean 5s summary"
    );
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn resolve_pieces_honors_master_and_per_piece_overrides() {
        assert_eq!(resolve_pieces(None, [None; PIECES]), [true; PIECES]);
        assert_eq!(resolve_pieces(Some("0"), [None; PIECES]), [false; PIECES]);

        let mut per = [None; PIECES];
        per[Piece::Flights as usize] = Some("1");
        per[Piece::State as usize] = Some("true");
        let resolved = resolve_pieces(Some("0"), per);
        assert!(resolved[Piece::Flights as usize]);
        assert!(resolved[Piece::State as usize]);
        assert!(!resolved[Piece::Subrender as usize]);

        let mut disable_one = [None; PIECES];
        disable_one[Piece::Heap as usize] = Some("0");
        let resolved = resolve_pieces(Some("1"), disable_one);
        assert!(!resolved[Piece::Heap as usize]);
        assert!(resolved[Piece::Constants as usize]);
    }

    #[test]
    fn counters_accumulate_and_drain_cleanly() {
        let _ = take_counters();
        count(Count::SubrenderHit);
        add(Count::FlightsFree, 4);
        let first = take_counters();
        assert_eq!(first[Count::SubrenderHit as usize], 1);
        assert_eq!(first[Count::FlightsFree as usize], 4);
        let second = take_counters();
        assert_eq!(second.iter().sum::<u64>(), 0);
    }
}
