//! The performance panel, in the output's top left corner
//! ([`super::show_in_corner`]): first the PC and the card (the processor's
//! name with the process's memory and the frame time, the memory installed
//! with the share of it in use, the card's name with how busy it is and its
//! memory in use) and the time since the start; then the title's frame rate and frame time over
//! the last second (with the rate frame generation presents at, while it
//! runs, in brackets after the title's) and a graph of the last frames'
//! times, the same pair
//! for the slowest hundredth and thousandth of the last minute's frames and
//! for its longest frame, how busy the card is and what a frame copies, the
//! process's and the card's memory (the card's as use / the limit of the
//! kept textures / budget), what of the card's memory each of the layer's
//! pools holds (`crate::hostmem`), whether the host ray-traces for the
//! title, the upscaler with its mode and its render and output size, frame
//! generation, and the host pipelines made and being made. Anti-Lag 2 has
//! no row: the layer does not use it. Toggled with F9 (`larp_hle`'s
//! gameinput), shown from the start with `LARP_PERF_OVERLAY=1`. The
//! settings menu, in the middle, shows beside it.
//!
//! Hidden, a present reads one atomic here. Shown, each of the title's
//! frames at the host's present notes its time ([`frame`]), and four times a
//! second the panel is made anew from counts kept elsewhere: atomics, the
//! frame line's per-second figures ([`second`]) and the system's memory
//! queries; no lock of the submission path is taken.

use std::sync::atomic::{AtomicU32, AtomicU64, Ordering};

/// Display mode of the F9 performance overlay: Off -> Compact -> Detailed -> Off.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
enum Mode {
    Off = 0,
    Compact = 1,
    Detailed = 2,
}

impl Mode {
    fn from_toggles(t: u32) -> Self {
        match t % 3 {
            1 => Self::Compact,
            2 => Self::Detailed,
            _ => Self::Off,
        }
    }
}

/// Toggles of the panel so far (`% 3`: 0 Off, 1 Compact, 2 Detailed);
/// [`UNREAD`] until the environment was read.
static TOGGLES: AtomicU32 = AtomicU32::new(UNREAD);
const UNREAD: u32 = u32::MAX;

/// [`TOGGLES`], read from the environment the first time.
fn toggles() -> u32 {
    let t = TOGGLES.load(Ordering::Acquire);
    if t != UNREAD {
        return t;
    }
    let initial = match std::env::var("LARP_PERF_OVERLAY").ok().as_deref().map(str::trim) {
        None | Some("" | "0" | "off" | "OFF" | "false" | "FALSE") => 0u32,
        Some("2" | "detailed" | "DETAILED" | "full" | "FULL") => 2u32,
        Some(_) => 1u32,
    };
    let _ = TOGGLES.compare_exchange(UNREAD, initial, Ordering::AcqRel, Ordering::Acquire);
    TOGGLES.load(Ordering::Acquire)
}

/// Cycles the performance overlay: Off -> Compact -> Detailed -> Off.
pub fn toggle() {
    toggles();
    // Under SHOW_GATE and the sampler's lock, so that a panel being made as it
    // is hidden is not shown after, and Compact <-> Detailed redraws immediately.
    let _gate = sampler::lock_show_gate();
    let mut sampler = sampler::lock();
    let next = TOGGLES.fetch_add(1, Ordering::AcqRel).wrapping_add(1);
    match Mode::from_toggles(next) {
        Mode::Off => {
            *sampler = None;
            sampler::clear_pending();
            super::hide_corner();
        }
        Mode::Compact | Mode::Detailed => {
            if let Some(s) = sampler.as_mut() {
                s.clear_refresh();
            }
        }
    }
}

/// Swap chain presents so far, on either path (the title's frames, and
/// frame generation's own with them).
static PRESENTS: AtomicU64 = AtomicU64::new(0);

/// A swap chain present was made.
pub(crate) fn presented() {
    PRESENTS.fetch_add(1, Ordering::Relaxed);
}

/// The frame line's figures of its last second, as f32 bits (NaN before
/// the first): the card's busy share in percent, the megabytes of title
/// memory a frame copied, and the CPU submission preparation time in ms/frame.
static BUSY: AtomicU32 = AtomicU32::new(u32::MAX);
static COPIED: AtomicU32 = AtomicU32::new(u32::MAX);
static PREP_MS: AtomicU32 = AtomicU32::new(u32::MAX);

/// The frame line's figures of the second just counted (`host`'s meter).
pub(crate) fn second(busy_percent: f64, copied_mb: f64, prep_ms: f64) {
    BUSY.store((busy_percent as f32).to_bits(), Ordering::Relaxed);
    COPIED.store((copied_mb as f32).to_bits(), Ordering::Relaxed);
    PREP_MS.store((prep_ms as f32).to_bits(), Ordering::Relaxed);
}

pub(crate) use sampler::{frame, take_gather_ns};

mod sampler {
    use std::collections::VecDeque;
    use std::sync::atomic::AtomicBool;
    use std::sync::{Condvar, Mutex, MutexGuard, OnceLock, TryLockError};
    use std::time::{Duration, Instant};

    use super::super::{Band, Panel, Row, Span, Tone};
    use crate::hostmem::{Place, Pool};
    use super::{BUSY, COPIED, Mode, Ordering, PREP_MS, PRESENTS, TOGGLES, toggles};

    /// The panel's width in characters, enough for "resolution" and a
    /// render and output size of 4K. The graph has a bar for each three
    /// pixels of it before scaling ([`GRAPH`] frames).
    const COLUMNS: u16 = 36;
    const GRAPH: usize = COLUMNS as usize * 4;
    /// How often the panel is made anew.
    const REFRESH: Duration = Duration::from_millis(250);
    /// The frames the rate and the time are of: the last second's.
    const RATE_OVER_MS: f32 = 1000.0;
    /// The frames the lows and the longest frame are of: the last minute's.
    const LOWS_OVER_MS: f32 = 60_000.0;
    /// The lows have a figure from this many frames on.
    const LOWS_LEAST: usize = 100;
    /// The samples of the presents' count the presented rate is over (the
    /// last second's, at [`REFRESH`]).
    const PRESENT_SAMPLES: usize = 5;
    /// How long after its count last moved ray tracing or the layer's
    /// upscaler counts as running.
    const LIVE: Duration = Duration::from_secs(1);

    /// A count kept elsewhere that grows while something runs, and when
    /// the panel last saw it move.
    struct Seen {
        count: u64,
        moved: Option<Instant>,
    }

    impl Seen {
        /// From the count as it stands: what moved before the panel showed
        /// does not count.
        fn new(count: u64) -> Self {
            Seen { count, moved: None }
        }

        /// Whether the count moved in the last [`LIVE`].
        fn live(&mut self, count: u64, now: Instant) -> bool {
            if count != self.count {
                (self.count, self.moved) = (count, Some(now));
            }
            self.moved.is_some_and(|at| now.duration_since(at) < LIVE)
        }
    }

    /// What the panel is made from on the Present thread (timing-only, lock-free).
    pub(super) struct Sampler {
        /// The visibility cycle (`TOGGLES / 3`) it was started at: hiding and
        /// showing again starts anew, while Compact -> Detailed preserves history.
        cycle: u32,
        last: Instant,
        /// The last frames' times, milliseconds, oldest first.
        times: VecDeque<f32>,
        /// The times of the last [`LOWS_OVER_MS`] of frames, oldest first,
        /// and their sum.
        minute: VecDeque<f32>,
        minute_ms: f32,
        refreshed: Option<Instant>,
        /// The presents' count at the last refreshes, oldest first.
        presents: VecDeque<(Instant, u64)>,
    }

    impl Sampler {
        pub(super) fn clear_refresh(&mut self) {
            self.refreshed = None;
        }
    }

    /// Snapshot handed off to the background panel-builder thread at `REFRESH`.
    struct Snapshot {
        cycle: u32,
        mode: Mode,
        now: Instant,
        times: Vec<f32>,
        minute: Vec<f32>,
        presents: Vec<(Instant, u64)>,
    }

    /// Off-thread panel builder state (owns CPU meter, activity trackers, and
    /// reusable scratch buffers so Present never blocks on OS/D3D12MA queries).
    struct WorkerState {
        cycle: u32,
        rt: Seen,
        upscales: Seen,
        cpu: CpuMeter,
        scratch_times: Vec<f32>,
        scratch_minute: Vec<f32>,
    }

    /// Process CPU utilization sampler (total `GetProcessTimes` kernel+user
    /// delta over wall-clock delta divided by logical core count).
    struct CpuMeter {
        #[cfg(windows)]
        last: Option<(Instant, u64)>,
        #[cfg(windows)]
        percent: Option<f32>,
        #[cfg(windows)]
        cores: usize,
    }

    impl CpuMeter {
        fn new() -> Self {
            Self {
                #[cfg(windows)]
                last: None,
                #[cfg(windows)]
                percent: None,
                #[cfg(windows)]
                cores: std::thread::available_parallelism().map_or(1, std::num::NonZeroUsize::get),
            }
        }

        #[cfg(windows)]
        fn sample(&mut self, now: Instant) -> Option<f32> {
            const FIRST_INTERVAL: Duration = Duration::from_millis(200);
            const STEADY_INTERVAL: Duration = Duration::from_millis(950);
            let min_dt = if self.percent.is_none() { FIRST_INTERVAL } else { STEADY_INTERVAL };
            if let Some((prev_at, _)) = self.last
                && now.duration_since(prev_at) < min_dt
            {
                return self.percent;
            }
            let total_100ns = process_cpu_100ns()?;
            if let Some((prev_at, prev_100ns)) = self.last {
                let dt = now.duration_since(prev_at);
                if let Some(pct) = cpu_percent(total_100ns.saturating_sub(prev_100ns), dt, self.cores) {
                    self.percent = Some(pct);
                }
            }
            self.last = Some((now, total_100ns));
            self.percent
        }

        #[cfg(not(windows))]
        fn sample(&mut self, _now: Instant) -> Option<f32> {
            None
        }
    }

    fn cpu_percent(delta_100ns: u64, wall_elapsed: Duration, logical_cores: usize) -> Option<f32> {
        let wall_secs = wall_elapsed.as_secs_f64();
        if !wall_secs.is_finite() || wall_secs <= 0.0 || logical_cores == 0 {
            return None;
        }
        let cpu_secs = delta_100ns as f64 * 1e-7;
        let pct = (cpu_secs / (wall_secs * logical_cores as f64)) * 100.0;
        pct.is_finite().then(|| (pct as f32).clamp(0.0, 100.0))
    }

    #[cfg(windows)]
    fn process_cpu_100ns() -> Option<u64> {
        use windows_sys::Win32::Foundation::FILETIME;
        use windows_sys::Win32::System::Threading::{GetCurrentProcess, GetProcessTimes};
        let zero = FILETIME { dwLowDateTime: 0, dwHighDateTime: 0 };
        let (mut created, mut exited, mut kernel, mut user) = (zero, zero, zero, zero);
        // SAFETY: querying our own process with four valid out pointers.
        let ok = unsafe { GetProcessTimes(GetCurrentProcess(), &mut created, &mut exited, &mut kernel, &mut user) };
        if ok == 0 {
            return None;
        }
        let ticks = |t: FILETIME| (u64::from(t.dwHighDateTime) << 32) | u64::from(t.dwLowDateTime);
        Some(ticks(kernel).saturating_add(ticks(user)))
    }

    #[derive(Debug, Clone, Copy, Default)]
    struct BottleneckInput {
        vram_used: u64,
        vram_target: u64,
        vram_budget: u64,
        shared_used: u64,
        dynamic_stage: u32,
        pipelines_making: u64,
        fps: Option<f32>,
        cap_fps: Option<f32>,
        gpu_busy: f32,
    }

    /// Classifies the primary frame-time limiter in priority order (clearest cause first).
    fn classify_bottleneck(input: BottleneckInput) -> (&'static str, Tone) {
        const TWO_GIB: u64 = 2 << 30;
        let vram_over_budget = input.vram_budget > 0 && input.vram_used > input.vram_budget;
        let vram_high_stage =
            input.vram_budget > 0 && input.vram_used > input.vram_target && input.dynamic_stage >= 3;
        let vram_spilling =
            input.vram_target > 0 && input.shared_used >= TWO_GIB && input.vram_used >= input.vram_target;
        if vram_over_budget || vram_high_stage || vram_spilling {
            return ("VRAM!", Tone::Rgb(crate::overlay::ERR_RED));
        }
        if input.pipelines_making > 0 {
            return ("Shaders", Tone::Fixed);
        }
        if let (Some(fps), Some(cap)) = (input.fps, input.cap_fps)
            && fps.is_finite()
            && cap.is_finite()
            && cap > 0.0
            && fps >= (cap - 2.0).max(0.5)
        {
            return ("FPS cap", Tone::Dim);
        }
        if !input.gpu_busy.is_finite() {
            return ("--", Tone::Dim);
        }
        if input.gpu_busy >= 90.0 {
            ("GPU", Tone::Now)
        } else if input.gpu_busy < 85.0 {
            ("CPU", Tone::Value)
        } else {
            ("GPU/CPU", Tone::Text)
        }
    }

    fn ray_regen_indicator(status: crate::ray_regen::RuntimeStatus) -> (String, Tone) {
        if !status.requested {
            ("RR: OFF".to_owned(), Tone::Dim)
        } else if status.active {
            ("RR: ON [DENOISER]".to_owned(), Tone::Rgb(GENERATED))
        } else if !status.eligible {
            let text = match status.gate_reason {
                Some(why) => format!("RR: OFF [{why}]"),
                None => "RR: OFF [GATED]".to_owned(),
            };
            (text, Tone::Rgb(crate::overlay::ROSE_SOFT))
        } else {
            ("RR: OFF [STANDBY]".to_owned(), Tone::Value)
        }
    }

    fn format_cpu_value(cpu_percent: Option<f32>, prep_ms: f32) -> Option<String> {
        let prep_ok = prep_ms.is_finite() && prep_ms >= 0.0;
        match (cpu_percent.filter(|p| p.is_finite()), prep_ok) {
            (Some(cpu), true) => Some(format!("{cpu:.0}%  {prep_ms:.1} ms/frame")),
            (None, true) => Some(format!("{prep_ms:.1} ms/frame")),
            (Some(cpu), false) => Some(format!("{cpu:.0}%")),
            (None, false) => None,
        }
    }

    static SAMPLER: Mutex<Option<Sampler>> = Mutex::new(None);
    static SHOW_GATE: Mutex<()> = Mutex::new(());
    static WORKER_SIGNAL: OnceLock<(Mutex<Option<Snapshot>>, Condvar)> = OnceLock::new();
    static WORKER_STARTED: OnceLock<()> = OnceLock::new();
    static WORKER_READY: AtomicBool = AtomicBool::new(false);
    /// Accumulated state/snapshot gather time (nanoseconds) from the last F9 refresh,
    /// consumed by the next overlay draw for slow-frame breakdown diagnostics.
    static LAST_GATHER_NS: std::sync::atomic::AtomicU64 = std::sync::atomic::AtomicU64::new(0);

    pub(crate) fn take_gather_ns() -> u64 {
        LAST_GATHER_NS.swap(0, Ordering::Relaxed)
    }

    pub(super) fn lock() -> MutexGuard<'static, Option<Sampler>> {
        SAMPLER.lock().unwrap_or_else(|e| e.into_inner())
    }

    pub(super) fn try_lock() -> Option<MutexGuard<'static, Option<Sampler>>> {
        match SAMPLER.try_lock() {
            Ok(guard) => Some(guard),
            Err(TryLockError::Poisoned(e)) => Some(e.into_inner()),
            Err(TryLockError::WouldBlock) => None,
        }
    }

    pub(super) fn lock_show_gate() -> MutexGuard<'static, ()> {
        SHOW_GATE.lock().unwrap_or_else(|e| e.into_inner())
    }

    fn worker_signal() -> &'static (Mutex<Option<Snapshot>>, Condvar) {
        WORKER_SIGNAL.get_or_init(|| (Mutex::new(None), Condvar::new()))
    }

    pub(super) fn clear_pending() {
        if let Some((slot, _)) = WORKER_SIGNAL.get()
            && let Ok(mut guard) = slot.try_lock()
        {
            *guard = None;
        }
    }

    fn worker_loop() {
        let (slot, wake) = worker_signal();
        let mut worker: Option<WorkerState> = None;
        loop {
            let snap = {
                let mut guard = slot.lock().unwrap_or_else(|e| e.into_inner());
                loop {
                    if let Some(s) = guard.take() {
                        break s;
                    }
                    guard = wake.wait(guard).unwrap_or_else(|e| e.into_inner());
                }
            };
            if Mode::from_toggles(TOGGLES.load(Ordering::Acquire)) == Mode::Off {
                continue;
            }
            if worker.as_ref().is_none_or(|w| w.cycle != snap.cycle) {
                worker = Some(WorkerState {
                    cycle: snap.cycle,
                    rt: Seen::new(crate::rt::activity().0),
                    upscales: Seen::new(crate::dlss::last_upscale().0),
                    cpu: CpuMeter::new(),
                    scratch_times: Vec::with_capacity(GRAPH + 1),
                    scratch_minute: Vec::new(),
                });
            }
            let w = worker.as_mut().expect("made above");
            let panel = w.panel(&snap);
            let _gate = lock_show_gate();
            let cur = TOGGLES.load(Ordering::Acquire);
            if Mode::from_toggles(cur) != Mode::Off && cur / 3 == snap.cycle {
                super::super::show_in_corner(panel);
            }
        }
    }

    fn enqueue_snapshot(snap: Snapshot) -> bool {
        WORKER_STARTED.get_or_init(|| {
            let _ = worker_signal();
            if std::thread::Builder::new()
                .name("larp-perf-panel".into())
                .spawn(worker_loop)
                .is_ok()
            {
                WORKER_READY.store(true, Ordering::Release);
            }
        });
        if !WORKER_READY.load(Ordering::Acquire) {
            return false;
        }
        let (slot, wake) = worker_signal();
        if let Ok(mut guard) = slot.try_lock() {
            *guard = Some(snap);
            wake.notify_one();
            true
        } else {
            false
        }
    }

    fn dedicated_vram() -> u64 {
        static DEDICATED: OnceLock<u64> = OnceLock::new();
        if let Some(&bytes) = DEDICATED.get() {
            return bytes;
        }
        let Some(host) = crate::host::host_if_initialized() else {
            return 0;
        };
        *DEDICATED.get_or_init(|| host.dedicated_video_memory())
    }

    fn lockfree_vram_target(g: [u64; 4]) -> u64 {
        let (budget, headroom) = crate::cardmem::planned_budget(
            g[0],
            crate::cardmem::requested(),
            dedicated_vram(),
        );
        crate::cardmem::Figures {
            budget,
            system: g[0],
            headroom,
            used: g[1],
        }
        .target()
    }

    /// One of the title's frames reached the host's present (on either
    /// path).
    pub(crate) fn frame() {
        if Mode::from_toggles(toggles()) == Mode::Off {
            return;
        }
        let gather_start = Instant::now();
        let Some(mut held) = try_lock() else {
            return;
        };
        let t = TOGGLES.load(Ordering::Acquire);
        let mode = Mode::from_toggles(t);
        if mode == Mode::Off {
            return;
        }
        let cycle = t / 3;
        let now = Instant::now();
        if held.as_ref().is_none_or(|s| s.cycle != cycle) {
            *held = Some(Sampler {
                cycle,
                last: now,
                times: VecDeque::with_capacity(GRAPH + 1),
                minute: VecDeque::new(),
                minute_ms: 0.0,
                refreshed: None,
                presents: VecDeque::with_capacity(PRESENT_SAMPLES + 1),
            });
        }
        let s = held.as_mut().expect("made above");
        if s.refreshed.is_some() || !s.times.is_empty() {
            let ms = now.duration_since(s.last).as_secs_f32() * 1000.0;
            s.times.push_back(ms);
            if s.times.len() > GRAPH {
                s.times.pop_front();
            }
            s.minute.push_back(ms);
            s.minute_ms += ms;
            while s.minute.len() > 1 && s.minute_ms - s.minute[0] >= LOWS_OVER_MS {
                s.minute_ms -= s.minute.pop_front().unwrap_or(0.0);
            }
        }
        s.last = now;
        if s.refreshed.is_some_and(|at| now.duration_since(at) < REFRESH) {
            return;
        }
        s.refreshed = Some(now);
        s.presents.push_back((now, PRESENTS.load(Ordering::Relaxed)));
        if s.presents.len() > PRESENT_SAMPLES {
            s.presents.pop_front();
        }
        let snap = Snapshot {
            cycle,
            mode,
            now,
            times: s.times.iter().copied().collect(),
            minute: s.minute.iter().copied().collect(),
            presents: s.presents.iter().copied().collect(),
        };
        drop(held);
        let _ = enqueue_snapshot(snap);
        let gather_ns = gather_start.elapsed().as_nanos().min(u128::from(u64::MAX)) as u64;
        if gather_ns > super::super::SLOW_OVERLAY_THRESHOLD_NS {
            LAST_GATHER_NS.store(0, Ordering::Relaxed);
            super::super::report_slow_overlay(gather_ns, 0, 0, 0, 0);
        } else {
            LAST_GATHER_NS.fetch_add(gather_ns, Ordering::Relaxed);
        }
    }

    fn span(column: u16, text: impl Into<String>, tone: Tone) -> Span {
        Span {
            column,
            text: text.into(),
            tone,
        }
    }

    /// A span that ends at the panel's right edge.
    fn right(text: impl Into<String>, tone: Tone) -> Span {
        let text = text.into();
        span(COLUMNS.saturating_sub(larp_core::i18n::display_width(&text) as u16), text, tone)
    }

    /// `text` cut to `width` columns.
    fn fit(text: &str, width: usize) -> String {
        let mut used = 0;
        text.chars()
            .take_while(|&c| {
                used += larp_core::i18n::char_width(c);
                used <= width
            })
            .collect()
    }

    /// A row of a name at the left and a value at the right, the name cut
    /// where it would run into the value.
    fn pair(name: &str, name_tone: Tone, value: impl Into<String>, tone: Tone) -> Row {
        let value = value.into();
        let room = usize::from(COLUMNS).saturating_sub(larp_core::i18n::display_width(&value) + 1);
        Row {
            band: Band::Plain,
            spans: vec![span(0, fit(name, room), name_tone), right(value, tone)],
        }
    }

    /// A row of a label at the left and its value at the right.
    fn line(label: &str, value: impl Into<String>, tone: Tone) -> Row {
        pair(label, Tone::Dim, value, tone)
    }

    /// A row of a processor's or a card's name and its figures: without
    /// its maker's name where the whole does not fit.
    fn device(name: &str, value: String) -> Row {
        let room = usize::from(COLUMNS).saturating_sub(larp_core::i18n::display_width(&value) + 1);
        let name = match name.split_once(' ') {
            Some((maker, rest)) if larp_core::i18n::display_width(name) > room && matches!(maker, "AMD" | "Intel" | "NVIDIA") => rest,
            _ => name,
        };
        Row {
            band: Band::Card,
            spans: vec![span(0, name, Tone::Text), right(value, Tone::Value)],
        }
    }

    /// A name as a processor's brand string or a card's driver gives it,
    /// without the trademark marks, the clock, the core count, the
    /// generation, the integrated graphics and words that say nothing.
    fn bare(name: &str) -> String {
        let name = name.replace("(R)", "").replace("(TM)", "").replace("(tm)", "");
        let name = [" @", " w/", " with "].iter().fold(name.as_str(), |n, &cut| n.split(cut).next().unwrap_or(n));
        // "13th" of "13th Gen Intel Core i7-13700K".
        let ordinal = |w: &str| {
            ["st", "nd", "rd", "th"]
                .iter()
                .any(|s| w.strip_suffix(s).is_some_and(|n| !n.is_empty() && n.bytes().all(|b| b.is_ascii_digit())))
        };
        name.split_whitespace()
            .filter(|w| !w.ends_with("-Core") && !matches!(*w, "Processor" | "CPU" | "Gen") && !ordinal(w))
            .collect::<Vec<_>>()
            .join(" ")
    }

    /// The processor's name, from its brand string (CPUID).
    fn cpu_name() -> &'static str {
        static NAME: OnceLock<String> = OnceLock::new();
        NAME.get_or_init(|| {
            use std::arch::x86_64::__cpuid;
            // SAFETY: (where the intrinsic is unsafe) CPUID is there on
            // every x86-64 processor, and its leaves past the highest it
            // names give no fault, only figures of no meaning.
            #[allow(unused_unsafe)]
            let cpuid = |leaf: u32| unsafe { __cpuid(leaf) };
            if cpuid(0x8000_0000).eax < 0x8000_0004 {
                return "CPU".to_owned();
            }
            let raw: Vec<u8> = (0x8000_0002u32..=0x8000_0004)
                .flat_map(|leaf| {
                    let r = cpuid(leaf);
                    [r.eax, r.ebx, r.ecx, r.edx].into_iter().flat_map(u32::to_le_bytes)
                })
                .take_while(|&b| b != 0)
                .collect();
            let name = bare(&String::from_utf8_lossy(&raw));
            if name.is_empty() { "CPU".to_owned() } else { name }
        })
    }

    /// The card's name as its driver gives it, without its maker's name;
    /// `None` until the host's device is made.
    fn gpu_name() -> Option<&'static str> {
        static NAME: OnceLock<String> = OnceLock::new();
        if let Some(name) = NAME.get() {
            return Some(name);
        }
        let name = bare(&crate::host::host()?.adapter_name());
        let name = name.strip_prefix("AMD ").or_else(|| name.strip_prefix("NVIDIA ")).unwrap_or(&name);
        Some(NAME.get_or_init(|| if name.is_empty() { "GPU".to_owned() } else { name.to_owned() }))
    }

    /// The PC's memory: the share in use (percent, as the system gives it),
    /// the bytes in use, and the memory installed (the system can use a
    /// little less of it).
    fn ram() -> Option<(u32, u64, u64)> {
        use windows_sys::Win32::System::SystemInformation::{
            GetPhysicallyInstalledSystemMemory, GlobalMemoryStatusEx, MEMORYSTATUSEX,
        };
        // SAFETY: plain data the call fills in.
        let mut m: MEMORYSTATUSEX = unsafe { std::mem::zeroed() };
        m.dwLength = size_of::<MEMORYSTATUSEX>() as u32;
        // SAFETY: a sized structure.
        if unsafe { GlobalMemoryStatusEx(&mut m) } == 0 {
            return None;
        }
        static INSTALLED: OnceLock<u64> = OnceLock::new();
        let installed = *INSTALLED.get_or_init(|| {
            let mut kb = 0u64;
            // SAFETY: a valid out pointer.
            if unsafe { GetPhysicallyInstalledSystemMemory(&mut kb) } != 0 { kb << 10 } else { 0 }
        });
        let installed = if installed > 0 { installed } else { m.ullTotalPhys };
        Some((m.dwMemoryLoad, m.ullTotalPhys.saturating_sub(m.ullAvailPhys), installed))
    }

    /// The time since the process started, as h:mm:ss.
    fn session() -> Option<String> {
        use windows_sys::Win32::Foundation::FILETIME;
        use windows_sys::Win32::System::SystemInformation::GetSystemTimePreciseAsFileTime;
        use windows_sys::Win32::System::Threading::{GetCurrentProcess, GetProcessTimes};
        let ticks = |t: FILETIME| (u64::from(t.dwHighDateTime) << 32) | u64::from(t.dwLowDateTime);
        static STARTED: OnceLock<Option<u64>> = OnceLock::new();
        let started = (*STARTED.get_or_init(|| {
            let zero = FILETIME { dwLowDateTime: 0, dwHighDateTime: 0 };
            let (mut created, mut exited, mut kernel, mut user) = (zero, zero, zero, zero);
            // SAFETY: our own process and four valid out pointers.
            let ok = unsafe { GetProcessTimes(GetCurrentProcess(), &mut created, &mut exited, &mut kernel, &mut user) } != 0;
            ok.then(|| ticks(created))
        }))?;
        let mut now = FILETIME { dwLowDateTime: 0, dwHighDateTime: 0 };
        // SAFETY: a valid out pointer.
        unsafe { GetSystemTimePreciseAsFileTime(&mut now) };
        let s = ticks(now).saturating_sub(started) / 10_000_000;
        Some(format!("{}:{:02}:{:02}", s / 3600, s / 60 % 60, s % 60))
    }

    /// FSR with the version AMD's runtime names, after its major version:
    /// "FSR 4 (4.0.2)".
    fn fsr(version: Option<String>) -> String {
        let Some(v) = version else { return "FSR".to_owned() };
        match v.split('.').next().filter(|m| !m.is_empty() && m.bytes().all(|b| b.is_ascii_digit())) {
            Some(major) => format!("FSR {major} ({v})"),
            None => format!("FSR ({v})"),
        }
    }

    /// The settings' upscaler modes (`larp_game`'s `upscaler_mode`): the
    /// part of the output's side the title renders, and the key of each's
    /// name.
    const MODES: [(f64, &str); 5] = [
        (1.0, "menu.choice.native"),
        (2.0 / 3.0, "menu.choice.quality"),
        (0.58, "menu.choice.balanced"),
        (0.5, "menu.choice.performance"),
        (1.0 / 3.0, "menu.choice.ultra_performance"),
    ];
    /// How many pixels of the output's width the render width may lie from
    /// its mode's: half the 16 of the grid it is put on (`crate::dlss`),
    /// and a little.
    const MODE_NEAR_PIXELS: f64 = 8.5;

    /// The key of the name of the settings' mode a render width is of for
    /// an output width; `None` for another part (one asked for in the
    /// environment, or the full size).
    fn mode_key(render: u32, output: u32) -> Option<&'static str> {
        let part = f64::from(render) / f64::from(output.max(1));
        let near = MODE_NEAR_PIXELS / f64::from(output.max(1));
        MODES.iter().find(|m| (m.0 - part).abs() <= near).map(|m| m.1)
    }

    /// A frame time as the rate it makes and itself, in the columns every
    /// such row shares: "<rate> fps  <time> ms", the time with a decimal
    /// under 100 ms.
    fn rate_and_time(ms: f32) -> String {
        let time = if ms < 99.95 { format!("{ms:.1}") } else { format!("{ms:.0}") };
        format!("{:>3.0} fps {time:>6} ms", 1000.0 / ms.max(0.001))
    }

    fn gb(bytes: u64) -> f64 {
        bytes as f64 / f64::from(1u32 << 30)
    }

    /// A size as the pools' rows give it: GB with a decimal from 1 GB on,
    /// else MB.
    fn size(bytes: u64) -> String {
        if bytes >= 1 << 30 { format!("{:.1} GB", gb(bytes)) } else { format!("{} MB", bytes >> 20) }
    }

    /// A pool's colour, in distinct tonal steps strictly within SanLauncher's
    /// dark obsidian + crimson/rose + silver/slate/charcoal palette.
    fn colour(pool: Pool) -> [u8; 3] {
        match pool {
            Pool::Textures => crate::overlay::ACCENT, // vivid crimson #E5484D
            Pool::Streamed => [194, 88, 96],          // muted rose
            Pool::FedHeap => [245, 168, 172],         // warm blush
            Pool::RayTracing => [255, 118, 124],      // bright rose-crimson
            Pool::Geometry => crate::overlay::FG_PRIMARY, // crisp silver #F3F5F8
            Pool::Copies => [180, 188, 202],          // cool silver-gray
            Pool::FrameGen => [216, 132, 140],        // dusty rose
            Pool::Bind => [142, 152, 170],            // mid slate
            Pool::Sharpen => [234, 202, 205],         // pale blush
            Pool::Upload => [118, 128, 146],          // slate gray
            Pool::ReadBack => [164, 92, 100],         // deep rose
            Pool::Diagnostics => [94, 104, 122],      // dark slate
            Pool::AliasPool => [138, 62, 70],         // dark crimson
        }
    }

    /// The rate frame generation presents at, in the head; and ray tracing,
    /// the layer's upscaler and frame generation while they run (soft rose-crimson).
    const GENERATED: [u8; 3] = crate::overlay::ACCENT_HOV;

    /// The free space of the layer's heaps, what is under [`ROW_LEAST`]
    /// together, and the card's memory no pool names (aligned to SanLauncher slate/charcoal tones).
    const FREE: [u8; 3] = [70, 80, 98];
    const OTHER: [u8; 3] = crate::overlay::FG_SECONDARY;
    const UNNAMED: [u8; 3] = crate::overlay::BORDER_STRONG;

    /// A pool with less than this on the card has no row of its own.
    const ROW_LEAST: u64 = 64 << 20;

    /// The card's memory by the layer's pools, under the `VRAM` row: a bar
    /// of the pools and the free space of the layer's heaps stacked,
    /// largest first, and the memory no pool names after them, on a scale
    /// whose whole width is the larger of `budget` and `used` (or of what
    /// the pools hold), with a mark at the budget; then, largest first, a
    /// row for each of these of [`ROW_LEAST`] or more, its name in its
    /// colour and its size, with a bar of its share of the same scale
    /// under it; the smaller ones, whatever they are, in one row.
    fn memory(rows: &mut Vec<Row>, budget: u64, used: u64) {
        let a = crate::hostmem::now();
        let mut parts: Vec<(&str, u64, [u8; 3])> =
            a.largest(Place::Card).into_iter().map(|(p, bytes)| (p.name(), bytes, colour(p))).collect();
        if a.free[Place::Card as usize] > 0 {
            parts.push((larp_core::i18n::text("perf.heaps_free"), a.free[Place::Card as usize], FREE));
        }
        parts.sort_by_key(|&(_, bytes, _)| std::cmp::Reverse(bytes));
        let named = a.total(Place::Card);
        let unnamed = used.saturating_sub(named);
        let scale = budget.max(used).max(named).max(1);
        let share = |bytes: u64| (u128::from(bytes) * u128::from(u16::MAX) / u128::from(scale)) as u16;
        let meter = |parts: Vec<(u16, [u8; 3])>, mark: Option<u16>, thick: u8| Row {
            band: Band::Meter { parts, mark, thick },
            spans: Vec::new(),
        };
        let stacked = parts.iter().map(|&(_, bytes, c)| (share(bytes), c)).chain([(share(unnamed), UNNAMED)]).collect();
        rows.push(meter(stacked, Some(share(budget)), 4));
        if unnamed > 0 {
            let at = parts.iter().position(|p| p.1 < unnamed).unwrap_or(parts.len());
            parts.insert(at, (larp_core::i18n::text("perf.unnamed_vram"), unnamed, UNNAMED));
        }
        let small: u64 = parts.iter().filter(|p| p.1 < ROW_LEAST).map(|p| p.1).sum();
        parts.retain(|p| p.1 >= ROW_LEAST);
        if small > 0 {
            parts.push((larp_core::i18n::text("perf.smaller_pools"), small, OTHER));
        }
        for (name, bytes, c) in parts {
            // The remainder's name in the panel's dim tone: its colour is
            // dimmer, as its bar's place is.
            let tone = if c == UNNAMED { Tone::Dim } else { Tone::Rgb(c) };
            let spans = vec![span(0, name, tone), right(size(bytes), Tone::Text)];
            rows.push(Row { band: Band::Plain, spans });
            rows.push(meter(vec![(share(bytes), c)], None, 2));
        }
        // Read-only cached D3D12MA per-pool [capacity/holes/spare MB] summary (never runs CalculateStatistics here).
        let cached_pools = crate::texheap::cached_pool_occupancy();
        let active_pools: Vec<String> = crate::texheap::POOL_NAMES
            .into_iter()
            .zip(cached_pools)
            .filter(|&(_, [cap, _, _])| cap > 0)
            .map(|(name, [cap, holes, spare])| {
                format!("{name} {}/{}/{}", cap >> 20, holes >> 20, spare >> 20)
            })
            .collect();
        if !active_pools.is_empty() {
            rows.push(line("Heaps (MB)", active_pools.join(" "), Tone::Dim));
        }
    }

    impl WorkerState {
        fn panel(&mut self, snap: &Snapshot) -> Panel {
            let (now, mode) = (snap.now, snap.mode);
            // The title's frames: the last second's rate, large, and its
            // frame time; after the rate, in brackets, what the swap chain
            // was given while frame generation runs.
            let each = crate::dlssfg::generated_each();
            // Intel's swap chain (`crate::xefg`) shows this many pictures for each the layer presents.
            let xess = crate::xefg::status().map(|(_, shown_each)| shown_each);
            let shown = match (snap.presents.first(), snap.presents.last()) {
                (Some(&(t0, c0)), Some(&(t1, c1))) if (each > 0 || xess.is_some()) && t1 > t0 => {
                    let rate = (c1 - c0) as f64 / t1.duration_since(t0).as_secs_f64();
                    // Under AMD's swap chain only the title's own pictures
                    // are presented by the layer; the swap chain shows the
                    // generated ones besides (`crate::fsrfg::proxy`).
                    let amd = crate::fsrfg::proxy() && crate::dlssfg::running() == Some(crate::dlssfg::Generator::Fsr);
                    Some(match xess {
                        Some(shown_each) => rate * f64::from(shown_each),
                        None if amd => rate * f64::from(each + 1),
                        None => rate,
                    })
                }
                _ => None,
            };
            let (mut n, mut sum) = (0u32, 0.0f32);
            for &ms in snap.times.iter().rev() {
                if sum >= RATE_OVER_MS {
                    break;
                }
                (n, sum) = (n + 1, sum + ms);
            }
            let mut head = Vec::with_capacity(4);
            if n > 0 {
                let rate = format!("{:.0}", n as f32 * 1000.0 / sum);
                let mut after = rate.chars().count() as u16 * 2 + 1;
                head.push(span(0, rate, Tone::Heading));
                if let Some(shown) = shown {
                    let shown = format!("({shown:.0})");
                    let width = shown.chars().count() as u16;
                    head.push(span(after, shown, Tone::Rgb(GENERATED)));
                    after += width + 1;
                }
                head.push(span(after, "fps", Tone::Dim));
                head.push(right(format!("{:.1} ms", sum / n as f32), Tone::Value));
            } else {
                head.push(span(0, "-", Tone::Dim));
                head.push(span(3, "fps", Tone::Dim));
            }

            let groups = crate::cardmem::video_memory_groups();
            let [busy, copied, prep_ms] =
                [&BUSY, &COPIED, &PREP_MS].map(|v| f32::from_bits(v.load(Ordering::Relaxed)));
            let [made, loaded, making, waiting] = crate::pipeline::host_counts();
            let target = groups.map(|g| lockfree_vram_target(g[0]));
            let fps = (n > 0 && sum > 0.0).then(|| n as f32 * 1000.0 / sum);
            let (limit_label, limit_tone) = classify_bottleneck(BottleneckInput {
                vram_used: groups.map_or(0, |g| g[0][1]),
                vram_target: target.unwrap_or(0),
                vram_budget: groups.map_or(0, |g| g[0][0]),
                shared_used: groups.map_or(0, |g| g[1][1]),
                dynamic_stage: crate::cardmem::dynamic_stage(),
                pipelines_making: making.max(waiting),
                fps,
                cap_fps: crate::frame::cap_fps(),
                gpu_busy: busy,
            });
            let cpu_pct = self.cpu.sample(now);

            // Reuse scratch buffer for 1% / 0.1% lows to avoid per-refresh Vec allocations.
            self.scratch_minute.clear();
            self.scratch_minute.extend_from_slice(&snap.minute);
            self.scratch_minute.sort_by(|a, b| b.total_cmp(a));
            let slowest = &self.scratch_minute;
            let low = |share: f32| {
                let k = ((slowest.len() as f32 * share).ceil() as usize).max(1);
                slowest[..k].iter().sum::<f32>() / k as f32
            };

            // Upscaler status.
            let (dispatches, kind, [rw, rh, ow, oh]) = crate::dlss::last_upscale();
            let upscaling = self.upscales.live(dispatches, now);
            let named = |kind: u32| match kind {
                crate::dlss::DLSS => "DLSS".to_owned(),
                crate::dlss::FSR => fsr(crate::fsr::version()),
                crate::dlss::XESS => match crate::xess::version() {
                    Some(v) => format!("XeSS {v}"),
                    None => "XeSS".to_owned(),
                },
                _ => larp_core::i18n::text("perf.title_own").to_owned(),
            };
            let told = crate::dlss::told();
            let (upscaler, upscaler_tone) = match told {
                _ if upscaling => (named(kind), Tone::Rgb(GENERATED)),
                crate::dlss::OWN => (named(told), Tone::Value),
                _ => (named(told), Tone::Dim),
            };

            // Frame generation status.
            let (fg, fg_tone) = match crate::dlssfg::running() {
                // Intel's XeSS frame generation (`crate::xefg`): its version and the frames shown to each of the title's.
                _ if crate::xefg::status().is_some() => {
                    let (v, shown) = crate::xefg::status().unwrap_or_default();
                    let label = if v.is_empty() {
                        format!("XeSS FG {shown}x")
                    } else {
                        format!("XeSS FG {v} {shown}x")
                    };
                    (label, Tone::Rgb(GENERATED))
                }
                _ if crate::xefg::presents() && crate::xefg::is_requested() => {
                    ("XeSS FG (waiting)".to_owned(), Tone::Dim)
                }
                Some(crate::dlssfg::Generator::Dlss) if each > 0 => (format!("DLSS {}x", each + 1), Tone::Rgb(GENERATED)),
                Some(crate::dlssfg::Generator::Fsr) if each > 0 => {
                    (format!("{} {}x", fsr(crate::dlssfg::fsr_version_made()), each + 1), Tone::Rgb(GENERATED))
                }
                _ => (larp_core::i18n::text("menu.choice.off").to_owned(), Tone::Dim),
            };

            if mode == Mode::Compact {
                let mut rows = Vec::with_capacity(14);
                rows.push(Row {
                    band: Band::Title,
                    spans: vec![span(0, "Performance", Tone::Heading), right("F9: Details", Tone::Dim)],
                });
                rows.push(Row { band: Band::Head, spans: head });
                rows.push(Row { band: Band::Rule, spans: Vec::new() });
                if slowest.len() >= LOWS_LEAST {
                    rows.push(line(larp_core::i18n::text("perf.1pct_low"), rate_and_time(low(0.01)), Tone::Value));
                } else {
                    rows.push(line(larp_core::i18n::text("perf.1pct_low"), "-", Tone::Dim));
                }
                rows.push(line("Limit", limit_label, limit_tone));
                if !busy.is_nan() {
                    rows.push(line("GPU", format!("{busy:.0}%"), Tone::Value));
                } else {
                    rows.push(line("GPU", "--", Tone::Dim));
                }
                let cpu_compact = match (
                    cpu_pct.filter(|p| p.is_finite()),
                    prep_ms.is_finite() && prep_ms >= 0.0,
                ) {
                    (Some(cpu), _) => Some(format!("{cpu:.0}%")),
                    (None, true) => Some(format!("{prep_ms:.1} ms")),
                    (None, false) => None,
                };
                if let Some(cpu_text) = cpu_compact {
                    rows.push(line("CPU", cpu_text, Tone::Value));
                } else {
                    rows.push(line("CPU", "--", Tone::Dim));
                }
                if let Some(g) = groups {
                    let vram_tone = if g[0][1] > g[0][0] { Tone::Rgb(crate::overlay::ERR_RED) } else { Tone::Value };
                    rows.push(line("VRAM", format!("{:.1} / {:.1} GB", gb(g[0][1]), gb(g[0][0])), vram_tone));
                }
                rows.push(Row { band: Band::Rule, spans: Vec::new() });
                let upscaler_compact = if upscaling && rw > 0 && ow > 0 {
                    match mode_key(rw, ow) {
                        Some(key) => format!("{upscaler} ({})", larp_core::i18n::text(key)),
                        None => upscaler,
                    }
                } else {
                    upscaler
                };
                rows.push(line(larp_core::i18n::text("perf.upscaler"), upscaler_compact, upscaler_tone));
                rows.push(line(larp_core::i18n::text("perf.frame_gen"), fg, fg_tone));
                match crate::antilag::status() {
                    Some((true, _)) => rows.push(line("Anti-Lag 2", larp_core::i18n::text("menu.choice.on"), Tone::Now)),
                    Some((false, _)) => rows.push(line("Anti-Lag 2", "Paused (FG)", Tone::Dim)),
                    None => rows.push(line("Anti-Lag 2", larp_core::i18n::text("menu.choice.off"), Tone::Dim)),
                }
                let (rr_text, rr_tone) = ray_regen_indicator(crate::ray_regen::runtime_status());
                rows.push(line("Ray Regen", rr_text, rr_tone));
                return Panel { columns: COLUMNS, rows };
            }

            // Detailed view: full hardware, frame-time graph, memory pools, RT, and pipeline diagnostics.
            let mut rows = Vec::with_capacity(32);
            rows.push(Row {
                band: Band::Title,
                spans: vec![span(0, "Performance (Detailed)", Tone::Heading), right("F9: Hide", Tone::Dim)],
            });
            let commit = crate::host::private_bytes();
            let frame_time = if n > 0 { format!("{:.1} ms", sum / n as f32) } else { "-".to_owned() };
            rows.push(device(cpu_name(), format!("{:.1} GB  {frame_time}", gb(commit))));
            if let Some((load, used, installed)) = ram() {
                let total = format!("{:.0} GB RAM", gb(installed));
                rows.push(Row {
                    band: Band::Card,
                    spans: vec![span(0, &total, Tone::Dim), right(format!("{load}%  {:.1} GB", gb(used)), Tone::Value)],
                });
            }
            if let Some(name) = gpu_name() {
                let figures = [
                    (!busy.is_nan()).then(|| format!("{busy:.0}%")),
                    groups.map(|g| format!("{:.1} GB", gb(g[0][1]))),
                ];
                rows.push(device(name, figures.into_iter().flatten().collect::<Vec<_>>().join("  ")));
            }
            if let Some(session) = session() {
                rows.push(line(larp_core::i18n::text("perf.session"), session, Tone::Value));
            }
            rows.push(Row { band: Band::Head, spans: head });
            // The frames' times, a bar each, the top of the graph the
            // longest (at least 33.3 ms, a frame at 30 fps); one more than
            // half again as long as the median is a hitch.
            let longest = snap.times.iter().copied().fold(0.0f32, f32::max);
            self.scratch_times.clear();
            self.scratch_times.extend_from_slice(&snap.times);
            self.scratch_times.sort_by(f32::total_cmp);
            let median = self.scratch_times.get(self.scratch_times.len() / 2).copied().unwrap_or(0.0);
            let top = longest.max(1000.0 / 30.0);
            let bars = snap
                .times
                .iter()
                .map(|&ms| {
                    let tone = if ms > 2.5 * median {
                        Tone::Rgb(crate::overlay::ACCENT)
                    } else if ms > 1.5 * median {
                        Tone::Rgb(crate::overlay::ROSE_MID)
                    } else {
                        Tone::Dim
                    };
                    ((ms / top * 255.0).clamp(0.0, 255.0) as u8, tone)
                })
                .collect();
            rows.push(Row {
                band: Band::Bars(bars),
                spans: Vec::new(),
            });
            if slowest.len() >= LOWS_LEAST {
                rows.push(line(larp_core::i18n::text("perf.1pct_low"), rate_and_time(low(0.01)), Tone::Value));
                rows.push(line(larp_core::i18n::text("perf.01pct_low"), rate_and_time(low(0.001)), Tone::Value));
                rows.push(line(larp_core::i18n::text("perf.longest"), rate_and_time(slowest[0]), Tone::Dim));
            } else {
                for key in ["perf.1pct_low", "perf.01pct_low", "perf.longest"] {
                    rows.push(line(larp_core::i18n::text(key), "-", Tone::Dim));
                }
            }
            rows.push(line("Limit", limit_label, limit_tone));
            if let Some(cpu_text) = format_cpu_value(cpu_pct, prep_ms) {
                rows.push(line("CPU", cpu_text, Tone::Value));
            }
            if !busy.is_nan() {
                rows.push(line("GPU", format!("{busy:.0}%  {copied:.0} MB/frame"), Tone::Value));
            }
            rows.push(line("Commit", format!("{:.1} GB", gb(commit)), Tone::Value));
            if let (Some(g), Some(target)) = (groups, target) {
                let over = |group: [u64; 4]| if group[1] > group[0] { Tone::Rgb(crate::overlay::ERR_RED) } else { Tone::Value };
                rows.push(line("VRAM", format!("{:.1} / {:.1} / {:.1} GB", gb(g[0][1]), gb(target), gb(g[0][0])), over(g[0])));
                memory(&mut rows, g[0][0], g[0][1]);
                if g[1][1] >= 1 << 29 {
                    rows.push(line(
                        larp_core::i18n::text("perf.shared"),
                        format!("{:.1} / {:.1} GB", gb(g[1][1]), gb(g[1][0])),
                        over(g[1]),
                    ));
                }
            }
            let (builds, host_rt) = crate::rt::activity();
            let (rt, rt_tone) = match (self.rt.live(builds, now), host_rt) {
                (true, _) => ("menu.choice.on", Tone::Rgb(GENERATED)),
                (false, true) => ("perf.rt_idle", Tone::Dim),
                (false, false) => ("menu.choice.off", Tone::Dim),
            };
            rows.push(line("RT", larp_core::i18n::text(rt), rt_tone));
            let (rr_text, rr_tone) = ray_regen_indicator(crate::ray_regen::runtime_status());
            rows.push(line("Ray Regen", rr_text, rr_tone));
            rows.push(line(larp_core::i18n::text("perf.upscaler"), upscaler, upscaler_tone));
            if upscaling && rw > 0 && ow > 0 {
                let ratio = f64::from(ow) / f64::from(rw);
                let mode = match mode_key(rw, ow) {
                    Some(key) => format!("{} {ratio:.2}x", larp_core::i18n::text(key)),
                    None => format!("{ratio:.2}x"),
                };
                rows.push(line(larp_core::i18n::text("perf.mode"), mode, Tone::Value));
                rows.push(line(larp_core::i18n::text("perf.resolution"), format!("{rw}x{rh} > {ow}x{oh}"), Tone::Value));
            }
            rows.push(line(larp_core::i18n::text("perf.frame_gen"), fg, fg_tone));
            match crate::antilag::status() {
                Some((true, paced)) => {
                    rows.push(line("Anti-Lag 2", format!("{} ({paced})", larp_core::i18n::text("menu.choice.on")), Tone::Now))
                }
                Some((false, _)) => rows.push(line("Anti-Lag 2", "Paused (FG)", Tone::Dim)),
                None => rows.push(line("Anti-Lag 2", larp_core::i18n::text("menu.choice.off"), Tone::Dim)),
            }
            rows.push(line(larp_core::i18n::text("perf.pipelines"), format!("{}", made + loaded), Tone::Value));
            if waiting > 0 {
                let queued = waiting.saturating_sub(making);
                rows.push(line(
                    larp_core::i18n::text("perf.compiling"),
                    larp_core::i18n::format("perf.compiling_detail", &[&making, &queued]),
                    Tone::Rgb(crate::overlay::ACCENT_HOV),
                ));
            }
            Panel { columns: COLUMNS, rows }
        }
    }

    #[cfg(test)]
    mod tests {
        use super::{
            BottleneckInput, GENERATED, bare, classify_bottleneck, fit, format_cpu_value, fsr, mode_key,
            ray_regen_indicator,
        };
        use crate::ray_regen::RuntimeStatus;

        #[test]
        fn classify_bottleneck_prioritizes_vram_shaders_cap_and_compute_balance() {
            const GB: u64 = 1 << 30;
            let base = BottleneckInput {
                vram_used: 10 * GB,
                vram_target: 13 * GB,
                vram_budget: 14 * GB,
                shared_used: 0,
                dynamic_stage: 0,
                pipelines_making: 0,
                fps: Some(48.0),
                cap_fps: Some(60.0),
                gpu_busy: 97.0,
            };
            assert_eq!(classify_bottleneck(base).0, "GPU");
            assert_eq!(classify_bottleneck(BottleneckInput { gpu_busy: 87.0, ..base }).0, "GPU/CPU");
            assert_eq!(classify_bottleneck(BottleneckInput { gpu_busy: 80.0, ..base }).0, "CPU");
            assert_eq!(classify_bottleneck(BottleneckInput { fps: Some(59.0), ..base }).0, "FPS cap");
            assert_eq!(classify_bottleneck(BottleneckInput { pipelines_making: 2, ..base }).0, "Shaders");
            assert_eq!(classify_bottleneck(BottleneckInput { vram_used: 14 * GB + 1, ..base }).0, "VRAM!");
            assert_eq!(
                classify_bottleneck(BottleneckInput { vram_used: 13 * GB, shared_used: 2 * GB, ..base }).0,
                "VRAM!"
            );
            assert_eq!(format_cpu_value(Some(24.4), 2.36).as_deref(), Some("24%  2.4 ms/frame"));
            assert_eq!(format_cpu_value(None, 3.1).as_deref(), Some("3.1 ms/frame"));
        }

        #[test]
        fn names_lose_marks_clock_cores_and_graphics() {
            assert_eq!(bare("AMD Ryzen 5 7600 6-Core Processor          "), "AMD Ryzen 5 7600");
            assert_eq!(bare("13th Gen Intel(R) Core(TM) i7-13700K"), "Intel Core i7-13700K");
            assert_eq!(bare("Intel(R) Core(TM) i7-9700K CPU @ 3.60GHz"), "Intel Core i7-9700K");
            assert_eq!(bare("AMD Ryzen 7 5700G with Radeon Graphics"), "AMD Ryzen 7 5700G");
            assert_eq!(bare("AMD Radeon RX 7800 XT"), "AMD Radeon RX 7800 XT");
        }

        #[test]
        fn fsr_names_its_major_version() {
            assert_eq!(fsr(Some("4.0.2".to_owned())), "FSR 4 (4.0.2)");
            assert_eq!(fsr(Some("3.1.6".to_owned())), "FSR 3 (3.1.6)");
            assert_eq!(fsr(Some("unknown".to_owned())), "FSR (unknown)");
            assert_eq!(fsr(None), "FSR");
        }

        #[test]
        fn modes_by_the_render_width_on_the_grid() {
            // Render widths as `crate::dlss::render_size` makes them.
            assert_eq!(mode_key(1280, 1920), Some("menu.choice.quality"));
            assert_eq!(mode_key(1120, 1920), Some("menu.choice.balanced"));
            assert_eq!(mode_key(960, 1920), Some("menu.choice.performance"));
            assert_eq!(mode_key(640, 1920), Some("menu.choice.ultra_performance"));
            assert_eq!(mode_key(1488, 2560), Some("menu.choice.balanced"));
            assert_eq!(mode_key(848, 2560), Some("menu.choice.ultra_performance"));
            assert_eq!(mode_key(2224, 3840), Some("menu.choice.balanced"));
            assert_eq!(mode_key(736, 1280), Some("menu.choice.balanced"));
            assert_eq!(mode_key(432, 1280), Some("menu.choice.ultra_performance"));
            // 0.6 is none of the settings' modes; the full size is native.
            assert_eq!(mode_key(1152, 1920), None);
            assert_eq!(mode_key(1920, 1920), Some("menu.choice.native"));
        }

        #[test]
        fn fit_counts_wide_characters_twice() {
            assert_eq!(fit("resolution", 3), "res");
            assert_eq!(fit("分辨率", 3), "分");
            assert_eq!(fit("RT", 10), "RT");
        }

        #[test]
        fn ray_regen_indicator_formats_off_gated_standby_and_denoiser_active() {
            assert_eq!(
                ray_regen_indicator(RuntimeStatus {
                    requested: false,
                    eligible: false,
                    active: false,
                    gate_reason: Some("RDNA 4"),
                }),
                ("RR: OFF".to_owned(), super::Tone::Dim)
            );
            assert_eq!(
                ray_regen_indicator(RuntimeStatus {
                    requested: true,
                    eligible: false,
                    active: false,
                    gate_reason: Some("RT off"),
                }),
                ("RR: OFF [RT off]".to_owned(), super::Tone::Rgb(crate::overlay::ROSE_SOFT))
            );
            assert_eq!(
                ray_regen_indicator(RuntimeStatus {
                    requested: true,
                    eligible: true,
                    active: false,
                    gate_reason: None,
                }),
                ("RR: OFF [STANDBY]".to_owned(), super::Tone::Value)
            );
            assert_eq!(
                ray_regen_indicator(RuntimeStatus {
                    requested: true,
                    eligible: true,
                    active: true,
                    gate_reason: None,
                }),
                ("RR: ON [DENOISER]".to_owned(), super::Tone::Rgb(GENERATED))
            );
        }

        #[test]
        fn sampler_try_lock_is_non_blocking_when_held() {
            let guard = super::lock();
            assert!(super::try_lock().is_none());
            drop(guard);
            assert!(super::try_lock().is_some());
        }

        #[test]
        fn lockfree_vram_target_matches_cardmem_margin() {
            const GB: u64 = 1 << 30;
            let t = super::lockfree_vram_target([16 * GB, 10 * GB, 0, 0]);
            assert_eq!(t, 15 * GB);
        }
    }
}
