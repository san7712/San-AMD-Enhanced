//! The title's view slots go back to its pool only when no list in flight
//! can name them, and their host slots keep what they showed until then.
//!
//! The title gives a view slot back with `desc_view_pool_free`, a lock-free
//! push onto a list that is last in, first out, with no frame count and no
//! fence: the slot freed last is the next one handed out.
//! Two of its paths free a slot
//! while frames in flight still pick it by the index in their data (a
//! material's parameter change, the mip record's release): lists recorded
//! before the free, and for the mip record's release lists of the frame
//! being recorded at the free, recorded after it, carry the index (the same
//! section). On the console that shows nothing: at most one frame is in
//! flight, and a slot handed out again names nothing until its texture's
//! reads are complete, then complete memory. Here the slot's next view is of
//! a host texture whose bytes are copied in at the next submission, and a
//! list sent before reads the texture's piece of the heap as it was left.
//!
//! So the push waits: [`defer`] (from the detour of `desc_view_pool_free`,
//! on the title's thread) queues the slot, and it is pushed ([`send`], and
//! at each later free) when [`FRAMES`] frames have begun since and every
//! submission started by then has finished. The frames counted are the
//! title's submit thread's (`crate::frame::current`: the frame-begin items it
//! has processed), not its render thread's, and a frame's lists are all
//! submitted once the submit thread begins the next frame. While the render
//! thread records frame M, the last frame whose lists can name the slot is
//! M, and the count is M-2 at least: the render thread waits for the present
//! before the last, no more.
//! Once it has recorded M, that last frame is M+1, which the update thread
//! builds then and whose draw data may name the slot, and the count is M-1
//! at least. Either way the count rises by three before every such list is
//! submitted. Until the
//! push no view can be written in the slot: the pool does not have it. The
//! layer's own state is as before: the detour tells it at the title's call
//! that the slot is freed (`crate::descriptor` `view_slot_freeing`,
//! `view_slot_freed`), and its record reads as no view from then
//! ([`defer`] clears the word the push will overwrite with the list's link;
//! no title code reads a freed slot's record).
//!
//! The same wait keeps the host slot: a slot freed while it showed a texture
//! of `crate::texevents`' registry keeps showing it while the slot waits here
//! (`crate::texevents::freed_held`), for the lists above, which may run up to
//! the push. Just before the push [`send`] ends that hold, and the host slot
//! is made from its record, null (`crate::texevents::slot_returning`): after
//! the push the pool may give the slot to a view on any thread at once, and
//! that view's making must find the hold over. So no record is ever written
//! in a slot whose hold stands, and one clock, this module's, ends both.
//!
//! The pool has no count of its own and `desc_view_pool_alloc` returns 0
//! from an empty list, untested by its callers. More than [`LIMIT`] slots
//! waiting is taken as a fault of this module's: the oldest are pushed
//! early, their holds ended first all the same, counted and said once.
//!
//! What the push calls is the title's function as it was, which is a
//! compare-and-exchange loop on the pool's globals and may run on any
//! thread.

use std::collections::VecDeque;
use std::sync::Mutex;
use std::sync::atomic::{AtomicBool, AtomicU64, AtomicUsize, Ordering::{Acquire, Relaxed, Release}};

/// Frames the submit thread must have begun since a free before its stamp
/// is taken (module comment).
const FRAMES: u64 = 3;

/// Slots waiting at most. The pool holds 327,680; a driven run frees up to
/// some 2,800 a frame.
const LIMIT: usize = 65_536;

struct Waiting {
    slot: u64,
    /// The frame of the free.
    frame: u64,
    /// The submission watermark when [`FRAMES`] frames had begun since the
    /// free and no `thin` / `queue::held` work was pending; 0 until then.
    stamp: u64,
    /// Host graphics queue fence value that must complete before return.
    gfx_fence: u64,
    /// Host compute queue fence value that must complete before return.
    cmp_fence: u64,
}

struct Queue {
    entries: VecDeque<Waiting>,
    /// Length of the stamped prefix `entries[0..stamped]` whose entries all
    /// have `stamp != 0`; every entry at `stamped..` still has `stamp == 0`.
    /// Advancing this cursor avoids rescanning thousands of already-stamped
    /// entries on every `defer` / `send`.
    stamped: usize,
}

impl Queue {
    const fn new() -> Self {
        Self {
            entries: VecDeque::new(),
            stamped: 0,
        }
    }

    fn push(&mut self, slot: u64, frame: u64) {
        self.entries.push_back(Waiting {
            slot,
            frame,
            stamp: 0,
            gfx_fence: 0,
            cmp_fence: 0,
        });
    }

    /// Stamps newly eligible entries starting at `self.stamped` (conservatively
    /// advancing `stamp` by 1 submission when `pending` is true so `thin` /
    /// `queue::held` work never starves stamping) and drains all entries whose
    /// GPU fences and submission count have completed (or that exceed `LIMIT`).
    fn take_ready(
        &mut self,
        frame: u64,
        watermark: crate::host::GpuWatermark,
        completed: crate::host::GpuWatermark,
        pending: bool,
    ) -> (Vec<u64>, u64, u64) {
        if self.entries.is_empty() {
            return (Vec::new(), 0, 0);
        }
        // Oldest first, so the frames and the stamps rise along the queue.
        let stamp_value = if pending {
            watermark.submission.saturating_add(1)
        } else {
            watermark.submission.max(1)
        };
        while let Some(w) = self.entries.get_mut(self.stamped) {
            if frame < w.frame.saturating_add(FRAMES) {
                break;
            }
            w.stamp = stamp_value;
            w.gfx_fence = watermark.graphics_fence;
            w.cmp_fence = watermark.compute_fence;
            self.stamped += 1;
        }
        let mut ready = Vec::new();
        let mut early = 0u64;
        let mut waited_frames = 0u64;
        while let Some(w) = self.entries.front() {
            let over = self.entries.len() > LIMIT;
            let done = w.stamp != 0
                && completed.submission >= w.stamp
                && completed.graphics_fence >= w.gfx_fence
                && completed.compute_fence >= w.cmp_fence;
            if !over && !done {
                break;
            }
            let was_stamped = w.stamp != 0;
            early += u64::from(over && !done);
            waited_frames += frame.saturating_sub(w.frame);
            ready.push(w.slot);
            self.entries.pop_front();
            if was_stamped {
                self.stamped -= 1;
            }
        }
        (ready, early, waited_frames)
    }
}

#[repr(align(64))]
struct Aligned<T>(T);

impl<T> std::ops::Deref for Aligned<T> {
    type Target = T;

    #[inline]
    fn deref(&self) -> &T {
        &self.0
    }
}

static QUEUE: Mutex<Queue> = Mutex::new(Queue::new());
/// Lock-free mirror of `!QUEUE.entries.is_empty()` so [`send`] skips locking
/// `QUEUE` when idle. Isolated on its own cache line away from [`FRAME`].
static HAS_WAITING: Aligned<AtomicBool> = Aligned(AtomicBool::new(false));

/// `desc_view_pool_free` as it was (`apps/larp` `hooks`), as an address;
/// 0 until the detour is placed. Write-once, isolated from hot counters.
static PUSH: Aligned<AtomicUsize> = Aligned(AtomicUsize::new(0));

const DEFERRED: usize = 0;
const PUSHED: usize = 1;
const EARLY: usize = 2;
const WAITED_FRAMES: usize = 3;
/// Host slots made null while their slot waits here: of texture and other
/// views (must be 0: `crate::texevents::freed_held` keeps a registry
/// texture's), of buffer views (the draws' pass over the buffer views picked
/// by index, `crate::draw`, looks at a freed one again and makes it null).
#[cfg_attr(not(feature = "diagnostics"), allow(dead_code))]
const NULLED_WAITING: usize = 4;
const COUNTS: usize = 6;
static FRAME: [AtomicU64; COUNTS] = [const { AtomicU64::new(0) }; COUNTS];
static MOST: AtomicU64 = AtomicU64::new(0);
static EARLY_SAID: AtomicU64 = AtomicU64::new(0);
/// The slots in [`QUEUE`], by their record's address, sharded to avoid global
/// lock contention between `defer`, `finish_send`, and `HostHeap::make_from`.
const WAITING_SHARDS: usize = 64;
static WAITING: [Mutex<Option<std::collections::HashSet<u64>>>; WAITING_SHARDS] =
    [const { Mutex::new(None) }; WAITING_SHARDS];
/// Lock-free count of entries in [`WAITING`] so [`waits`] skips locking when empty.
static WAITING_COUNT: AtomicUsize = AtomicUsize::new(0);

#[inline]
fn waiting_shard(slot: u64) -> &'static Mutex<Option<std::collections::HashSet<u64>>> {
    &WAITING[((slot >> 5) as usize) & (WAITING_SHARDS - 1)]
}

/// Whether the `desc_view_pool_free` detour is installed and holding freed
/// view slots back until in-flight GPU work finishes.
pub(crate) fn active() -> bool {
    PUSH.load(Relaxed) != 0
}

/// Whether the slot at `slot` (its record's address) waits here for its push
/// back to the title's pool.
pub(crate) fn waits(slot: u64) -> bool {
    if WAITING_COUNT.load(Acquire) == 0 {
        return false;
    }
    waiting_shard(slot)
        .lock()
        .unwrap_or_else(|e| e.into_inner())
        .as_ref()
        .is_some_and(|w| w.contains(&slot))
}

fn mark_waiting(slot: u64) {
    if waiting_shard(slot)
        .lock()
        .unwrap_or_else(|e| e.into_inner())
        .get_or_insert_with(Default::default)
        .insert(slot)
    {
        WAITING_COUNT.fetch_add(1, Release);
    }
}

fn unmark_waiting(slot: u64) {
    if waiting_shard(slot)
        .lock()
        .unwrap_or_else(|e| e.into_inner())
        .as_mut()
        .is_some_and(|w| w.remove(&slot))
    {
        WAITING_COUNT.fetch_sub(1, Release);
    }
}

/// The detour is placed: `push` is `desc_view_pool_free` as it was.
pub fn placed(push: usize) {
    PUSH.store(push, Relaxed);
}

/// The title freed the view slot at `slot` (its record's address), and the
/// layer has been told: the record reads as no view from here on, and the
/// slot goes back to the title's pool when no list in flight can name it
/// (module comment). The slots that can go back now do.
pub fn defer(slot: u64) {
    // Register in WAITING before clearing the record's tag word so a concurrent
    // HostHeap::make_from that sees tag == 0 always observes waits(slot) == true
    // and preserves the live host descriptor until in-flight GPU work finishes.
    mark_waiting(slot);
    // A write of the record, counted as the layer's writes are
    // (`crate::descriptor::writing`).
    {
        let _writing = crate::descriptor::writing(slot);
        // SAFETY: the slot's record, which the title gave up with this call
        // and which no thread writes until the pool hands the slot out
        // again; the push writes this word.
        unsafe { (slot as *mut u32).write_unaligned(0) };
    }
    FRAME[DEFERRED].fetch_add(1, Relaxed);
    let push = PUSH.load(Relaxed);
    let (ready, early, waited_frames) = {
        let mut q = QUEUE.lock().unwrap_or_else(|e| e.into_inner());
        let frame = crate::frame::current();
        q.push(slot, frame);
        MOST.fetch_max(q.entries.len() as u64, Relaxed);
        let out = if push != 0 {
            let pending = crate::list::thin_busy()
                || crate::queue::has_held_runs()
                || (!crate::host::in_submit() && crate::queue::submitting());
            let (watermark, completed) = (crate::host::gpu_watermark(), crate::host::gpu_completed());
            q.take_ready(frame, watermark, completed, pending)
        } else {
            (Vec::new(), 0, 0)
        };
        HAS_WAITING.store(!q.entries.is_empty(), Release);
        out
    };
    if push != 0 {
        finish_send(push, ready, early, waited_frames);
    }
}

fn finish_send(push: usize, ready: Vec<u64>, early: u64, waited_frames: u64) {
    if waited_frames > 0 {
        FRAME[WAITED_FRAMES].fetch_add(waited_frames, Relaxed);
    }
    if early > 0 {
        FRAME[EARLY].fetch_add(early, Relaxed);
        if EARLY_SAID.swap(1, Relaxed) == 0 {
            tracing::warn!(
                "freed view slots: more than {LIMIT} wait to go back to the title's pool; the oldest go back before \
                 their lists have finished (said once; counted in the periodic line)"
            );
        }
    }
    if ready.is_empty() {
        return;
    }
    FRAME[PUSHED].fetch_add(ready.len() as u64, Relaxed);
    // SAFETY: `desc_view_pool_free(slot)` as it was, for a slot the title
    // freed and nothing has taken since; a compare-and-exchange loop on the
    // pool's list, on any thread.
    let push: extern "system" fn(u64) -> u64 = unsafe { std::mem::transmute(push) };
    for slot in ready {
        // End the hold right before returning the host slot to null/clearing
        // t255 so `make_from` sees `waits(slot) == false`, while the title's
        // pool still does not hold `slot` until `push(slot)` runs below.
        unmark_waiting(slot);
        crate::texevents::slot_returning(slot);
        crate::descriptor::view_slot_returning(slot);
        push(slot);
    }
    crate::descriptor::drain_deferred_textures();
}

/// Pushes the slots whose wait is over (module comment), each after the
/// layer's hold on its host slot is ended; from [`defer`] and once a
/// submission (`Host::submit`). The holds are ended outside the queue's
/// lock: ending one takes the registry's lock and makes the host slot.
pub(crate) fn send() {
    send_with(true);
}

/// [`send`] invoked from `Host::submit`, where `queue::submitting()` is
/// true for the current submission itself (`IN_SUBMIT` covers it).
pub(crate) fn send_from_submit() {
    send_with(false);
}

fn send_with(check_submitting: bool) {
    let push = PUSH.load(Relaxed);
    if push == 0 || !HAS_WAITING.load(Acquire) {
        return;
    }
    let (ready, early, waited_frames) = {
        let mut q = QUEUE.lock().unwrap_or_else(|e| e.into_inner());
        if q.entries.is_empty() {
            HAS_WAITING.store(false, Release);
            return;
        }
        let frame = crate::frame::current();
        let pending = crate::list::thin_busy()
            || crate::queue::has_held_runs()
            || (check_submitting && !crate::host::in_submit() && crate::queue::submitting());
        let (watermark, completed) = (crate::host::gpu_watermark(), crate::host::gpu_completed());
        let out = q.take_ready(frame, watermark, completed, pending);
        if q.entries.is_empty() {
            HAS_WAITING.store(false, Release);
        }
        out
    };
    finish_send(push, ready, early, waited_frames);
}

/// Diagnostics: the host slot of the title slot at `handle` was made null;
/// `buffer`: it held a buffer view. Counted if the slot waits here; of
/// texture and other views, counted by `what` it showed (the texture's
/// description) for the periodic line, and the first [`SAID`] since the
/// start or the title's last frame reset ([`frame_reset`]) said with `how`
/// (who made it null). What it showed, if it was so counted.
#[cfg_attr(not(feature = "diagnostics"), allow(unused_variables))]
pub(crate) fn nulled(handle: u64, buffer: bool, what: impl FnOnce() -> String, how: impl FnOnce() -> String) -> Option<String> {
    #[cfg(feature = "diagnostics")]
    if PUSH.load(Relaxed) != 0
        && waiting_shard(handle)
            .lock()
            .unwrap_or_else(|e| e.into_inner())
            .as_ref()
            .is_some_and(|w| w.contains(&handle))
    {
        FRAME[NULLED_WAITING + usize::from(buffer)].fetch_add(1, Relaxed);
        if !buffer {
            let what = what();
            if NULLED_SAID.fetch_add(1, Relaxed) < SAID {
                tracing::trace!(
                    "freed view slots: the host slot of {handle:#x} made null while the slot is held back: it showed \
                     {what}; {} (frame {})",
                    how(),
                    crate::frame::current()
                );
            }
            *NULLED_BY.lock().unwrap_or_else(|e| e.into_inner()).get_or_insert_with(Default::default).entry(what.clone()).or_insert(0) += 1;
            return Some(what);
        }
    }
    None
}

/// The title's frame reset begins (`crate::dlss::resetting`): diagnostics
/// builds say the next [`SAID`] nulls of [`nulled`] again, those of what the
/// reset releases.
pub(crate) fn frame_reset() {
    #[cfg(feature = "diagnostics")]
    {
        NULLED_SAID.store(0, Relaxed);
        tracing::debug!("freed view slots: the title's frame reset begins (frame {})", crate::frame::current());
    }
}

/// The nulls [`nulled`] says at most, from the start and from each frame
/// reset.
#[cfg(feature = "diagnostics")]
const SAID: u64 = 200;
#[cfg(feature = "diagnostics")]
static NULLED_SAID: AtomicU64 = AtomicU64::new(0);
/// Since the last line: the nulls [`nulled`] counted of texture and other
/// views, by what the slot showed.
#[cfg(feature = "diagnostics")]
static NULLED_BY: Mutex<Option<std::collections::HashMap<String, u64>>> = Mutex::new(None);

/// The periodic line (diagnostics builds): per frame, the frees held back
/// and the slots pushed, how long they waited, those pushed early for the
/// limit (must be 0), and the host slots made null while they waited
/// ([`nulled`]), then those of texture and other views by what they showed.
pub(crate) fn line(frames: f64) {
    #[cfg(feature = "diagnostics")]
    {
        let c: [f64; COUNTS] = std::array::from_fn(|i| FRAME[i].swap(0, Relaxed) as f64);
        let waiting = QUEUE.lock().unwrap_or_else(|e| e.into_inner()).entries.len();
        if c[DEFERRED] > 0.0 || waiting > 0 {
            tracing::debug!(
                "freed view slots per frame: {:.1} held back from the title's pool, {:.1} given back (after {:.1} frames \
                 on average), {:.2} given back early for the limit of {LIMIT} waiting (expected 0); host slots made \
                 null while their slot was held back: of texture and other views {:.2} (expected 0), of buffer views \
                 {:.2}; now {waiting} wait, the most since the start {}",
                c[DEFERRED] / frames,
                c[PUSHED] / frames,
                if c[PUSHED] > 0.0 { c[WAITED_FRAMES] / c[PUSHED] } else { 0.0 },
                c[EARLY] / frames,
                c[NULLED_WAITING] / frames,
                c[NULLED_WAITING + 1] / frames,
                MOST.load(Relaxed),
            );
        }
        let by = NULLED_BY.lock().unwrap_or_else(|e| e.into_inner()).take().unwrap_or_default();
        if !by.is_empty() {
            let mut by: Vec<(String, u64)> = by.into_iter().collect();
            by.sort_unstable_by(|a, b| b.1.cmp(&a.1).then_with(|| a.0.cmp(&b.0)));
            let kinds = by.len();
            let most: Vec<String> = by.iter().take(16).map(|(what, n)| format!("{n} of {what}")).collect();
            tracing::debug!(
                "freed view slots: host slots of texture and other views made null while held back since the last \
                 line, by what they showed ({kinds} kinds, the 16 most): {}",
                most.join("; ")
            );
        }
    }
    #[cfg(not(feature = "diagnostics"))]
    let _ = frames;
}

#[cfg(test)]
mod tests {
    use super::*;

    fn ref_take_ready(
        q: &mut VecDeque<Waiting>,
        frame: u64,
        started: u64,
        finished: u64,
    ) -> (Vec<u64>, u64, u64) {
        if q.is_empty() {
            return (Vec::new(), 0, 0);
        }
        for w in q.iter_mut() {
            if w.stamp != 0 {
                continue;
            }
            if frame < w.frame.saturating_add(FRAMES) {
                break;
            }
            w.stamp = started.max(1);
        }
        let mut ready = Vec::new();
        let mut early = 0u64;
        let mut waited_frames = 0u64;
        while let Some(w) = q.front() {
            let over = q.len() > LIMIT;
            if !over && (w.stamp == 0 || finished < w.stamp) {
                break;
            }
            early += u64::from(over && (w.stamp == 0 || finished < w.stamp));
            waited_frames += frame.saturating_sub(w.frame);
            ready.push(w.slot);
            q.pop_front();
        }
        (ready, early, waited_frames)
    }

    #[test]
    fn queue_stamp_cursor_matches_full_scan_and_limit_eviction() {
        let mut fast = Queue::new();
        let mut reference: VecDeque<Waiting> = VecDeque::new();
        let mut slot = 0x1000u64;
        let mut frame = 1u64;
        let mut started = 1u64;
        let mut finished = 0u64;
        let wm = |s: u64| crate::host::GpuWatermark {
            submission: s,
            graphics_fence: s,
            compute_fence: 0,
        };

        for step in 0..400u64 {
            if step % 20 == 0 {
                frame += 1;
            }
            if step % 7 == 0 {
                started += 1;
            }
            if step % 11 == 0 && finished < started {
                finished += 1;
            }
            for _ in 0..5 {
                slot += 0x20;
                fast.push(slot, frame);
                reference.push_back(Waiting {
                    slot,
                    frame,
                    stamp: 0,
                    gfx_fence: 0,
                    cmp_fence: 0,
                });
                let got = fast.take_ready(frame, wm(started), wm(finished), false);
                let exp = ref_take_ready(&mut reference, frame, started, finished);
                assert_eq!(got, exp);
                assert_eq!(fast.entries.len(), reference.len());
                assert!(fast.stamped <= fast.entries.len());
            }
        }
        frame += FRAMES + 1;
        started += 1;
        finished = started;
        assert_eq!(
            fast.take_ready(frame, wm(started), wm(finished), false),
            ref_take_ready(&mut reference, frame, started, finished)
        );
        assert!(fast.entries.is_empty());
        assert_eq!(fast.stamped, 0);
    }

    #[test]
    fn slotfree_gates_on_gpu_fence_and_pending_thin_work() {
        let mut q = Queue::new();
        let slot = 0xCAFE_0000u64;
        q.push(slot, 10);

        let wm = crate::host::GpuWatermark {
            submission: 5,
            graphics_fence: 12,
            compute_fence: 3,
        };
        let done_sub_only = crate::host::GpuWatermark {
            submission: 5,
            graphics_fence: 11,
            compute_fence: 3,
        };
        let done_gfx_only = crate::host::GpuWatermark {
            submission: 5,
            graphics_fence: 12,
            compute_fence: 2,
        };
        let done_next_sub = crate::host::GpuWatermark {
            submission: 6,
            graphics_fence: 12,
            compute_fence: 3,
        };

        // When thin/held work is pending, stamp conservatively at (wm.submission + 1)
        // so stamping progresses without starvation while holding the slot past `wm`.
        let (ready, _, _) = q.take_ready(10 + FRAMES, wm, wm, true);
        assert!(ready.is_empty());
        assert_eq!(q.stamped, 1);

        // Still held while fences or the next submission lag.
        let (ready, _, _) = q.take_ready(10 + FRAMES, wm, done_sub_only, false);
        assert!(ready.is_empty());

        let (ready, _, _) = q.take_ready(10 + FRAMES, wm, done_gfx_only, false);
        assert!(ready.is_empty());

        // Released once submission + 1, graphics fence, and compute fence all complete.
        let (ready, _, _) = q.take_ready(10 + FRAMES, wm, done_next_sub, false);
        assert_eq!(ready, vec![slot]);
        assert!(q.entries.is_empty());
    }

    #[test]
    fn freed_slot_waits_in_flight_until_unmarked() {
        let slot_addr = 0xDEAD_BEEF_1000u64;
        assert!(!waits(slot_addr));
        mark_waiting(slot_addr);
        assert!(waits(slot_addr));
        // A duplicate mark does not double-count WAITING_COUNT.
        mark_waiting(slot_addr);
        assert!(waits(slot_addr));
        unmark_waiting(slot_addr);
        assert!(!waits(slot_addr));
    }
}
