//! Which of the host's processors the title runs on.
//!
//! The console is uniform: eight cores of one kind with two hardware
//! threads each, seven of them the title's, which are the fourteen
//! processors its masks count. The title places its threads by those
//! numbers with `SetThreadGroupAffinity`, its only placement call (the five
//! recording threads share 8 to 12). On the console that only keeps groups
//! of threads apart; it says nothing about which of a host's cores are the
//! better ones, and a host has kinds: cores with a larger shared cache, or
//! cores of a faster class.
//!
//! `LARP_CORES` says what is done:
//! - `fast`, the default: the threads that run the title are bound to the
//!   host's better cores ([`better`]), with the layer's threads that do a
//!   frame's work beside them, and the title's masks are not passed on: the
//!   host's scheduler spreads those threads over those cores. Every other
//!   thread runs on all the processors the process was started with, so
//!   that compiles and writes do not take processors from the title's
//!   threads while the others idle: the layer's pipeline workers, its
//!   writers and watchers, the emulated console units (storage, XMA), and
//!   the host libraries' threads (the host D3D12's, the card driver's, the
//!   host's thread pool). The process itself is not bound: a thread's mask
//!   must lie inside its process's. A new thread starts with its process's
//!   mask, not its creator's (on Windows; Wine's server does the same), so
//!   each thread is bound by itself, before it runs anything of its own:
//!   - the title's main thread first thing (`spawn_main`'s start, [`title_thread`]);
//!   - every thread a title image creates: the title's `CreateThread` is
//!     this module's, which creates it suspended and binds it ([`CreateThread`]);
//!   - the layer's threads that run title code (the task queues' workers,
//!     delayed deliveries and completions, input callbacks, suspend
//!     routines) as each starts ([`title_thread`]);
//!   - the layer's frame threads as each starts (`larp_gpu::on_frame_thread`).
//!
//!   A mask a title image gives a thread with `SetThreadAffinityMask` (the
//!   video library's, for its own threads: one console processor) is not
//!   passed on either ([`SetThreadAffinityMask`]): it would take the thread
//!   off those cores, or put it on one processor of them.
//!
//!   A thread the card driver starts from the host's own side under Proton
//!   is not a Windows thread: it takes its creator's mask (Linux), which is
//!   all of the process's processors unless a bound thread created it. A host
//!   whose cores are all alike to the process binds nothing.
//! - `title`: the process is not bound, and a mask of console processors is
//!   translated: each console processor is one host core, taken in the
//!   host's order, and the thread may run on every hardware thread of the
//!   cores its mask names. (The call as it was put the five recording
//!   threads on two cores and a half on Windows, which numbers a core's two
//!   hardware threads next to each other: the other hardware thread of a
//!   recording thread's core busy for 76 to 84% of its running time, kernel
//!   traces.) A host that cannot give each console processor
//!   a core of its own gets no placement.
//! - `free`: nothing is bound and no mask is passed on.
#![allow(non_snake_case)]
// Title code calls this through its import table, passing pointers the real
// API would trust.
#![allow(clippy::not_unsafe_ptr_arg_deref)]

use std::ffi::c_void;
use std::sync::atomic::AtomicU64;
use std::sync::atomic::Ordering::Relaxed;
use std::sync::{Mutex, OnceLock};

use crate::modules::files::host;
use crate::{HleModule, hle_export};

/// `GROUP_AFFINITY`.
#[repr(C)]
#[derive(Clone, Copy)]
pub struct GroupAffinity {
    mask: usize,
    group: u16,
    reserved: [u16; 3],
}

/// Processors the console gives a title, numbered from 0.
const CONSOLE_PROCESSORS: usize = 14;

/// Why the host has no core for each console processor.
#[derive(Clone, Copy)]
enum NoCores {
    /// The host would not describe its cores.
    NotTold,
    /// Its processors are in more than one group: a thread's mask names
    /// processors of one group only.
    Groups,
    /// It has this many cores of its fastest kind, fewer than the console
    /// has processors.
    Few(usize),
}

/// The host's cores of its fastest kind in the host's order, as the mask of
/// each core's processors: the first [`CONSOLE_PROCESSORS`] of them, one
/// for each console processor.
fn cores() -> &'static Result<[u64; CONSOLE_PROCESSORS], NoCores> {
    static CORES: OnceLock<Result<[u64; CONSOLE_PROCESSORS], NoCores>> = OnceLock::new();
    CORES.get_or_init(|| {
        let cores = host_cores();
        match &cores {
            Ok(cores) => tracing::info!(
                "thread placement: a console processor is a host core; console processors 0 to {} are the host's \
                 processors {}",
                CONSOLE_PROCESSORS - 1,
                cores.iter().map(|&core| listed(core)).collect::<Vec<_>>().join(", ")
            ),
            Err(why) => tracing::info!(
                "thread placement: the host has no core for each of the console's {CONSOLE_PROCESSORS} processors \
                 ({}); the title's placement of its threads is not passed on",
                match why {
                    NoCores::NotTold => "it would not describe its cores".to_owned(),
                    NoCores::Groups => "its processors are in more than one group".to_owned(),
                    NoCores::Few(cores) => format!("it has {cores} cores of its fastest kind"),
                }
            ),
        }
        cores
    })
}

/// `RelationProcessorCore`.
const CORE: u32 = 0;
/// `RelationCache`.
const CACHE: u32 = 2;

/// The host's description of itself by `relation`
/// (`GetLogicalProcessorInformationEx`): of each entry, its bytes.
fn described(relation: u32) -> Option<Vec<Vec<u8>>> {
    let describe = host!("kernel32.dll", "GetLogicalProcessorInformationEx": extern "system" fn(u32, *mut u8, *mut u32) -> i32);
    let mut len = 0u32;
    describe(relation, std::ptr::null_mut(), &mut len);
    // (In 8-byte words: the entries hold 8-byte masks.)
    let mut words = vec![0u64; (len as usize).div_ceil(8)];
    if len == 0 || describe(relation, words.as_mut_ptr().cast(), &mut len) == 0 {
        return None;
    }
    let bytes: Vec<u8> = words.iter().flat_map(|w| w.to_le_bytes()).take(len as usize).collect();
    let mut entries = Vec::new();
    let mut at = 0;
    while at + 8 <= bytes.len() {
        let size = word(&bytes, at + 4, 4) as usize;
        if size < 8 || at + size > bytes.len() {
            return None;
        }
        if word(&bytes, at, 4) as u32 == relation {
            entries.push(bytes[at..at + size].to_vec());
        }
        at += size;
    }
    Some(entries)
}

/// The `n` bytes of `bytes` at `at` as a number.
fn word(bytes: &[u8], at: usize, n: usize) -> u64 {
    bytes[at..at + n].iter().rev().fold(0u64, |v, &b| v << 8 | u64::from(b))
}

/// The host's cores: of each, its efficiency class and its processors.
fn classed_cores() -> Result<Vec<(u8, u64)>, NoCores> {
    /// A `SYSTEM_LOGICAL_PROCESSOR_INFORMATION_EX` of a core with one group:
    /// relationship and size, flags, efficiency class, 20 reserved bytes,
    /// the group count at 30, the group's mask at 32 and its number at 40.
    const ENTRY: usize = 48;
    let mut found = Vec::new();
    for entry in described(CORE).ok_or(NoCores::NotTold)? {
        if entry.len() < ENTRY {
            return Err(NoCores::NotTold);
        }
        if word(&entry, 30, 2) != 1 || word(&entry, 40, 2) != 0 {
            return Err(NoCores::Groups);
        }
        found.push((entry[9], word(&entry, 32, 8)));
    }
    Ok(found)
}

/// The host's better cores, as a mask of their processors: of its cores of
/// the fastest class, those under the largest third-level cache where the
/// sizes of those caches differ (a processor with the stacked cache on one
/// half of its cores), else all of that class. `None` where the host does
/// not describe its cores or has several processor groups.
fn better() -> Option<u64> {
    /// A cache's entry: its level at 8, its size at 12, its processors'
    /// mask at 40 and their group at 48.
    const ENTRY: usize = 56;
    let cores = classed_cores().ok()?;
    let fastest = cores.iter().map(|core| core.0).max()?;
    let fast = cores.iter().filter(|core| core.0 == fastest).fold(0, |all, core| all | core.1);
    // (size, the processors under it) of each third-level cache over them.
    let caches: Vec<(u64, u64)> = described(CACHE)
        .unwrap_or_default()
        .iter()
        .filter(|entry| entry.len() >= ENTRY && entry[8] == 3 && word(entry, 48, 2) == 0)
        .map(|entry| (word(entry, 12, 4), word(entry, 40, 8)))
        .filter(|cache| cache.1 & fast != 0)
        .collect();
    let largest = caches.iter().map(|cache| cache.0).max();
    let under = caches.iter().filter(|cache| Some(cache.0) == largest).fold(0, |all, cache| all | cache.1);
    Some(if under & fast != 0 { under & fast } else { fast })
}

/// What `LARP_CORES` asks for (the module's text).
#[derive(Clone, Copy, PartialEq)]
enum Mode {
    Fast,
    Title,
    Free,
    /// `console` (experimental): the console's shape on a host of eight or
    /// more alike cores ([`console_split`]): the title's threads and the
    /// layer's frame threads on all of its cores but the last, as the
    /// console gives the title seven cores of eight, and the layer's
    /// background workers (storage decoding, pipeline builds) on the last
    /// core's hardware threads, as the console's own units and system do
    /// that work beside the title's cores.
    Console,
    /// `console-bg` (experimental): only the background workers on the last
    /// core; nothing else is bound.
    ConsoleBackground,
}

/// The mode, read when first asked ([`start`]).
fn mode() -> Mode {
    static MODE: OnceLock<Mode> = OnceLock::new();
    *MODE.get_or_init(|| {
        let mode = match std::env::var("LARP_CORES").as_deref().map(str::trim) {
            Ok("title") => Mode::Title,
            Ok("free") => Mode::Free,
            Ok("console") => Mode::Console,
            Ok("console-bg") => Mode::ConsoleBackground,
            Ok("fast") | Err(_) => Mode::Fast,
            Ok(other) => {
                tracing::warn!(
                    "thread placement: LARP_CORES={other} is none of fast, title, free, console and console-bg; fast is used"
                );
                Mode::Fast
            }
        };
        if mode == Mode::Free {
            tracing::info!("thread placement: LARP_CORES=free; nothing is bound");
        }
        mode
    })
}

/// Reads the mode and, in [`Mode::Fast`] / [`Mode::Console`], which processors
/// threads are bound to, and has the layer's frame threads bound as they start.
/// Called once, before any title code runs.
pub fn start() {
    larp_gpu::on_frame_thread(frame_thread);
    let bound = bound_to();
    if let Some(mask) = bound {
        larp_gpu::set_frame_threads(mask.count_ones() as usize);
    }
    // (In the console modes the background core is chosen with the rest,
    // and in `console-bg` with nothing bound.)
    if (bound.is_some() || mode() == Mode::ConsoleBackground) && background_ecores_mask().is_some() {
        larp_gpu::on_background_thread(bind_background_ecores);
    }
    #[cfg(feature = "diagnostics")]
    if bound.is_some() {
        larp_gpu::on_report(report);
    }
}

/// The console's shape (`LARP_CORES=console` and `console-bg`): of the
/// host's cores of its fastest kind within the process's processors, in the
/// host's order, the last core's processors for the layer's background
/// workers (kept in [`BACKGROUND_MASK`]) and the other cores' for the title;
/// `None` (and no background core) where the host has fewer than eight such
/// cores, as the console's seven for the title and one beside them.
fn console_split() -> Option<u64> {
    const LEAST: usize = 8;
    let process = host!("kernel32.dll", "GetCurrentProcess": extern "system" fn() -> *mut c_void)();
    let get = host!("kernel32.dll", "GetProcessAffinityMask": extern "system" fn(*mut c_void, *mut usize, *mut usize) -> i32);
    let (mut allowed, mut system) = (0usize, 0usize);
    if get(process, &mut allowed, &mut system) == 0 {
        tracing::warn!("thread placement: the host would not say the process's processors; nothing is bound");
        return None;
    }
    let Ok(found) = classed_cores() else {
        tracing::info!("thread placement: the host does not describe its cores in one group; nothing is bound");
        return None;
    };
    let fastest = found.iter().map(|core| core.0).max()?;
    let mut masks: Vec<u64> = found
        .iter()
        .filter(|core| core.0 == fastest)
        .map(|core| core.1 & allowed as u64)
        .filter(|&mask| mask != 0)
        .collect();
    masks.sort_unstable_by_key(|mask| mask.trailing_zeros());
    if masks.len() < LEAST {
        tracing::info!(
            cores = masks.len(),
            "thread placement: LARP_CORES=console needs {LEAST} cores of the host's fastest kind; nothing is bound"
        );
        return None;
    }
    let (background, title) = masks.split_last()?;
    let title = title.iter().fold(0, |all, mask| all | mask);
    BACKGROUND_MASK.store(*background, Relaxed);
    tracing::info!(
        title = listed(title),
        background = listed(*background),
        title_bound = mode() == Mode::Console,
        "thread placement: the console's shape (LARP_CORES=console or console-bg): the layer's background workers \
         on the last core"
    );
    Some(title)
}

static BACKGROUND_MASK: AtomicU64 = AtomicU64::new(0);

fn background_ecores_enabled() -> bool {
    static ON: OnceLock<bool> = OnceLock::new();
    *ON.get_or_init(|| {
        !matches!(
            std::env::var("LARP_BG_ECORES").ok().as_deref().map(str::trim),
            Some("0" | "off" | "false" | "OFF" | "FALSE")
        )
    })
}

fn background_ecores_mask() -> Option<usize> {
    if !background_ecores_enabled() {
        return None;
    }
    let bg = BACKGROUND_MASK.load(Relaxed);
    // (A hybrid host's E-cores from four; the console modes' one core.)
    let least = if matches!(mode(), Mode::Console | Mode::ConsoleBackground) { 1 } else { 4 };
    if bg.count_ones() >= least {
        Some(bg as usize)
    } else {
        None
    }
}

/// Binds (`ecores_only = true`) or unbinds (`false`) the current background worker
/// thread onto non-frame E-cores (or the last core in `console`/`console-bg`).
pub(crate) fn bind_background_ecores(ecores_only: bool) {
    let Some(bg_mask) = background_ecores_mask() else { return };
    thread_local! { static OLD: std::cell::Cell<usize> = const { std::cell::Cell::new(0) }; }
    let previous = OLD.get();
    if ecores_only == (previous != 0) {
        return;
    }
    let set = host!("kernel32.dll", "SetThreadAffinityMask": extern "system" fn(*mut c_void, usize) -> usize);
    let old = set(current_thread(), if ecores_only { bg_mask } else { previous });
    if old == 0 {
        tracing::debug!("thread placement: background affinity request declined");
        return;
    }
    OLD.set(if ecores_only { old } else { 0 });
    static LOGGED: std::sync::atomic::AtomicBool = std::sync::atomic::AtomicBool::new(false);
    if ecores_only && !LOGGED.swap(true, Relaxed) {
        tracing::info!(
            ecores = listed(bg_mask as u64),
            count = bg_mask.count_ones(),
            "thread placement: background decompression & in-world pipeline workers offloaded to E-cores (LARP_BG_ECORES=1), \
             or to the last core (LARP_CORES=console or console-bg)"
        );
    }
}

/// The processors the title's threads and the layer's frame threads are
/// bound to (the module's text): in [`Mode::Fast`] the host's better cores
/// within the process's processors, where they are fewer than those;
/// in [`Mode::Console`] all fastest cores but the last; otherwise none.
fn bound_to() -> Option<usize> {
    static BOUND: OnceLock<Option<usize>> = OnceLock::new();
    *BOUND.get_or_init(|| match mode() {
        Mode::Fast => chosen(),
        Mode::Console => console_split().map(|mask| mask as usize),
        Mode::ConsoleBackground => {
            console_split();
            None
        }
        Mode::Title | Mode::Free => None,
    })
}

fn chosen() -> Option<usize> {
    let process = host!("kernel32.dll", "GetCurrentProcess": extern "system" fn() -> *mut c_void)();
    let get = host!("kernel32.dll", "GetProcessAffinityMask": extern "system" fn(*mut c_void, *mut usize, *mut usize) -> i32);
    let (mut allowed, mut system) = (0usize, 0usize);
    if get(process, &mut allowed, &mut system) == 0 {
        tracing::warn!("thread placement: the host would not say the process's processors; nothing is bound");
        return None;
    }
    let Some(better) = better() else {
        tracing::info!("thread placement: the host does not describe its cores in one group; nothing is bound");
        return None;
    };
    // (Inside what the process was started with.)
    let wanted = better & allowed as u64;
    if wanted == 0 || wanted == allowed as u64 {
        tracing::info!(
            processors = listed(allowed as u64),
            "thread placement: the host's cores are all alike to the process; nothing is bound"
        );
        return None;
    }
    tracing::info!(
        bound = listed(wanted),
        free = listed(allowed as u64),
        "thread placement: the title's threads and the layer's frame threads are bound to the host's better cores \
         as each starts; every other thread (pipeline compiles, the layer's writers, storage and XMA, the host \
         libraries' threads) runs on all of the process's processors"
    );
    Some(wanted as usize)
}

/// Whose a bound thread is.
#[derive(Clone, Copy)]
enum Side {
    Title,
    Layer,
}

/// Threads bound so far: the title's, the layer's frame threads; and binds
/// the host refused.
static BOUND_THREADS: [AtomicU64; 3] = [const { AtomicU64::new(0) }; 3];

/// Binds `thread` to [`bound_to`]'s processors, if any.
fn bind(thread: *mut c_void, side: Side) {
    let Some(mask) = bound_to() else { return };
    let set = host!("kernel32.dll", "SetThreadAffinityMask": extern "system" fn(*mut c_void, usize) -> usize);
    if set(thread, mask) == 0 {
        if BOUND_THREADS[2].fetch_add(1, Relaxed) == 0 {
            tracing::warn!(
                error = %std::io::Error::last_os_error(),
                "thread placement: the host refused to bind a thread; it runs on all of the process's processors"
            );
        }
        return;
    }
    BOUND_THREADS[side as usize].fetch_add(1, Relaxed);
}

fn current_thread() -> *mut c_void {
    host!("kernel32.dll", "GetCurrentThread": extern "system" fn() -> *mut c_void)()
}

/// MXCSR's flush-to-zero (results) and denormals-are-zero (inputs) bits.
const FTZ_DAZ: u32 = 0x8000 | 0x0040;

/// Whether title threads get [`FTZ_DAZ`] (`LARP_DENORMALS`, ported from
/// larp-dilih / GIMZZY's fork): unset, `flush` or `1` flush (default ON);
/// `keep`, `0` or `off` leave the host's float mode.
fn flush_denormals() -> bool {
    static ON: OnceLock<bool> = OnceLock::new();
    *ON.get_or_init(|| {
        let flush = std::env::var("LARP_DENORMALS")
            .ok()
            .is_none_or(|v| !matches!(v.trim().to_ascii_lowercase().as_str(), "keep" | "0" | "off"));
        if flush {
            tracing::info!("title threads: denormal floats flushed to zero as on the console (LARP_DENORMALS=flush)");
        }
        flush
    })
}

/// Sets flush-to-zero and denormals-are-zero on the calling thread, matching
/// the console's hardware float mode so decaying audio reverb/filter tails and
/// physics subnormals do not trigger 10x-100x slower x86 denormal assists.
pub fn console_float_mode() {
    if flush_denormals() {
        set_ftz_daz();
    }
}

fn set_ftz_daz() {
    #[cfg(target_arch = "x86_64")]
    {
        let mut csr = 0u32;
        // SAFETY: reads and writes this thread's SSE control word; only the
        // two denormal bits change.
        unsafe {
            std::arch::asm!("stmxcsr [{}]", in(reg) &raw mut csr, options(nostack));
            csr |= FTZ_DAZ;
            std::arch::asm!("ldmxcsr [{}]", in(reg) &raw const csr, options(nostack));
        }
    }
}

struct Start {
    start: extern "system" fn(*mut c_void) -> u32,
    parameter: *mut c_void,
}

extern "system" fn title_start(start: *mut c_void) -> u32 {
    // SAFETY: made by `CreateThread` below with `Box::into_raw`, for this
    // thread alone.
    let Start { start, parameter } = *unsafe { Box::from_raw(start.cast::<Start>()) };
    console_float_mode();
    start(parameter)
}

/// Binds the calling thread, one that runs title code, where the title's
/// threads run (the module's text), and gives it the console's floating-point
/// mode ([`console_float_mode`]). Called first by such a thread.
pub fn title_thread() {
    console_float_mode();
    bind(current_thread(), Side::Title);
}

/// [`title_thread`] for a thread of the layer's that does a frame's work
/// (`larp_gpu::on_frame_thread`).
fn frame_thread() {
    bind(current_thread(), Side::Layer);
}

/// The report's line, when threads were bound since the last one.
#[cfg(feature = "diagnostics")]
fn report() {
    static SAID: Mutex<[u64; 3]> = Mutex::new([0; 3]);
    let now: [u64; 3] = std::array::from_fn(|i| BOUND_THREADS[i].load(Relaxed));
    let mut said = SAID.lock().unwrap_or_else(|e| e.into_inner());
    if *said == now {
        return;
    }
    *said = now;
    tracing::debug!(
        "thread placement: bound to the better cores so far: {} title threads, {} of the layer's frame threads; \
         {} binds refused",
        now[0],
        now[1],
        now[2]
    );
}

/// `CREATE_SUSPENDED`.
const CREATE_SUSPENDED: u32 = 4;

const TRAMPOLINE_RVA: usize = 0x221_5ea0;
const SUBRENDER_RVA: usize = 0x43c_4140;
const RENDER_WRAPPER_RVA: usize = 0x23c_efb0;
const RENDER_RVA: usize = 0x23c_efe0;
const WORKER_RVA: usize = 0x221_c1f0;
const DEFAULT_AUDIO_PRIO: i32 = 0;
const DEFAULT_JOB_PRIO: i32 = 0;

/// Maps `CreateThread` handle -> real RAGE 9 thread entry RVA (when started
/// via the title's trampoline at `title+0x2215ea0`) so `SetThreadPriority`
/// can fix console-vs-PC priority inversions when `LARP_ENTRY_PRIO` is on (default `1`).
static THREAD_ENTRY_RVA: Mutex<Option<std::collections::HashMap<usize, usize>>> = Mutex::new(None);

fn parse_entry_prio_enabled(raw: Option<&str>) -> bool {
    raw.map(str::trim).is_none_or(|v| {
        !matches!(
            v.to_ascii_lowercase().as_str(),
            "0" | "off" | "false" | "no"
        )
    })
}

/// Whether entry-aware `SetThreadPriority` routing is enabled (`LARP_ENTRY_PRIO`,
/// default ON `1` when unset; `0`/`off`/`false`/`no` disables).
pub(crate) fn entry_prio_enabled() -> bool {
    static ON: OnceLock<bool> = OnceLock::new();
    *ON.get_or_init(|| parse_entry_prio_enabled(std::env::var("LARP_ENTRY_PRIO").ok().as_deref()))
}

fn parse_clamped_prio(raw: Option<&str>, default: i32, min: i32, max: i32) -> i32 {
    raw.map(str::trim)
        .filter(|s| !s.is_empty())
        .and_then(|s| s.parse::<i32>().ok())
        .unwrap_or(default)
        .clamp(min, max)
}

fn audio_prio() -> i32 {
    static PRIO: OnceLock<i32> = OnceLock::new();
    *PRIO.get_or_init(|| {
        parse_clamped_prio(
            std::env::var("LARP_AUDIO_PRIO").ok().as_deref(),
            DEFAULT_AUDIO_PRIO,
            -2,
            15,
        )
    })
}

fn job_prio() -> i32 {
    static PRIO: OnceLock<i32> = OnceLock::new();
    *PRIO.get_or_init(|| {
        parse_clamped_prio(
            std::env::var("LARP_JOB_PRIO").ok().as_deref(),
            DEFAULT_JOB_PRIO,
            -2,
            2,
        )
    })
}

fn extract_trampoline_entry_rva(
    base: usize,
    start: usize,
    parameter: *const c_void,
) -> Option<usize> {
    if base == 0 || start.checked_sub(base) != Some(TRAMPOLINE_RVA) {
        return None;
    }
    if parameter.is_null() || (parameter as usize) < 0x1_0000 {
        return None;
    }
    // SAFETY: `start` is the title's thread-start trampoline at `title+0x2215ea0`,
    // whose parameter points to `[real_fn, real_arg, handle]`.
    let real_fn = unsafe { (parameter as *const usize).read_unaligned() };
    real_fn.checked_sub(base).filter(|&rva| rva > 0)
}

fn record_thread_entry(thread: *mut c_void, start: *const c_void, parameter: *mut c_void) {
    if thread.is_null() || start.is_null() || parameter.is_null() {
        return;
    }
    let Some(base) = crate::runtime::main_image() else {
        return;
    };
    let Some(rva) = extract_trampoline_entry_rva(base, start as usize, parameter.cast_const())
    else {
        return;
    };
    let mut map = THREAD_ENTRY_RVA.lock().unwrap_or_else(|e| e.into_inner());
    map.get_or_insert_with(std::collections::HashMap::new)
        .insert(thread as usize, rva);
}

fn classify_priority_for_rva(rva: Option<usize>, priority: i32, audio: i32, job: i32) -> i32 {
    let Some(rva) = rva else {
        return priority;
    };
    match rva {
        // Subrender recording workers (0 -> +2 HIGHEST)
        SUBRENDER_RVA if priority < 2 => 2,
        // Render thread (+1 -> +2 HIGHEST); `0x23cefb0` tail-calls `0x23cefe0`.
        RENDER_WRAPPER_RVA | RENDER_RVA if priority < 2 => 2,
        // Audio mix worker (TIME_CRITICAL +15 -> `LARP_AUDIO_PRIO`, default 0)
        WORKER_RVA if priority == 15 => audio.clamp(-2, 15),
        // SysDependency job workers (+2 -> `LARP_JOB_PRIO`, default 0)
        WORKER_RVA if priority == 2 => job.clamp(-2, 2),
        _ => priority,
    }
}

/// Adjusts console thread priorities that cause priority inversions on PCs when
/// `LARP_ENTRY_PRIO=1`: boosts `Subrender` (`0x43c4140`) and `Render`
/// (`0x23cefb0` / `0x23cefe0`) to `+2`, and lowers `0x221c1f0` Audio Mix (`+15`
/// -> `LARP_AUDIO_PRIO`) and `SysDependency` (`+2` -> `LARP_JOB_PRIO`).
pub(crate) fn classify_thread_priority(thread: *mut c_void, priority: i32) -> i32 {
    let audio = audio_prio();
    let job = job_prio();
    static ACTIVATED: std::sync::Once = std::sync::Once::new();
    ACTIVATED.call_once(|| {
        tracing::info!(
            audio_prio = audio,
            job_prio = job,
            "SetThreadPriority: entry-aware priority routing active (LARP_ENTRY_PRIO=1, LARP_AUDIO_PRIO={audio}, LARP_JOB_PRIO={job})"
        );
    });
    let rva = THREAD_ENTRY_RVA
        .lock()
        .unwrap_or_else(|e| e.into_inner())
        .as_ref()
        .and_then(|m| m.get(&(thread as usize)).copied());
    let given = classify_priority_for_rva(rva, priority, audio, job);
    if let Some(rva) = rva
        && given != priority
    {
        tracing::info!(
            entry = format_args!("title+{rva:#x}"),
            from = priority,
            to = given,
            "thread priority adjusted for PC scheduling"
        );
    }
    given
}

#[cfg(test)]
pub(crate) fn set_test_thread_entry(thread: *mut c_void, rva: Option<usize>) {
    let mut map = THREAD_ENTRY_RVA.lock().unwrap_or_else(|e| e.into_inner());
    match rva {
        Some(rva) => {
            map.get_or_insert_with(std::collections::HashMap::new)
                .insert(thread as usize, rva);
        }
        None => {
            if let Some(m) = map.as_mut() {
                m.remove(&(thread as usize));
            }
        }
    }
}

/// A title image's new thread, bound where the title's threads run (the
/// module's text) before it runs: created suspended, bound, then let go
/// unless the title asked for it suspended.
pub extern "system" fn CreateThread(
    attributes: *const c_void,
    stack: usize,
    start: *const c_void,
    parameter: *mut c_void,
    flags: u32,
    id: *mut u32,
) -> *mut c_void {
    let create = host!("kernel32.dll", "CreateThread": extern "system" fn(*const c_void, usize, *const c_void, *mut c_void, u32, *mut u32) -> *mut c_void);
    let orig_start = start;
    let orig_parameter = parameter;
    let (start, parameter, wrapped) = if !start.is_null() && flush_denormals() {
        // SAFETY: the title passes a thread start routine.
        let routine = unsafe { std::mem::transmute::<*const c_void, extern "system" fn(*mut c_void) -> u32>(start) };
        let wrapped = Box::into_raw(Box::new(Start { start: routine, parameter }));
        (title_start as *const c_void, wrapped.cast::<c_void>(), Some(wrapped))
    } else {
        (start, parameter, None)
    };
    let free_if_not_made = |thread: *mut c_void| {
        if thread.is_null()
            && let Some(wrapped) = wrapped
        {
            // SAFETY: no thread was made to take it.
            drop(unsafe { Box::from_raw(wrapped) });
        }
        thread
    };
    if bound_to().is_none() {
        let thread = free_if_not_made(create(attributes, stack, start, parameter, flags, id));
        if entry_prio_enabled() {
            record_thread_entry(thread, orig_start, orig_parameter);
        }
        return thread;
    }
    let thread = free_if_not_made(create(attributes, stack, start, parameter, flags | CREATE_SUSPENDED, id));
    if thread.is_null() {
        return thread;
    }
    if entry_prio_enabled() {
        record_thread_entry(thread, orig_start, orig_parameter);
    }
    bind(thread, Side::Title);
    if flags & CREATE_SUSPENDED == 0 {
        host!("kernel32.dll", "ResumeThread": extern "system" fn(*mut c_void) -> u32)(thread);
    }
    thread
}

/// A title image's mask for a thread: in [`Mode::Fast`] not passed on (the
/// module's text; the answer is the mask the thread is taken to have, the
/// better cores); in the other modes the host's call as it is.
pub extern "system" fn SetThreadAffinityMask(thread: *mut c_void, mask: usize) -> usize {
    static SAID: std::sync::Once = std::sync::Once::new();
    match bound_to() {
        Some(bound) => {
            SAID.call_once(|| {
                tracing::debug!(
                    asked = listed(mask as u64),
                    "thread placement: a title image places a thread with SetThreadAffinityMask; not passed on"
                )
            });
            bound
        }
        None => host!("kernel32.dll", "SetThreadAffinityMask": extern "system" fn(*mut c_void, usize) -> usize)(thread, mask),
    }
}

fn host_cores() -> Result<[u64; CONSOLE_PROCESSORS], NoCores> {
    // (efficiency class, the core's processors)
    let found = classed_cores()?;
    // On a host with two kinds of core, the faster kind (the higher class).
    let fastest = found.iter().map(|core| core.0).max().ok_or(NoCores::NotTold)?;
    let mut masks: Vec<u64> = found.iter().filter(|core| core.0 == fastest && core.1 != 0).map(|core| core.1).collect();
    masks.sort_unstable_by_key(|mask| mask.trailing_zeros());
    if masks.len() < CONSOLE_PROCESSORS {
        return Err(NoCores::Few(masks.len()));
    }
    Ok(std::array::from_fn(|k| masks[k]))
}

/// The processors of `mask` as text: "8-12", "0-7, 13".
fn listed(mask: u64) -> String {
    let mut out: Vec<String> = Vec::new();
    let mut n = 0;
    while n < 64 {
        if mask >> n & 1 == 0 {
            n += 1;
            continue;
        }
        let first = n;
        while n < 64 && mask >> n & 1 == 1 {
            n += 1;
        }
        out.push(if n - 1 == first { format!("{first}") } else { format!("{first}-{}", n - 1) });
    }
    out.join(", ")
}

/// What the layer does with a mask the title places a thread with, in
/// [`Mode::Title`].
enum Placed {
    /// A mask of console processors: these host processors.
    Host(u64),
    /// A mask of console processors on a host with no core for each: the
    /// thread is not placed.
    Dropped,
    /// Not console processors (no processor, or one past the console's:
    /// the title's mask of "all", which it makes from the host's own
    /// count): to the host as it is.
    AsItIs,
}

fn placed(mask: u64) -> Placed {
    if mask == 0 || mask >> CONSOLE_PROCESSORS != 0 {
        return Placed::AsItIs;
    }
    match cores() {
        Ok(cores) => Placed::Host(
            (0..CONSOLE_PROCESSORS).filter(|k| mask >> k & 1 == 1).fold(0, |host, k| host | cores[k]),
        ),
        Err(_) => Placed::Dropped,
    }
}

/// Says each mask of console processors the title places threads with once,
/// with what became of it.
fn said(mask: u64, host: Option<u64>, done: bool) {
    static SAID: Mutex<Vec<u64>> = Mutex::new(Vec::new());
    let mut said = SAID.lock().unwrap_or_else(|e| e.into_inner());
    if said.contains(&mask) {
        return;
    }
    said.push(mask);
    match host {
        Some(host) => tracing::debug!(
            console = listed(mask),
            host = listed(host),
            accepted = done,
            "thread placement: the title places a thread on console processors; it runs on the host's"
        ),
        None => tracing::debug!(console = listed(mask), "thread placement: the title places a thread on console processors; not passed on"),
    }
}

/// The title's placement of a thread: not passed on, or translated from the
/// console's processors to the host's, by the mode (the module's text).
pub extern "system" fn SetThreadGroupAffinity(
    thread: *mut c_void,
    affinity: *const GroupAffinity,
    previous: *mut GroupAffinity,
) -> i32 {
    let set = host!("kernel32.dll", "SetThreadGroupAffinity": extern "system" fn(*mut c_void, *const GroupAffinity, *mut GroupAffinity) -> i32);
    if affinity.is_null() {
        return set(thread, affinity, previous);
    }
    // SAFETY: the title passes a `GROUP_AFFINITY`.
    let asked = unsafe { affinity.read_unaligned() };
    let placed = if mode() == Mode::Title { placed(asked.mask as u64) } else { Placed::Dropped };
    match placed {
        Placed::AsItIs => set(thread, affinity, previous),
        Placed::Host(mask) => {
            // (The group as the title has it: it reads the thread's own
            // first, and the cores are all of group 0.)
            let host = GroupAffinity { mask: mask as usize, ..asked };
            let done = set(thread, &host, previous);
            said(asked.mask as u64, Some(mask), done != 0);
            done
        }
        Placed::Dropped => {
            said(asked.mask as u64, None, true);
            if previous.is_null() {
                return 1;
            }
            // What the thread has, as the call would have told it.
            let get = host!("kernel32.dll", "GetThreadGroupAffinity": extern "system" fn(*mut c_void, *mut GroupAffinity) -> i32);
            get(thread, previous)
        }
    }
}

fn keep_priority_boost() -> bool {
    static ON: OnceLock<bool> = OnceLock::new();
    *ON.get_or_init(|| {
        std::env::var("LARP_PRIORITY_BOOST")
            .ok()
            .is_none_or(|v| !matches!(v.trim().to_ascii_lowercase().as_str(), "0" | "off" | "false"))
    })
}

/// Preserves Windows dynamic thread wake priority boosts for the process
/// (`LARP_PRIORITY_BOOST`, default ON; ported from larp-dilih / GIMZZY's fork):
/// the title calls `SetProcessPriorityBoost(process, TRUE)` at startup
/// (`0x1421b5cf7`), which would otherwise strip wake boosts from our D3D12
/// submission, relay, audio and DirectStorage threads as well.
pub extern "system" fn SetProcessPriorityBoost(process: *mut c_void, disable: i32) -> i32 {
    if disable != 0 && keep_priority_boost() {
        tracing::info!(
            "priority boost (LARP_PRIORITY_BOOST=keep): absorbed title SetProcessPriorityBoost(disable=1) to preserve host wake boosts"
        );
        return 1;
    }
    host!("kernel32.dll", "SetProcessPriorityBoost": extern "system" fn(*mut c_void, i32) -> i32)(process, disable)
}

pub(crate) fn module() -> HleModule {
    HleModule {
        name: "placement",
        dlls: &[
            "kernel32.dll",
            "kernelbase.dll",
            "api-ms-win-core-processtopology-*",
            "api-ms-win-core-processthreads-*",
        ],
        exports: vec![
            hle_export!(SetThreadGroupAffinity),
            hle_export!(SetThreadAffinityMask),
            hle_export!(CreateThread),
            hle_export!(SetProcessPriorityBoost),
        ],
    }
}

#[cfg(all(test, target_arch = "x86_64"))]
mod tests {
    use super::*;

    fn mxcsr() -> u32 {
        let mut csr = 0u32;
        // SAFETY: reads this thread's SSE control word.
        unsafe { std::arch::asm!("stmxcsr [{}]", in(reg) &raw mut csr, options(nostack)) };
        csr
    }

    extern "system" fn report(out: *mut c_void) -> u32 {
        let tiny = std::hint::black_box(f32::from_bits(1));
        // SAFETY: the test passes a `[u32; 2]` that outlives the thread.
        unsafe { out.cast::<[u32; 2]>().write([mxcsr(), (tiny * std::hint::black_box(1.0f32)).to_bits()]) };
        7
    }

    #[test]
    fn ftz_daz_flushes_denormals() {
        let seen = std::thread::spawn(|| {
            set_ftz_daz();
            let mut seen = [0u32; 2];
            report((&raw mut seen).cast());
            seen
        })
        .join()
        .unwrap();
        assert_eq!(seen[0] & FTZ_DAZ, FTZ_DAZ, "mxcsr {:#x}", seen[0]);
        assert_eq!(seen[1], 0, "the denormal was kept");
    }

    #[test]
    fn title_threads_start_as_asked() {
        let mut seen = [0u32; 2];
        let thread = CreateThread(
            std::ptr::null(),
            0,
            report as *const c_void,
            (&raw mut seen).cast(),
            0,
            std::ptr::null_mut(),
        );
        assert!(!thread.is_null());
        let wait = host!("kernel32.dll", "WaitForSingleObject": extern "system" fn(*mut c_void, u32) -> u32);
        let code = host!("kernel32.dll", "GetExitCodeThread": extern "system" fn(*mut c_void, *mut u32) -> i32);
        assert_eq!(wait(thread, 10_000), 0);
        let mut exit = 0;
        assert!(code(thread, &mut exit) != 0);
        assert_eq!(exit, 7);
        if flush_denormals() {
            assert_eq!(seen[0] & FTZ_DAZ, FTZ_DAZ, "mxcsr {:#x}", seen[0]);
        }
        host!("kernel32.dll", "CloseHandle": extern "system" fn(*mut c_void) -> i32)(thread);
    }

    #[test]
    fn entry_prio_flag_defaults_on_and_honors_off_values() {
        assert!(parse_entry_prio_enabled(None));
        assert!(parse_entry_prio_enabled(Some("")));
        assert!(parse_entry_prio_enabled(Some("1")));
        assert!(parse_entry_prio_enabled(Some("on")));
        assert!(parse_entry_prio_enabled(Some("true")));
        assert!(parse_entry_prio_enabled(Some(" ON ")));
        assert!(parse_entry_prio_enabled(Some("TRUE")));
        if std::env::var_os("LARP_ENTRY_PRIO").is_none() {
            assert!(entry_prio_enabled());
        }

        assert!(!parse_entry_prio_enabled(Some("0")));
        assert!(!parse_entry_prio_enabled(Some(" 0 ")));
        assert!(!parse_entry_prio_enabled(Some("off")));
        assert!(!parse_entry_prio_enabled(Some("OFF")));
        assert!(!parse_entry_prio_enabled(Some("false")));
        assert!(!parse_entry_prio_enabled(Some("no")));
    }

    #[test]
    fn entry_prio_classifier_maps_known_threads_and_falls_back() {
        // Subrender (`0x43c4140`) boosts `< 2 -> 2`.
        assert_eq!(classify_priority_for_rva(Some(SUBRENDER_RVA), 0, 0, 0), 2);
        assert_eq!(classify_priority_for_rva(Some(SUBRENDER_RVA), 1, 0, 0), 2);
        assert_eq!(classify_priority_for_rva(Some(SUBRENDER_RVA), 2, 0, 0), 2);
        assert_eq!(classify_priority_for_rva(Some(SUBRENDER_RVA), 15, 0, 0), 15);

        // Render (`0x23cefb0` / `0x23cefe0`) boosts `< 2 -> 2`.
        assert_eq!(classify_priority_for_rva(Some(RENDER_WRAPPER_RVA), 1, 0, 0), 2);
        assert_eq!(classify_priority_for_rva(Some(RENDER_RVA), 0, 0, 0), 2);
        assert_eq!(classify_priority_for_rva(Some(RENDER_RVA), 2, 0, 0), 2);

        // Audio Mix (`0x221c1f0` +15 -> `LARP_AUDIO_PRIO`, default 0, clamped `-2..=15`).
        assert_eq!(classify_priority_for_rva(Some(WORKER_RVA), 15, 0, 0), 0);
        assert_eq!(classify_priority_for_rva(Some(WORKER_RVA), 15, 1, 0), 1);
        assert_eq!(classify_priority_for_rva(Some(WORKER_RVA), 15, -5, 0), -2);
        assert_eq!(classify_priority_for_rva(Some(WORKER_RVA), 15, 99, 0), 15);

        // SysDependency (`0x221c1f0` +2 -> `LARP_JOB_PRIO`, default 0, clamped `-2..=2`).
        assert_eq!(classify_priority_for_rva(Some(WORKER_RVA), 2, 0, 0), 0);
        assert_eq!(classify_priority_for_rva(Some(WORKER_RVA), 2, 0, -1), -1);
        assert_eq!(classify_priority_for_rva(Some(WORKER_RVA), 2, 0, -9), -2);
        assert_eq!(classify_priority_for_rva(Some(WORKER_RVA), 2, 0, 99), 2);
        assert_eq!(classify_priority_for_rva(Some(WORKER_RVA), 0, 1, 1), 0);

        // Unknown thread / unknown RVA passes priority through unchanged.
        assert_eq!(classify_priority_for_rva(None, 2, 0, 0), 2);
        assert_eq!(classify_priority_for_rva(None, 15, 0, 0), 15);
        assert_eq!(classify_priority_for_rva(Some(0x123_4560), 1, 0, 0), 1);
    }

    #[test]
    fn audio_and_job_prio_env_parsing_and_clamping() {
        assert_eq!(parse_clamped_prio(None, DEFAULT_AUDIO_PRIO, -2, 15), 0);
        assert_eq!(parse_clamped_prio(Some(" "), DEFAULT_AUDIO_PRIO, -2, 15), 0);
        assert_eq!(parse_clamped_prio(Some("bad"), DEFAULT_AUDIO_PRIO, -2, 15), 0);
        assert_eq!(parse_clamped_prio(Some(" 2 "), DEFAULT_AUDIO_PRIO, -2, 15), 2);
        assert_eq!(parse_clamped_prio(Some("-9"), DEFAULT_AUDIO_PRIO, -2, 15), -2);
        assert_eq!(parse_clamped_prio(Some("99"), DEFAULT_AUDIO_PRIO, -2, 15), 15);

        assert_eq!(parse_clamped_prio(None, DEFAULT_JOB_PRIO, -2, 2), 0);
        assert_eq!(parse_clamped_prio(Some("-4"), DEFAULT_JOB_PRIO, -2, 2), -2);
        assert_eq!(parse_clamped_prio(Some("7"), DEFAULT_JOB_PRIO, -2, 2), 2);
        assert_eq!(parse_clamped_prio(Some("1"), DEFAULT_JOB_PRIO, -2, 2), 1);
    }

    #[test]
    fn trampoline_entry_rva_guards() {
        let base = 0x14000_0000usize;
        let wrapper = [base + SUBRENDER_RVA, 0x1111, 0x2222];
        assert_eq!(
            extract_trampoline_entry_rva(base, base + TRAMPOLINE_RVA, wrapper.as_ptr().cast()),
            Some(SUBRENDER_RVA)
        );
        // Non-trampoline start address is ignored.
        assert_eq!(
            extract_trampoline_entry_rva(base, base + 0x1000, wrapper.as_ptr().cast()),
            None
        );
        // Start below base, zero base, null/low parameter, or real_fn below base are ignored.
        assert_eq!(
            extract_trampoline_entry_rva(base, base - 0x10, wrapper.as_ptr().cast()),
            None
        );
        assert_eq!(
            extract_trampoline_entry_rva(0, TRAMPOLINE_RVA, wrapper.as_ptr().cast()),
            None
        );
        assert_eq!(
            extract_trampoline_entry_rva(base, base + TRAMPOLINE_RVA, std::ptr::null()),
            None
        );
        assert_eq!(
            extract_trampoline_entry_rva(base, base + TRAMPOLINE_RVA, 0x1000 as *const c_void),
            None
        );
        let below_base = [base - 0x1000, 0, 0];
        assert_eq!(
            extract_trampoline_entry_rva(base, base + TRAMPOLINE_RVA, below_base.as_ptr().cast()),
            None
        );
    }
}
