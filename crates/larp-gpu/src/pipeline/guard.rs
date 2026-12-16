// Copyright (C) 2026 the Kelvaroq contributors.
// SPDX-License-Identifier: GPL-3.0-or-later

//! SEH compiler crash guard around D3D12 pipeline creation (`amdxc64.dll`
//! null/low-address read AVs) plus persistent `pipelines-set-aside.txt` and
//! in-flight suspect journal.

mod rules;

use std::cell::Cell;
use std::ffi::c_void;
use std::sync::atomic::{AtomicBool, AtomicU64, Ordering::Relaxed};
use std::sync::{Mutex, OnceLock, RwLock};

use windows::Win32::Foundation::{E_FAIL, E_POINTER};
use windows::Win32::Graphics::Direct3D12::*;
use windows::core::{GUID, HRESULT, Interface};

#[repr(C)]
#[derive(Clone, Copy, Debug, Default, PartialEq, Eq)]
pub(crate) struct Fault {
    pub(crate) code: u32,
    pub(crate) at: u64,
    pub(crate) access: u64,
    pub(crate) address: u64,
}

unsafe extern "C" {
    fn larp_guarded_create(
        create: *const c_void,
        this: *mut c_void,
        desc: *const c_void,
        riid: *const GUID,
        out: *mut *mut c_void,
        fault: *mut Fault,
        strict: i32,
    ) -> HRESULT;

    #[cfg(test)]
    fn larp_amd_compiler_read(
        code: u32,
        count: u32,
        access: usize,
        address: usize,
        at: *const c_void,
        compiler: *const c_void,
    ) -> i32;
}

unsafe extern "system" {
    fn larp_guard_fault_for_test(
        this: *mut c_void,
        desc: *const c_void,
        riid: *const GUID,
        out: *mut *mut c_void,
    ) -> HRESULT;

    #[cfg(test)]
    fn larp_guard_execute_fault_for_test(
        this: *mut c_void,
        desc: *const c_void,
        riid: *const GUID,
        out: *mut *mut c_void,
    ) -> HRESULT;
}

thread_local! {
    static FAULT: Cell<Option<(Fault, bool)>> = const { Cell::new(None) };
    static STOPPED: Cell<bool> = const { Cell::new(false) };
}

static SET_ASIDE: AtomicU64 = AtomicU64::new(0);
static PASSED_OVER: AtomicU64 = AtomicU64::new(0);

#[allow(dead_code)]
pub(crate) fn counts() -> (u64, u64) {
    (SET_ASIDE.load(Relaxed), PASSED_OVER.load(Relaxed))
}

pub(crate) fn enabled() -> bool {
    static ON: OnceLock<bool> = OnceLock::new();
    *ON.get_or_init(|| {
        let on = match std::env::var("LARP_COMPILER_GUARD").ok().as_deref().map(str::trim) {
            Some("0") => false,
            Some(v) if v.eq_ignore_ascii_case("off") || v.eq_ignore_ascii_case("false") => false,
            Some(v) if !v.is_empty() => true,
            _ => crate::amdgen::is_amd(),
        };
        tracing::info!(on, "compiler guard: SEH guard around driver pipeline compiles (LARP_COMPILER_GUARD)");
        on
    })
}

/// # Safety
/// As the call's: `desc` is a whole description pointing at live data.
pub(crate) unsafe fn compute(
    device: &ID3D12Device,
    desc: &D3D12_COMPUTE_PIPELINE_STATE_DESC,
) -> windows::core::Result<ID3D12PipelineState> {
    if !enabled() && fault_test().is_none() {
        return unsafe { device.CreateComputePipelineState(desc) };
    }
    let entry = Interface::vtable(device).CreateComputePipelineState as *const c_void;
    unsafe { call(entry, device.as_raw(), std::ptr::from_ref(desc).cast()) }
}

/// # Safety
/// As the call's: `desc` is a whole description pointing at live data.
pub(crate) unsafe fn graphics(
    device: &ID3D12Device,
    desc: &D3D12_GRAPHICS_PIPELINE_STATE_DESC,
) -> windows::core::Result<ID3D12PipelineState> {
    if !enabled() && fault_test().is_none() {
        return unsafe { device.CreateGraphicsPipelineState(desc) };
    }
    let entry = Interface::vtable(device).CreateGraphicsPipelineState as *const c_void;
    unsafe { call(entry, device.as_raw(), std::ptr::from_ref(desc).cast()) }
}

/// # Safety
/// As the call's: `desc` describes a stream of whole subobjects pointing at live data.
pub(crate) unsafe fn stream(
    device: &ID3D12Device2,
    desc: &D3D12_PIPELINE_STATE_STREAM_DESC,
) -> windows::core::Result<ID3D12PipelineState> {
    if !enabled() && fault_test().is_none() {
        return unsafe { device.CreatePipelineState(desc) };
    }
    let entry = Interface::vtable(device).CreatePipelineState as *const c_void;
    unsafe { call(entry, device.as_raw(), std::ptr::from_ref(desc).cast()) }
}

unsafe fn call(
    create: *const c_void,
    this: *mut c_void,
    desc: *const c_void,
) -> windows::core::Result<ID3D12PipelineState> {
    let injected = inject();
    let strict = !injected && enabled();
    let create = if injected { larp_guard_fault_for_test as *const c_void } else { create };
    let mut fault = Fault::default();
    let mut out = std::ptr::null_mut();
    let result = unsafe {
        larp_guarded_create(
            create,
            this,
            desc,
            &ID3D12PipelineState::IID,
            &mut out,
            &mut fault,
            i32::from(strict),
        )
    };
    if fault.code != 0 {
        FAULT.set(Some((fault, injected)));
        return Err(windows::core::Error::new(
            E_FAIL,
            format!("the driver's compiler faulted: {}", described(&fault)),
        ));
    }
    result.ok()?;
    if out.is_null() {
        return Err(E_POINTER.into());
    }
    Ok(unsafe { ID3D12PipelineState::from_raw(out) })
}

fn described(f: &Fault) -> String {
    rules::fault_words(f.code, &module_offset(f.at), f.access, f.address)
}

fn module_offset(at: u64) -> String {
    use windows_sys::Win32::System::LibraryLoader::{
        GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS, GET_MODULE_HANDLE_EX_FLAG_UNCHANGED_REFCOUNT, GetModuleFileNameW,
        GetModuleHandleExW,
    };
    let mut module = std::ptr::null_mut();
    let found = unsafe {
        GetModuleHandleExW(
            GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS | GET_MODULE_HANDLE_EX_FLAG_UNCHANGED_REFCOUNT,
            at as usize as *const u16,
            &mut module,
        )
    } != 0;
    if !found {
        return format!("{at:#x}");
    }
    let mut path = [0u16; 512];
    let n = unsafe { GetModuleFileNameW(module, path.as_mut_ptr(), path.len() as u32) } as usize;
    let path = String::from_utf16_lossy(&path[..n.min(path.len())]);
    let file = path.rsplit(['\\', '/']).next().unwrap_or("?");
    format!("{file}+{:#x}", at.wrapping_sub(module as usize as u64))
}

#[cfg(not(test))]
const LIST_FILE: &str = "pipelines-set-aside.txt";

fn compiler_identity(driver: String, strict: bool) -> String {
    if strict {
        format!("{driver}-{}", crate::shader_cache::host_signature())
    } else {
        driver
    }
}

fn list() -> &'static Mutex<rules::List> {
    static LIST: OnceLock<Mutex<rules::List>> = OnceLock::new();
    LIST.get_or_init(|| {
        #[cfg(test)]
        let (driver, path) = ("test".to_owned(), None);
        #[cfg(not(test))]
        let (driver, path) = (
            compiler_identity(
                crate::host::host()
                    .and_then(|h| h.adapter_stamp())
                    .unwrap_or_else(|| "unknown".to_owned()),
                enabled(),
            ),
            super::blobs::dir().map(|dir| dir.join(LIST_FILE)),
        );
        let list = rules::List::load(path, &driver, fault_test().is_some());
        if !list.is_empty() {
            tracing::warn!(
                pipelines = list.len(),
                file = ?list.path(),
                driver = list.driver(),
                "compiler guard: pipelines the driver's compiler faulted on, set aside by earlier runs on this card \
                 and driver, are passed over (their draws or dispatches are dropped)"
            );
        }
        Mutex::new(list)
    })
}

const IN_FLIGHT_FILE: &str = "pipelines-in-flight.txt";
const SUSPECT_FILE: &str = "pipelines-suspect.txt";

static SUSPECTS: Mutex<Option<std::collections::HashSet<String>>> = Mutex::new(None);
static JOURNAL: AtomicBool = AtomicBool::new(false);
static ALONE: RwLock<()> = RwLock::new(());

fn beside_blobs(file: &str) -> Option<std::path::PathBuf> {
    super::blobs::dir().map(|dir| dir.join(file))
}

fn write_whole(path: &std::path::Path, text: &str) -> std::io::Result<()> {
    let tmp = path.with_extension(format!("txt.{}.tmp", std::process::id()));
    std::fs::write(&tmp, text)?;
    std::fs::rename(&tmp, path)
}

pub(crate) fn settle_last_end() {
    let (Some(flight), Some(suspect)) = (beside_blobs(IN_FLIGHT_FILE), beside_blobs(SUSPECT_FILE)) else {
        return;
    };
    let read = |p: &std::path::Path| -> Vec<String> {
        std::fs::read_to_string(p)
            .unwrap_or_default()
            .lines()
            .map(str::trim)
            .filter(|l| l.len() == 32 && l.bytes().all(|b| b.is_ascii_hexdigit()))
            .map(str::to_owned)
            .collect()
    };
    let in_flight = rules::in_flight(&std::fs::read_to_string(&flight).unwrap_or_default());
    let before: std::collections::HashSet<String> = read(&suspect).into_iter().collect();
    let (confirmed, after) = rules::settle(&in_flight, &before);
    for name in &in_flight {
        if !confirmed.contains(name) && !before.contains(name) {
            tracing::warn!(
                pipeline = %name,
                "compiler guard: pipeline in flight at the last abnormal end: {name} (suspect: made again alone)"
            );
        }
    }
    if !confirmed.is_empty() {
        let mut list = list().lock().unwrap_or_else(|e| e.into_inner());
        for name in &confirmed {
            let entry = rules::Entry {
                name: name.clone(),
                driver: list.driver().to_owned(),
                kind: "in-flight".to_owned(),
                code: 0,
                time: std::time::SystemTime::now()
                    .duration_since(std::time::UNIX_EPOCH)
                    .map_or(0, |d| d.as_secs()),
                injected: false,
                shaders: String::new(),
            };
            let written = list.add(&entry);
            SET_ASIDE.fetch_add(1, Relaxed);
            tracing::warn!(
                pipeline = %name,
                driver = list.driver(),
                not_written = ?written.err(),
                "compiler guard: pipeline in flight at two abnormal ends: {name} set aside for this driver (its draws \
                 or dispatches are dropped; a new driver makes it again)"
            );
        }
    }
    if after != before {
        let mut text: Vec<&String> = after.iter().collect();
        text.sort();
        let text: String = text.into_iter().map(|n| format!("{n}\n")).collect();
        if let Err(e) = write_whole(&suspect, &text) {
            tracing::warn!(error = %e, "compiler guard: the suspects not written");
        }
    }
    let _ = std::fs::remove_file(&flight);
    *SUSPECTS.lock().unwrap_or_else(|e| e.into_inner()) = Some(after);
}

static JOURNAL_FILE: Mutex<Option<std::fs::File>> = Mutex::new(None);
static JOURNAL_KEPT: AtomicBool = AtomicBool::new(false);
static ALONE_NAME: Mutex<Option<String>> = Mutex::new(None);

pub(crate) fn journal_start() {
    if JOURNAL.load(Relaxed) {
        return;
    }
    let Some(flight) = beside_blobs(IN_FLIGHT_FILE) else { return };
    if let Some(dir) = flight.parent() {
        let _ = std::fs::create_dir_all(dir);
    }
    match std::fs::File::create(&flight) {
        Ok(file) => {
            *JOURNAL_FILE.lock().unwrap_or_else(|e| e.into_inner()) = Some(file);
            JOURNAL_KEPT.store(false, Relaxed);
            JOURNAL.store(true, Relaxed);
        }
        Err(e) => tracing::warn!(error = %e, "compiler guard: no journal of the pipelines in flight"),
    }
}

pub(crate) fn journal_line(name: &str, begin: bool) {
    if !JOURNAL.load(Relaxed) {
        return;
    }
    use std::io::Write;
    if let Some(file) = JOURNAL_FILE.lock().unwrap_or_else(|e| e.into_inner()).as_mut() {
        let _ = file.write_all(format!("{}{name}\n", if begin { '+' } else { '-' }).as_bytes());
    }
}

#[allow(dead_code)]
pub(crate) fn journal_freeze(failed: Option<&str>) {
    if !JOURNAL.load(Relaxed) {
        return;
    }
    if let Some(name) = failed {
        journal_line(name, true);
    }
    JOURNAL_KEPT.store(true, Relaxed);
    let alone = ALONE_NAME.lock().unwrap_or_else(|e| e.into_inner()).take();
    if let Some(name) = alone {
        drop_suspect(&name);
        let mut list = list().lock().unwrap_or_else(|e| e.into_inner());
        let entry = rules::Entry {
            name: name.clone(),
            driver: list.driver().to_owned(),
            kind: "removed".to_owned(),
            code: 0,
            time: std::time::SystemTime::now()
                .duration_since(std::time::UNIX_EPOCH)
                .map_or(0, |d| d.as_secs()),
            injected: false,
            shaders: String::new(),
        };
        let written = list.add(&entry);
        SET_ASIDE.fetch_add(1, Relaxed);
        tracing::warn!(
            pipeline = %name,
            driver = list.driver(),
            not_written = ?written.err(),
            "compiler guard: the host device was removed again while a suspect was made alone: {name} set aside for \
             this driver"
        );
    }
}

pub(crate) fn journal_stop() {
    if JOURNAL.swap(false, Relaxed) {
        JOURNAL_FILE.lock().unwrap_or_else(|e| e.into_inner()).take();
        if !JOURNAL_KEPT.load(Relaxed)
            && let Some(flight) = beside_blobs(IN_FLIGHT_FILE)
        {
            let _ = std::fs::remove_file(flight);
        }
    }
}

fn drop_suspect(name: &str) {
    let mut suspects = SUSPECTS.lock().unwrap_or_else(|e| e.into_inner());
    if let Some(s) = suspects.as_mut()
        && s.remove(name)
        && let Some(path) = beside_blobs(SUSPECT_FILE)
    {
        let mut left: Vec<&String> = s.iter().collect();
        left.sort();
        let text: String = left.into_iter().map(|n| format!("{n}\n")).collect();
        let _ = write_whole(&path, &text);
    }
}

fn is_suspect(name: &str) -> bool {
    SUSPECTS
        .lock()
        .unwrap_or_else(|e| e.into_inner())
        .as_ref()
        .is_some_and(|s| s.contains(name))
}

pub(crate) enum Gate {
    Shared(#[allow(dead_code)] std::sync::RwLockReadGuard<'static, ()>),
    Alone(#[allow(dead_code)] std::sync::RwLockWriteGuard<'static, ()>, String),
    None,
}

pub(crate) fn gate(name: &str) -> Gate {
    if !JOURNAL.load(Relaxed) {
        return Gate::None;
    }
    if is_suspect(name) {
        let alone = ALONE.write().unwrap_or_else(|e| e.into_inner());
        *ALONE_NAME.lock().unwrap_or_else(|e| e.into_inner()) = Some(name.to_owned());
        tracing::info!(pipeline = name, "compiler guard: a suspect made again alone, the other creations waiting");
        return Gate::Alone(alone, name.to_owned());
    }
    Gate::Shared(ALONE.read().unwrap_or_else(|e| e.into_inner()))
}

impl Drop for Gate {
    fn drop(&mut self) {
        if let Gate::Alone(_, name) = self {
            let removed = crate::host::host()
                .is_some_and(|h| unsafe { h.device.GetDeviceRemovedReason() }.is_err());
            if rules::clears_suspect(removed) {
                ALONE_NAME.lock().unwrap_or_else(|e| e.into_inner()).take();
                drop_suspect(name);
            }
        }
    }
}

pub(crate) fn begin() {
    STOPPED.set(false);
    FAULT.set(None);
}

pub(crate) fn listed(name: &str) -> Option<windows::core::Error> {
    let list = list().lock().unwrap_or_else(|e| e.into_inner());
    if !list.holds(name) {
        return None;
    }
    PASSED_OVER.fetch_add(1, Relaxed);
    STOPPED.set(true);
    static SAID: Mutex<Option<std::collections::HashSet<String>>> = Mutex::new(None);
    if SAID
        .lock()
        .unwrap_or_else(|e| e.into_inner())
        .get_or_insert_with(Default::default)
        .insert(name.to_owned())
    {
        tracing::warn!(
            "pipeline set aside for this driver: {name} (set aside by an earlier run on this card and driver ({}); passed over)",
            list.driver()
        );
    }
    Some(windows::core::Error::new(
        E_FAIL,
        format!(
            "set aside: the driver's compiler faulted on this pipeline on this card and driver ({}; {})",
            list.driver(),
            list.path()
                .map_or_else(|| "this run".to_owned(), |p| p.display().to_string())
        ),
    ))
}

pub(crate) fn faulted(name: &str, kind: &str, shaders: &str) -> Option<windows::core::Error> {
    let (fault, injected) = FAULT.take()?;
    STOPPED.set(true);
    SET_ASIDE.fetch_add(1, Relaxed);
    let said = described(&fault);
    {
        let mut list = list().lock().unwrap_or_else(|e| e.into_inner());
        let entry = rules::Entry {
            name: name.to_owned(),
            driver: list.driver().to_owned(),
            kind: kind.to_owned(),
            code: fault.code,
            time: std::time::SystemTime::now()
                .duration_since(std::time::UNIX_EPOCH)
                .map_or(0, |d| d.as_secs()),
            injected,
            shaders: shaders.to_owned(),
        };
        let written = list.add(&entry);
        tracing::warn!(
            pipeline = name,
            kind,
            shaders,
            fault = %said,
            injected,
            driver = list.driver(),
            list = %list.path().map_or_else(|| "none (no cache folder: this run only)".to_owned(), |p| p.display().to_string()),
            not_written = ?written.err(),
            "compiler guard: the driver's compiler faulted making a pipeline; the run goes on without it (its draws \
             or dispatches are dropped), and no run on this card and driver makes it again"
        );
        tracing::warn!(
            "pipeline set aside for this driver: {name} ({kind}; the driver's compiler faulted: {said}; {})",
            list.driver()
        );
    }
    watch();
    Some(windows::core::Error::new(
        E_FAIL,
        format!("the driver's compiler faulted ({said}); set aside"),
    ))
}

pub(crate) fn stopped() -> bool {
    STOPPED.get()
}

fn watch() {
    #[cfg(not(test))]
    {
        static STARTED: std::sync::Once = std::sync::Once::new();
        STARTED.call_once(|| {
            let spawned = std::thread::Builder::new()
                .name("larp-compiler-guard".into())
                .spawn(|| {
                    loop {
                        std::thread::sleep(std::time::Duration::from_secs(5));
                        if let Some((us, what)) = super::blobs::longest_call()
                            && rules::stuck(us / 1000)
                        {
                            crate::host::fail(format_args!(
                                "pipelines: {what} has run for {} s since the driver's compiler faulted (compiler \
                                 guard): the driver is taken as stuck where the fault left it; the pipeline that \
                                 faulted is set aside, the next run passes over it",
                                us / 1_000_000
                            ));
                        }
                    }
                });
            if let Err(e) = spawned {
                tracing::warn!(error = %e, "compiler guard: no watcher for a driver stuck after a fault");
            }
        });
    }
}

fn fault_test() -> Option<u64> {
    #[cfg(feature = "diagnostics")]
    {
        static AT: OnceLock<Option<u64>> = OnceLock::new();
        *AT.get_or_init(|| {
            let at = rules::fault_at(std::env::var("LARP_COMPILER_FAULT_TEST").ok().as_deref());
            if let Some(n) = at {
                tracing::warn!(
                    n,
                    "compiler guard: creation {n} on a pipeline worker faults, under the guard \
                     (LARP_COMPILER_FAULT_TEST; its line in the list holds only for runs that inject)"
                );
            }
            at
        })
    }
    #[cfg(not(feature = "diagnostics"))]
    {
        None
    }
}

fn inject() -> bool {
    static SEEN: AtomicU64 = AtomicU64::new(0);
    let Some(at) = fault_test() else { return false };
    let worker = std::thread::current()
        .name()
        .and_then(|n| n.strip_prefix("larp-pipelines-"))
        .is_some_and(|i| !i.is_empty() && i.bytes().all(|b| b.is_ascii_digit()));
    worker && SEEN.fetch_add(1, Relaxed) + 1 == at
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn guard_catches_injected_read_and_execute_faults() {
        let mut fault = Fault::default();
        let mut out = std::ptr::null_mut();
        let hr = unsafe {
            larp_guarded_create(
                larp_guard_fault_for_test as *const c_void,
                std::ptr::null_mut(),
                std::ptr::null(),
                &ID3D12PipelineState::IID,
                &mut out,
                &mut fault,
                0,
            )
        };
        assert_eq!(hr, E_FAIL);
        assert_eq!(fault.code, 0xC000_0005);
        assert_eq!(fault.address, 0x10);
        assert!(out.is_null());

        let mut exec_fault = Fault::default();
        let hr2 = unsafe {
            larp_guarded_create(
                larp_guard_execute_fault_for_test as *const c_void,
                std::ptr::null_mut(),
                std::ptr::null(),
                &ID3D12PipelineState::IID,
                &mut out,
                &mut exec_fault,
                0,
            )
        };
        assert_eq!(hr2, E_FAIL);
        assert_eq!(exec_fault.code, 0xC000_0005);
        assert_eq!(exec_fault.access, 8);
    }

    #[test]
    fn strict_amd_filter_requires_read_below_64k_inside_module() {
        // Non-null or write access or wrong code or null compiler pointer -> rejected.
        let at = strict_amd_filter_requires_read_below_64k_inside_module as *const c_void;
        assert_eq!(unsafe { larp_amd_compiler_read(0xC000_0005, 2, 1, 0x10, at, std::ptr::null()) }, 0);
        assert_eq!(unsafe { larp_amd_compiler_read(0xC000_0005, 2, 0, 0x10000, at, at) }, 0);
        assert_eq!(unsafe { larp_amd_compiler_read(0xC000_001D, 2, 0, 0x10, at, at) }, 0);
    }
}
