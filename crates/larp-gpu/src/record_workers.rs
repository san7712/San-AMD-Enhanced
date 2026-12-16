//! Priority boost and sizing helpers for deferred recording / stream workers.

use std::cell::Cell;
use std::sync::atomic::{AtomicBool, AtomicU64, AtomicUsize, Ordering};
use std::sync::{Mutex, OnceLock};

use windows::Win32::Foundation::{CloseHandle, DuplicateHandle, DUPLICATE_SAME_ACCESS, HANDLE};
use windows::Win32::System::Threading::{
    GetCurrentProcess, GetCurrentThread, GetThreadPriority, SetThreadPriority,
    THREAD_PRIORITY_ABOVE_NORMAL,
};

const THREAD_PRIORITY_ERROR_RETURN: i32 = i32::MAX;

struct OwnedHandle(HANDLE);

// SAFETY: Win32 thread handles returned by DuplicateHandle are valid across threads
// until CloseHandle is called in Drop.
unsafe impl Send for OwnedHandle {}
// SAFETY: Win32 thread priority APIs synchronize in the kernel per thread object.
unsafe impl Sync for OwnedHandle {}

impl Drop for OwnedHandle {
    fn drop(&mut self) {
        if !self.0.is_invalid() {
            // SAFETY: self.0 is an owned duplicated handle closed exactly once on drop.
            if let Err(err) = unsafe { CloseHandle(self.0) } {
                tracing::debug!(error = %err, "record_workers: CloseHandle failed");
            }
        }
    }
}

struct WorkerSlot {
    handle: OwnedHandle,
    base_priority: i32,
    boosted: bool,
}

thread_local! {
    static WORKER_SLOT: Cell<Option<usize>> = const { Cell::new(None) };
}

static RAISES: AtomicU64 = AtomicU64::new(0);

fn parse_env_bool(name: &str, default: bool) -> bool {
    match std::env::var(name).ok().as_deref().map(str::trim) {
        Some("0") | Some("false") | Some("FALSE") => false,
        Some("1") | Some("true") | Some("TRUE") => true,
        _ => default,
    }
}

fn parse_env_usize(name: &str) -> Option<usize> {
    std::env::var(name)
        .ok()
        .and_then(|v| v.trim().parse::<usize>().ok())
        .filter(|&v| v > 0)
}

/// Whether dynamic worker boost for stalled command-stream drains is enabled (`LARP_STREAM_DEMAND_PRIORITY`).
#[inline]
pub(crate) fn demand_priority() -> bool {
    static ENABLED: OnceLock<bool> = OnceLock::new();
    *ENABLED.get_or_init(|| parse_env_bool("LARP_STREAM_DEMAND_PRIORITY", true))
}

/// Compute configured worker/chunk count, honoring `LARP_DEFERRED_WORKERS` or `LARP_DEFERRED_CHUNK`.
#[allow(dead_code)]
pub(crate) fn sized_on(default_workers: usize, default_chunk: usize) -> (usize, usize) {
    let workers = parse_env_usize("LARP_DEFERRED_WORKERS").unwrap_or(default_workers.max(1));
    let chunk = parse_env_usize("LARP_DEFERRED_CHUNK").unwrap_or(default_chunk.max(1));
    (workers, chunk)
}

/// Registry of recording/stream worker threads whose priority can be raised while draining.
pub(crate) struct Pool {
    slots: Mutex<Vec<Option<WorkerSlot>>>,
    active_count: AtomicUsize,
    raised: AtomicBool,
}

impl Pool {
    pub(crate) const fn new() -> Self {
        Self {
            slots: Mutex::new(Vec::new()),
            active_count: AtomicUsize::new(0),
            raised: AtomicBool::new(false),
        }
    }

    /// Registers the calling worker thread in this pool and marks TLS `on_stream_worker()`.
    #[allow(dead_code)]
    pub(crate) fn register(&self) -> WorkerGuard<'_> {
        let mut raw = HANDLE::default();
        // SAFETY: duplicating the calling thread's pseudo-handle into a real handle.
        let dup_ok = unsafe {
            let proc = GetCurrentProcess();
            DuplicateHandle(proc, GetCurrentThread(), proc, &mut raw, 0, false, DUPLICATE_SAME_ACCESS)
                .is_ok()
        };
        let slot_idx = if dup_ok && !raw.is_invalid() {
            // SAFETY: raw is a valid handle to the calling thread.
            let base = unsafe { GetThreadPriority(raw) };
            let base_priority = if base == THREAD_PRIORITY_ERROR_RETURN {
                0
            } else {
                base
            };
            let entry = WorkerSlot {
                handle: OwnedHandle(raw),
                base_priority,
                boosted: false,
            };
            let mut guard = self.slots.lock().unwrap_or_else(|e| e.into_inner());
            if let Some((idx, empty)) = guard.iter_mut().enumerate().find(|(_, s)| s.is_none()) {
                *empty = Some(entry);
                self.active_count.fetch_add(1, Ordering::Relaxed);
                Some(idx)
            } else {
                let idx = guard.len();
                guard.push(Some(entry));
                self.active_count.fetch_add(1, Ordering::Relaxed);
                Some(idx)
            }
        } else {
            None
        };
        WORKER_SLOT.with(|c| c.set(slot_idx));
        WorkerGuard {
            pool: self,
            slot: slot_idx,
        }
    }

    /// Temporarily boosts registered stream workers above normal priority when draining stalls.
    pub(crate) fn raise_drainer(&self) {
        if !demand_priority() || self.active_count.load(Ordering::Relaxed) == 0 {
            return;
        }
        if self.raised.swap(true, Ordering::AcqRel) {
            return;
        }
        let mut guard = self.slots.lock().unwrap_or_else(|e| e.into_inner());
        let mut any_raised = false;
        for slot in guard.iter_mut().flatten() {
            if !slot.boosted && slot.base_priority < THREAD_PRIORITY_ABOVE_NORMAL.0 {
                // SAFETY: slot.handle is an owned valid thread handle protected by self.slots.
                if unsafe { SetThreadPriority(slot.handle.0, THREAD_PRIORITY_ABOVE_NORMAL) }.is_ok() {
                    slot.boosted = true;
                    any_raised = true;
                }
            }
        }
        if any_raised {
            RAISES.fetch_add(1, Ordering::Relaxed);
        }
    }

    /// Restores registered worker priorities after the drain completes.
    pub(crate) fn drain_ended(&self) {
        if !self.raised.swap(false, Ordering::AcqRel) {
            return;
        }
        let mut guard = self.slots.lock().unwrap_or_else(|e| e.into_inner());
        for slot in guard.iter_mut().flatten() {
            if slot.boosted {
                // SAFETY: slot.handle is valid and base_priority came from GetThreadPriority.
                let restore = windows::Win32::System::Threading::THREAD_PRIORITY(slot.base_priority);
                if let Err(err) = unsafe { SetThreadPriority(slot.handle.0, restore) } {
                    tracing::debug!(error = %err, "record_workers: priority restore failed");
                }
                slot.boosted = false;
            }
        }
    }

    /// Number of currently registered active worker threads in this pool.
    #[inline]
    pub(crate) fn stream_count(&self) -> usize {
        self.active_count.load(Ordering::Relaxed)
    }
}

/// RAII guard unregistering a thread from `Pool` on exit.
#[allow(dead_code)]
pub(crate) struct WorkerGuard<'a> {
    pool: &'a Pool,
    slot: Option<usize>,
}

impl Drop for WorkerGuard<'_> {
    fn drop(&mut self) {
        WORKER_SLOT.with(|c| c.set(None));
        let Some(idx) = self.slot else {
            return;
        };
        let mut guard = self.pool.slots.lock().unwrap_or_else(|e| e.into_inner());
        if let Some(entry) = guard.get_mut(idx)
            && entry.is_some()
        {
            *entry = None;
            self.pool.active_count.fetch_sub(1, Ordering::Relaxed);
        }
    }
}

/// Returns the current thread's registered worker slot, if executing on a registered worker.
#[allow(dead_code)]
#[inline]
pub(crate) fn worker_slot() -> Option<usize> {
    WORKER_SLOT.with(Cell::get)
}

/// True when running on a registered command-stream worker thread.
#[allow(dead_code)]
#[inline]
pub(crate) fn on_stream_worker() -> bool {
    worker_slot().is_some()
}

/// Global command-stream worker pool.
pub(crate) fn streams() -> &'static Pool {
    static STREAMS: Pool = Pool::new();
    &STREAMS
}

/// Periodic diagnostic summary of worker priority boosts.
pub(crate) fn log(frames: f64) {
    if RAISES.load(Ordering::Relaxed) == 0 {
        return;
    }
    let raises = RAISES.swap(0, Ordering::Relaxed);
    if raises == 0 {
        return;
    }
    let active = streams().stream_count();
    tracing::info!(
        target: "larp_gpu",
        frames = frames as u64,
        stream_workers = active,
        drainer_raises = raises,
        "record_workers summary"
    );
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn empty_pool_raise_and_drain_are_noops() {
        let pool = Pool::new();
        assert_eq!(pool.stream_count(), 0);
        assert!(!on_stream_worker());
        pool.raise_drainer();
        pool.drain_ended();
    }

    #[test]
    fn worker_registration_tracks_slot_and_restores_cleanly() {
        let pool = Pool::new();
        {
            let _guard = pool.register();
            assert_eq!(pool.stream_count(), 1);
            assert!(on_stream_worker());
            pool.raise_drainer();
            pool.drain_ended();
        }
        assert_eq!(pool.stream_count(), 0);
        assert!(!on_stream_worker());
    }
}
