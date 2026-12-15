//! Commit-limit survival and single-shot diagnostics for host `VirtualAlloc`
//! / `VirtualAlloc2` calls that hit the Windows pagefile / commit limit.

use std::sync::{Once, OnceLock};

use windows_sys::Win32::Foundation::ERROR_COMMITMENT_LIMIT;
use windows_sys::Win32::System::ProcessStatus::{K32GetPerformanceInfo, PERFORMANCE_INFORMATION};

/// `ERROR_NOT_ENOUGH_MEMORY` (`8`): returned by Windows alongside
/// `ERROR_COMMITMENT_LIMIT` (`1455`) under commit-limit exhaustion.
const ERROR_NOT_ENOUGH_MEMORY_CODE: i32 = 8;

static ON_COMMIT_ERROR: OnceLock<fn(&str)> = OnceLock::new();

/// Registers a crash-log sink invoked once if page commit hits the OS commit
/// limit / OOM (`ERROR_COMMITMENT_LIMIT` or `ERROR_NOT_ENOUGH_MEMORY`).
pub fn on_commit_error(f: fn(&str)) {
    let _ = ON_COMMIT_ERROR.set(f);
}

/// Whether `err` represents Windows commit-limit or host memory exhaustion.
pub fn is_commit_exhausted(err: &std::io::Error) -> bool {
    matches!(
        err.raw_os_error(),
        Some(code) if code == ERROR_COMMITMENT_LIMIT as i32 || code == ERROR_NOT_ENOUGH_MEMORY_CODE
    )
}

/// Formats a user-actionable diagnostic message describing a commit-limit failure.
pub fn format_message(
    area: &str,
    bytes: usize,
    err: &std::io::Error,
    info: Option<&PERFORMANCE_INFORMATION>,
) -> String {
    let mut msg = format!(
        "larp: Windows commit limit reached while committing {bytes} bytes of {area}: {err}.\n"
    );
    if let Some(info) = info {
        const MIB: usize = 1024 * 1024;
        let committed = info.CommitTotal.saturating_mul(info.PageSize) / MIB;
        let limit = info.CommitLimit.saturating_mul(info.PageSize) / MIB;
        msg.push_str(&format!("System commit: {committed} MiB of {limit} MiB in use.\n"));
    }
    msg.push_str("Close other applications or increase the Windows paging file size, then retry.\n");
    msg
}

/// Reports commit-limit exhaustion once through the registered crash-log sink
/// (`on_commit_error`), if `err` indicates commit-limit / OOM exhaustion.
pub fn report(area: &str, bytes: usize, err: &std::io::Error) {
    if !is_commit_exhausted(err) {
        return;
    }
    static REPORTED_ONCE: Once = Once::new();
    REPORTED_ONCE.call_once(|| {
        let mut info = PERFORMANCE_INFORMATION {
            cb: size_of::<PERFORMANCE_INFORMATION>() as u32,
            ..Default::default()
        };
        // SAFETY: `info` is stack-allocated with `cb` initialized to its exact byte size.
        let ok = unsafe { K32GetPerformanceInfo(&mut info, info.cb) } != 0;
        let msg = format_message(area, bytes, err, ok.then_some(&info));
        if let Some(sink) = ON_COMMIT_ERROR.get() {
            sink(&msg);
        }
    });
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn commit_exhausted_matches_1455_and_8_only() {
        assert!(is_commit_exhausted(&std::io::Error::from_raw_os_error(
            ERROR_COMMITMENT_LIMIT as i32
        )));
        assert!(is_commit_exhausted(&std::io::Error::from_raw_os_error(8)));
        assert!(!is_commit_exhausted(&std::io::Error::from_raw_os_error(87)));
    }

    #[test]
    fn format_message_includes_area_bytes_and_commit_usage() {
        let info = PERFORMANCE_INFORMATION {
            cb: size_of::<PERFORMANCE_INFORMATION>() as u32,
            CommitTotal: 4096,
            CommitLimit: 8192,
            PageSize: 4096,
            ..Default::default()
        };
        let err = std::io::Error::from_raw_os_error(ERROR_COMMITMENT_LIMIT as i32);
        let msg = format_message("streamed arena memory", 65536, &err, Some(&info));
        assert!(msg.contains("65536 bytes of streamed arena memory"));
        assert!(msg.contains("System commit: 16 MiB of 32 MiB in use."));
    }
}
