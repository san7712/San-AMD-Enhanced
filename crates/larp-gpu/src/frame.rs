//! Frame pacing: the title sets a frame interval and waits for each frame
//! to begin. Ours is a clock started by the first interval set, ticking
//! once per interval; the token is the frame number. Each event kind
//! (origin, vblank, flip) happens once per tick, so two waits for the same
//! kind never end on the same tick: the title polls the origin
//! with "token on time-out" (starting its next frame at once) and is paced
//! by a blocking wait for the flip before each present.
//!
//! shortcut: event offsets are ignored (every event is at the tick); tie
//! the clock to presentation if a title paces by them.
#![allow(clippy::not_unsafe_ptr_arg_deref)]

use std::cell::RefCell;
use std::sync::Mutex;
use std::sync::atomic::{AtomicU64, Ordering};
use std::time::{Duration, Instant};

use crate::object::{HRESULT, S_FALSE, S_OK, This};

/// What a wait returns when its time is up first.
const TIMEOUT: HRESULT = S_FALSE;
/// The frame-origin event: the one that starts frames and makes tokens.
const ORIGIN: u32 = 0;
/// Make the frame's token even if the wait times out (the title starts the
/// frame early).
const TOKEN_ON_TIMEOUT: u32 = 2;
const SIXTIETH: Duration = Duration::from_micros(16_667);
/// Default spin-wait margin before a frame-wait deadline (`1500 us`), absorber for
/// Windows OS wakeup jitter while preserving compatibility with `LARP_EVEN_PACING=0`,
/// FPS caps, and XeSS/FSR Frame Generation. Overridable via `LARP_FRAME_SPIN_MARGIN` (us).
pub(crate) const DEFAULT_MARGIN_US: u64 = 1_500;
pub(crate) const MAX_MARGIN_US: u64 = 4_000;

fn parse_spin_margin(raw: Option<&str>) -> Duration {
    let us = raw
        .and_then(|v| v.trim().parse::<u64>().ok())
        .unwrap_or(DEFAULT_MARGIN_US)
        .min(MAX_MARGIN_US);
    Duration::from_micros(us)
}

pub(crate) fn spin_margin() -> Duration {
    static MARGIN: std::sync::OnceLock<Duration> = std::sync::OnceLock::new();
    *MARGIN.get_or_init(|| {
        parse_spin_margin(std::env::var("LARP_FRAME_SPIN_MARGIN").ok().as_deref())
    })
}

fn sleep_spin_split_with(wait: Duration, margin: Duration) -> (Duration, Duration) {
    if wait.is_zero() {
        return (Duration::ZERO, Duration::ZERO);
    }
    if wait > margin {
        (wait - margin, margin)
    } else {
        (Duration::ZERO, wait)
    }
}

fn sleep_spin_split(wait: Duration) -> (Duration, Duration) {
    sleep_spin_split_with(wait, spin_margin())
}

/// Thread-local high-resolution waitable timer (`CreateWaitableTimerExW` with
/// `CREATE_WAITABLE_TIMER_HIGH_RESOLUTION`, Windows 10 1803+). Falls back to `None`
/// on environments that refuse it so [`sleep_until`] degrades cleanly.
struct HighResTimer(windows_sys::Win32::Foundation::HANDLE);

impl HighResTimer {
    fn open() -> Option<Self> {
        use windows_sys::Win32::System::Threading::{
            CREATE_WAITABLE_TIMER_HIGH_RESOLUTION, CreateWaitableTimerExW, TIMER_ALL_ACCESS,
        };
        // SAFETY: creating an unnamed, auto-reset high-resolution waitable timer.
        let handle = unsafe {
            CreateWaitableTimerExW(
                std::ptr::null(),
                std::ptr::null(),
                CREATE_WAITABLE_TIMER_HIGH_RESOLUTION,
                TIMER_ALL_ACCESS,
            )
        };
        if handle.is_null() { None } else { Some(Self(handle)) }
    }

    fn wait(&self, dur: Duration) -> bool {
        use windows_sys::Win32::System::Threading::{INFINITE, SetWaitableTimer, WaitForSingleObject};
        let ticks_100ns = dur.as_nanos() / 100;
        let Ok(ticks) = i64::try_from(ticks_100ns) else {
            return false;
        };
        if ticks <= 0 {
            return true;
        }
        let due = -ticks;
        // SAFETY: `self.0` is a valid waitable timer handle owned by this thread.
        unsafe {
            if SetWaitableTimer(self.0, &due, 0, None, std::ptr::null(), 0) == 0 {
                return false;
            }
            WaitForSingleObject(self.0, INFINITE) == 0
        }
    }
}

impl Drop for HighResTimer {
    fn drop(&mut self) {
        // SAFETY: `self.0` was returned by `CreateWaitableTimerExW` and is non-null.
        unsafe {
            windows_sys::Win32::Foundation::CloseHandle(self.0);
        }
    }
}

thread_local! {
    static WAIT_TIMER: RefCell<Option<Option<HighResTimer>>> = const { RefCell::new(None) };
}

/// Hybrid high-res waitable timer + tighter `spin_margin()` spin tail wait for sub-50 us pacing.
/// Never busy-spins if `deadline` is already in the past.
fn sleep_until(deadline: Instant) {
    let now = Instant::now();
    let Some(wait) = deadline.checked_duration_since(now) else {
        return;
    };
    if wait.is_zero() {
        return;
    }
    let margin = spin_margin();
    let (coarse, _) = sleep_spin_split_with(wait, margin);
    if !coarse.is_zero() {
        let waited = WAIT_TIMER.with(|cell| {
            let mut slot = cell.borrow_mut();
            let timer = slot.get_or_insert_with(HighResTimer::open);
            timer.as_ref().is_some_and(|t| t.wait(coarse))
        });
        if !waited {
            if coarse > Duration::from_millis(2) {
                std::thread::sleep(coarse - Duration::from_millis(1));
            } else {
                std::thread::sleep(wait);
                return;
            }
        }
    }
    let spin_cap = margin.max(Duration::from_micros(500)) * 2;
    let mut now = Instant::now();
    if deadline.saturating_duration_since(now) <= spin_cap {
        while now < deadline {
            std::hint::spin_loop();
            now = Instant::now();
        }
    } else if now < deadline {
        std::thread::sleep(deadline - now);
    }
}

fn sleep_then_spin(wait: Duration) {
    if wait.is_zero() {
        return;
    }
    let Some(deadline) = Instant::now().checked_add(wait) else {
        return;
    };
    sleep_until(deadline);
}

struct Clock {
    start: Instant,
    interval: Duration,
    /// The tick number at `start` (ticks go on across interval changes).
    first: u64,
}

static CLOCK: Mutex<Option<Clock>> = Mutex::new(None);
static FRAME: AtomicU64 = AtomicU64::new(0);
/// Current active frame-pacing interval in microseconds (0 before any interval
/// is set or ticked), updated lock-free alongside [`CLOCK`].
static INTERVAL_US: AtomicU64 = AtomicU64::new(0);
/// Last frame interval explicitly requested by the title via [`set_interval`], in microseconds.
static TITLE_INTERVAL_US: AtomicU64 = AtomicU64::new(0);
/// Per event kind (origin, vblank, flip), when the last blocking wait for it
/// ended, for even pacing ([`even_pacing`]).
static LAST_BEGIN: [Mutex<Option<Instant>>; 3] = [const { Mutex::new(None) }; 3];
/// When `LARP_EVEN_PACING=1` and `LARP_PACING_SMOOTH` is on, clamps only extreme
/// post-hitch rebound bursts (e.g. a `16.8 ms` double-present right after a `>45 ms` hitch)
/// without holding normal steady frames back to a trailing EMA floor.
#[derive(Default)]
struct EvenPresentFloor {
    last_sample: Option<Instant>,
    rebound_us: f64,
    cap_us: u64,
}

impl EvenPresentFloor {
    fn floor_interval(&mut self, now: Instant, cap: Duration) -> Duration {
        self.floor_interval_with(now, cap, crate::perf_flags::pacing_smooth())
    }

    fn floor_interval_with(&mut self, now: Instant, cap: Duration, smooth_on: bool) -> Duration {
        const HITCH_TRIGGER_US: f64 = 45_000.0;
        const HITCH_MAX_US: f64 = 250_000.0;
        const MAX_FLOOR_US: f64 = 75_000.0;
        const REBOUND_RATIO: f64 = 0.60;

        let cap_us_u64 = (cap.as_nanos() / 1_000).max(1) as u64;
        let cap_us = cap_us_u64 as f64;
        if self.cap_us != cap_us_u64 || !smooth_on {
            self.cap_us = cap_us_u64;
            self.rebound_us = cap_us;
            self.last_sample = Some(now);
            return cap;
        }
        let Some(prev) = self.last_sample else {
            self.rebound_us = cap_us;
            self.last_sample = Some(now);
            return cap;
        };
        let work_us = now.saturating_duration_since(prev).as_nanos() as f64 / 1_000.0;
        self.last_sample = Some(now);
        let trigger_us = HITCH_TRIGGER_US.max(cap_us * 1.5);
        self.rebound_us = if work_us > trigger_us && work_us <= HITCH_MAX_US {
            (work_us * REBOUND_RATIO).clamp(cap_us, MAX_FLOOR_US.max(cap_us))
        } else {
            cap_us
        };
        Duration::from_micros(self.rebound_us.max(cap_us).round() as u64)
    }
}

static LAST_PRESENT: Mutex<Option<Instant>> = Mutex::new(None);
static EVEN_FLOOR: Mutex<EvenPresentFloor> = Mutex::new(EvenPresentFloor {
    last_sample: None,
    rebound_us: 0.0,
    cap_us: 0,
});
static PACED_INTERVAL_US: AtomicU64 = AtomicU64::new(0);
/// When the last `LARP_PRESENT_PACING=1` present was handed to the swap chain.
static LAST_PACED_PRESENT: Mutex<Option<Instant>> = Mutex::new(None);

/// `LARP_EVEN_PACING=1`: frames begin at least one interval apart, never
/// sooner to catch up (see [`wait`]). On by default (`0`/`false`/`off` disables).
fn even_pacing() -> bool {
    static ON: std::sync::OnceLock<bool> = std::sync::OnceLock::new();
    *ON.get_or_init(|| {
        let on = !std::env::var("LARP_EVEN_PACING").is_ok_and(|v| matches!(v.trim(), "0" | "false" | "off"));
        if on {
            tracing::info!("frame pacing: even (a frame begins at least one interval after the last, never sooner to catch up)");
        }
        on
    })
}

/// Live `frame_rate` override from F10 (`larp_hle::settings::asking`, issue #219):
/// `(interval_us, until_frame)`. When the title commits a live `frame_rate` change,
/// its `frame_settings_apply_display_q` reads the previous value and calls
/// `SetFrameIntervalX` with the stale interval right before committing the new
/// block. Applying the new interval immediately and correcting any stale
/// `SetFrameIntervalX` during that commit window eliminates the 1-change lag.
static LIVE_OVERRIDE_US: AtomicU64 = AtomicU64::new(0);
static LIVE_OVERRIDE_UNTIL: AtomicU64 = AtomicU64::new(0);

/// Applies a live `frame_rate` cap from the layer's F10 settings menu immediately
/// and shields the clock against the title's stale `SetFrameIntervalX` calls
/// emitted during the same settings commit (#219).
pub fn apply_live_fps(fps: Option<u32>) {
    let Some(fps) = fps.filter(|&f| f > 0) else {
        LIVE_OVERRIDE_US.store(0, Ordering::Relaxed);
        LIVE_OVERRIDE_UNTIL.store(0, Ordering::Relaxed);
        let title_us = TITLE_INTERVAL_US.load(Ordering::Relaxed);
        if title_us > 0 {
            let interval = Duration::from_micros(title_us);
            tracing::info!(?interval, "frame interval: restored title target after clearing live frame_rate");
            set_clock_interval(interval);
        }
        return;
    };
    let us = (1_000_000u64 + u64::from(fps) / 2) / u64::from(fps);
    let until = FRAME.load(Ordering::Relaxed).saturating_add(4);
    LIVE_OVERRIDE_US.store(us, Ordering::Relaxed);
    LIVE_OVERRIDE_UNTIL.store(until, Ordering::Release);
    let interval = Duration::from_micros(us);
    tracing::info!(fps, ?interval, "frame interval: applied live frame_rate setting");
    set_clock_interval(interval);
}

fn set_clock_interval(interval: Duration) {
    // A new interval starts from now, after the last tick handed out.
    let first = LAST
        .iter()
        .map(|t| t.load(Ordering::Relaxed))
        .max()
        .unwrap_or(0);
    let mut guard = clock();
    INTERVAL_US.store(interval.as_micros().max(1) as u64, Ordering::Relaxed);
    *guard = Some(Clock {
        start: Instant::now(),
        interval,
        first,
    });
}

fn effective_interval_us(asked_us: u32) -> Duration {
    let override_us = LIVE_OVERRIDE_US.load(Ordering::Relaxed);
    if override_us != 0 && FRAME.load(Ordering::Relaxed) <= LIVE_OVERRIDE_UNTIL.load(Ordering::Acquire) {
        return Duration::from_micros(override_us);
    }
    if override_us != 0 {
        LIVE_OVERRIDE_US.store(0, Ordering::Relaxed);
    }
    match asked_us {
        0 => SIXTIETH,
        us => Duration::from_micros(u64::from(us)),
    }
}

fn clock() -> std::sync::MutexGuard<'static, Option<Clock>> {
    CLOCK.lock().unwrap_or_else(|e| e.into_inner())
}

/// Device method: a frame every `length` microseconds. The period is how
/// many intervals a frame may take to reach the display (pipeline depth),
/// not part of the rate.
pub(crate) extern "system" fn set_interval(
    _: This,
    _output: This,
    length: u32,
    _period: u32,
    _flags: u32,
) -> HRESULT {
    let title_interval = match length {
        0 => SIXTIETH,
        us => Duration::from_micros(u64::from(us)),
    };
    TITLE_INTERVAL_US.store(title_interval.as_micros().max(1) as u64, Ordering::Relaxed);
    let interval = effective_interval_us(length);
    tracing::info!(?interval, asked_us = length, "frame interval: asked by the title");
    set_clock_interval(interval);
    S_OK
}

/// Active frame-rate cap in frames per second (`None` before pacing begins).
pub(crate) fn cap_fps() -> Option<f32> {
    let us = INTERVAL_US.load(Ordering::Relaxed);
    (us > 0).then(|| 1_000_000.0 / us as f32)
}

/// The clock's interval now (a sixtieth before the title set one).
fn clock_interval() -> Duration {
    clock().as_ref().map_or(SIXTIETH, |c| c.interval)
}

fn present_wait_from(last: Option<Instant>, now: Instant, interval: Duration) -> Duration {
    last.map_or(Duration::ZERO, |prev| (prev + interval).saturating_duration_since(now))
}

fn next_present_anchor(last: Option<Instant>, now: Instant, interval: Duration) -> Instant {
    let target = last.map_or(now, |prev| prev + interval);
    if now.saturating_duration_since(target) < Duration::from_millis(1) {
        target
    } else {
        now
    }
}

fn cap_active() -> bool {
    INTERVAL_US.load(Ordering::Relaxed) > 0 && !clock_interval().is_zero()
}

/// Enforces at least `clock_interval()` since the last `Present` when even pacing
/// or an active FPS cap (`INTERVAL_US > 0`) is in effect.
/// Skipped when `LARP_PRESENT_PACING=1` is active (`before_present` handles present pacing).
pub(crate) fn pace_before_present() {
    if present_pacing() || (!even_pacing() && !cap_active()) {
        return;
    }
    let interval = clock_interval();
    if interval.is_zero() {
        return;
    }
    let floor = if even_pacing() && !(crate::dlssfg::active_or_asked() || crate::xefg::presents()) {
        let paced = PACED_INTERVAL_US.load(Ordering::Relaxed);
        Duration::from_micros(paced).max(interval)
    } else {
        interval
    };
    let deadline = {
        let last = *LAST_PRESENT.lock().unwrap_or_else(|e| e.into_inner());
        last.map(|prev| prev + floor)
    };
    if let Some(deadline) = deadline {
        sleep_until(deadline);
    }
}

/// Records completion of `Present` for [`pace_before_present`].
/// Uses even-pacing anchor + smoothed minimum interval when even pacing is enabled and FG is inactive;
/// otherwise anchors to `now` for hard FPS cap enforcement.
pub(crate) fn note_presented() {
    if present_pacing() || (!even_pacing() && !cap_active()) {
        return;
    }
    let interval = clock_interval();
    if interval.is_zero() {
        return;
    }
    let fg = crate::dlssfg::active_or_asked() || crate::xefg::presents();
    let now = Instant::now();
    let smoothed = if even_pacing() && !fg {
        let floor = EVEN_FLOOR.lock().unwrap_or_else(|e| e.into_inner()).floor_interval(now, interval);
        PACED_INTERVAL_US.store(floor.as_micros().max(1) as u64, Ordering::Relaxed);
        floor
    } else {
        PACED_INTERVAL_US.store(0, Ordering::Relaxed);
        interval
    };
    let mut last = LAST_PRESENT.lock().unwrap_or_else(|e| e.into_inner());
    *last = Some(if even_pacing() && !fg {
        next_present_anchor(*last, now, smoothed)
    } else {
        now
    });
}

/// Device method: events are scheduled at every tick.
pub(crate) extern "system" fn schedule(
    _: This,
    _kind: u32,
    _offset: u32,
    _list: *const u8,
    _flags: u32,
) -> HRESULT {
    S_OK
}

/// Frames begun so far (frame waits that ended).
pub fn current() -> u64 {
    FRAME.load(Ordering::Relaxed)
}

/// Per event kind (origin, vblank, flip and later kinds): the last tick a
/// wait for it ended on.
static LAST: [AtomicU64; 3] = [const { AtomicU64::new(0) }; 3];

fn last(kind: u32) -> &'static AtomicU64 {
    &LAST[(kind as usize).min(LAST.len() - 1)]
}

/// The next tick after now and after the last one a wait for `kind` ended
/// on (an event happens once per tick: a wait woken a little early must not
/// let the next one end on the same tick), and how long until it.
fn next_tick(kind: u32) -> (u64, Duration) {
    let mut clock = clock();
    let c = clock.get_or_insert_with(|| {
        INTERVAL_US.store(SIXTIETH.as_micros() as u64, Ordering::Relaxed);
        Clock {
            start: Instant::now(),
            interval: SIXTIETH,
            first: 0,
        }
    });
    let elapsed = c.start.elapsed().as_nanos();
    let interval = c.interval.as_nanos().max(1);
    let tick =
        (c.first + (elapsed / interval + 1) as u64).max(last(kind).load(Ordering::Relaxed) + 1);
    let at = u128::from(tick - c.first) * interval;
    (
        tick,
        Duration::from_nanos(at.saturating_sub(elapsed) as u64),
    )
}

/// Device method: blocks until the next tick (or the time-out); an origin
/// wait then hands out the new frame's token. Other events keep the token
/// the title passes. Ticks are absolute (start plus whole intervals), so
/// lateness never accumulates.
pub(crate) extern "system" fn wait(
    _: This,
    kind: u32,
    timeout_ms: u32,
    _list: *const u8,
    flags: u32,
    token: *mut u64,
) -> HRESULT {
    larp_tracy::title_thread_name("title: waits for frame events");
    let _zones = crate::submitzones::enter(crate::submitzones::Place::FrameWait);
    let origin = kind == ORIGIN;
    let (mut tick, mut wait) = next_tick(kind);
    let limit = Duration::from_millis(u64::from(timeout_ms));
    // A poll: its time is up before the clock's next tick can come.
    let _timed = crate::framewaits::call(if limit < clock_interval() {
        crate::framewaits::Call::EventPoll
    } else {
        crate::framewaits::Call::EventWait
    });
    let interval = clock_interval();
    // A blocking wait for an event that has happened since the last wait
    // for it ended (a frame took longer than a tick) ends at once, on the
    // tick that passed: sleeping on to the next one cost 17 ms of every
    // 730 ms frame (one run: "2.0 frame waits sleeping 16.8 ms"). Polls (a
    // time-out shorter than a tick) answer as before.
    // Even pacing applies to the waits that pace: blocking ones (a time-out of
    // a tick or more), of whichever kind. This title polls the origin (with
    // "token on time-out") and blocks on the flip before each present, so its
    // frames are paced by the flip wait: an origin-only rule never applied.
    let even = even_pacing() && limit >= interval;
    let last_begin = &LAST_BEGIN[(kind as usize).min(LAST_BEGIN.len() - 1)];
    if even {
        // Even pacing (`LARP_EVEN_PACING=1`): a frame begins at least one smoothed interval
        // after the last one began (preventing catch-up bursts after 45–60 ms frames).
        let effective = {
            let paced = PACED_INTERVAL_US.load(Ordering::Relaxed);
            Duration::from_micros(paced).max(interval)
        };
        let begun = *last_begin.lock().unwrap_or_else(|e| e.into_inner());
        let now = Instant::now();
        wait = begun.map_or(Duration::ZERO, |b| (b + effective).saturating_duration_since(now));
    } else if (limit >= wait || !limit.is_zero())
        && tick > last(kind).load(Ordering::Relaxed) + 1
    {
        tick -= 1;
        wait = Duration::ZERO;
    }
    crate::framewaits::slept(wait.min(limit).as_micros() as u64);
    let hr = if wait > limit {
        sleep_then_spin(limit);
        TIMEOUT
    } else {
        sleep_then_spin(wait);
        last(kind).fetch_max(tick, Ordering::Relaxed);
        if even {
            // The begin kept on the even schedule when on time (the sleep's few hundred
            // microseconds over do not add up), moved to now when late.
            let effective = {
                let paced = PACED_INTERVAL_US.load(Ordering::Relaxed);
                Duration::from_micros(paced).max(interval)
            };
            let now = Instant::now();
            let mut begun = last_begin.lock().unwrap_or_else(|e| e.into_inner());
            let target = begun.map_or(now, |b| b + effective);
            *begun = Some(if now.saturating_duration_since(target) < Duration::from_millis(2) { target } else { now });
        }
        S_OK
    };
    #[cfg(feature = "diagnostics")]
    {
        use crate::copystat::{C, add};
        add(C::PaceWaits, 1);
        add(C::PaceUs, wait.min(limit).as_micros() as u64);
    }
    // A frame begun on a time-out takes no tick: its flip still does.
    if origin && (hr == S_OK || flags & TOKEN_ON_TIMEOUT != 0) {
        // Tokens count frames (consecutive), not ticks.
        let frame = FRAME.fetch_add(1, Ordering::Relaxed) + 1;
        // The title's frame as it begins one: the origin event's new token.
        larp_tracy::frame_mark_named!("title frame (origin event)");
        crate::host::tick();
        crate::stall::start();
        crate::reflex::submit_begin();
        if !token.is_null() {
            // SAFETY: checked non-null; the title passes its token.
            unsafe { token.write(frame) };
        }
    }
    #[cfg(feature = "diagnostics")]
    tracing::trace!(
        kind,
        timeout_ms,
        flags,
        hr,
        tick,
        wait_us = wait.as_micros() as u64,
        frame = current(),
        "frame wait: returned"
    );
    hr
}

/// `LARP_PRESENT_PACING=1`: presents at least one frame interval apart,
/// measured at the swap chain's Present, never sooner to catch up after a
/// late one ([`before_present`]). Off unless set; read once.
fn present_pacing() -> bool {
    static ON: std::sync::OnceLock<bool> = std::sync::OnceLock::new();
    *ON.get_or_init(|| {
        let on = std::env::var("LARP_PRESENT_PACING").is_ok_and(|v| v.trim() == "1");
        if on {
            tracing::info!("frame pacing: at the present (presents one interval apart, never sooner to catch up)");
        }
        on
    })
}

/// Right before the swap chain's Present (`LARP_PRESENT_PACING=1`): waits
/// until one interval after the last present. The frame waits pace when a
/// frame begins; the work between that and its present varies by several
/// milliseconds a frame, and with tearing allowed (variable refresh) the
/// present is when the picture changes, so this is where the intervals are
/// made even. A late present is not followed by an early one: the schedule
/// moves to it. On time within 2 ms, the schedule is kept (the sleep's
/// overshoot does not add up).
pub(crate) fn before_present() {
    if !present_pacing() {
        return;
    }
    let interval = clock_interval();
    let mut last = LAST_PACED_PRESENT.lock().unwrap_or_else(|e| e.into_inner());
    let target = last.map(|l| l + interval);
    if let Some(target) = target {
        sleep_until(target);
    }
    let now = Instant::now();
    *last = Some(match target {
        Some(target) if now.saturating_duration_since(target) < Duration::from_millis(2) => target,
        _ => now,
    });
}

/// Device method: no statistics are kept, so none are returned.
pub(crate) extern "system" fn statistics(
    _: This,
    _token: u64,
    _kinds: u32,
    count: *mut u32,
    _out: *mut u8,
) -> HRESULT {
    if !count.is_null() {
        // SAFETY: checked non-null.
        unsafe { count.write(0) };
    }
    S_OK
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn live_fps_override_absorbs_stale_title_set_interval_during_commit() {
        let saved_frame = FRAME.load(Ordering::Relaxed);
        FRAME.store(100, Ordering::Relaxed);

        apply_live_fps(Some(60));
        assert_eq!(effective_interval_us(33_333), Duration::from_micros(16_667));
        apply_live_fps(Some(30));
        assert_eq!(effective_interval_us(16_667), Duration::from_micros(33_333));
        FRAME.store(105, Ordering::Relaxed);
        assert_eq!(effective_interval_us(25_000), Duration::from_micros(25_000));

        apply_live_fps(None);
        FRAME.store(saved_frame, Ordering::Relaxed);
    }

    #[test]
    fn present_floor_prevents_catch_up_snap_after_late_frame() {
        let interval = Duration::from_micros(33_333);
        let t0 = Instant::now();
        let anchor0 = next_present_anchor(None, t0, interval);
        assert_eq!(anchor0, t0);

        // Late frame arrives at +45 ms (>1 ms past target +33.333 ms): anchor resets to now.
        let t1_late = t0 + Duration::from_millis(45);
        let anchor1 = next_present_anchor(Some(anchor0), t1_late, interval);
        assert_eq!(anchor1, t1_late);

        // Next frame finishes quickly, 10.7 ms later: floor enforces the remaining 22.633 ms.
        let t2_early = t1_late + Duration::from_micros(10_700);
        let wait = present_wait_from(Some(anchor1), t2_early, interval);
        assert_eq!(wait, interval - Duration::from_micros(10_700));
    }

    #[test]
    fn spin_margin_defaults_to_1500us_and_clamps_to_4000us() {
        assert_eq!(parse_spin_margin(None), Duration::from_micros(1_500));
        assert_eq!(parse_spin_margin(Some("bad")), Duration::from_micros(1_500));
        assert_eq!(parse_spin_margin(Some("0")), Duration::ZERO);
        assert_eq!(parse_spin_margin(Some("1200")), Duration::from_micros(1_200));
        assert_eq!(parse_spin_margin(Some("99999")), Duration::from_micros(4_000));

        let (coarse, spin) = sleep_spin_split_with(Duration::from_millis(10), Duration::from_micros(1_500));
        assert_eq!(coarse, Duration::from_micros(8_500));
        assert_eq!(spin, Duration::from_micros(1_500));
    }

    #[test]
    fn past_deadline_never_waits_or_spins() {
        // Running at 35 FPS (~28.5 ms) under a 240 FPS cap (4.167 ms interval):
        let interval = Duration::from_micros(4_167);
        let now = Instant::now();
        let past_last = now.checked_sub(Duration::from_millis(28)).unwrap_or(now);
        assert_eq!(present_wait_from(Some(past_last), now, interval), Duration::ZERO);
        // `sleep_until` on an already-elapsed deadline returns without spinning.
        let t0 = Instant::now();
        sleep_until(past_last + interval);
        assert!(t0.elapsed() < Duration::from_millis(2));
    }

    #[test]
    fn even_present_floor_prevents_burst_after_slow_frames() {
        let cap = Duration::from_micros(16_667);
        let mut floor = EvenPresentFloor::default();
        let mut now = Instant::now();
        assert_eq!(floor.floor_interval_with(now, cap, true), cap);

        // Normal steady frames below cap (30 ms <= 45 ms) never build a trailing floor.
        for _ in 0..8 {
            now += Duration::from_millis(30);
            assert_eq!(floor.floor_interval_with(now, cap, true), cap);
        }

        // An extreme >45 ms hitch (50 ms) clamps the immediate next-frame rebound burst.
        now += Duration::from_millis(50);
        let f = floor.floor_interval_with(now, cap, true);
        assert!(f > Duration::from_millis(24), "expected rebound floor >24 ms, got {f:?}");
        assert!(f <= Duration::from_millis(75), "expected bounded floor <=75 ms, got {f:?}");
        let burst = present_wait_from(Some(now), now + Duration::from_micros(16_800), f);
        assert!(burst >= Duration::from_millis(7), "expected non-trivial wait against 16.8 ms burst, got {burst:?}");

        // As soon as a non-hitch frame arrives, floor clears back to cap immediately.
        now += Duration::from_millis(30);
        assert_eq!(floor.floor_interval_with(now, cap, true), cap);

        // Kill switch (`LARP_PACING_SMOOTH=0`) disables rebound clamping even after >45 ms hitches.
        now += Duration::from_millis(50);
        assert_eq!(floor.floor_interval_with(now, cap, false), cap);
    }
}
