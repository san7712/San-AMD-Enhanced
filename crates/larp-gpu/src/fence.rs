//! Fences: a 64-bit value and the events waiting for it. Nothing runs on a
//! GPU yet, so only signals (the title's, later our queues') move one.
#![allow(clippy::not_unsafe_ptr_arg_deref)]

use std::ffi::c_void;
use std::sync::atomic::{AtomicU64, Ordering};
use std::sync::{Arc, Mutex, OnceLock};

use crate::object::{self, E_NOTIMPL, FENCE, HRESULT, Iid, Object, S_OK, Table, This, guid};
use crate::resource::PAGEABLE_IIDS;

pub(crate) const FENCE_IIDS: [Iid; 4] = [
    guid(
        0x0a753dcf,
        0xc4d8,
        0x4b91,
        [0xad, 0xf6, 0xbe, 0x5a, 0x60, 0xd9, 0x5a, 0x76],
    ),
    PAGEABLE_IIDS[0],
    PAGEABLE_IIDS[1],
    PAGEABLE_IIDS[2],
];

#[repr(C)]
struct Fence {
    object: Object,
    /// Titles also read it straight from memory, at the fence's GPU
    /// address.
    value: AtomicU64,
    flags: u32,
    /// Registration and publication of each signal share this lock.
    waiters: Mutex<Vec<(u64, Completion)>>,
}

enum Completion {
    Event(usize),
    // The relay can publish several signals before the helper or a caller
    // checks again. A rewind must not undo an earlier signal for this wait.
    Threshold(Arc<OnceLock<()>>),
}

/// One pending queue or null-event wait, retaining its fence until consumed.
pub(crate) struct FenceWait {
    /// The fence whose value can also be written directly by a list.
    pub(crate) fence: FenceRef,
    /// The value requested by this wait.
    pub(crate) target: u64,
    reached: Arc<OnceLock<()>>,
}

impl FenceWait {
    /// Register before settling or draining. A wait behind queued work must
    /// still take its place in line even if the current value is high enough.
    pub(crate) fn register(this: This, target: u64, behind_work: bool) -> Option<Self> {
        let fence = fence(this);
        let mut waiters = fence.waiters.lock().unwrap_or_else(|e| e.into_inner());
        // Acquire pairs with the Release in set, including the immediate case.
        if !behind_work && fence.value.load(Ordering::Acquire) >= target {
            return None;
        }
        let reached = Arc::new(OnceLock::new());
        waiters.push((target, Completion::Threshold(Arc::clone(&reached))));
        Some(Self {
            fence: FenceRef::retain(this),
            target,
            reached,
        })
    }

    /// A signal reached the target, or a bottom-of-pipe write meets it now.
    pub(crate) fn met(&self) -> bool {
        value(self.fence.as_this()) >= self.target || self.reached.get().is_some()
    }
}

impl Drop for FenceWait {
    fn drop(&mut self) {
        // A signal removes its own registrations. A direct write, forced
        // present or queue destruction can finish a wait without a signal.
        if self.reached.get().is_none() {
            let fence = fence(self.fence.as_this());
            let mut waiters = fence.waiters.lock().unwrap_or_else(|e| e.into_inner());
            waiters.retain(|(_, w)| {
                !matches!(w, Completion::Threshold(r) if Arc::ptr_eq(r, &self.reached))
            });
        }
    }
}

fn fence<'a>(this: This) -> &'a Fence {
    // SAFETY: called from fence methods only.
    unsafe { &*this.cast::<Fence>() }
}

pub(crate) extern "system" fn create(
    _: This,
    initial: u64,
    flags: u32,
    iid: *const Iid,
    out: *mut This,
) -> HRESULT {
    tracing::debug!(initial, flags, "fence: made");
    let fence = Box::new(Fence {
        object: Object::new(&FUNCTIONS),
        value: AtomicU64::new(initial),
        flags,
        waiters: Mutex::new(Vec::new()),
    });
    object::hand_out(FENCE, fence, iid, &FENCE_IIDS, out)
}

fn set_event(event: usize) {
    // SAFETY: the title passed an event handle.
    unsafe { windows_sys::Win32::System::Threading::SetEvent(event as *mut c_void) };
}

type WakeAddress = unsafe extern "system" fn(*const c_void);
type WaitAddress = unsafe extern "system" fn(*const c_void, *const c_void, usize, u32) -> i32;

struct AddressWait {
    wake: Option<WakeAddress>,
    wait: Option<WaitAddress>,
}

fn address_wait() -> &'static AddressWait {
    use windows_sys::Win32::System::LibraryLoader::{GetModuleHandleW, GetProcAddress, LoadLibraryW};

    static API: std::sync::OnceLock<AddressWait> = std::sync::OnceLock::new();
    API.get_or_init(|| {
        let name = windows::core::w!("api-ms-win-core-synch-l1-2-0.dll");
        // SAFETY: NUL-terminated library and procedure names. A loaded
        // API set remains available for the life of the process.
        unsafe {
            let mut module = GetModuleHandleW(name.as_ptr());
            if module.is_null() {
                module = LoadLibraryW(name.as_ptr());
            }
            if module.is_null() {
                return AddressWait { wake: None, wait: None };
            }
            type Procedure = unsafe extern "system" fn() -> isize;
            AddressWait {
                wake: GetProcAddress(module, c"WakeByAddressAll".as_ptr().cast())
                    .map(|proc| std::mem::transmute::<Procedure, WakeAddress>(proc)),
                wait: GetProcAddress(module, c"WaitOnAddress".as_ptr().cast())
                    .map(|proc| std::mem::transmute::<Procedure, WaitAddress>(proc)),
            }
        }
    })
}

pub(crate) fn wake_address(addr: *const c_void) {
    if let Some(wake) = address_wait().wake {
        // SAFETY: the live address is a key for waking blocked threads.
        unsafe { wake(addr) };
    }
}

/// Wait for a value change, or the timeout if address waits are unavailable.
///
/// # Safety
///
/// `addr` and `cmp` must be valid, readable, and properly aligned for `size`
/// bytes for the full duration of the call, and `size` must be one of the
/// widths accepted by `WaitOnAddress` (1, 2, 4, or 8 bytes).
pub unsafe fn wait_on_address(addr: *const c_void, cmp: *const c_void, size: usize, timeout_ms: u32) -> bool {
    if let Some(wait) = address_wait().wait {
        // SAFETY: the caller passes live equally sized values.
        unsafe { wait(addr, cmp, size, timeout_ms) != 0 }
    } else {
        std::thread::sleep(std::time::Duration::from_millis(u64::from(timeout_ms)));
        false
    }
}

extern "system" fn query(this: This, iid: *const Iid, out: *mut This) -> HRESULT {
    object::answer(
        FENCE,
        iid,
        object::is(iid, &FENCE_IIDS).then_some(this),
        out,
    )
}
extern "system" fn release(this: This) -> u32 {
    object::release_boxed::<Fence>(this)
}

/// An owned COM reference to a [`Fence`], keeping it alive while a queue holds
/// a wait or signal (or a deferred late signal) against it even if the title
/// releases its own reference first.
pub(crate) struct FenceRef(usize);

impl FenceRef {
    /// Retains an additional COM reference to `this` (a live [`Fence`]).
    pub(crate) fn retain(this: This) -> Self {
        object::add_ref(this);
        Self(this as usize)
    }

    pub(crate) fn as_this(&self) -> This {
        self.0 as This
    }

    pub(crate) fn addr(&self) -> usize {
        self.0
    }
}

impl Drop for FenceRef {
    fn drop(&mut self) {
        release(self.as_this());
    }
}

/// The title's call: the value.
extern "system" fn completed(this: This) -> u64 {
    let _zone = larp_tracy::zone_fine!("fence: completed value");
    fence(this).value.load(Ordering::Acquire)
}
/// The value, for the layer's own looks.
pub(crate) fn value(this: This) -> u64 {
    fence(this).value.load(Ordering::Acquire)
}
/// Register before settling: the settle itself can reach and rewind the fence.
fn settle_null_event_with(this: This, target: u64, settle: impl FnOnce()) -> HRESULT {
    if value(this) >= target {
        return S_OK;
    }
    let Some(wait) = FenceWait::register(this, target, false) else {
        return S_OK;
    };
    settle();
    if wait.met() {
        return S_OK;
    }
    // shortcut: a null event means "block until reached"; nothing can
    // reach it while no GPU work runs, so fail instead of hanging.
    tracing::warn!(value = target, "fence: a blocking wait (no event) is not implemented; refused");
    E_NOTIMPL
}

extern "system" fn set_event_on_completion(this: This, value: u64, event: *mut c_void) -> HRESULT {
    let _zone = larp_tracy::zone!("fence: SetEventOnCompletion");
    if event.is_null() {
        return settle_null_event_with(this, value, || {
            // With submissions sent to the card and not waited for
            // (`crate::host::late`) the signal may be behind them: they are
            // settled, which sets it.
            if crate::host::late() {
                crate::host::settle_for_fence_value(this, value);
            }
        });
    }
    let fence = fence(this);
    let mut waiters = fence.waiters.lock().unwrap_or_else(|e| e.into_inner());
    if fence.value.load(Ordering::Acquire) >= value {
        set_event(event as usize);
        return S_OK;
    }
    waiters.push((value, Completion::Event(event as usize)));
    #[cfg(feature = "diagnostics")]
    crate::copystat::fence_asked(event as usize);
    S_OK
}
/// Moves the fence to `value` and sets the events that waited for it.
pub(crate) fn set(this: This, value: u64) {
    let fence = fence(this);
    let mut waiters = fence.waiters.lock().unwrap_or_else(|e| e.into_inner());
    publish_locked(this, value, &mut waiters);
}

// The caller holds this fence's waiters lock until publication is complete.
fn publish_locked(this: This, value: u64, waiters: &mut Vec<(u64, Completion)>) {
    let fence = fence(this);
    // Release publishes work preceding this signal to Acquire readers of value.
    fence.value.store(value, Ordering::Release);
    wake_address((&raw const fence.value).cast());
    crate::framewaits::reached(this as usize, value);
    waiters.retain(|(wanted, completion)| {
        if *wanted > value {
            return true;
        }
        match completion {
            Completion::Event(event) => {
                set_event(*event);
                #[cfg(feature = "diagnostics")]
                crate::copystat::fence_set(*event);
            }
            Completion::Threshold(reached) => {
                let _ = reached.set(());
            }
        }
        false
    });
}
pub(crate) extern "system" fn signal(this: This, value: u64) -> HRESULT {
    set(this, value);
    // A queue may have waited for it: what it held runs now.
    crate::queue::release_held(false, crate::queue::Releaser::Fence);
    S_OK
}

extern "system" fn creation_flags(this: This) -> u32 {
    fence(this).flags
}
/// Where the value lives (GPU addresses are CPU addresses).
extern "system" fn gpu_address(this: This) -> u64 {
    (&raw const fence(this).value) as u64
}

/// IUnknown 3, object 4, device child 1, fence 3, fence 1 (2, a console
/// one among them).
static FUNCTIONS: Table<24> = {
    let mut f = object::d3d12_object(object::missing_table::<FENCE, 24>());
    f[0] = query as *const ();
    f[2] = release as *const ();
    f[7] = object::parent_device as *const (); // 0x38
    f[8] = completed as *const (); // 0x40
    f[9] = set_event_on_completion as *const (); // 0x48
    f[10] = signal as *const (); // 0x50
    f[11] = creation_flags as *const (); // 0x58
    f[12] = gpu_address as *const (); // 0x60
    Table(f)
};

#[cfg(test)]
mod tests {
    use super::*;

    struct TestFence(This);

    impl TestFence {
        fn new(initial: u64) -> Self {
            let mut ptr: This = std::ptr::null();
            assert_eq!(create(std::ptr::null(), initial, 0, &FENCE_IIDS[0], &mut ptr), S_OK);
            Self(ptr)
        }
        fn ptr(&self) -> This {
            self.0
        }
    }

    impl Drop for TestFence {
        fn drop(&mut self) {
            release(self.0);
        }
    }

    #[test]
    fn null_event_remembers_a_threshold_reached_before_rewind() {
        let f = TestFence::new(0);
        let ptr = f.ptr();
        let hr = settle_null_event_with(ptr, 10, || {
            // Both deferred signals land before the waiter can check again.
            set(ptr, 10);
            set(ptr, 5);
        });
        assert_eq!(hr, S_OK);
        assert_eq!(completed(ptr), 5);

        // A new wait for the same threshold must settle again.
        let mut settled = false;
        let hr = settle_null_event_with(ptr, 10, || {
            settled = true;
            set(ptr, 10);
        });
        assert_eq!(hr, S_OK);
        assert!(settled);
    }

    #[test]
    fn cancelling_a_wait_keeps_its_peer_and_direct_writes_still_count() {
        let f = TestFence::new(0);
        let register = |target| {
            FenceWait::register(f.ptr(), target, false).expect("fence below target")
        };
        let first = register(10);
        let peer = register(10);
        let higher = register(11);
        drop(first);
        let fence = fence(f.ptr());
        assert_eq!(fence.waiters.lock().unwrap().len(), 2);
        set(f.ptr(), 10);
        set(f.ptr(), 5);
        assert!(peer.met());
        assert!(!higher.met());
        // Simulate a list writing the exposed value without a call to set.
        // Release pairs with the Acquire load in value.
        fence.value.store(11, Ordering::Release);
        assert!(higher.met());
        drop(higher);
        assert!(fence.waiters.lock().unwrap().is_empty());
    }

    #[test]
    fn non_null_event_registration_and_signal_behavior_unchanged() {
        use windows_sys::Win32::Foundation::{CloseHandle, WAIT_OBJECT_0, WAIT_TIMEOUT};
        use windows_sys::Win32::System::Threading::{CreateEventW, ResetEvent, WaitForSingleObject};

        let f = TestFence::new(2);
        let ev_already = unsafe { CreateEventW(std::ptr::null(), 1, 0, std::ptr::null()) };
        let ev_later = unsafe { CreateEventW(std::ptr::null(), 1, 0, std::ptr::null()) };
        assert!(!ev_already.is_null() && !ev_later.is_null());

        assert_eq!(set_event_on_completion(f.ptr(), 2, ev_already), S_OK);
        assert_eq!(unsafe { WaitForSingleObject(ev_already, 0) }, WAIT_OBJECT_0);
        unsafe { ResetEvent(ev_already) };

        assert_eq!(set_event_on_completion(f.ptr(), 4, ev_later), S_OK);
        assert_eq!(unsafe { WaitForSingleObject(ev_later, 0) }, WAIT_TIMEOUT);

        set(f.ptr(), 4);
        set(f.ptr(), 1);
        assert_eq!(completed(f.ptr()), 1);
        assert_eq!(unsafe { WaitForSingleObject(ev_later, 1000) }, WAIT_OBJECT_0);

        unsafe {
            CloseHandle(ev_already);
            CloseHandle(ev_later);
        }
    }
}
