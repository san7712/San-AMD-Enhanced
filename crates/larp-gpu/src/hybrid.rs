//! Background 1 Hz hybrid memory coordinator driving zero-copy direct-read
//! demotion/promotion, live 1/3 texture streaming throttle, and VRAM give-back.

use std::sync::OnceLock;
use std::time::Duration;

pub(crate) fn start() {
    static STARTED: OnceLock<()> = OnceLock::new();
    if STARTED.get().is_some() {
        return;
    }
    let direct = crate::direct_reads::on();
    let give = crate::give_back::allowed();
    let _relief = crate::perf_flags::opt_give_back_relief();
    STARTED.get_or_init(|| {
        let made = std::thread::Builder::new()
            .name("larp-hybrid-memory".to_owned())
            .spawn(move || {
                use windows_sys::Win32::System::Threading::{
                    GetCurrentThread, SetThreadPriority, THREAD_PRIORITY_BELOW_NORMAL,
                };
                // SAFETY: lowers priority of our background memory-management thread.
                unsafe { SetThreadPriority(GetCurrentThread(), THREAD_PRIORITY_BELOW_NORMAL) };
                let mut seconds = 0u64;
                loop {
                    std::thread::sleep(Duration::from_secs(1));
                    seconds += 1;
                    if direct
                        && (!crate::direct_reads::auto_short_circuit() || crate::shadow::has_demoted())
                    {
                        crate::shadow::direct_pass();
                    }
                    crate::texture_budget::live::second();
                    if give
                        && (!crate::give_back::auto_short_circuit()
                            || crate::give_back::active()
                            || crate::give_back::relief_active())
                    {
                        crate::give_back::second();
                    }
                    if seconds.is_multiple_of(5)
                        && direct
                        && (!crate::direct_reads::auto_short_circuit() || crate::shadow::has_demoted())
                    {
                        crate::direct_reads::log_activity();
                    }
                }
            });
        if let Err(e) = made {
            tracing::warn!(error = %e, "hybrid memory layer: failed to spawn worker thread");
        }
    });
}
