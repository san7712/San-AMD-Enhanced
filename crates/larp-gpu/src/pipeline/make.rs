//! Host pipelines are made by workers, from the start on: every pipeline
//! the list of an earlier run names ([`listed`], `super::created`) and
//! every one the title creates is queued at once, and the title is kept at
//! its menu until the queue is empty ([`holding_input`]), with the count
//! across the top of the picture ([`progress`]). Translating a shader and
//! the host driver's compile take from milliseconds to seconds each, and
//! the title draws with any of its 84,000 pipelines with no word before:
//! made at the first draw, each held the title's thread for its making
//! (one run: 1,050 first uses in 19 minutes of driving, 809 made by
//! title threads).
//!
//! A draw or dispatch whose pipeline is still not made (a first run has no
//! list, and the title creates its second batch 23 s before its world)
//! asks for it ahead of the queue and waits ([`ready`]).
//!
//! A graphics pipeline made before any draw asked for it is released as
//! soon as it is made ([`Pending::make`]): what its making leaves is its
//! cached blob on disk (`super::blobs`), compiled if the host had none or
//! refused the one it had, and the first draw with it makes it again from
//! that blob, in milliseconds, on the thread that asks ([`claim`]). Kept
//! alive, each of the 95,000 held its own cache of the driver's code and
//! its SPIR-V in the host's memory for the whole run (11.7 GB resident in
//! one run, the size of the blobs on disk), for the few thousand a
//! session draws with.
//!
//! A compute pipeline is kept from its making on, as the title holds its
//! own: it creates each of its few thousand before its world. They are the
//! slowest to make again from a blob, a thread that dispatches with one not
//! made makes it itself, and a dispatch dropped meanwhile loses what later
//! passes and frames read ([`Pending::lasting`]).
//!
//! With `LARP_PIPELINE_HOLD=drawn` ([`hold_drawn`]) the title is held only
//! for the pipelines draws and dispatches of earlier runs asked for (the
//! drawn list, `LARP_KEEP_DRAWN`, and the dispatched list), queued ahead of
//! the rest ([`Queue`]'s first lane). The rest is made after the hold, beside
//! the title, by fewer workers at a lower priority ([`role`]).

use std::collections::{BTreeSet, HashMap, HashSet, VecDeque};
use std::sync::atomic::{AtomicBool, AtomicU8, AtomicU32, AtomicU64, AtomicUsize, Ordering};
use std::sync::{Arc, Condvar, Mutex, OnceLock};
use std::time::{Duration, Instant};

use super::Shader;
use super::host::{GraphicsState, HostPipeline};

/// What a host pipeline is made from, and the host pipeline once made.
pub(crate) struct Pending {
    shaders: Vec<Arc<Shader>>,
    pub(crate) graphics: Option<Box<GraphicsState>>,
    queue_state: AtomicU8,
    /// The worker making it now, as its index plus one; 0 while no worker
    /// is ([`Queue::pop`] sets it, the worker clears it when done): whose
    /// priority a thread that waits for it raises ([`boost_maker`]).
    maker: AtomicU32,
    made: OnceLock<Option<HostPipeline>>,
    /// What identifies it across runs (shader containers and state).
    key: String,
    /// The frame a draw or dispatch first asked for it in ([`first_ask`]).
    asked: AtomicU64,
    /// It was made with nothing asking for it and released
    /// ([`Pending::make`]): the title's creation of it queues it no more
    /// ([`queue`]), the first draw or dispatch with it does.
    warmed: AtomicBool,
    /// Draws and dispatches dropped while it was being made: how many, the
    /// first and the last frame ([`note_dropped`]).
    #[cfg(feature = "diagnostics")]
    dropped: Mutex<Option<(u64, u64, u64)>>,
    /// The quad mask variant of this one's pipeline ([`Pending::quad_of`]),
    /// made with its graphics state.
    base: Option<Arc<Pending>>,
    /// Queued in the first lane and not finished ([`FIRST_WAITING`]).
    first: AtomicBool,
    /// Exhausted its compile grace window once under a budgeted wait: the next
    /// ask waits in full (`crate::viking_drop`).
    dropped_once: AtomicBool,
}

// SAFETY: D3D12 objects are free-threaded; the graphics state (whose input
// elements point into its own names) is only read after creation.
unsafe impl Send for Pending {}
// SAFETY: as above.
unsafe impl Sync for Pending {}

impl Pending {
    pub(crate) fn new(shaders: Vec<Arc<Shader>>, graphics: Option<Box<GraphicsState>>) -> Pending {
        let key = key_of(shaders.iter().map(|s| (s.stage, s.hash.as_str())), graphics.as_deref());
        Pending {
            shaders,
            graphics,
            queue_state: AtomicU8::new(NOT_QUEUED),
            maker: AtomicU32::new(0),
            made: OnceLock::new(),
            key,
            asked: AtomicU64::new(u64::MAX),
            warmed: AtomicBool::new(false),
            #[cfg(feature = "diagnostics")]
            dropped: Mutex::new(None),
            base: None,
            first: AtomicBool::new(false),
            dropped_once: AtomicBool::new(false),
        }
    }

    /// What the quad mask variant of `base`'s host pipeline is made from
    /// (`super::quad_pipeline`): the same shaders and graphics state, and a key
    /// of its own.
    pub(crate) fn quad_of(base: &Arc<Pending>) -> Pending {
        Pending {
            shaders: base.shaders.clone(),
            graphics: None,
            queue_state: AtomicU8::new(NOT_QUEUED),
            maker: AtomicU32::new(0),
            made: OnceLock::new(),
            key: quad_key(&base.key),
            asked: AtomicU64::new(u64::MAX),
            warmed: AtomicBool::new(false),
            #[cfg(feature = "diagnostics")]
            dropped: Mutex::new(None),
            base: Some(base.clone()),
            first: AtomicBool::new(false),
            dropped_once: AtomicBool::new(false),
        }
    }

    /// What identifies it across runs ([`key_of`]).
    pub(crate) fn key(&self) -> &str {
        &self.key
    }

    /// Makes the host pipeline, and keeps it if it is a compute pipeline,
    /// if a draw has asked for it or if it cannot be made (which is kept
    /// as the answer); a graphics pipeline nothing has asked for is
    /// released, its blob on disk, and stands as not queued again. That
    /// choice is made under the queue's lock, where a first ask queues it
    /// ([`start`]): an ask before the choice is seen by it, and one after
    /// finds the pipeline not queued.
    fn make(&self) {
        if self.made.get().is_some() {
            return;
        }
        // The driver's compiler crashed on this pipeline before: never made,
        // without waking a worker (larp #208: amdxc64.dll).
        if is_bad_key(&self.key) {
            SKIPPED_BAD.fetch_add(1, Ordering::Relaxed);
            tracing::warn!(
                pipeline = %self.key,
                shaders = ?self.shaders,
                "pipeline: not made, the driver's compiler crashed on it before (LARP_WARM_BAD=0: the list is unread)"
            );
            let _ = self.made.set(None);
            let (lock, done) = &DONE;
            let _held = lock.lock().unwrap_or_else(|e| e.into_inner());
            done.notify_all();
            return;
        }
        if let Some(why) = left_out(&self.shaders) {
            tracing::info!(pipeline = %self.key, reason = why, "pipeline: left out");
            let _ = self.made.set(None);
            let (lock, done) = &DONE;
            let _held = lock.lock().unwrap_or_else(|e| e.into_inner());
            done.notify_all();
            return;
        }
        let host = || match &self.base {
            None => HostPipeline::new(&self.shaders, self.graphics.as_deref(), false),
            Some(base) => {
                let made = HostPipeline::new(&self.shaders, base.graphics.as_deref(), true);
                if let Some(p) = &made {
                    tracing::debug!(shaders = ?self.shaders, pixel_stage_added = p.quad_stage, "quad mask variant: made");
                    #[cfg(feature = "diagnostics")]
                    crate::draw::quad_variant_made(p.quad_stage);
                }
                made
            }
        };
        // A graphics pipeline nothing has asked for is made only for its
        // blob (released below), so not at all when its blob is there
        // already (`super::blobs::unless_on_disk` or `super::manifest`): at a
        // start after the first, the listed ones with a blob on disk are passed
        // over undescribed (no shader translation, no root signature). A draw
        // asking for it since makes it now; one asking later finds it released.
        // One a draw of an earlier run asked for is made and kept, as if
        // asked for already ([`drawn_before`]).
        let drawn = !self.computes() && drawn_before(&self.key) && can_keep_used_resident();
        let warming = !self.computes() && !drawn && self.asked.load(Ordering::Relaxed) == u64::MAX;
        let expected = if warming { super::manifest::expected(&self.key) } else { None };
        let decision = super::manifest::warm_decision(
            super::manifest::mode(),
            warming,
            expected.is_some(),
            expected.as_deref().is_some_and(super::blobs::on_disk),
        );
        let skip = decision == super::manifest::Warm::Skip;
        let warmed = warm_or_make(
            skip,
            || {
                let _ = super::blobs::take_last_name();
                let (made, passed) = super::blobs::unless_on_disk(warming, host);
                let name = super::blobs::take_last_name();
                let checked = match (decision, expected.as_deref()) {
                    (super::manifest::Warm::Verify, Some(expected)) => {
                        super::manifest::verified(&self.key, expected, name.as_deref())
                    }
                    _ => true,
                };
                if made.is_some() || passed {
                    super::manifest::note(&self.key, name);
                } else if !checked {
                    super::manifest::forget(&self.key);
                }
                (made, passed)
            },
            || self.release_if_unasked(),
            || {
                let _ = super::blobs::take_last_name();
                let made = host();
                if made.is_some() {
                    let name = super::blobs::take_last_name();
                    super::manifest::note(&self.key, name);
                }
                made
            },
        );
        let (passed_over, skipped) = passed_over_counted(skip, warmed.is_none());
        if passed_over {
            super::blobs::PASSED_OVER.fetch_add(1, Ordering::Relaxed);
            if self.first.load(Ordering::Relaxed) {
                FIRST_PASSED_OVER.fetch_add(1, Ordering::Relaxed);
            }
        }
        if skipped {
            super::manifest::SKIPPED.fetch_add(1, Ordering::Relaxed);
        }
        let Some(made) = warmed else {
            let (lock, done) = &DONE;
            let _held = lock.lock().unwrap_or_else(|e| e.into_inner());
            done.notify_all();
            return;
        };
        let compute = made.is_some() && self.computes();
        if drawn && made.is_some() {
            KEPT_DRAWN.fetch_add(1, Ordering::Relaxed);
        }
        let keep = made.is_none() || compute || drawn || {
            let _queue = QUEUE.lock().unwrap_or_else(|e| e.into_inner());
            let asked = self.asked.load(Ordering::Relaxed) != u64::MAX;
            if !asked {
                self.warmed.store(true, Ordering::Relaxed);
                self.queue_state.store(NOT_QUEUED, Ordering::Relaxed);
            }
            asked
        };
        if keep {
            let kept = if compute { &KEPT_COMPUTE } else { &KEPT_FOR_DRAWS };
            kept.fetch_add(u64::from(made.is_some()), Ordering::Relaxed);
            let _ = self.made.set(made);
        } else {
            RELEASED.fetch_add(1, Ordering::Relaxed);
            drop(made);
        }
        {
            let (lock, done) = &DONE;
            let _held = lock.lock().unwrap_or_else(|e| e.into_inner());
            done.notify_all();
        }
        #[cfg(feature = "diagnostics")]
        if let Some((count, first, last)) = self.dropped.lock().unwrap_or_else(|e| e.into_inner()).take() {
            tracing::debug!(
                count,
                first,
                last,
                shaders = %self.named(),
                "pipeline: made after draws or dispatches with it were dropped while it was being made"
            );
        }
    }

    /// Releases a passed-over warming pipeline if no draw asked for it
    /// meanwhile; returns `true` when released.
    fn release_if_unasked(&self) -> bool {
        let _queue = QUEUE.lock().unwrap_or_else(|e| e.into_inner());
        let asked = self.asked.load(Ordering::Relaxed) != u64::MAX;
        if !asked {
            self.warmed.store(true, Ordering::Relaxed);
            self.queue_state.store(NOT_QUEUED, Ordering::Relaxed);
        }
        !asked
    }

    /// Whether it is a compute pipeline.
    fn computes(&self) -> bool {
        matches!(self.shaders.as_slice(), [only] if only.stage == "compute")
    }

    /// Whether a `drawn` hold makes it before the title gets its input
    /// ([`hold_drawn`]): a graphics pipeline draws of earlier runs asked
    /// for, a compute pipeline dispatches of earlier runs asked for, and
    /// every compute pipeline while no dispatch is listed (a list of the
    /// builds before this). A dispatch with a compute pipeline not made
    /// waits for it whatever it costs (what it writes is read by later
    /// passes and frames, [`Pending::lasting`]); with the list those are
    /// the few the earlier runs did not dispatch.
    fn first_lane(&self) -> bool {
        if self.computes() {
            let dispatched = dispatched_list();
            dispatched.is_empty() || dispatched.contains(&self.key)
        } else {
            drawn_before(&self.key)
        }
    }

    /// What the host driver compiles for it, one key per shader ([`Queue::pop`]):
    /// the shared container (never freed), and the low bit for a quad mask
    /// variant's pixel stage, which is a program of its own.
    fn stage_keys(&self) -> impl Iterator<Item = usize> + '_ {
        let quad = self.base.is_some();
        self.shaders
            .iter()
            .map(move |s| Arc::as_ptr(s) as usize | usize::from(quad && s.stage == "pixel"))
    }

    /// Whether what a draw or dispatch with it would have written can be
    /// lost for good when it is dropped ([`wait_lasting`]): a dispatch's
    /// results are read by later passes and frames, and the title's
    /// decoration bake draws its characters' skin once, while it loads.
    fn lasting(&self) -> bool {
        self.computes()
            || self.shaders.iter().any(|s| crate::draw::BAKE_PIXEL_SHADERS.contains(&s.hash.as_str()))
    }

    /// Graphics state of this pipeline, following `base` for quad-mask
    /// variants whose state lives on the base pipeline.
    fn graphics_state(&self) -> Option<&GraphicsState> {
        self.graphics
            .as_deref()
            .or_else(|| self.base.as_deref().and_then(|b| b.graphics.as_deref()))
    }

    /// Whether this pipeline is a non-lasting depth-tested color world
    /// geometry pipeline that can compile asynchronously on background workers
    /// without stalling gameplay draws.
    fn is_async_geometry(&self) -> bool {
        !self.lasting()
            && self
                .graphics_state()
                .is_some_and(GraphicsState::is_depth_tested_geometry)
    }

    /// Its shaders with the title's names for them, from their containers
    /// (diagnostics).
    #[cfg(feature = "diagnostics")]
    fn named(&self) -> String {
        let named: Vec<String> = self
            .shaders
            .iter()
            .map(|s| format!("{} {} {}", s.stage, s.hash, entry_name(&s.container).unwrap_or("?")))
            .collect();
        named.join(", ")
    }
}

/// What identifies a title pipeline across runs: its shaders, by stage and
/// container hash, and all its graphics state holds.
pub(crate) fn key_of<'a>(shaders: impl Iterator<Item = (&'a str, &'a str)>, graphics: Option<&GraphicsState>) -> String {
    let mut key = blake3::Hasher::new();
    for (stage, hash) in shaders {
        key.update(stage.as_bytes());
        key.update(hash.as_bytes());
    }
    key.update(graphics.map(|g| g.describe()).unwrap_or_default().as_bytes());
    key.finalize().to_hex()[..32].to_owned()
}

/// The host pipeline [`Pending::make`] ends with for a pipeline, or `None`
/// if it was passed over for its blob and released ([`Pending::release_if_unasked`]).
fn warm_or_make<P>(
    skip: bool,
    describe: impl FnOnce() -> (Option<P>, bool),
    release: impl FnOnce() -> bool,
    make: impl FnOnce() -> Option<P>,
) -> Option<Option<P>> {
    let (made, passed) = if skip { (None, true) } else { describe() };
    if passed {
        if release() {
            return None;
        }
        return Some(make());
    }
    Some(made)
}

/// Which counters a pipeline [`warm_or_make`] passed over adds to:
/// `super::blobs::PASSED_OVER`, and `super::manifest::SKIPPED` when the warm
/// manifest passed it over (`skip`). Neither unless it was `released`.
fn passed_over_counted(skip: bool, released: bool) -> (bool, bool) {
    (released, released && skip)
}

/// The title's name of a shader (`PS_<name>_<hash>_Wrapped`), as its
/// container holds it (diagnostics).
#[cfg(feature = "diagnostics")]
fn entry_name(container: &[u8]) -> Option<&str> {
    const END: &[u8] = b"_Wrapped";
    let end = container.windows(END.len()).position(|w| w == END)? + END.len();
    let start = container[..end]
        .iter()
        .rposition(|b| !(b.is_ascii_alphanumeric() || *b == b'_'))
        .map_or(0, |i| i + 1);
    std::str::from_utf8(&container[start..end]).ok()
}

/// A draw or dispatch with `p` was dropped while it was being made
/// (diagnostics): its first such drop is said at once, with the shaders'
/// names; how many there were, and in which frames, when it is made. (The
/// frame lines' counts of drops by reason cover one second in five.)
#[cfg(feature = "diagnostics")]
pub(crate) fn note_dropped(p: &Pending) {
    let frame = crate::frame::current();
    let mut dropped = p.dropped.lock().unwrap_or_else(|e| e.into_inner());
    if let Some((count, _, last)) = dropped.as_mut() {
        *count += 1;
        *last = frame;
        return;
    }
    *dropped = Some((1, frame, frame));
    drop(dropped);
    tracing::debug!(
        frame,
        lasting = p.lasting(),
        shaders = %p.named(),
        "pipeline: a draw or dispatch dropped while it is being made (the first with this pipeline)"
    );
}

/// Why a pipeline has no host pipeline (diagnostics): its shaders that do
/// not translate, else "refused" or "being made"; `None` if it has one.
#[cfg(feature = "diagnostics")]
pub(crate) fn missing(p: &Pending) -> Option<String> {
    match p.made.get() {
        Some(Some(_)) => None,
        None => Some("being made".into()),
        Some(None) => {
            let failed: Vec<String> = p
                .shaders
                .iter()
                .filter(|s| matches!(s.translated.get(), Some(None)))
                .map(|s| format!("{} {}", s.stage, s.hash))
                .collect();
            Some(if failed.is_empty() {
                format!("refused {:?}", p.shaders)
            } else {
                failed.join(" + ")
            })
        }
    }
}

/// Graphics pipelines kept for the draws that asked for them, compute
/// pipelines (all kept), and the graphics pipelines released as soon as
/// made because nothing had asked ([`Pending::make`]).
static KEPT_FOR_DRAWS: AtomicU64 = AtomicU64::new(0);
static KEPT_COMPUTE: AtomicU64 = AtomicU64::new(0);
static RELEASED: AtomicU64 = AtomicU64::new(0);
/// Of [`KEPT_FOR_DRAWS`]: kept from their making on because a draw of an
/// earlier run asked for them ([`drawn_before`]).
static KEPT_DRAWN: AtomicU64 = AtomicU64::new(0);

/// Maximum previously-used graphics host PSOs kept resident during warmup
/// (bounded to prevent RAM bloat across thousands of unused PSOs).
const USED_RESIDENT_CAP: u64 = 5120;
/// Lower resident PSO cap for `<= 16 GiB` system RAM hosts so warmup doesn't
/// exhaust small pagefiles.
const USED_RESIDENT_CAP_SMALL_RAM: u64 = 2560;
/// Raised resident PSO cap for cards with `>= 12 GiB` reported local VRAM
/// budget so long sessions avoid late pipeline churn/drops.
const USED_RESIDENT_CAP_HIGH_VRAM: u64 = 8192;
const HIGH_VRAM_BUDGET_BYTES: u64 = 12 << 30;
const SMALL_RAM_TOTAL_BYTES: u64 = 16 << 30;
/// Minimum available physical RAM (2 GiB) required before keeping extra
/// previously-used graphics PSOs resident during warmup.
const USED_MIN_AVAILABLE_RAM: u64 = 2 << 30;
static DRAWN_VRAM_LOW: AtomicBool = AtomicBool::new(false);

fn small_ram_system() -> bool {
    static SMALL: OnceLock<bool> = OnceLock::new();
    *SMALL.get_or_init(|| {
        crate::host::total_physical_ram().is_some_and(|r| r <= SMALL_RAM_TOTAL_BYTES)
    })
}

fn default_used_resident_cap(vram_budget: Option<u64>, total_ram: Option<u64>) -> u64 {
    if total_ram.is_some_and(|r| r <= SMALL_RAM_TOTAL_BYTES) {
        USED_RESIDENT_CAP_SMALL_RAM
    } else if vram_budget.is_some_and(|b| b >= HIGH_VRAM_BUDGET_BYTES) {
        USED_RESIDENT_CAP_HIGH_VRAM
    } else {
        USED_RESIDENT_CAP
    }
}

fn parse_drawn_pipeline_limit(value: Option<&str>) -> Result<Option<u64>, String> {
    let Some(v) = value.map(str::trim) else {
        return Ok(None);
    };
    if v.is_empty()
        || ["default", "unlimited", "none"]
            .iter()
            .any(|w| v.eq_ignore_ascii_case(w))
    {
        return Ok(None);
    }
    v.parse::<u64>().map(Some).map_err(|_| v.to_owned())
}

fn used_resident_cap() -> u64 {
    static OVERRIDE: OnceLock<Option<u64>> = OnceLock::new();
    let explicit = *OVERRIDE.get_or_init(|| {
        let raw = std::env::var("LARP_DRAWN_PIPELINE_LIMIT").ok();
        match parse_drawn_pipeline_limit(raw.as_deref()) {
            Ok(limit) => limit,
            Err(bad) => {
                tracing::warn!(
                    value = %bad,
                    default = USED_RESIDENT_CAP,
                    "pipelines: LARP_DRAWN_PIPELINE_LIMIT is not a count; using default cap"
                );
                None
            }
        }
    });
    if let Some(limit) = explicit {
        return limit;
    }
    let budget = crate::cardmem::figures().filter(|f| f.budget != 0).map(|f| f.budget);
    default_used_resident_cap(budget, crate::host::total_physical_ram())
}

fn can_keep_used_resident() -> bool {
    let cap = used_resident_cap();
    let kept = KEPT_DRAWN.load(Ordering::Relaxed);
    if kept >= cap {
        return false;
    }
    let check_interval = if small_ram_system() { 16 } else { 64 };
    if kept.is_multiple_of(check_interval) {
        if let Some(f) = crate::cardmem::figures().filter(|f| f.budget != 0) {
            let was_low = DRAWN_VRAM_LOW.load(Ordering::Relaxed);
            let now_low = if !was_low {
                f.used >= f.target()
            } else {
                let margin = (f.budget / 32).min(256 << 20);
                f.used >= f.target().saturating_sub(margin)
            };
            DRAWN_VRAM_LOW.store(now_low, Ordering::Relaxed);
        }
        if crate::host::available_physical_ram().is_some_and(|a| a < USED_MIN_AVAILABLE_RAM) {
            return false;
        }
    }
    !DRAWN_VRAM_LOW.load(Ordering::Relaxed)
}

/// `LARP_KEEP_DRAWN` (default on; `0` or `off` turns it off): the graphics
/// pipelines draws ask for are listed on disk (`super::created::note_drawn`),
/// and at the next start each listed one is kept once made instead of being
/// released for its blob. Released, the first draw with it makes it again
/// from the blob on the title's thread, 1.6 to 2 ms each, some 1,450 of
/// them at a world's entry and at scene cuts (larp issue #51). Kept, each
/// holds its driver code in memory for the run. Not part of the shader
/// cache's key: the translation does not change.
fn keep_drawn() -> bool {
    static ON: OnceLock<bool> = OnceLock::new();
    *ON.get_or_init(|| {
        let on = std::env::var("LARP_KEEP_DRAWN").map_or(true, |v| v != "0" && !v.eq_ignore_ascii_case("off"));
        tracing::info!(on, "pipelines: the ones draws asked for in earlier runs kept once made (LARP_KEEP_DRAWN)");
        on
    })
}

/// Whether a draw of an earlier run asked for the graphics pipeline with
/// `key` (the list `super::created::drawn` reads once, at the first ask).
fn drawn_before(key: &str) -> bool {
    drawn_list().contains(key)
}

/// The keys of the graphics pipelines draws of earlier runs asked for
/// (empty with `LARP_KEEP_DRAWN` off), read once.
fn drawn_list() -> &'static HashSet<String> {
    static DRAWN: OnceLock<HashSet<String>> = OnceLock::new();
    DRAWN.get_or_init(|| {
        if !keep_drawn() {
            return HashSet::new();
        }
        let (drawn, session) = super::created::drawn();
        tracing::info!(
            count = drawn.len(),
            session,
            "pipelines: those draws of earlier runs asked for are kept once made"
        );
        drawn
    })
}

/// The keys of the compute pipelines dispatches of earlier runs asked for
/// (empty with `LARP_KEEP_DRAWN` off), read once.
fn dispatched_list() -> &'static HashSet<String> {
    static DISPATCHED: OnceLock<HashSet<String>> = OnceLock::new();
    DISPATCHED.get_or_init(|| if keep_drawn() { super::created::dispatched() } else { HashSet::new() })
}

/// `LARP_PIPELINE_HOLD` (`all`, the default, or `drawn`): what the title is
/// held at its menu for ([`holding_input`]) and its render phases wait for
/// ([`wait_until_all_made`]).
///
/// - `all`: every queued pipeline, the whole listed set (102,515 in one
///   run): 27 to 74 s with every cache warm (graphics pipelines with a
///   blob on disk are passed over, [`Pending::make`]). With the driver's
///   own cache empty (a new driver, another exe name) the driver compiles
///   every compute pipeline and every graphics pipeline a draw asked for
///   before; after a change to the translation (no blob on disk) every
///   pipeline is made anew, 20 to 30 minutes.
/// - `drawn`: the pipelines of the first lane ([`Pending::first_lane`]):
///   the graphics pipelines of the drawn list (about 2,200, at most 6,000)
///   and the compute pipelines dispatches of earlier runs asked for (of
///   2,682; all of them while none is listed), and what the title asks for
///   meanwhile. The rest is made after the hold, beside the title,
///   by fewer workers at a lower priority ([`role`],
///   `LARP_PIPELINE_BACKGROUND_THREADS`). A draw with one of them not made
///   yet asks for it ahead of the rest and waits for it as with `all`
///   ([`ready`]); with `LARP_PIPELINE_WAIT_MS` it is dropped for a frame
///   instead, never a draw or dispatch whose loss would last
///   ([`Pending::lasting`]).
///
/// `drawn` stands as `all` when the drawn list has fewer than
/// [`DRAWN_HOLD_MIN`] entries (a first run, `LARP_KEEP_DRAWN=0`): the world
/// would start with most of what it draws not made.
fn hold_drawn() -> bool {
    static ON: OnceLock<bool> = OnceLock::new();
    *ON.get_or_init(|| {
        if !parse_hold_drawn(std::env::var("LARP_PIPELINE_HOLD").ok().as_deref()) {
            tracing::info!("pipelines: the title is held until every queued pipeline is made (LARP_PIPELINE_HOLD=all)");
            return false;
        }
        let drawn = drawn_list().len();
        if drawn < DRAWN_HOLD_MIN {
            tracing::warn!(
                drawn,
                needed = DRAWN_HOLD_MIN,
                keep_drawn = keep_drawn(),
                "pipelines: LARP_PIPELINE_HOLD=drawn, but the drawn list is too short; the title is held until every \
                 queued pipeline is made"
            );
            return false;
        }
        let dispatched = dispatched_list().len();
        tracing::info!(
            drawn,
            dispatched,
            every_compute_pipeline = dispatched == 0,
            background_workers = background_workers(),
            "pipelines: the title is held for the pipelines draws and dispatches of earlier runs asked for, the \
             rest is made after it in the background (LARP_PIPELINE_HOLD=drawn)"
        );
        true
    })
}

/// Entries the drawn list needs for a `drawn` hold ([`hold_drawn`]).
const DRAWN_HOLD_MIN: usize = 200;

fn parse_hold_drawn(value: Option<&str>) -> bool {
    value.is_some_and(|v| v.trim().eq_ignore_ascii_case("drawn"))
}

/// `LARP_PIPELINE_BACKGROUND_THREADS` (1 to 32, default 2): the workers
/// that make the rest after a `drawn` hold ([`role`]). Beside them one
/// worker makes only what the title waits for.
fn background_workers() -> usize {
    static COUNT: OnceLock<usize> = OnceLock::new();
    *COUNT.get_or_init(|| parse_background_workers(std::env::var("LARP_PIPELINE_BACKGROUND_THREADS").ok().as_deref()))
}

fn parse_background_workers(value: Option<&str>) -> usize {
    value.and_then(|v| v.trim().parse::<usize>().ok()).map_or(BACKGROUND_WORKERS, |n| n.clamp(1, 32))
}

const BACKGROUND_WORKERS: usize = 2;

/// Each worker's own thread handle (`OpenThread`, as a number; 0: none),
/// by its index, never closed: a handle closed and its number taken again
/// would raise another thread ([`raise_maker`]).
static WORKER_THREADS: [AtomicUsize; 32] = [const { AtomicUsize::new(0) }; 32];

/// A title thread raised the worker ([`raise_maker`]): it sets its own
/// priority again before its next pipeline.
static WORKER_RAISED: [AtomicBool; 32] = [const { AtomicBool::new(false) }; 32];

/// Workers raised for a title thread that waited ([`raise_maker`]).
static RAISED: AtomicU64 = AtomicU64::new(0);

/// A draw or dispatch asks for `p`, not made yet: a worker that makes it at
/// the lowest priority (one of the rest after a `drawn` hold, taken before
/// anything asked) is raised to normal, the title thread's own, so the
/// wait is not left to the time the title's threads leave over. What is
/// asked for is never taken at the lowest priority ([`workers`]); this is
/// for what was taken before the ask. The worker may have gone on to its
/// next pipeline meanwhile, which then has the raise; it sets its own
/// priority again before the one after ([`WORKER_RAISED`]).
fn raise_maker(p: &Pending) {
    boost_maker(p);
}

/// What a pipeline worker makes ([`role`]).
#[derive(Clone, Copy, PartialEq, Eq, Debug)]
enum Role {
    /// Anything queued.
    Any,
    /// What the title asks for, and the first lane: not the rest.
    Foreground,
    /// Nothing: the worker ends.
    Leave,
}

/// What worker `index` of `workers` makes: anything while the title is
/// held, and with an `all` hold. After a `drawn` hold (`after_drawn`) worker
/// 0 makes only what the title asks for and the first lane, so a draw that
/// waits finds a worker free; the next `background` make the rest too (at a
/// lower priority, `workers`); the others end. A single worker makes
/// anything.
fn role(index: usize, workers: usize, background: usize, after_drawn: bool) -> Role {
    if !after_drawn || workers < 2 {
        return Role::Any;
    }
    match index {
        0 => Role::Foreground,
        i if i <= background => Role::Any,
        _ => Role::Leave,
    }
}

/// Signalled whenever a worker has made a pipeline.
static DONE: (Mutex<()>, Condvar) = (Mutex::new(()), Condvar::new());

/// Waiting allowed per title frame, over all threads.
const WAIT_BUDGET: Duration = Duration::from_millis(500);

/// Pipelines queued and not made yet.
static WAITING: AtomicU64 = AtomicU64::new(0);

/// Pipelines queued and not made yet (for the frame line).
pub(crate) fn waiting() -> u64 {
    WAITING.load(Ordering::Relaxed)
}

/// The host pipeline if it is made (or is made within the frame's budget);
/// queues it on first use.
pub(crate) fn ready(p: &Arc<Pending>) -> Option<&HostPipeline> {
    let frame = crate::frame::current();
    if p.asked.load(Ordering::Relaxed) == u64::MAX
        && p.asked.compare_exchange(u64::MAX, frame, Ordering::Relaxed, Ordering::Relaxed).is_ok()
    {
        if let Some(base) = &p.base {
            // The next start makes the variant with its pipeline ([`listed`]).
            super::created::note_quad(&base.key);
        }
        // The next start keeps it once made ([`drawn_before`]); a `drawn`
        // hold makes it first ([`Pending::first_lane`]).
        if keep_drawn() {
            if p.computes() {
                super::created::note_dispatched(&p.key);
            } else {
                super::created::note_drawn(&p.key);
            }
        }
    }
    if p.made.get().is_none() {
        if quad_wait_skips(p.lasting(), p.base.is_some(), quad_variant_waits()) {
            // `quad_mask` variant: `draw::State::quad_pipeline` seamlessly falls
            // back to the base pipeline while workers compile the variant.
            start(p, REQUESTED);
            return None;
        }
        start(p, REQUESTED);
        raise_maker(p);
        let cull = p.shaders.iter().any(|s| s.cull) && crate::cullfirst::on();
        let screen_pass = p
            .graphics
            .as_deref()
            .or_else(|| p.base.as_ref().and_then(|b| b.graphics.as_deref()))
            .is_some_and(GraphicsState::screen_pass);
        if !p.lasting() && !p.computes() && !cull && !screen_pass && !holding_input() && compile_async() {
            return None;
        }
        if !p.lasting()
            && !cull
            && !screen_pass
            && !p.dropped_once.load(Ordering::Relaxed)
            && let Some(budget) = pipeline_wait_budget()
        {
            wait_budgeted(p, frame, budget);
            if p.made.get().is_none() && crate::viking_drop::over(Arc::as_ptr(p) as usize) {
                // This pipeline has exhausted its compile grace window;
                // the next ask waits in full so an unknown one-time draw
                // can never be lost forever.
                p.dropped_once.store(true, Ordering::Relaxed);
            }
        } else if waits_for_all() {
            if !p.is_async_geometry() || wait_all_graphics() {
                wait_for(p, frame);
            }
        } else {
            wait(p, frame);
            if p.made.get().is_none() && p.lasting() && p.asked.load(Ordering::Relaxed) == frame {
                wait_lasting(p, frame);
            }
        }
    }
    p.made.get()?.as_ref()
}

/// `LARP_WAIT_PIPELINES=1` forces synchronous waits even on depth-tested
/// color world geometry PSOs during `waits_for_all()`.
fn wait_all_graphics() -> bool {
    static ON: OnceLock<bool> = OnceLock::new();
    *ON.get_or_init(|| std::env::var_os("LARP_WAIT_PIPELINES").is_some_and(|v| v == "1"))
}

/// A quad mask variant that is not lasting is never waited for unless
/// `LARP_QUAD_VARIANT_WAIT=1`: its draw falls back seamlessly to the base
/// pipeline meanwhile (`draw::State::quad_pipeline`).
fn quad_wait_skips(lasting: bool, is_quad_variant: bool, quad_variant_waits: bool) -> bool {
    !lasting && is_quad_variant && !quad_variant_waits
}

fn quad_variant_waits() -> bool {
    static ON: OnceLock<bool> = OnceLock::new();
    *ON.get_or_init(|| {
        let on = std::env::var("LARP_QUAD_VARIANT_WAIT").as_deref() == Ok("1");
        if on {
            tracing::info!("pipelines: draws wait for their quad mask variant being made (LARP_QUAD_VARIANT_WAIT)");
        }
        on
    })
}

/// Opt-in (`LARP_COMPILE_ASYNC=1`): in-world non-lasting graphics pipelines
/// compile asynchronously on background workers without blocking draws.
fn compile_async() -> bool {
    static ON: OnceLock<bool> = OnceLock::new();
    *ON.get_or_init(|| {
        let on = std::env::var("LARP_COMPILE_ASYNC").ok().is_some_and(|v| {
            matches!(v.trim().to_ascii_lowercase().as_str(), "1" | "on" | "true" | "yes")
        });
        if on {
            tracing::info!(
                "pipelines: in-world non-lasting graphics PSOs compile asynchronously without blocking draws (LARP_COMPILE_ASYNC)"
            );
        }
        on
    })
}

fn parse_wait_budget(raw: Option<&str>) -> Option<Duration> {
    let ms = raw?.trim().parse::<u64>().ok()?;
    (ms > 0).then(|| Duration::from_millis(ms))
}

/// Opt-in per-frame wait budget (`LARP_PIPELINE_WAIT_MS=<ms>`) for
/// non-lasting graphics pipelines. Unset or 0 keeps the default wait path.
fn pipeline_wait_budget() -> Option<Duration> {
    static BUDGET: OnceLock<Option<Duration>> = OnceLock::new();
    *BUDGET.get_or_init(|| {
        let budget = parse_wait_budget(
            crate::viking_drop::budget(std::env::var("LARP_PIPELINE_WAIT_MS").ok()).as_deref(),
        );
        if let Some(d) = budget {
            tracing::info!(
                budget_ms = d.as_millis() as u64,
                "pipelines: graphics pipelines use per-frame worker wait budget (LARP_PIPELINE_WAIT_MS)"
            );
        }
        budget
    })
}

/// Whether a draw or dispatch whose pipeline is being made waits for it,
/// however long that takes: nothing is dropped for a pipeline that is
/// being made. On where the title's watchdog can be fed
/// ([`feed_watchdog_at`]: this build of the title); otherwise the frame's
/// budget ([`wait`]) and the waits past it ([`wait_lasting`]).
///
/// Two cold runs dropped the first frames of work the title
/// sets up once and then carries from frame to frame (hair strands, the
/// sky's and the lights' caches), and stayed wrong minutes after every
/// pipeline was made (hair broken, the scene darker); a warm run,
/// same build, dropped almost nothing and was right. A warm run's late
/// pipeline is rare (18 first drops in all of it) and costs one load or
/// compile (a tenth of a second mostly; graphics ones are made on the
/// waiting thread), so it is waited for too.
fn waits_for_all() -> bool {
    static ON: OnceLock<bool> = OnceLock::new();
    *ON.get_or_init(|| {
        let on = HEARTBEAT.load(Ordering::Relaxed) != 0;
        tracing::info!(
            on,
            "pipelines: draws and dispatches wait for every pipeline being made, however long (where the title's \
             watchdog is fed)"
        );
        on
    })
}

/// The title's watchdog heartbeat (0: not known for this build).
static HEARTBEAT: AtomicUsize = AtomicUsize::new(0);

/// The title's watchdog heartbeat is at `at` (`larp_loader::watchdog_heartbeat`).
pub(crate) fn feed_watchdog_at(at: usize) {
    HEARTBEAT.store(at, Ordering::Relaxed);
    feeder();
}

/// Whether the watchdog is fed for the whole run and not only while a title
/// thread waits for a pipeline: with GPU-based validation on
/// (`LARP_D3D12_GBV` with the debug layer; `crate::host`). Validation
/// patches every shader, a pipeline's first use then takes a third of a
/// second to a second with no title thread in [`wait_for`], and the
/// world's first frame outlasts the watchdog's 30 seconds (one run
/// was ended by the watchdog). A frame's time under validation
/// says nothing the watchdog should judge.
fn feeds_always() -> bool {
    static ON: OnceLock<bool> = OnceLock::new();
    *ON.get_or_init(|| {
        std::env::var_os("LARP_D3D12_DEBUG").is_some()
            && std::env::var_os("LARP_D3D12_GBV").is_some()
    })
}

/// Title threads waiting in [`wait_for`] now.
static IN_WAIT: AtomicU64 = AtomicU64::new(0);

/// A stretch of time in which title threads waited for pipelines
/// ([`wait_for`]), from the first wait to the last one's end with less
/// than a second between waits.
struct Episode {
    began: Instant,
    frame: u64,
    /// Library loads and compiles so far when it began, and those made by
    /// title threads ([`MADE_HERE`]).
    made: u64,
    here: u64,
    waits: u64,
    longest: Duration,
    /// When the last wait ended (`None` while one is under way).
    ended: Option<Instant>,
    /// When it was last said while under way ([`tell_episode`]).
    told: Option<Instant>,
}

static EPISODE: Mutex<Option<Episode>> = Mutex::new(None);

/// Library loads and compiles so far.
fn made_so_far() -> u64 {
    super::blobs::MADE.load(Ordering::Relaxed) + super::blobs::LOADED.load(Ordering::Relaxed)
}

/// Episodes under a second, and their milliseconds (said in the
/// "host pipelines: all made" line).
static SHORT: [AtomicU64; 2] = [const { AtomicU64::new(0) }; 2];

/// Waits for `p` until it is made: on this thread if no worker has taken
/// it, else until the worker is done. The watchdog is fed meanwhile
/// ([`feeder`]).
///
/// A compute pipeline is made here too, not put at the front of the queue
/// for a worker: in one cold run a thread that waited hid the title's next
/// dispatch, so one pipeline was made at a time (240 compute
/// pipelines, one or two in flight, 7 of the 8 workers idle). With every
/// pipeline queued at creation ([`created`]) the workers are all busy, and
/// a pipeline put at the front waited for one of them to come free; made
/// here, the title's next need is a compiler of its own beside the
/// workers. (The budgeted waits leave compute to the workers: a compile
/// can take many seconds, and those waits can end.)
fn wait_for(p: &Arc<Pending>, frame: u64) {
    let _zone = larp_tracy::zone!("pipeline: wait until made");
    feeder();
    if IN_WAIT.fetch_add(1, Ordering::Relaxed) == 0 {
        let mut episode = EPISODE.lock().unwrap_or_else(|e| e.into_inner());
        match episode.as_mut() {
            Some(e) => e.ended = None,
            None => {
                *episode = Some(Episode {
                    began: Instant::now(),
                    frame,
                    made: made_so_far(),
                    here: MADE_HERE.load(Ordering::Relaxed),
                    waits: 0,
                    longest: Duration::ZERO,
                    ended: None,
                    told: None,
                })
            }
        }
    }
    let started = Instant::now();
    let here = claim(p);
    if here {
        let _noted = crate::stall::doing(crate::stall::Doing::PipelineMake, frame);
        make_here(p);
    } else {
        let _noted = crate::stall::doing(crate::stall::Doing::PipelineWait, frame);
        if p.made.get().is_none() {
            boost_maker(p);
            let (lock, done) = &DONE;
            let mut held = lock.lock().unwrap_or_else(|e| e.into_inner());
            let mut said = Duration::from_secs(60);
            while p.made.get().is_none() {
                held = done.wait_timeout(held, Duration::from_secs(1)).unwrap_or_else(|e| e.into_inner()).0;
                if started.elapsed() >= said {
                    said *= 2;
                    tracing::warn!(
                        s = started.elapsed().as_secs(),
                        being_made = waiting(),
                        shaders = ?p.shaders,
                        "pipeline: a draw or dispatch is still waiting for it"
                    );
                }
            }
        }
    }
    let waited = started.elapsed();
    if long_in_play(waited, holding_input()) {
        // Said for the first 16 and then at each power of two: which pipeline
        // a frame of the world stood for, and whether this thread made it.
        static SAID: AtomicU64 = AtomicU64::new(0);
        let nth = SAID.fetch_add(1, Ordering::Relaxed) + 1;
        if nth <= 16 || nth.is_power_of_two() {
            tracing::info!(
                ms = waited.as_millis() as u64,
                made_by_this_thread = here,
                compute = p.computes(),
                lasting = p.lasting(),
                shaders = ?p.shaders,
                nth,
                "pipeline: a draw or dispatch waited for its pipeline in play"
            );
        }
    }
    let mut episode = EPISODE.lock().unwrap_or_else(|e| e.into_inner());
    if let Some(e) = episode.as_mut() {
        e.waits += 1;
        e.longest = e.longest.max(waited);
        if IN_WAIT.fetch_sub(1, Ordering::Relaxed) == 1 {
            e.ended = Some(Instant::now());
        }
    } else {
        IN_WAIT.fetch_sub(1, Ordering::Relaxed);
    }
}

/// A wait for a pipeline long enough to be seen as a hitch.
const LONG_WAIT: Duration = Duration::from_millis(250);

/// Whether a wait of `waited` is said in the log ([`wait_for`]): a long one
/// once the title has its input (while it is held at its menu every draw
/// waits for the pipelines being made, and the count across the top says so).
fn long_in_play(waited: Duration, holding: bool) -> bool {
    !holding && waited >= LONG_WAIT
}

/// Ends the episode if no wait is under way and the last ended a second
/// ago or more: said in a line if it took a second or more.
fn end_episode() {
    let mut episode = EPISODE.lock().unwrap_or_else(|e| e.into_inner());
    let Some(e) = episode.as_ref() else { return };
    let Some(ended) = e.ended else { return };
    if IN_WAIT.load(Ordering::Relaxed) != 0 || ended.elapsed() < Duration::from_secs(1) {
        return;
    }
    let took = ended.duration_since(e.began);
    if took >= Duration::from_secs(1) {
        tracing::debug!(
            frames_begun_meanwhile = crate::frame::current().saturating_sub(e.frame),
            first_frame = e.frame,
            s = format_args!("{:.1}", took.as_secs_f64()),
            pipelines_made_meanwhile = made_so_far().saturating_sub(e.made),
            made_by_title_threads = MADE_HERE.load(Ordering::Relaxed).saturating_sub(e.here),
            waits = e.waits,
            longest_s = format_args!("{:.1}", e.longest.as_secs_f64()),
            still_being_made = waiting(),
            "pipelines: title threads waited for pipelines being made"
        );
    } else {
        SHORT[0].fetch_add(1, Ordering::Relaxed);
        SHORT[1].fetch_add(took.as_millis() as u64, Ordering::Relaxed);
    }
    *episode = None;
}

/// Says an episode under way every 30 s (its end is said by
/// [`end_episode`]; in one run it never ended, and no single wait reached
/// the minute that [`wait_for`] warns at): how long so far, the pipelines
/// made meanwhile (by anyone: loaded or compiled), and who is making what.
fn tell_episode() {
    const EVERY: Duration = Duration::from_secs(30);
    let mut episode = EPISODE.lock().unwrap_or_else(|e| e.into_inner());
    let Some(e) = episode.as_mut() else { return };
    if e.told.unwrap_or(e.began).elapsed() < EVERY {
        return;
    }
    e.told = Some(Instant::now());
    let workers = WORKERS.load(Ordering::Relaxed);
    let busy = BUSY.load(Ordering::Relaxed);
    tracing::debug!(
        s = e.began.elapsed().as_secs(),
        first_frame = e.frame,
        frames_begun_meanwhile = crate::frame::current().saturating_sub(e.frame),
        pipelines_made_meanwhile = made_so_far().saturating_sub(e.made),
        made_by_title_threads = MADE_HERE.load(Ordering::Relaxed).saturating_sub(e.here),
        waits_ended = e.waits,
        title_threads_waiting = IN_WAIT.load(Ordering::Relaxed),
        title_threads_making = HERE_NOW.load(Ordering::Relaxed),
        workers_making = busy,
        workers_idle = workers.saturating_sub(busy),
        being_made = waiting(),
        "pipelines: title threads are waiting for pipelines being made (every 30 s while it lasts)"
    );
}

/// Starts, once, the thread that feeds the title's watchdog twice a second
/// while pipelines are queued or being made ([`WAITING`]) or a title thread
/// waits for one, or all the time ([`feeds_always`]) (its heartbeat changes,
/// as when the title advances: the watchdog ends the title after 30 seconds
/// without a change), and ends the wait episodes ([`end_episode`]).
///
/// While the queue is not empty, and not only while a title thread waits
/// in here: at its start the title maps its memory pool for some hundred
/// frames' worth of time without ending a frame, in no call of ours, and
/// that stretch grows with what the workers compile beside it (2.3 s with
/// every pipeline loaded from its blob in one run; with the blobs refused
/// and compiled anew, 88 s in another, and three more were ended by
/// the watchdog 30 s into it with no wait of ours under way).
fn feeder() {
    static STARTED: std::sync::Once = std::sync::Once::new();
    STARTED.call_once(|| {
        let spawned = std::thread::Builder::new().name("larp-watchdog-feed".into()).spawn(|| {
            let mut fed = false;
            loop {
                std::thread::sleep(Duration::from_millis(500));
                let at = HEARTBEAT.load(Ordering::Relaxed);
                if at != 0
                    && (queue_feeds()
                        || IN_WAIT.load(Ordering::Relaxed) != 0
                        || AT_PHASES.load(Ordering::Relaxed)
                        || feeds_always())
                {
                    // SAFETY: the heartbeat of this build of the title
                    // (`larp_loader::watchdog_heartbeat`), an aligned
                    // 8-byte value in its mapped data; the title only
                    // stores times there and compares them.
                    unsafe { (*(at as *const AtomicU64)).fetch_add(1, Ordering::Relaxed) };
                    FEEDS.fetch_add(1, Ordering::Relaxed);
                    if !fed {
                        fed = true;
                        if feeds_always() {
                            tracing::info!("title's watchdog: fed for the whole run (GPU-based validation is on)");
                        } else {
                            tracing::info!("title's watchdog: fed while pipelines are being made");
                        }
                    }
                }
                end_episode();
                tell_episode();
            }
        });
        if let Err(e) = spawned {
            tracing::warn!(error = %e, "title's watchdog: no thread to feed it");
        }
    });
}

/// Times the watchdog was fed ([`feeder`]).
static FEEDS: AtomicU64 = AtomicU64::new(0);

/// Whether the queue feeds the watchdog ([`feeder`]): while anything is
/// queued or being made; after a `drawn` hold ([`hold_drawn`]) while the
/// first lane has any, not for the rest: that is made beside a world that
/// advances, for minutes in which a title that stalls would not be ended
/// by its watchdog (a title thread that waits for one of the rest feeds it,
/// [`IN_WAIT`]).
fn queue_feeds() -> bool {
    if DRAWN_RELEASED.load(Ordering::Relaxed) {
        FIRST_WAITING.load(Ordering::Relaxed) != 0
    } else {
        WAITING.load(Ordering::Relaxed) != 0
    }
}

/// The waits past the frame's budget ([`wait_lasting`]) go only to work
/// the title asks for once (as first made they did not):
///
/// - Only in the frame a pipeline is first asked for. A program the title
///   runs every frame asks again in the next one and loses one frame's
///   output; one it runs once has no next frame. At world entry in one cold run
///   753 pipelines' lasting work and 562 others
///   were dropped in one frame; "made after drops" showed most of them
///   running every frame (CS_ComputeImposterTransform: 16,294 dispatches
///   dropped over 54 frames), and 15 of the 17 waits were lost, at
///   4 s a frame, until the 60 s the run had were gone.
/// - The pipeline waited for goes to the front of the queue: it waited
///   behind the 1,145 asked for before it, which a 4 s wait cannot outlast.
/// - In place of 60 s per run: waits bank a quarter of the time that
///   passes, up to this, so later once-work (a character baked as it
///   streams in) still finds some, and frames are held for no more than a
///   quarter of any long stretch.
const LASTING_BANK: Duration = Duration::from_secs(8);

/// Puts `p`, asked for and not taken by a worker yet, at the front of the queue.
fn bump(p: &Arc<Pending>) {
    let mut queue = QUEUE.lock().unwrap_or_else(|e| e.into_inner());
    if p.queue_state.load(Ordering::Relaxed) == REQUESTED {
        // The entry further back is passed over once a worker has taken it.
        queue.requested.push_front(p.clone());
    }
}

/// A draw or dispatch keeps what it would write when its pipeline is still
/// being made:
///
/// - A graphics pipeline no worker has taken yet is made by the title's
///   thread that waits for it, within the frame's wait ([`wait`]), not
///   behind the queued ones. In one run the workers were
///   at the compute programs a change had made new (1,757 queued), and the
///   decoration bake's first draw (`PS_BakeDecorations`) waited
///   its 500 ms for one of them to come free and was dropped: its pipeline
///   was made 0.8 s after its first bind, the driver's part in 11 ms.
///   Graphics pipelines took a driver at most 2.1 s in those runs
///   (90% under 0.45 s); compute pipelines up to 14 s (90% under 2.6 s),
///   and are left to the workers.
/// - A draw or dispatch whose loss lasts ([`Pending::lasting`]) waits on
///   past the frame's wait ([`wait_lasting`]).
///
/// Takes `p` from the queue for the calling thread to make, if it is queued
/// and no worker has taken it ([`Queue::pop`] passes it over then); whether
/// it did.
fn claim(p: &Pending) -> bool {
    let _queue = QUEUE.lock().unwrap_or_else(|e| e.into_inner());
    let state = p.queue_state.load(Ordering::Relaxed);
    if state != QUEUED && state != REQUESTED {
        return false;
    }
    p.queue_state.store(MAKING, Ordering::Relaxed);
    true
}

/// Makes `p` on this thread ([`claim`]ed): counted as a worker counts it,
/// and the last one made says the queue ran out as a worker would (in one run
/// title threads made the last ones of world entry, and the "all
/// made" line after it never came).
fn make_here(p: &Pending) {
    HERE_NOW.fetch_add(1, Ordering::Relaxed);
    p.make();
    HERE_NOW.fetch_sub(1, Ordering::Relaxed);
    MADE_HERE.fetch_add(1, Ordering::Relaxed);
    finished(p);
}

/// Pipelines made by the title's threads that waited for them ([`claim`]).
static MADE_HERE: AtomicU64 = AtomicU64::new(0);
/// Title threads making a pipeline now ([`make_here`]), workers making one
/// now, and workers started ([`workers`]).
static HERE_NOW: AtomicU64 = AtomicU64::new(0);
static BUSY: AtomicU64 = AtomicU64::new(0);
static WORKERS: AtomicU64 = AtomicU64::new(0);

/// Pipelines being made now, by workers and by title threads.
pub(crate) fn making_now() -> u64 {
    BUSY.load(Ordering::Relaxed) + HERE_NOW.load(Ordering::Relaxed)
}

/// What all of a frame's waits past its budget may take ([`wait_lasting`]).
const LASTING_FRAME: Duration = Duration::from_secs(4);

/// Waits on for `p` after the frame's budget ([`wait`]) when what its draw
/// or dispatch writes would be lost for good: up to [`LASTING_FRAME`] for
/// all of a frame's such waits together, and what is banked
/// ([`LASTING_BANK`]), so no frame is held anywhere near the title's watchdog (about 30 s
/// without its main thread advancing, `larp-loader` `hooks`). A compute
/// pipeline is waited for, not made here: one can take a driver many
/// seconds, and a wait can end.
fn wait_lasting(p: &Arc<Pending>, frame: u64) {
    let _zone = larp_tracy::zone!("pipeline: wait past the frame's budget");
    /// The frame `frame_spent` is of; what was taken of it; what is
    /// banked ([`LASTING_BANK`]) and when that was last counted.
    struct Spent {
        frame: u64,
        frame_spent: Duration,
        bank: Option<(Duration, Instant)>,
    }
    static SPENT: Mutex<Spent> = Mutex::new(Spent {
        frame: u64::MAX,
        frame_spent: Duration::ZERO,
        bank: None,
    });
    let left = {
        let mut spent = SPENT.lock().unwrap_or_else(|e| e.into_inner());
        if spent.frame != frame {
            (spent.frame, spent.frame_spent) = (frame, Duration::ZERO);
        }
        let now = Instant::now();
        let (banked, at) = spent.bank.unwrap_or((LASTING_BANK, now));
        let room = (banked + now.duration_since(at) / 4).min(LASTING_BANK);
        spent.bank = Some((room, now));
        let left = LASTING_FRAME.saturating_sub(spent.frame_spent).min(room);
        spent.frame_spent += left;
        if let Some((banked, _)) = spent.bank.as_mut() {
            *banked = banked.saturating_sub(left);
        }
        left
    };
    if left.is_zero() {
        return;
    }
    let started = Instant::now();
    if !p.computes() && claim(p) {
        make_here(p);
    } else {
        bump(p);
        until_made(p, left);
    }
    let waited = started.elapsed().min(left);
    {
        let mut spent = SPENT.lock().unwrap_or_else(|e| e.into_inner());
        if spent.frame == frame {
            spent.frame_spent = spent.frame_spent.saturating_sub(left - waited);
        }
        if let Some((banked, _)) = spent.bank.as_mut() {
            *banked = (*banked + (left - waited)).min(LASTING_BANK);
        }
    }
    let kept = p.made.get().is_some();
    static ONCE: std::sync::Once = std::sync::Once::new();
    ONCE.call_once(|| {
        tracing::debug!(
            frame,
            ms = waited.as_millis() as u64,
            kept,
            "pipeline: a draw or dispatch whose loss would last waited for it past the frame's budget (the first)"
        );
    });
    KEPT[usize::from(!kept)].fetch_add(1, Ordering::Relaxed);
    KEPT_MS.fetch_add(waited.as_millis() as u64, Ordering::Relaxed);
}

/// Waits past the frames' budgets ([`wait_lasting`]) that ended with the
/// pipeline made, and those that did not; and their milliseconds.
static KEPT: [AtomicU64; 2] = [const { AtomicU64::new(0) }; 2];
static KEPT_MS: AtomicU64 = AtomicU64::new(0);

/// Waits until `p` is made or `left` has passed.
fn until_made(p: &Pending, left: Duration) {
    if p.made.get().is_some() {
        return;
    }
    boost_maker(p);
    let started = Instant::now();
    let (lock, done) = &DONE;
    let mut held = lock.lock().unwrap_or_else(|e| e.into_inner());
    while p.made.get().is_none() {
        let rest = left.saturating_sub(started.elapsed());
        if rest.is_zero() {
            break;
        }
        held = done.wait_timeout(held, rest).unwrap_or_else(|e| e.into_inner()).0;
    }
}

/// The key of the quad mask variant of the pipeline with `key`.
fn quad_key(key: &str) -> String {
    blake3::hash(format!("{key} quad mask").as_bytes()).to_hex()[..32].to_owned()
}

/// Title pipelines by key: the title's creation of one the list named
/// gets the one queued or made already, and so does a second creation of
/// the same.
static SHARED: Mutex<Option<HashMap<String, Arc<Pending>>>> = Mutex::new(None);

/// The one pipeline with `p`'s key.
pub(crate) fn shared(p: Pending) -> Arc<Pending> {
    let mut shared = SHARED.lock().unwrap_or_else(|e| e.into_inner());
    shared.get_or_insert_with(HashMap::new).entry(p.key.clone()).or_insert_with(|| Arc::new(p)).clone()
}

/// Hands `p` to the workers unless it is queued or made, or one of its
/// shaders is skipped (`LARP_SKIP_PIPELINES`).
fn queue(p: &Arc<Pending>) {
    // One made and released already has its blob: its first draw makes it.
    if p.warmed.load(Ordering::Relaxed) {
        return;
    }
    if super::skipped_shader(&p.shaders).is_none() && !p.shaders.is_empty() {
        start(p, QUEUED);
    }
}

/// At the title's creation of a pipeline: the one with its key, queued for
/// the workers. The first creation starts the listed ones ([`listed`]).
pub(crate) fn created(p: Pending) -> Arc<Pending> {
    static LISTED: std::sync::Once = std::sync::Once::new();
    LISTED.call_once(listed);
    CREATED[usize::from(p.computes())].fetch_add(1, Ordering::Relaxed);
    let p = shared(p);
    queue(&p);
    p
}

/// Queues every pipeline the list of earlier runs names
/// (`super::created`), on a thread of its own, and starts the progress
/// ([`progress`]). The title creates its first pipelines in its first
/// seconds, before its menu; from then the workers have the whole set, the
/// second batch included, which the title itself creates only when its
/// world loads.
///
/// With each listed pipeline the quad mask variant ([`Pending::quad_of`])
/// if it draws to a target set a variant was drawn with. The title sets a
/// quad sample mask for the fading draws of its G-buffer draw lists, LOD
/// cross-fades and entity alpha, and one title pipeline serves its masked
/// and unmasked draws:
/// which pipelines fade is said only at the draw, but a creation
/// says what it draws to. In one run 382 of the 451 pipelines with a
/// variant drew to the two six-target sets, which 6,924 of the listed
/// creations do.
fn listed() {
    // What the hold is for, settled before anything is queued: a creation
    // queues in the first lane or behind it by it ([`start`]).
    hold_drawn();
    let _ = HELD_FROM.set(Instant::now());
    set_worker_phase(&HOLD, true);
    let spawned = std::thread::Builder::new().name("larp-pipelines-listed".into()).spawn(|| {
        let began = Instant::now();
        // Before any listed pipeline is queued: those it names with a blob on
        // disk are passed over undescribed (`Pending::make`).
        super::manifest::load();
        let list = super::created::list();
        let bytes = super::created::container_bytes();
        let mut stored = super::created::ListedShaders::new(&bytes);
        let with_variant = super::created::quads();
        let target_sets: HashSet<String> = list
            .iter()
            .filter(|listed| with_variant.contains(&listed.key()))
            .filter_map(|listed| Some(listed.graphics()?.target_set()))
            .collect();
        let [mut queued, mut variants, mut without_shader] = [0u64; 3];
        for listed in &list {
            let shaders: Option<Vec<Arc<Shader>>> = listed
                .shaders
                .iter()
                .map(|(stage, hash)| stored.resolve(stage, hash))
                .collect();
            let Some(shaders) = shaders else {
                without_shader += 1;
                continue;
            };
            let graphics = listed.graphics();
            let variant = graphics.as_ref().is_some_and(|g| target_sets.contains(&g.target_set()));
            let p = shared(Pending::new(shaders, graphics));
            queue(&p);
            queued += 1;
            if variant {
                queue(&shared(Pending::quad_of(&p)));
                variants += 1;
            }
        }
        tracing::info!(
            listed = list.len(),
            queued,
            quad_mask_variants = variants,
            their_target_sets = target_sets.len(),
            without_a_stored_shader = without_shader,
            ms = began.elapsed().as_millis() as u64,
            "pipelines: those of the title's creations in earlier runs are queued"
        );
        LISTED_QUEUED.store(true, Ordering::Relaxed);
    });
    if let Err(e) = spawned {
        tracing::warn!(error = %e, "pipelines: no thread to queue the listed ones");
        LISTED_QUEUED.store(true, Ordering::Relaxed);
    }
    progress();
}

/// Whether [`listed`] has queued all it had.
static LISTED_QUEUED: AtomicBool = AtomicBool::new(false);

/// Whether the title is kept at its menu ([`holding_input`]).
static HOLD: AtomicBool = AtomicBool::new(false);

/// When the hold began (the title's first creation of a pipeline).
static HELD_FROM: OnceLock<Instant> = OnceLock::new();

/// Milliseconds since the hold began.
fn held_ms() -> u64 {
    HELD_FROM.get().map_or(0, |at| at.elapsed().as_millis() as u64)
}

/// A `drawn` hold is over ([`hold_drawn`]): the workers take their roles
/// after it ([`role`]).
static DRAWN_RELEASED: AtomicBool = AtomicBool::new(false);

/// Whether the title gets no input yet: from its first creation of a
/// pipeline until the workers' queue has been empty for [`HOLD_EMPTY`]
/// with the listed pipelines queued. The title's menu shows and its world
/// does not start; the menu's own first batch is created within 4 s of
/// the first creation (58,003 graphics pipelines), far
/// faster than the workers make it, so a queue that long empty has no
/// more coming before a button is pressed. Held once: the pipelines the title creates
/// later (the second batch of a first run, with no list; tens in play)
/// are made beside the title. With a `drawn` hold ([`hold_drawn`]) the
/// first lane's queue is the one that has to stand empty.
pub fn holding_input() -> bool {
    HOLD.load(Ordering::Relaxed)
}

const HOLD_EMPTY: Duration = Duration::from_secs(3);

/// With pipelines waiting and none made for this long, the title is held for them no more
/// ([`progress`], [`wait_until_all_made`]). Both waits had no limit, so anything that keeps a
/// pipeline from being made kept the title at its menu for good, the count a few short of its
/// end, with nothing in the log (larp-amd issues 1142 and 1140).
const HOLD_STUCK: Duration = Duration::from_secs(180);

/// None was made for [`HOLD_STUCK`] with some waiting, and none has been since.
static STUCK: AtomicBool = AtomicBool::new(false);

/// Whether the title stands in [`wait_until_all_made`] (its watchdog is
/// fed meanwhile, [`feeder`]).
static AT_PHASES: AtomicBool = AtomicBool::new(false);

/// Signalled only when the last queued pipeline is finished ([`finished`]),
/// for [`wait_until_all_made`]: on `DONE` the title's thread would wake at
/// every pipeline made, thousands at world entry.
static DRAINED: (Mutex<()>, Condvar) = (Mutex::new(()), Condvar::new());

/// Whether [`wait_until_all_made`] waits for queued pipelines (`LARP_PIPELINE_WAIT=0`: no).
fn waits_for_phases() -> bool {
    static WAITS: OnceLock<bool> = OnceLock::new();
    *WAITS.get_or_init(|| std::env::var_os("LARP_PIPELINE_WAIT").is_none_or(|v| v != "0"))
}

/// With at most this many pipelines left and no progress for [`STUCK_AFTER`],
/// stop blocking the title's startup on the remaining compiles.
const STUCK_LEFT: u64 = 16;
const STUCK_AFTER: Duration = Duration::from_secs(90);

/// Waits until `waiting` reaches 0, signalled on `done` under `lock` by
/// whoever brings it there ([`finished`]), with a periodic 1 s check for
/// stalled compiles (`left <= STUCK_LEFT` with no progress for `stuck_after`).
fn await_drained(
    lock: &Mutex<()>,
    done: &Condvar,
    waiting: &AtomicU64,
    finished: &AtomicU64,
    stuck_after: Duration,
) -> u64 {
    let mut last = (finished.load(Ordering::Relaxed), Instant::now());
    let mut held = lock.lock().unwrap_or_else(|e| e.into_inner());
    loop {
        let left = waiting.load(Ordering::Relaxed);
        if left == 0 {
            return 0;
        }
        let now_finished = finished.load(Ordering::Relaxed);
        if now_finished != last.0 {
            last = (now_finished, Instant::now());
        } else if left <= STUCK_LEFT && last.1.elapsed() >= stuck_after {
            return left;
        }
        let (guard, _) = done
            .wait_timeout(held, Duration::from_secs(1))
            .unwrap_or_else(|e| e.into_inner());
        held = guard;
    }
}

/// Returns when no pipeline is queued or being made: called on the
/// title's thread where the title itself waits for all its pipeline jobs,
/// at the end of the routine that builds its render phases
/// (`frame_render_phases_create`).
/// That routine's constructors create the
/// title's second batch, some 23,500 pipelines, after the start is
/// pressed, and then wait with no limit for the console's compiles; here
/// a creation returns at once, so that wait is over at once and the world
/// started 23 s later with the batch still being made. In a run whose
/// list named the batch ([`listed`]) the queue is empty by then, and this
/// returns at once; in a first run the title stands on its loading screen
/// until the batch is made, the count at the top ([`progress`]).
///
/// With a `drawn` hold ([`hold_drawn`]) only the first lane is waited for
/// ([`FIRST_WAITING`]); the rest goes on being made beside the world.
pub fn wait_until_all_made() {
    if !waits_for_phases() {
        return;
    }
    let began = Instant::now();
    let drawn = hold_drawn();
    let counted = if drawn { &FIRST_WAITING } else { &WAITING };
    let waiting = counted.load(Ordering::Relaxed);
    feeder();
    set_worker_phase(&AT_PHASES, true);
    while counted.load(Ordering::Relaxed) > 0 && !STUCK.load(Ordering::Relaxed) {
        std::thread::sleep(Duration::from_millis(50));
    }
    set_worker_phase(&AT_PHASES, false);
    if counted.load(Ordering::Relaxed) > 0 {
        tracing::warn!(
            still_waiting = counted.load(Ordering::Relaxed),
            ms = began.elapsed().as_millis() as u64,
            "pipelines: the title's render phases are built with pipelines still waiting that are not being made \
             (said by the progress thread); the title goes on without them"
        );
    }
    if drawn {
        tracing::info!(
            queued_at_its_start = waiting,
            ms = began.elapsed().as_millis() as u64,
            still_made_in_the_background = WAITING.load(Ordering::Relaxed),
            "pipelines: the title's render phases are built, it was held until those drawn and dispatched before \
             were made (LARP_PIPELINE_HOLD=drawn)"
        );
        return;
    }
    tracing::info!(
        queued_at_its_start = waiting,
        ms = began.elapsed().as_millis() as u64,
        "pipelines: the title's render phases are built, it was held until every queued pipeline was made"
    );
}

/// Pipelines made of those ever queued (by workers and by title threads).
static FINISHED: AtomicU64 = AtomicU64::new(0);

/// Of [`WAITING`]: those queued in the first lane ([`Queue::push`]) and not
/// made yet; and of [`FINISHED`], those of the first lane.
static FIRST_WAITING: AtomicU64 = AtomicU64::new(0);
static FIRST_FINISHED: AtomicU64 = AtomicU64::new(0);
static FIRST_PASSED_OVER: AtomicU64 = AtomicU64::new(0);

/// `p` left the queue made.
fn finished(p: &Pending) {
    FINISHED.fetch_add(1, Ordering::Relaxed);
    if p.first.swap(false, Ordering::Relaxed) {
        FIRST_FINISHED.fetch_add(1, Ordering::Relaxed);
        FIRST_WAITING.fetch_sub(1, Ordering::Relaxed);
    }
    if WAITING.fetch_sub(1, Ordering::Relaxed) == 1 {
        // The last one out wakes [`wait_until_all_made`]: signalled under
        // DRAINED's lock, after the decrement, so a waiter that checked
        // WAITING under the same lock cannot miss it between its check
        // and its wait.
        {
            let (lock, drained) = &DRAINED;
            let _held = lock.lock().unwrap_or_else(|e| e.into_inner());
            drained.notify_all();
        }
        say_drained();
    }
}

/// Starts the thread that shows the queue's progress across the top of
/// the picture while pipelines are being made, a bar and "made / of" for
/// the batch since the queue was last empty (while the title is held, and
/// later for a batch of [`SHOWN_FROM`] or more), and that ends the hold.
///
/// With a `drawn` hold ([`hold_drawn`]) the count and the hold are those of
/// the first lane ([`FIRST_WAITING`]); what is made after it in the
/// background is not shown, and said in a line when it is all made.
fn progress() {
    /// A batch smaller than this after the hold is not shown: a handful
    /// made in play would flash the bar.
    const SHOWN_FROM: u64 = 10;
    let drawn = hold_drawn();
    let (counted, done, passed) = if drawn {
        (&FIRST_WAITING, &FIRST_FINISHED, &FIRST_PASSED_OVER)
    } else {
        (&WAITING, &FINISHED, &super::blobs::PASSED_OVER)
    };
    let spawned = std::thread::Builder::new().name("larp-pipelines-progress".into()).spawn(move || {
        // What was finished when the batch began, and since when the queue is empty.
        let mut batch_from = done.load(Ordering::Relaxed);
        let mut skipped_from = passed.load(Ordering::Relaxed);
        let mut empty_since: Option<Instant> = None;
        let mut shown: Option<(u64, u64)> = None;
        // After a `drawn` hold: when it ended, and all that was finished then.
        let mut background: Option<(Instant, u64)> = None;
        // All that was finished when one was last made, and when that was ([`HOLD_STUCK`]).
        let mut still = (FINISHED.load(Ordering::Relaxed), Instant::now());
        loop {
            std::thread::sleep(Duration::from_millis(250));
            let finished = FINISHED.load(Ordering::Relaxed);
            let all_waiting = WAITING.load(Ordering::Relaxed);
            if finished != still.0 || all_waiting == 0 {
                still = (finished, Instant::now());
                STUCK.store(false, Ordering::Relaxed);
            } else if !STUCK.load(Ordering::Relaxed) && still.1.elapsed() >= HOLD_STUCK {
                let (lanes, first_compiles) = {
                    let q = QUEUE.lock().unwrap_or_else(|e| e.into_inner());
                    (
                        [q.requested.len(), q.first.len(), q.queued.len()],
                        q.compiling.len(),
                    )
                };
                tracing::warn!(
                    waiting = all_waiting,
                    s = HOLD_STUCK.as_secs(),
                    workers_busy = BUSY.load(Ordering::Relaxed),
                    title_threads_making = HERE_NOW.load(Ordering::Relaxed),
                    queued_requested_first_rest = ?lanes,
                    first_compiles_in_flight = first_compiles,
                    held = HOLD.load(Ordering::Relaxed),
                    "pipelines: none was made for this long with these still waiting; the title is held for them no \
                     more (a draw with one of them is left out until it is made)"
                );
                STUCK.store(true, Ordering::Relaxed);
                let was_held = {
                    let _queue = QUEUE.lock().unwrap_or_else(|e| e.into_inner());
                    let was_held = HOLD.swap(false, Ordering::Relaxed);
                    if was_held && drawn {
                        DRAWN_RELEASED.store(true, Ordering::Relaxed);
                    }
                    AVAILABLE.notify_all();
                    PARKED_WORKERS.notify_all();
                    was_held
                };
                let _ = was_held;
                if shown.take().is_some() {
                    crate::overlay::hide_top();
                }
            }
            if STUCK.load(Ordering::Relaxed) {
                continue;
            }
            if let Some((since, from)) = background
                && WAITING.load(Ordering::Relaxed) == 0
            {
                background = None;
                tracing::info!(
                    made = FINISHED.load(Ordering::Relaxed).saturating_sub(from),
                    s = since.elapsed().as_secs(),
                    workers_raised_for_waits = RAISED.load(Ordering::Relaxed),
                    "pipelines: the rest is made, in the background since the title got its input \
                     (LARP_PIPELINE_HOLD=drawn)"
                );
            }
            let waiting = counted.load(Ordering::Relaxed);
            let skipped_batch = passed.load(Ordering::Relaxed).saturating_sub(skipped_from);
            let made = done.load(Ordering::Relaxed).saturating_sub(batch_from).saturating_sub(skipped_batch);
            let of = made + waiting;
            let hold = HOLD.load(Ordering::Relaxed);
            if waiting == 0 {
                let since = *empty_since.get_or_insert_with(Instant::now);
                if hold && LISTED_QUEUED.load(Ordering::Relaxed) && since.elapsed() >= HOLD_EMPTY {
                    {
                        let _queue = QUEUE.lock().unwrap_or_else(|e| e.into_inner());
                        HOLD.store(false, Ordering::Relaxed);
                        if drawn {
                            DRAWN_RELEASED.store(true, Ordering::Relaxed);
                        }
                        AVAILABLE.notify_all();
                        PARKED_WORKERS.notify_all();
                    }
                    if drawn {
                        background = Some((Instant::now(), FINISHED.load(Ordering::Relaxed)));
                        tracing::info!(
                            made,
                            held_ms = held_ms(),
                            made_in_the_background = WAITING.load(Ordering::Relaxed),
                            background_workers = background_workers(),
                            "pipelines: those drawn and dispatched before are made, the title gets its input \
                             (LARP_PIPELINE_HOLD=drawn)"
                        );
                    } else {
                        tracing::info!(
                            made,
                            held_ms = held_ms(),
                            skipped_with_blob = super::blobs::PASSED_OVER.load(Ordering::Relaxed),
                            manifest_skipped = super::manifest::SKIPPED.load(Ordering::Relaxed),
                            "pipelines: every queued one is made, the title gets its input"
                        );
                    }
                }
                if !HOLD.load(Ordering::Relaxed) {
                    batch_from = done.load(Ordering::Relaxed);
                    skipped_from = passed.load(Ordering::Relaxed);
                    if shown.take().is_some() {
                        crate::overlay::hide_top();
                    }
                    continue;
                }
            } else {
                empty_since = None;
            }
            if (hold || of >= SHOWN_FROM) && shown != Some((made, of)) {
                shown = Some((made, of));
                crate::overlay::show_at_top(progress_panel(made, of));
            }
        }
    });
    if let Err(e) = spawned {
        tracing::warn!(error = %e, "pipelines: no thread for their progress, the title is not held at its menu");
        set_worker_phase(&HOLD, false);
    }
}

/// The progress panel: the count, a bar under it, and what to do meanwhile.
fn progress_panel(made: u64, of: u64) -> crate::overlay::Panel {
    use crate::overlay::{Band, Panel, Row, Span, Tone};
    const COLUMNS: u16 = 50;
    let title = larp_core::i18n::text("overlay.compiling_pipelines");
    const HINT: &str = "You can continue once the pipelines are compiled.";
    let count = format!("{made} / {of}");
    let count_w = larp_core::i18n::display_width(&count) as u16;
    let filled = if of == 0 {
        u16::MAX
    } else {
        ((made.min(of) * u64::from(u16::MAX)) / of) as u16
    };
    Panel {
        columns: COLUMNS,
        rows: vec![
            Row {
                band: Band::Title,
                spans: vec![
                    Span { column: 0, text: title.into(), tone: Tone::Heading },
                    Span { column: COLUMNS.saturating_sub(count_w), text: count, tone: Tone::Value },
                ],
            },
            Row {
                band: Band::Meter { parts: vec![(filled, crate::overlay::ACCENT)], mark: None, thick: 4 },
                spans: Vec::new(),
            },
            Row { band: Band::Plain, spans: vec![Span { column: 0, text: HINT.into(), tone: Tone::Dim }] },
        ],
    }
}

/// Title pipelines created (with shaders): graphics and mesh, compute.
static CREATED: [AtomicU64; 2] = [const { AtomicU64::new(0) }; 2];

/// Waits for `p` while frame `frame` has budget left ([`WAIT_BUDGET`]).
///
/// The frame's budget is one for all threads together: a thread that
/// waits takes what is left of it and gives back what it did not use.
/// Counted only when a wait had ended, the budget was one per thread: each
/// of the title's five recording threads began its first wait of a frame
/// with nothing counted yet and waited the whole half second, 2.5 s of
/// waiting in every frame in which pipelines were being made (several runs:
/// "2504 ms waiting for pipelines" in each such frame).
fn run_with_frame_budget(
    spent_lock: &Mutex<(u64, Duration)>,
    budget: Duration,
    frame: u64,
    f: impl FnOnce(Duration),
) {
    let left = {
        let mut spent = spent_lock.lock().unwrap_or_else(|e| e.into_inner());
        if spent.0 != frame {
            *spent = (frame, Duration::ZERO);
        }
        let left = budget.saturating_sub(spent.1);
        spent.1 += left;
        left
    };
    if left.is_zero() {
        return;
    }
    let started = Instant::now();
    f(left);
    let waited = started.elapsed().min(left);
    {
        let mut spent = spent_lock.lock().unwrap_or_else(|e| e.into_inner());
        // A frame that began meanwhile has its own budget.
        if spent.0 == frame {
            spent.1 = spent.1.saturating_sub(left - waited);
        }
    }
    #[cfg(feature = "diagnostics")]
    crate::copystat::add(
        crate::copystat::C::PipelineWaitUs,
        started.elapsed().as_micros() as u64,
    );
}

fn wait(p: &Pending, frame: u64) {
    let _zone = larp_tracy::zone!("pipeline: wait in the frame's budget");
    // The frame the budget belongs to, and what was waited of it (or is
    // taken by a thread waiting now).
    static SPENT: Mutex<(u64, Duration)> = Mutex::new((u64::MAX, Duration::ZERO));
    run_with_frame_budget(&SPENT, WAIT_BUDGET, frame, |left| {
        // (A graphics pipeline takes a driver well under the budget mostly;
        // one made here can take longer, and the frame's budget is spent then.)
        if !p.computes() && claim(p) {
            make_here(p);
        } else {
            until_made(p, left);
        }
    });
}

/// Waits up to `budget` per title frame (shared across all threads) for a
/// worker to finish `p`, never calling `make_here()` on the title thread.
fn wait_budgeted(p: &Pending, frame: u64, budget: Duration) {
    let _zone = larp_tracy::zone!("pipeline: budgeted worker wait");
    static SPENT: Mutex<(u64, Duration)> = Mutex::new((u64::MAX, Duration::ZERO));
    run_with_frame_budget(&SPENT, budget, frame, |left| {
        until_made(p, left);
    });
}

/// Where a pipeline stands with the makers.
const NOT_QUEUED: u8 = 0;
/// Listed, or created by the title, and asked for by nothing yet.
const QUEUED: u8 = 1;
/// A draw or dispatch asks for it now ([`ready`]): ahead of the queued.
const REQUESTED: u8 = 2;
const MAKING: u8 = 3;

/// How far into the graphics lane [`Queue::pop`] looks for a pipeline
/// whose new shaders no other worker is compiling (#4434).
const GRAPHICS_SCAN: usize = 256;

/// The workers' queue: what a draw or dispatch asks for, then the first
/// lane (a `drawn` hold's, [`hold_drawn`]; empty with an `all` hold), then
/// the rest in the order queued.
struct Queue {
    first: VecDeque<Arc<Pending>>,
    queued: VecDeque<Arc<Pending>>,
    requested: VecDeque<Arc<Pending>>,
    /// Every shader a popped pipeline had ([`Pending::stage_keys`]): the
    /// first pipeline with one has the driver compile it.
    started: BTreeSet<usize>,
    /// Of those, the ones the first pipeline is still being made with, and
    /// by which worker: until that worker pops again ([`Queue::done`]).
    compiling: Vec<(usize, usize)>,
}

/// The first entry of `lane` that still stands at `state`, taken off it.
fn take_at(lane: &mut VecDeque<Arc<Pending>>, state: u8) -> Option<Arc<Pending>> {
    std::iter::from_fn(|| lane.pop_front()).find(|p| p.queue_state.load(Ordering::Relaxed) == state)
}

impl Queue {
    const fn new() -> Self {
        Self {
            first: VecDeque::new(),
            queued: VecDeque::new(),
            requested: VecDeque::new(),
            started: BTreeSet::new(),
            compiling: Vec::new(),
        }
    }

    /// Worker `worker` made what it popped last (or leaves).
    fn done(&mut self, worker: usize) {
        self.compiling.retain(|&(w, _)| w != worker);
    }

    /// Queues a pipeline (in the first lane if `first`, and counted in it
    /// then: [`Pending::first`]), or puts a queued one among those asked
    /// for. Returns whether it is new to the queue, or `None` if nothing
    /// changed.
    fn push(&mut self, p: &Arc<Pending>, priority: u8, first: bool) -> Option<bool> {
        let prev = p.queue_state.load(Ordering::Relaxed);
        if prev >= priority {
            return None;
        }
        p.queue_state.store(priority, Ordering::Relaxed);
        if priority == REQUESTED {
            self.requested.push_back(p.clone());
        } else if first {
            p.first.store(true, Ordering::Relaxed);
            self.first.push_back(p.clone());
        } else {
            self.queued.push_back(p.clone());
        }
        Some(prev == NOT_QUEUED)
    }

    /// The next to make, and whether it is of the rest (not asked for, not
    /// of the first lane); of the rest only if `rest`.
    fn pop(&mut self, worker: usize, rest: bool) -> Option<(Arc<Pending>, bool)> {
        self.done(worker);
        // A requested entry can have been claimed by a title thread ([`claim`]);
        // a queued one can have been asked for since, and claimed.
        let (p, of_rest) = match take_at(&mut self.requested, REQUESTED).or_else(|| take_at(&mut self.first, QUEUED)) {
            Some(p) => (p, false),
            None if rest => (self.pop_graphics()?, true),
            None => return None,
        };
        for key in p.stage_keys() {
            if self.started.insert(key) {
                self.compiling.push((worker, key));
            }
        }
        p.queue_state.store(MAKING, Ordering::Relaxed);
        Some((p, of_rest))
    }

    /// The first queued pipeline none of whose shaders another worker is
    /// compiling for the first time, within [`GRAPHICS_SCAN`] of the front;
    /// else the front one (#4434).
    fn pop_graphics(&mut self) -> Option<Arc<Pending>> {
        while self.queued.front().is_some_and(|p| p.queue_state.load(Ordering::Relaxed) != QUEUED) {
            self.queued.pop_front();
        }
        let compiling = &self.compiling;
        let at = if compiling.is_empty() {
            0
        } else {
            self.queued
                .iter()
                .take(GRAPHICS_SCAN)
                .position(|p| {
                    p.queue_state.load(Ordering::Relaxed) == QUEUED
                        && !p.stage_keys().any(|k| compiling.iter().any(|&(_, c)| c == k))
                })
                .unwrap_or(0)
        };
        self.queued.remove(at)
    }
}

static QUEUE: Mutex<Queue> = Mutex::new(Queue::new());
static AVAILABLE: Condvar = Condvar::new();
static PARKED_WORKERS: Condvar = Condvar::new();

fn bulk_building() -> bool {
    HOLD.load(Ordering::Relaxed) || AT_PHASES.load(Ordering::Relaxed)
}

fn set_worker_phase(flag: &AtomicBool, active: bool) {
    let _queue = QUEUE.lock().unwrap_or_else(|e| e.into_inner());
    flag.store(active, Ordering::Relaxed);
    AVAILABLE.notify_all();
    PARKED_WORKERS.notify_all();
}

/// Concurrent active driver PSO compilations allowed once startup preload
/// ends (`!bulk_building()`): 2 (or 3 on >=16 logical cores), overridable
/// via `LARP_IN_WORLD_PIPELINE_WORKERS`.
fn in_world_worker_cap() -> usize {
    static CAP: OnceLock<usize> = OnceLock::new();
    *CAP.get_or_init(|| {
        let logical = std::thread::available_parallelism().map_or(4, |n| n.get());
        let default = if logical >= 16 { 3 } else { 2 };
        let cap = std::env::var("LARP_IN_WORLD_PIPELINE_WORKERS")
            .ok()
            .and_then(|s| s.trim().parse::<usize>().ok())
            .map(|n| n.clamp(1, 32))
            .unwrap_or(default);
        tracing::info!(in_world_cap = cap, logical, "host pipeline workers: in-world concurrency cap");
        cap
    })
}

/// Queues `p`, or puts it ahead of the queued for a draw that asks. Queue
/// changes and worker claims happen under the same lock.
fn start(p: &Arc<Pending>, priority: u8) {
    // An ask looks under the lock ([`Queue::push`]): a worker may be about
    // to release the pipeline it is making ([`Pending::make`]).
    if priority != REQUESTED && p.queue_state.load(Ordering::Relaxed) >= priority {
        return;
    }
    if !workers() {
        if p.queue_state.swap(MAKING, Ordering::Relaxed) == NOT_QUEUED {
            p.make();
        }
        return;
    }
    let first = priority == QUEUED && hold_drawn() && p.first_lane();
    let mut queue = QUEUE.lock().unwrap_or_else(|e| e.into_inner());
    if let Some(new) = queue.push(p, priority, first) {
        if new {
            PEAK.fetch_max(WAITING.fetch_add(1, Ordering::Relaxed) + 1, Ordering::Relaxed);
            if p.first.load(Ordering::Relaxed) {
                FIRST_WAITING.fetch_add(1, Ordering::Relaxed);
            }
        }
        // After a `drawn` hold not every worker makes everything ([`role`]):
        // one woken that may not take this would leave it waiting.
        if DRAWN_RELEASED.load(Ordering::Relaxed) {
            AVAILABLE.notify_all();
        } else {
            AVAILABLE.notify_one();
        }
    }
}

/// The next pipeline worker `index` of `workers` makes ([`role`]), and
/// whether it is of the rest; `None` when the worker is to end.
fn next(index: usize, workers: usize) -> Option<(Arc<Pending>, bool)> {
    let cap = in_world_worker_cap();
    let mut queue = QUEUE.lock().unwrap_or_else(|e| e.into_inner());
    loop {
        let role = role(index, workers, background_workers(), DRAWN_RELEASED.load(Ordering::Relaxed));
        if role == Role::Leave {
            queue.done(index);
            return None;
        }
        if !bulk_building() && index >= cap {
            queue.done(index);
            queue = PARKED_WORKERS.wait(queue).unwrap_or_else(|e| e.into_inner());
            continue;
        }
        if let Some(job) = queue.pop(index, role == Role::Any) {
            return Some(job);
        }
        queue = AVAILABLE.wait(queue).unwrap_or_else(|e| e.into_inner());
    }
}

/// How many workers make pipelines: three quarters of the logical
/// processors, 2 to 24. A worker is busy for the whole of a compile (the
/// driver's compiler runs on the calling thread), and the whole set is
/// made while the title stands at its menu ([`holding_input`]), where it
/// has little to do itself. On a 32-thread PC (16 cores) the
/// driver's compiles run side by side, at a cost each: the 176 compute
/// pipelines over 0.2 s that one run made one or two at a time took 344 s
/// there, 427 s with eight in flight (1.24 times as long each)
/// and 710 s with 24 (an offline warm of that time on an empty cache, our
/// translation on the same threads, 2.06 times): 8 / 1.24 = 6.5 and
/// 24 / 2.06 = 11.7 compiles' worth at once. Offline, 32 threads made the
/// 83,579 listed pipelines anew in 253 s.
fn worker_count() -> usize {
    let logical = std::thread::available_parallelism().map_or(4, |n| n.get());
    let env_val = std::env::var("LARP_PRELOAD_THREADS")
        .or_else(|_| std::env::var("LARP_PRELOAD_CPU"))
        .ok();
    let workers = match env_val.as_deref().map(|s| s.trim().to_ascii_lowercase()).as_deref() {
        Some("low") => (logical / 4).max(1),
        Some("medium" | "med") => (logical / 2).max(2),
        Some("high") => (logical * 3 / 4).clamp(2, 24),
        Some("max" | "full") => logical.clamp(2, 32),
        Some(n) => n.parse::<usize>().ok().map(|v| v.clamp(1, 32)).unwrap_or((logical * 3 / 4).clamp(2, 24)),
        None => (logical * 3 / 4).clamp(2, 24),
    };
    // On non-RDNA 4 AMD GPUs the default is at most 8: the driver's compiler (amdxc64) crashes
    // under heavy parallel load on older RDNA generations (larp #208); RDNA 4 (RX 9000) keeps
    // full scaling and LARP_PRELOAD_THREADS still wins.
    let workers = if env_val.is_none() && crate::amdgen::is_non_rdna4_amd() {
        let capped = workers.min(8);
        if capped < workers {
            tracing::info!(
                workers = capped,
                uncapped = workers,
                "host pipeline workers: non-RDNA 4 AMD default capped at 8 (amdxc64 compiler crashes, larp #208; LARP_PRELOAD_THREADS wins)"
            );
        }
        capped
    } else {
        workers
    };
    tracing::info!(workers, "host pipeline workers: started");
    workers
}

static WORKER_TOTAL: AtomicUsize = AtomicUsize::new(0);

fn spawn_worker(i: usize, workers: usize) -> bool {
    let slot = NEXT_SLOT.fetch_add(1, Ordering::Relaxed);
    let mut builder = std::thread::Builder::new().name(format!("larp-pipelines-{i}"));
    if crate::perf_flags::proxy_compat() {
        builder = builder.stack_size(4 * 1024 * 1024);
    }
    let spawned = builder
        .spawn(move || {
            use windows::Win32::System::Threading::{
                GetCurrentThread, SetThreadPriority, THREAD_PRIORITY_BELOW_NORMAL, THREAD_PRIORITY_LOWEST,
            };
            WORKER_SLOT.set(slot);
            disable_worker_power_throttling();
            register_worker(i);
            let spare = (Mutex::new(()), AtomicU8::new(BOOST_NONE));
            let (prio_lock, prio_mark) = match (PRIORITY_LOCKS.get(i), BOOSTED.get(i)) {
                (Some(lock), Some(mark)) => (lock, mark),
                _ => (&spare.0, &spare.1),
            };
            // Below the title's own threads (loading, recording).
            // SAFETY: a plain call on our own thread.
            unsafe {
                let _ = SetThreadPriority(GetCurrentThread(), THREAD_PRIORITY_BELOW_NORMAL);
            }
            // Lower still for the rest after a `drawn` hold, beside
            // the title's world ([`hold_drawn`]); `None` once a title
            // thread raised it ([`boost_maker`]).
            let mut lowest: Option<bool> = Some(false);
            loop {
                let asked = Instant::now();
                let Some((p, of_rest)) = next(i, workers) else {
                    WORKERS.fetch_sub(1, Ordering::Relaxed);
                    tracing::debug!(worker = i, "host pipeline workers: one ends after the drawn hold");
                    return;
                };
                p.maker.store(worker_id(i), Ordering::Release);
                if boost_on_pop(prio_lock, prio_mark, &p, || set_own_thread_priority(true)) {
                    BOOSTS.fetch_add(1, Ordering::Relaxed);
                    lowest = None;
                }
                let low = !HOLD.load(Ordering::Relaxed) || (of_rest && DRAWN_RELEASED.load(Ordering::Relaxed));
                lowest = set_own_priority(prio_lock, prio_mark, lowest, low, |is_low| {
                    let priority = if is_low { THREAD_PRIORITY_LOWEST } else { THREAD_PRIORITY_BELOW_NORMAL };
                    // SAFETY: as above.
                    unsafe {
                        let _ = SetThreadPriority(GetCurrentThread(), priority);
                    }
                });
                let began = Instant::now();
                BUSY.fetch_add(1, Ordering::Relaxed);
                {
                    let _making = Making::new(&p.maker, worker_id(i));
                    let _compile = Compile::begin(slot, &p);
                    p.make();
                }
                BUSY.fetch_sub(1, Ordering::Relaxed);
                lowest = after_made(prio_lock, prio_mark, lowest);
                let ns = |d: Duration| u64::try_from(d.as_nanos()).unwrap_or(u64::MAX);
                WORKER_NS[0].fetch_add(ns(began - asked), Ordering::Relaxed);
                WORKER_NS[1].fetch_add(ns(began.elapsed()), Ordering::Relaxed);
                finished(&p);
            }
        });
    if let Err(e) = spawned {
        tracing::warn!(error = %e, "host pipeline workers: one not started");
        false
    } else {
        WORKERS.fetch_add(1, Ordering::Relaxed);
        true
    }
}

/// Starts the workers ([`worker_count`]) on first use.
fn workers() -> bool {
    static RUNNING: OnceLock<bool> = OnceLock::new();
    *RUNNING.get_or_init(|| {
        let mut running = false;
        guard_start();
        let workers = worker_count();
        WORKER_TOTAL.store(workers, Ordering::Release);
        for i in 0..workers {
            running |= spawn_worker(i, workers);
        }
        running
    })
}

/// `warm-bad.txt`: pipeline keys whose compile crashed `amdxc64.dll` in two runs.
const WARM_BAD_FILE: &str = "warm-bad.txt";
static SKIPPED_BAD: AtomicU64 = AtomicU64::new(0);
static GUARD_CAUGHT: AtomicU64 = AtomicU64::new(0);
static BAD_KEYS: Mutex<Option<HashSet<String>>> = Mutex::new(None);
static BAD_KEYS_LOADED: OnceLock<()> = OnceLock::new();
static HAS_BAD_KEYS: AtomicBool = AtomicBool::new(false);

fn warm_bad_disabled() -> bool {
    std::env::var("LARP_WARM_BAD").is_ok_and(|v| v.trim() == "0")
}

fn driver_version() -> i64 {
    static VERSION: OnceLock<i64> = OnceLock::new();
    *VERSION.get_or_init(|| {
        use windows::Win32::Graphics::Dxgi::*;
        use windows::core::Interface;
        let Some(host) = crate::host::host() else {
            return 0;
        };
        // SAFETY: plain factory and adapter queries for a live device.
        unsafe {
            CreateDXGIFactory2::<IDXGIFactory4>(DXGI_CREATE_FACTORY_FLAGS(0))
                .and_then(|factory| factory.EnumAdapterByLuid::<IDXGIAdapter1>(host.device.GetAdapterLuid()))
                .and_then(|adapter| adapter.CheckInterfaceSupport(&IDXGIDevice::IID))
                .unwrap_or(0)
        }
    })
}

fn warm_fingerprint() -> String {
    let mut h = blake3::Hasher::new();
    h.update(larp_shader::SOURCES.as_bytes());
    h.update(env!("CARGO_PKG_VERSION").as_bytes());
    h.update(&[u8::from(larp_shader::emit::host_is_amd_now())]);
    h.update(&driver_version().to_le_bytes());
    h.finalize().to_hex()[..16].to_owned()
}

fn is_hex(s: &str, len: usize) -> bool {
    s.len() == len && s.bytes().all(|b| b.is_ascii_hexdigit())
}

fn format_bad_entry(key: &str, fingerprint: &str, reason: &str) -> String {
    if reason.is_empty() {
        format!("{key} fp={fingerprint}")
    } else {
        format!("{key} fp={fingerprint} {reason}")
    }
}

fn parse_bad_keys(text: &str, fingerprint: &str) -> HashSet<String> {
    let mut keys = HashSet::new();
    for line in text.lines() {
        let line = line.trim_start();
        if line.is_empty() || line.starts_with('#') {
            continue;
        }
        let mut parts = line.split_whitespace();
        let Some(first) = parts.next() else {
            continue;
        };
        if let Some(second) = parts.next() {
            if let Some(fp) = second.strip_prefix("fp=")
                && is_hex(fp, 16)
            {
                if fp == fingerprint {
                    keys.insert(first.to_owned());
                }
                continue;
            }
            if is_hex(first, 16) && is_hex(second, 32) {
                if first == fingerprint {
                    keys.insert(second.to_owned());
                }
                continue;
            }
        }
        keys.insert(first.to_owned());
    }
    keys
}

fn strike_line(key: &str, fingerprint: &str, shaders: &str) -> String {
    format!("# strike {key} fp={fingerprint} ended the compiler once: {shaders}")
}

fn has_strike(listed: &str, key: &str, fingerprint: &str) -> bool {
    let tag = format!("fp={fingerprint}");
    listed.lines().any(|line| {
        let mut parts = line.trim_start().strip_prefix("# strike ").into_iter().flat_map(str::split_whitespace);
        parts.next() == Some(key) && parts.next() == Some(tag.as_str())
    })
}

fn bad_keys<R>(f: impl FnOnce(&mut HashSet<String>) -> R) -> R {
    let mut keys = BAD_KEYS.lock().unwrap_or_else(|e| e.into_inner());
    let keys = keys.get_or_insert_with(|| {
        if warm_bad_disabled() {
            return Default::default();
        }
        let listed = super::blobs::dir()
            .and_then(|d| std::fs::read_to_string(d.join(WARM_BAD_FILE)).ok())
            .unwrap_or_default();
        if listed.is_empty() {
            return Default::default();
        }
        parse_bad_keys(&listed, &warm_fingerprint())
    });
    let out = f(keys);
    HAS_BAD_KEYS.store(!keys.is_empty(), Ordering::Release);
    out
}

fn is_bad_key(key: &str) -> bool {
    BAD_KEYS_LOADED.get_or_init(|| bad_keys(|_| {}));
    if !HAS_BAD_KEYS.load(Ordering::Acquire) {
        return false;
    }
    bad_keys(|keys| keys.contains(key))
}

fn compiler_guard_enabled(env_val: Option<&str>, rdna2: bool) -> bool {
    match env_val.map(str::trim) {
        Some("0") => false,
        Some(v) if v.eq_ignore_ascii_case("off") || v.eq_ignore_ascii_case("false") => false,
        Some(v) if !v.is_empty() => true,
        _ => rdna2,
    }
}

/// Opts a pipeline compile worker out of Windows 11 EcoQoS thread power
/// throttling so unfocused/Alt-Tabbed pipeline builds keep full CPU clocks.
fn disable_worker_power_throttling() {
    // SAFETY: plain call on our own thread; `state` outlives the call.
    unsafe {
        use windows::Win32::System::Threading::{
            GetCurrentThread, SetThreadInformation, THREAD_POWER_THROTTLING_CURRENT_VERSION,
            THREAD_POWER_THROTTLING_EXECUTION_SPEED, THREAD_POWER_THROTTLING_STATE,
            ThreadPowerThrottling,
        };
        let state = THREAD_POWER_THROTTLING_STATE {
            Version: THREAD_POWER_THROTTLING_CURRENT_VERSION,
            ControlMask: THREAD_POWER_THROTTLING_EXECUTION_SPEED,
            StateMask: 0,
        };
        let _ = SetThreadInformation(
            GetCurrentThread(),
            ThreadPowerThrottling,
            (&raw const state).cast(),
            size_of_val(&state) as u32,
        );
    }
}

/// Whether the driver's compiler crashes are caught: defaults to `crate::amdgen::is_rdna2()`
/// so RDNA 4 (RX 9000) never installs the first-chance VEH or serializes `ACTIVE_JOBS` locks,
/// while RDNA 2 stays protected (`LARP_COMPILER_GUARD=1` forces on, `=0` forces off).
fn guard_on() -> bool {
    static ON: OnceLock<bool> = OnceLock::new();
    *ON.get_or_init(|| {
        let env_val = std::env::var("LARP_COMPILER_GUARD").ok();
        compiler_guard_enabled(env_val.as_deref(), crate::amdgen::is_rdna2())
    })
}

const MAX_SLOTS: usize = 128;
static CRASHED: [AtomicBool; MAX_SLOTS] = [const { AtomicBool::new(false) }; MAX_SLOTS];
static FAULT_ADDR: [AtomicU64; MAX_SLOTS] = [const { AtomicU64::new(0) }; MAX_SLOTS];
static FAULT_RIP: [AtomicU64; MAX_SLOTS] = [const { AtomicU64::new(0) }; MAX_SLOTS];
static NEXT_SLOT: AtomicUsize = AtomicUsize::new(0);
static CRASH_EVENT: AtomicUsize = AtomicUsize::new(0);
static ACTIVE_JOBS: Mutex<Vec<Option<Arc<Pending>>>> = Mutex::new(Vec::new());

thread_local! {
    static WORKER_SLOT: std::cell::Cell<usize> = const { std::cell::Cell::new(usize::MAX) };
    static COMPILING: std::cell::Cell<bool> = const { std::cell::Cell::new(false) };
}

struct Compile {
    slot: usize,
}

impl Compile {
    fn begin(slot: usize, p: &Arc<Pending>) -> Compile {
        if slot < MAX_SLOTS && guard_on() {
            let mut jobs = ACTIVE_JOBS.lock().unwrap_or_else(|e| e.into_inner());
            if jobs.len() < MAX_SLOTS {
                jobs.resize(MAX_SLOTS, None);
            }
            jobs[slot] = Some(p.clone());
            COMPILING.set(true);
        }
        Compile { slot }
    }
}

impl Drop for Compile {
    fn drop(&mut self) {
        if COMPILING.replace(false) && self.slot < MAX_SLOTS {
            let mut jobs = ACTIVE_JOBS.lock().unwrap_or_else(|e| e.into_inner());
            if let Some(job) = jobs.get_mut(self.slot) {
                *job = None;
            }
        }
    }
}

fn guard_start() {
    use windows_sys::Win32::System::Diagnostics::Debug::AddVectoredExceptionHandler;
    use windows_sys::Win32::System::Threading::CreateEventW;
    static ONCE: std::sync::Once = std::sync::Once::new();
    if !guard_on() {
        return;
    }
    ONCE.call_once(|| {
        let Some((base, end)) = amdxc_range() else {
            tracing::info!("the driver's compiler guard is not installed: amdxc64.dll is not loaded (not an AMD D3D12 driver)");
            return;
        };
        AMDXC_BASE.store(base, Ordering::Relaxed);
        AMDXC_END.store(end, Ordering::Release);
        // SAFETY: an unnamed auto-reset event, no security attributes.
        let event = unsafe { CreateEventW(std::ptr::null(), 0, 0, std::ptr::null()) };
        if event.is_null() {
            tracing::warn!("no event for the driver's compiler crashes: they are not caught");
            return;
        }
        CRASH_EVENT.store(event as usize, Ordering::Release);
        let spawned = std::thread::Builder::new().name("larp-pipeline-watch".into()).spawn(watch);
        if let Err(e) = spawned {
            tracing::warn!(error = %e, "no thread for the driver's compiler crashes: they are not caught");
            return;
        }
        // SAFETY: a handler that lives as long as the process.
        unsafe {
            AddVectoredExceptionHandler(1, Some(compiler_crashed));
        }
        tracing::info!("the driver's compiler crashing on a worker is caught (LARP_COMPILER_GUARD=0: not)");
    });
}

static AMDXC_BASE: AtomicU64 = AtomicU64::new(0);
static AMDXC_END: AtomicU64 = AtomicU64::new(0);

fn amdxc_range() -> Option<(u64, u64)> {
    use windows_sys::Win32::System::LibraryLoader::GetModuleHandleW;
    use windows_sys::Win32::System::ProcessStatus::{K32GetModuleInformation, MODULEINFO};
    use windows_sys::Win32::System::Threading::GetCurrentProcess;
    let name: Vec<u16> = "amdxc64.dll".encode_utf16().chain([0]).collect();
    // SAFETY: NUL-terminated name; module stays loaded with the device.
    unsafe {
        let module = GetModuleHandleW(name.as_ptr());
        if module.is_null() {
            return None;
        }
        let mut info: MODULEINFO = std::mem::zeroed();
        if K32GetModuleInformation(GetCurrentProcess(), module, &mut info, std::mem::size_of::<MODULEINFO>() as u32) == 0 {
            return None;
        }
        let base = info.lpBaseOfDll as u64;
        Some((base, base + u64::from(info.SizeOfImage)))
    }
}

unsafe extern "system" fn compiler_crashed(
    info: *mut windows_sys::Win32::System::Diagnostics::Debug::EXCEPTION_POINTERS,
) -> i32 {
    use windows_sys::Win32::Foundation::{EXCEPTION_ACCESS_VIOLATION, NTSTATUS};
    use windows_sys::Win32::System::Diagnostics::Debug::EXCEPTION_CONTINUE_SEARCH;
    use windows_sys::Win32::System::Threading::{SetEvent, Sleep};
    // SAFETY: the system passes a live record.
    unsafe {
        let record = &*(*info).ExceptionRecord;
        if record.ExceptionCode != EXCEPTION_ACCESS_VIOLATION as NTSTATUS
            || record.NumberParameters < 2
            || record.ExceptionInformation[1] >= 0x10000
        {
            return EXCEPTION_CONTINUE_SEARCH;
        }
        if !COMPILING.try_with(|c| c.get()).unwrap_or(false) {
            return EXCEPTION_CONTINUE_SEARCH;
        }
        #[cfg(target_arch = "x86_64")]
        {
            let rip = (*(*info).ContextRecord).Rip;
            if rip < AMDXC_BASE.load(Ordering::Relaxed) || rip >= AMDXC_END.load(Ordering::Acquire) {
                return EXCEPTION_CONTINUE_SEARCH;
            }
        }
        let slot = WORKER_SLOT.try_with(|s| s.get()).unwrap_or(usize::MAX);
        if slot >= MAX_SLOTS {
            return EXCEPTION_CONTINUE_SEARCH;
        }
        let _ = COMPILING.try_with(|c| c.set(false));
        FAULT_ADDR[slot].store(record.ExceptionInformation[1] as u64, Ordering::Relaxed);
        #[cfg(target_arch = "x86_64")]
        FAULT_RIP[slot].store((*(*info).ContextRecord).Rip, Ordering::Relaxed);
        CRASHED[slot].store(true, Ordering::Release);
        let event = CRASH_EVENT.load(Ordering::Acquire);
        if event != 0 {
            SetEvent(event as windows_sys::Win32::Foundation::HANDLE);
        }
        loop {
            Sleep(u32::MAX - 1);
        }
    }
}

const STUCK_AFTER_CRASH: Duration = Duration::from_secs(120);
const MAX_GUARD_REPLACEMENTS: u64 = 4;

fn watch() {
    use windows_sys::Win32::System::Threading::{INFINITE, WaitForSingleObject};
    let created = || super::blobs::MADE.load(Ordering::Relaxed) + super::blobs::LOADED.load(Ordering::Relaxed);
    let mut since: Option<(Instant, u64)> = None;
    loop {
        let event = CRASH_EVENT.load(Ordering::Acquire);
        let wait = if since.is_some() { 5_000 } else { INFINITE };
        // SAFETY: the event lives as long as the process.
        unsafe { WaitForSingleObject(event as windows_sys::Win32::Foundation::HANDLE, wait) };
        for slot in 0..MAX_SLOTS {
            if CRASHED[slot].swap(false, Ordering::AcqRel) {
                lost(slot);
                since = Some((Instant::now(), created()));
            }
        }
        if let Some((at, then)) = since {
            if created() != then {
                since = None;
            } else if making_now() == 0 {
                since = Some((Instant::now(), then));
            } else if at.elapsed() >= STUCK_AFTER_CRASH {
                crate::host::fail(format_args!(
                    "pipelines: none created in {} s since the driver's compiler crashed, with {} in the making: \
                     the driver is stuck where the crash left it. The pipeline it crashed on is in warm-bad.txt, \
                     and the next run passes over it (larp #208; LARP_COMPILER_GUARD=0: not caught)",
                    STUCK_AFTER_CRASH.as_secs(),
                    making_now()
                ));
            }
        }
    }
}

fn lost(slot: usize) {
    let job = {
        let mut jobs = ACTIVE_JOBS.lock().unwrap_or_else(|e| e.into_inner());
        jobs.get_mut(slot).and_then(Option::take)
    };
    let Some(p) = job else {
        return;
    };
    GUARD_CAUGHT.fetch_add(1, Ordering::Relaxed);
    tracing::error!(
        key = p.key,
        shaders = ?p.shaders,
        rip = format_args!("{:#x}", FAULT_RIP[slot].load(Ordering::Relaxed)),
        address = format_args!("{:#x}", FAULT_ADDR[slot].load(Ordering::Relaxed)),
        "the driver's compiler crashed making a pipeline: it is left out, the worker is replaced (larp #208; LARP_COMPILER_GUARD=0: not caught)"
    );
    let known = bad_keys(|keys| !keys.insert(p.key.clone()));
    if !known
        && let Some(dir) = super::blobs::dir()
    {
        use std::io::Write;
        let path = dir.join(WARM_BAD_FILE);
        let fingerprint = warm_fingerprint();
        let listed = std::fs::read_to_string(&path).unwrap_or_default();
        let line = if has_strike(&listed, &p.key, &fingerprint) {
            format_bad_entry(&p.key, &fingerprint, &format!("ended the compiler in two runs: {:?}", p.shaders))
        } else {
            strike_line(&p.key, &fingerprint, &format!("{:?}", p.shaders))
        };
        if let Ok(mut f) = std::fs::OpenOptions::new().create(true).append(true).open(&path) {
            let _ = writeln!(f, "{line}");
        }
    }
    let _ = p.made.set(None);
    std::sync::atomic::fence(Ordering::SeqCst);
    {
        let (lock, done) = &DONE;
        let _held = lock.lock().unwrap_or_else(|e| e.into_inner());
        done.notify_all();
    }
    BUSY.fetch_sub(1, Ordering::Relaxed);
    WORKERS.fetch_sub(1, Ordering::Relaxed);
    finished(&p);
    let caught = GUARD_CAUGHT.load(Ordering::Relaxed);
    if caught > MAX_GUARD_REPLACEMENTS {
        crate::host::fail(format_args!(
            "pipelines: the driver's compiler crashed {caught} times in this run; each crash is noted in warm-bad.txt \
             and a pipeline that crashes it in two runs is left out from then on (larp #208; LARP_COMPILER_GUARD=0: \
             not caught)"
        ));
    } else {
        let total = WORKER_TOTAL.load(Ordering::Acquire).max(1);
        if !spawn_worker(slot % total, total) {
            tracing::warn!("no worker to take the place of the one the compiler crashed under");
        }
    }
}

const BOOSTABLE: usize = 64;
static WORKER_HANDLES: [AtomicUsize; BOOSTABLE] = [const { AtomicUsize::new(0) }; BOOSTABLE];
const BOOST_NONE: u8 = 0;
const BOOST_CHECKING: u8 = 1;
const BOOST_RAISED: u8 = 2;
static BOOSTED: [AtomicU8; BOOSTABLE] = [const { AtomicU8::new(BOOST_NONE) }; BOOSTABLE];
static PRIORITY_LOCKS: [Mutex<()>; BOOSTABLE] = [const { Mutex::new(()) }; BOOSTABLE];
static BOOSTS: AtomicU64 = AtomicU64::new(0);

fn worker_id(i: usize) -> u32 {
    u32::try_from(i + 1).unwrap_or(u32::MAX)
}

fn set_own_thread_priority(normal: bool) -> bool {
    use windows_sys::Win32::System::Threading::{
        GetCurrentThread, SetThreadPriority, THREAD_PRIORITY_BELOW_NORMAL, THREAD_PRIORITY_NORMAL,
    };
    let priority = if normal { THREAD_PRIORITY_NORMAL } else { THREAD_PRIORITY_BELOW_NORMAL };
    // SAFETY: a plain call on our own thread's pseudo handle.
    unsafe { SetThreadPriority(GetCurrentThread(), priority) != 0 }
}

fn register_worker(i: usize) {
    use windows_sys::Win32::Foundation::{DuplicateHandle, HANDLE};
    use windows_sys::Win32::System::Threading::{
        GetCurrentProcess, GetCurrentThread, THREAD_QUERY_LIMITED_INFORMATION, THREAD_SET_LIMITED_INFORMATION,
    };
    let Some(slot) = WORKER_HANDLES.get(i) else { return };
    let mut handle: HANDLE = std::ptr::null_mut();
    // SAFETY: duplicates this thread's pseudo handle into a real one for this process.
    let duplicated = unsafe {
        DuplicateHandle(
            GetCurrentProcess(),
            GetCurrentThread(),
            GetCurrentProcess(),
            &mut handle,
            THREAD_SET_LIMITED_INFORMATION | THREAD_QUERY_LIMITED_INFORMATION,
            0,
            0,
        )
    } != 0;
    if duplicated {
        slot.store(handle as usize, Ordering::Release);
    }
}

fn boost_target(maker: u32, made: bool) -> Option<usize> {
    let i = usize::try_from(maker).ok()?.checked_sub(1)?;
    (!made && i < BOOSTABLE).then_some(i)
}

fn raise_marked(
    lock: &Mutex<()>,
    mark: &AtomicU8,
    still_making: impl FnOnce() -> bool,
    raise: impl FnOnce() -> bool,
) -> bool {
    if mark.load(Ordering::Acquire) == BOOST_RAISED {
        return false;
    }
    let _held = lock.lock().unwrap_or_else(|e| e.into_inner());
    if mark.load(Ordering::Relaxed) == BOOST_RAISED {
        return false;
    }
    mark.store(BOOST_CHECKING, Ordering::SeqCst);
    if still_making() && raise() {
        mark.store(BOOST_RAISED, Ordering::SeqCst);
        return true;
    }
    mark.store(BOOST_NONE, Ordering::SeqCst);
    false
}

fn after_made(lock: &Mutex<()>, mark: &AtomicU8, raised: Option<bool>) -> Option<bool> {
    if mark.load(Ordering::SeqCst) == BOOST_NONE {
        return raised;
    }
    let _held = lock.lock().unwrap_or_else(|e| e.into_inner());
    if mark.swap(BOOST_NONE, Ordering::SeqCst) == BOOST_RAISED { None } else { raised }
}

fn set_own_priority(
    lock: &Mutex<()>,
    mark: &AtomicU8,
    raised: Option<bool>,
    want: bool,
    set: impl FnOnce(bool),
) -> Option<bool> {
    if raised == Some(want) {
        return raised;
    }
    let _held = lock.lock().unwrap_or_else(|e| e.into_inner());
    if mark.load(Ordering::Relaxed) == BOOST_RAISED {
        return raised;
    }
    set(want);
    Some(want)
}

fn boost_on_pop(lock: &Mutex<()>, mark: &AtomicU8, p: &Pending, raise: impl FnOnce() -> bool) -> bool {
    p.asked.load(Ordering::Relaxed) != u64::MAX && raise_marked(lock, mark, || true, raise)
}

fn boost_maker_in(p: &Pending, locks: &[Mutex<()>], marks: &[AtomicU8], raise: impl FnOnce(usize) -> bool) -> bool {
    let target = || boost_target(p.maker.load(Ordering::SeqCst), p.made.get().is_some());
    let Some(i) = target() else { return false };
    let (Some(lock), Some(mark)) = (locks.get(i), marks.get(i)) else { return false };
    raise_marked(lock, mark, || target() == Some(i), || raise(i))
}

fn boost_maker(p: &Pending) {
    let raised = boost_maker_in(p, &PRIORITY_LOCKS, &BOOSTED, |i| {
        let handle = WORKER_HANDLES[i].load(Ordering::Acquire);
        handle != 0
            && unsafe {
                use windows_sys::Win32::System::Threading::{SetThreadPriority, THREAD_PRIORITY_NORMAL};
                SetThreadPriority(handle as windows_sys::Win32::Foundation::HANDLE, THREAD_PRIORITY_NORMAL) != 0
            }
    });
    if raised {
        BOOSTS.fetch_add(1, Ordering::Relaxed);
    }
}

struct Making<'a> {
    slot: &'a AtomicU32,
    id: u32,
}

impl<'a> Making<'a> {
    fn new(slot: &'a AtomicU32, id: u32) -> Self {
        Self { slot, id }
    }
}

impl Drop for Making<'_> {
    fn drop(&mut self) {
        let _ = self.slot.compare_exchange(self.id, 0, Ordering::SeqCst, Ordering::SeqCst);
    }
}

/// The workers' time since the start, in ns: waiting for a pipeline to
/// make, and making them (of which the translations' and the host's are
/// `TRANSLATION_NS` and the blobs' counts). Read by [`say_drained`].
static WORKER_NS: [AtomicU64; 2] = [const { AtomicU64::new(0) }; 2];

/// The most pipelines waiting at once since the workers last ran out.
static PEAK: AtomicU64 = AtomicU64::new(0);

/// The workers ran out of work: the "host pipelines: all made" line, after
/// a batch of 10 or more.
fn say_drained() {
    use super::blobs::{LOADED, MADE};
    if PEAK.swap(0, Ordering::Relaxed) >= 10 {
        tracing::debug!(
            made = MADE.load(Ordering::Relaxed),
            loaded = LOADED.load(Ordering::Relaxed),
            made_by_title_threads = MADE_HERE.load(Ordering::Relaxed),
            kept_for_draws = KEPT_FOR_DRAWS.load(Ordering::Relaxed),
            kept_drawn_before = KEPT_DRAWN.load(Ordering::Relaxed),
            kept_compute = KEPT_COMPUTE.load(Ordering::Relaxed),
            released_unasked = RELEASED.load(Ordering::Relaxed),
            not_made_blob_on_disk = super::blobs::PASSED_OVER.load(Ordering::Relaxed),
            manifest_skipped = super::manifest::SKIPPED.load(Ordering::Relaxed),
            lasting_waits_kept = KEPT[0].load(Ordering::Relaxed),
            lasting_waits_lost = KEPT[1].load(Ordering::Relaxed),
            lasting_wait_ms = KEPT_MS.load(Ordering::Relaxed),
            created_graphics = CREATED[0].load(Ordering::Relaxed),
            created_compute = CREATED[1].load(Ordering::Relaxed),
            short_wait_episodes = SHORT[0].load(Ordering::Relaxed),
            short_wait_episode_ms = SHORT[1].load(Ordering::Relaxed),
            watchdog_feeds = FEEDS.load(Ordering::Relaxed),
            commit_gb = format_args!("{:.1}", crate::host::private_bytes() as f64 / 1e9),
            workers_waiting_s = WORKER_NS[0].load(Ordering::Relaxed) / 1_000_000_000,
            workers_making_s = WORKER_NS[1].load(Ordering::Relaxed) / 1_000_000_000,
            translating_s = super::TRANSLATION_NS[0].load(Ordering::Relaxed) / 1_000_000_000,
            waiting_for_translations_s =
                super::TRANSLATION_NS[1].load(Ordering::Relaxed) / 1_000_000_000,
            "host pipelines: all made"
        );
    }
}

/// Breakable-glass alpha prepass pixel shader that crashes AMD's `amdxc64`
/// shader compiler on RX 9060 XT / 9070 XT (RDNA 3/4). Skipped automatically
/// on AMD GPUs unless `LARP_AMD_GLASS_PREPASS=1`.
const AMD_GLASS_PREPASS: &str = "cad3ecfdcdcf2a7d";

/// Shader hashes whose pipelines are skipped via `LARP_LEAVE_OUT=<hash>[,...]`.
fn leave_out() -> &'static [String] {
    static HASHES: OnceLock<Vec<String>> = OnceLock::new();
    HASHES.get_or_init(|| {
        std::env::var("LARP_LEAVE_OUT")
            .unwrap_or_default()
            .split(',')
            .map(|h| h.trim().to_ascii_lowercase())
            .filter(|h| h.len() == 16 && h.bytes().all(|b| b.is_ascii_hexdigit()))
            .collect()
    })
}

fn amd_glass_left_out(shaders: &[Arc<Shader>]) -> bool {
    static SKIP: OnceLock<bool> = OnceLock::new();
    let skip = *SKIP.get_or_init(|| {
        amd_glass_skip(
            std::env::var("LARP_AMD_GLASS_PREPASS").ok().as_deref(),
            crate::host::host().and_then(|h| h.adapter_ids()),
        )
    });
    skip && shaders.iter().any(|s| s.hash.eq_ignore_ascii_case(AMD_GLASS_PREPASS))
}

fn amd_glass_skip(asked: Option<&str>, adapter: Option<(u32, u32)>) -> bool {
    match asked.map(str::trim) {
        Some("1") => false,
        Some("0") => true,
        _ => adapter.is_some_and(|(vendor, device)| {
            vendor == 0x1002
                && (amd_rx9000(device)
                    || matches!(crate::amdgen::generation(device), Some(crate::amdgen::AmdGen::Rdna2)))
        }),
    }
}

/// Mesh program at whose `DispatchMesh` AMD's RX 9000 driver loses the device
/// (page fault, 0x887A0006): every GPU crash record with breadcrumbs from an
/// RX 9000 card that stopped at one of two programs stopped at this one or at
/// [`AMD_MESH_ASKED`] (larp-amd #65 on an RX 9060 XT, play logs 18 and 20 at the
/// gun shop; wizardslop #10, the zoom-in at the bachelor party). Left out by
/// default on an RX 9000 card ([`amd_leave_out`]).
const AMD_MESH_RX9000: &str = "06a8af4c912176a2";

/// Compute shader that hits a null dereference (`amdxc64.dll+0x861b9f`,
/// `0xC0000005` reading `0x8`) during `CreateComputePipelineState` on RX 9070 XT
/// (driver 32.0.32029.2010). Left out by default on RX 9000 (`LARP_AMD_LEAVE_OUT=off`
/// re-enables it).
const AMD_COMPUTE_RX9000: &str = "c1eee35dbc50a9ef";

/// The other mesh program such records stopped at (larp-amd #68 on an RX 9070 XT,
/// play log 17). Fewer reports: left out only when `LARP_AMD_LEAVE_OUT` names it.
const AMD_MESH_ASKED: &str = "4cc64e0e379e2541";

/// Whether an AMD card's PCI device id is an RX 9000 card (RDNA 4: Navi 48
/// 0x7550, Navi 44 0x7590), by the id and not by its driver.
fn amd_rx9000(device_id: u32) -> bool {
    device_id & 0xff00 == 0x7500
}

/// The programs `LARP_AMD_LEAVE_OUT` leaves out on an AMD card: unset or
/// `default`, [`AMD_MESH_RX9000`] on an RX 9000 card and none on others; `off`
/// (or `0`, `none`), none; else a list of `default`, `on` (or `1`: that
/// program on any AMD card, an RX 7000 too) and 16-digit hashes, as
/// `default,4cc64e0e379e2541`. A list without `default` replaces it.
fn amd_leave_out_list(value: Option<&str>, rx9000: bool) -> Vec<String> {
    let value = value.map(str::trim).filter(|v| !v.is_empty()).unwrap_or("default");
    if matches!(value.to_ascii_lowercase().as_str(), "off" | "0" | "none") {
        return Vec::new();
    }
    let mut list = Vec::new();
    for token in value.split(',').map(|t| t.trim().to_ascii_lowercase()) {
        match token.as_str() {
            "default" if rx9000 => {
                for h in [AMD_MESH_RX9000, AMD_COMPUTE_RX9000] {
                    if !list.iter().any(|x| x == h) {
                        list.push(h.to_owned());
                    }
                }
            }
            "default" => continue,
            "on" | "1" => {
                if !list.iter().any(|x| x == AMD_MESH_RX9000) {
                    list.push(AMD_MESH_RX9000.to_owned());
                }
            }
            h if h.len() == 16 && h.bytes().all(|b| b.is_ascii_hexdigit()) => {
                if !list.contains(&token) {
                    list.push(token);
                }
            }
            _ => continue,
        }
    }
    list
}

/// [`amd_leave_out_list`] for this host: none on a card that is not AMD's.
fn amd_leave_out() -> &'static [String] {
    static HASHES: OnceLock<Vec<String>> = OnceLock::new();
    HASHES.get_or_init(|| {
        let ids = crate::host::host().and_then(|h| h.adapter_ids());
        match ids {
            Some((0x1002, device)) => {
                amd_leave_out_list(std::env::var("LARP_AMD_LEAVE_OUT").ok().as_deref(), amd_rx9000(device))
            }
            _ => Vec::new(),
        }
    })
}

/// Why [`amd_leave_out`] leaves `hash` out, for the log.
fn amd_leave_out_why(hash: &str) -> &'static str {
    match hash {
        AMD_MESH_RX9000 => {
            "AMD RX 9000: the driver loses the device at this mesh program's dispatch (LARP_AMD_LEAVE_OUT=off draws it)"
        }
        AMD_COMPUTE_RX9000 => {
            "AMD RX 9000: amdxc64 compiler crash during CreateComputePipelineState (LARP_AMD_LEAVE_OUT=off keeps it)"
        }
        AMD_MESH_ASKED => "AMD: named in LARP_AMD_LEAVE_OUT (mesh program of a second crash record)",
        _ => "AMD: named in LARP_AMD_LEAVE_OUT",
    }
}

/// Says once, at the first pipeline the host makes (at the start), which
/// programs' pipelines this run leaves out and why.
fn say_left_out() {
    static SAID: std::sync::Once = std::sync::Once::new();
    SAID.call_once(|| {
        let mut out: Vec<String> = Vec::new();
        for h in leave_out() {
            out.push(format!("{h} (named in LARP_LEAVE_OUT)"));
        }
        for h in amd_leave_out() {
            if !leave_out().contains(h) {
                out.push(format!("{h} ({})", amd_leave_out_why(h)));
            }
        }
        if amd_glass_skip(
            std::env::var("LARP_AMD_GLASS_PREPASS").ok().as_deref(),
            crate::host::host().and_then(|h| h.adapter_ids()),
        ) {
            out.push(format!(
                "{AMD_GLASS_PREPASS} (RDNA 2 / RDNA 4 amdxc64 breakable-glass prepass crash workaround, LARP_AMD_GLASS_PREPASS=1 keeps it)"
            ));
        }
        if out.is_empty() {
            tracing::info!("pipelines left out: none");
        } else {
            tracing::info!(
                count = out.len(),
                "pipelines left out (their draws and dispatches are skipped): {}",
                out.join("; ")
            );
        }
    });
}

fn left_out(shaders: &[Arc<Shader>]) -> Option<&'static str> {
    say_left_out();
    if !leave_out().is_empty() && shaders.iter().any(|s| leave_out().contains(&s.hash)) {
        return Some("named in LARP_LEAVE_OUT");
    }
    if let Some(s) = shaders.iter().find(|s| amd_leave_out().iter().any(|h| s.hash.eq_ignore_ascii_case(h))) {
        return Some(amd_leave_out_why(&s.hash.to_ascii_lowercase()));
    }
    if amd_glass_left_out(shaders) {
        return Some("RDNA 2 / RDNA 4 amdxc64 breakable-glass prepass crash workaround (LARP_AMD_GLASS_PREPASS=1 keeps it)");
    }
    None
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn parse_wait_budget_handles_opt_in_values() {
        assert_eq!(parse_wait_budget(None), None);
        assert_eq!(parse_wait_budget(Some("")), None);
        assert_eq!(parse_wait_budget(Some("0")), None);
        assert_eq!(parse_wait_budget(Some(" 0 ")), None);
        assert_eq!(parse_wait_budget(Some("-5")), None);
        assert_eq!(parse_wait_budget(Some("invalid")), None);
        assert_eq!(parse_wait_budget(Some("8")), Some(Duration::from_millis(8)));
        assert_eq!(parse_wait_budget(Some(" 12 ")), Some(Duration::from_millis(12)));
    }

    #[test]
    fn rx9000_by_device_id() {
        assert!(amd_rx9000(0x7550)); // RX 9070 XT, 9070 (Navi 48)
        assert!(amd_rx9000(0x7590)); // RX 9060 XT (Navi 44)
        assert!(!amd_rx9000(0x744c)); // RX 7900 XTX (Navi 31)
        assert!(!amd_rx9000(0x747e)); // RX 7800 XT (Navi 32)
        assert!(!amd_rx9000(0x73df)); // RX 6700 XT (Navi 22)
        assert!(!amd_rx9000(0x73bf)); // RX 6800 XT (Navi 21)
    }

    #[test]
    fn should_skip_amd_glass_prepass_on_rdna4_and_rdna2_unless_asked() {
        for device in [0x7550u32, 0x7590, 0x73bf, 0x73df] {
            assert!(amd_glass_skip(None, Some((0x1002, device))));
            assert!(!amd_glass_skip(Some("1"), Some((0x1002, device))));
        }
        assert!(!amd_glass_skip(None, Some((0x1002, 0x744c))));
        assert!(amd_glass_skip(Some("0"), Some((0x1002, 0x744c))));
        assert!(!amd_glass_skip(None, Some((0x10de, 0x2684))));
        assert!(!amd_glass_skip(None, None));
    }

    #[test]
    fn amd_leave_out_defaults_and_switch() {
        let rx9000 = |v: Option<&str>| amd_leave_out_list(v, true);
        let other = |v: Option<&str>| amd_leave_out_list(v, false);
        // Unset or default: the RX 9000 programs on an RX 9000 card, none elsewhere.
        assert_eq!(rx9000(None), vec![AMD_MESH_RX9000, AMD_COMPUTE_RX9000]);
        assert_eq!(rx9000(Some("")), vec![AMD_MESH_RX9000, AMD_COMPUTE_RX9000]);
        assert_eq!(rx9000(Some("default")), vec![AMD_MESH_RX9000, AMD_COMPUTE_RX9000]);
        assert!(other(None).is_empty());
        assert!(other(Some("default")).is_empty());
        // off draws it.
        assert!(rx9000(Some("off")).is_empty());
        assert!(rx9000(Some(" 0 ")).is_empty());
        assert!(rx9000(Some("None")).is_empty());
        // on: the program on any AMD card (an RX 7000 tester).
        assert_eq!(other(Some("on")), vec![AMD_MESH_RX9000]);
        assert_eq!(other(Some("1")), vec![AMD_MESH_RX9000]);
        // The second program only when named, added to the default or alone.
        assert_eq!(
            rx9000(Some("default,4cc64e0e379e2541")),
            vec![AMD_MESH_RX9000, AMD_COMPUTE_RX9000, AMD_MESH_ASKED]
        );
        assert_eq!(other(Some("default,4CC64E0E379E2541")), vec![AMD_MESH_ASKED]);
        assert_eq!(rx9000(Some("4cc64e0e379e2541")), vec![AMD_MESH_ASKED]);
        assert_eq!(other(Some("on,4cc64e0e379e2541")), vec![AMD_MESH_RX9000, AMD_MESH_ASKED]);
        // Duplicates once; words and short hashes not understood are passed over.
        assert_eq!(
            rx9000(Some("default,on,06a8af4c912176a2,xyz,1234")),
            vec![AMD_MESH_RX9000, AMD_COMPUTE_RX9000]
        );
    }

    #[test]
    fn a_wait_is_said_only_when_long_and_in_play() {
        assert!(long_in_play(LONG_WAIT, false));
        assert!(long_in_play(Duration::from_secs(5), false));
        assert!(!long_in_play(LONG_WAIT - Duration::from_millis(1), false));
        assert!(!long_in_play(Duration::from_secs(5), true));
    }

    fn pending(stage: &'static str, name: &str) -> Arc<Pending> {
        let shader = Arc::new(Shader {
            stage,
            hash: name.to_owned(),
            container: Vec::new(),
            translated: OnceLock::new(),
            quad: OnceLock::new(),
            cull: false,
            dof: false,
        });
        Arc::new(Pending::new(vec![shader], None))
    }

    fn drained(queue: &mut Queue, rest: bool) -> Vec<(String, bool)> {
        std::iter::from_fn(|| queue.pop(0, rest)).map(|(p, of_rest)| (p.shaders[0].hash.clone(), of_rest)).collect()
    }

    fn named(list: &[(&str, bool)]) -> Vec<(String, bool)> {
        list.iter().map(|&(name, of_rest)| (name.to_owned(), of_rest)).collect()
    }

    #[test]
    fn hold_switch_parses() {
        assert!(!parse_hold_drawn(None));
        assert!(!parse_hold_drawn(Some("all")));
        assert!(!parse_hold_drawn(Some("")));
        assert!(!parse_hold_drawn(Some("1")));
        assert!(parse_hold_drawn(Some("drawn")));
        assert!(parse_hold_drawn(Some(" Drawn ")));
    }

    #[test]
    fn background_workers_parse_within_1_to_32() {
        assert_eq!(parse_background_workers(None), BACKGROUND_WORKERS);
        assert_eq!(parse_background_workers(Some("x")), BACKGROUND_WORKERS);
        assert_eq!(parse_background_workers(Some(" 4 ")), 4);
        assert_eq!(parse_background_workers(Some("0")), 1);
        assert_eq!(parse_background_workers(Some("99")), 32);
    }

    #[test]
    fn workers_take_their_roles_only_after_a_drawn_hold() {
        // During any hold, and with an `all` hold, every worker makes anything.
        for i in 0..12 {
            assert_eq!(role(i, 12, 2, false), Role::Any);
        }
        // After a `drawn` hold: one for what the title waits for, two for
        // the rest as well, the others end.
        assert_eq!(role(0, 12, 2, true), Role::Foreground);
        assert_eq!(role(1, 12, 2, true), Role::Any);
        assert_eq!(role(2, 12, 2, true), Role::Any);
        assert_eq!(role(3, 12, 2, true), Role::Leave);
        assert_eq!(role(11, 12, 2, true), Role::Leave);
        // A single worker makes anything; more asked than there are, all stay.
        assert_eq!(role(0, 1, 2, true), Role::Any);
        assert_eq!(role(1, 2, 5, true), Role::Any);
    }

    #[test]
    fn queue_makes_asked_then_first_lane_then_the_rest() {
        let mut queue = Queue::new();
        let [r1, f1, r2, f2] =
            [pending("vertex", "r1"), pending("compute", "f1"), pending("vertex", "r2"), pending("vertex", "f2")];
        assert_eq!(queue.push(&r1, QUEUED, false), Some(true));
        assert_eq!(queue.push(&f1, QUEUED, true), Some(true));
        assert_eq!(queue.push(&r2, QUEUED, false), Some(true));
        assert_eq!(queue.push(&f2, QUEUED, true), Some(true));
        assert!(f1.first.load(Ordering::Relaxed) && f2.first.load(Ordering::Relaxed));
        assert!(!r1.first.load(Ordering::Relaxed) && !r2.first.load(Ordering::Relaxed));
        // Queued again changes nothing; asked for, it goes ahead of all.
        assert_eq!(queue.push(&r1, QUEUED, false), None);
        assert_eq!(queue.push(&r2, REQUESTED, false), Some(false));
        // A worker for the foreground takes no part of the rest.
        assert_eq!(drained(&mut queue, false), named(&[("r2", false), ("f1", false), ("f2", false)]));
        assert_eq!(drained(&mut queue, true), named(&[("r1", true)]));
        assert_eq!(r1.queue_state.load(Ordering::Relaxed), MAKING);
    }

    #[test]
    fn queue_without_a_first_lane_keeps_the_order_queued() {
        let mut queue = Queue::new();
        let [a, b, c] = [pending("vertex", "a"), pending("compute", "b"), pending("vertex", "c")];
        for p in [&a, &b, &c] {
            assert_eq!(queue.push(p, QUEUED, false), Some(true));
        }
        assert_eq!(queue.push(&c, REQUESTED, false), Some(false));
        // A title thread claimed `a` meanwhile: passed over.
        a.queue_state.store(MAKING, Ordering::Relaxed);
        assert_eq!(drained(&mut queue, true), named(&[("c", false), ("b", true)]));
    }

    #[test]
    fn compiler_guard_defaults_to_rdna2_only_and_honors_explicit_overrides() {
        assert!(!super::compiler_guard_enabled(None, false)); // RDNA 4 / RDNA 3 / NVIDIA default off
        assert!(super::compiler_guard_enabled(None, true));   // RDNA 2 default on
        assert!(!super::compiler_guard_enabled(Some(""), false));
        assert!(super::compiler_guard_enabled(Some("1"), false));
        assert!(!super::compiler_guard_enabled(Some("0"), true));
        assert!(!super::compiler_guard_enabled(Some("off"), true));
    }

    #[test]
    fn default_used_resident_cap_scales_with_vram_budget() {
        assert_eq!(default_used_resident_cap(None, None), USED_RESIDENT_CAP);
        assert_eq!(default_used_resident_cap(Some(8 << 30), Some(32 << 30)), USED_RESIDENT_CAP);
        assert_eq!(default_used_resident_cap(Some((12 << 30) - 1), Some(32 << 30)), USED_RESIDENT_CAP);
        assert_eq!(default_used_resident_cap(Some(12 << 30), Some(32 << 30)), USED_RESIDENT_CAP_HIGH_VRAM);
        assert_eq!(default_used_resident_cap(Some(15 << 30), Some(32 << 30)), USED_RESIDENT_CAP_HIGH_VRAM);
        assert_eq!(default_used_resident_cap(Some(16 << 30), Some(16 << 30)), USED_RESIDENT_CAP_SMALL_RAM);
        assert_eq!(default_used_resident_cap(None, Some(16 << 30)), USED_RESIDENT_CAP_SMALL_RAM);
    }
}
