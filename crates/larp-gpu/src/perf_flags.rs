//! Environment-variable feature flags for GPU CPU-overhead optimizations.
//! Every optimization defaults to ON; set `<FLAG>=0` or `<FLAG>=off` to
//! disable it for A/B testing without rebuilding.

use std::sync::OnceLock;

#[inline]
#[inline]
fn flag_on(val: Option<&std::ffi::OsStr>) -> bool {
    val.is_none_or(|v| {
        let s = v.to_string_lossy();
        let t = s.trim();
        t != "0" && !t.eq_ignore_ascii_case("off")
    })
}

#[inline]
pub(crate) fn env_bool(cell: &OnceLock<bool>, var: &str, label: &str) -> bool {
    *cell.get_or_init(|| {
        let on = flag_on(std::env::var_os(var).as_deref());
        tracing::info!(on, "perf: {label} ({var})");
        on
    })
}

#[inline]
pub(crate) fn fast_heap_tables() -> bool {
    static ON: OnceLock<bool> = OnceLock::new();
    env_bool(&ON, "LARP_FAST_HEAP_TABLES", "fast heap table cache")
}

#[inline]
pub(crate) fn opt_copy_batch() -> bool {
    static ON: OnceLock<bool> = OnceLock::new();
    env_bool(&ON, "LARP_OPT_COPY_BATCH", "copy-upload batching & coalescing")
}

#[inline]
pub(crate) fn opt_view_mirror() -> bool {
    static ON: OnceLock<bool> = OnceLock::new();
    env_bool(&ON, "LARP_OPT_VIEW_MIRROR", "descriptor view mirror fast path")
}

#[inline]
pub(crate) fn opt_list_reuse() -> bool {
    static ON: OnceLock<bool> = OnceLock::new();
    env_bool(&ON, "LARP_OPT_LIST_REUSE", "command-list reset/recycle fast path")
}

#[inline]
pub(crate) fn opt_release_held() -> bool {
    static ON: OnceLock<bool> = OnceLock::new();
    env_bool(
        &ON,
        "LARP_OPT_RELEASE_HELD",
        "non-blocking release_held + bounded COM reaper",
    )
}

#[inline]
pub(crate) fn opt_copy_on_graphics() -> bool {
    static ON: OnceLock<bool> = OnceLock::new();
    *ON.get_or_init(|| {
        let on = std::env::var_os("LARP_COPY_ON_GRAPHICS")
            .is_some_and(|v| v == "1" || v.eq_ignore_ascii_case("on"));
        tracing::info!(
            on,
            "perf: inline buffer uploads on graphics queue (LARP_COPY_ON_GRAPHICS)"
        );
        on
    })
}

#[inline]
pub(crate) fn opt_skip_empty_lists() -> bool {
    static ON: OnceLock<bool> = OnceLock::new();
    *ON.get_or_init(|| {
        let on = std::env::var_os("LARP_SKIP_EMPTY_LISTS")
            .or_else(|| std::env::var_os("LARP_OPT_SKIP_UNTOUCHED_LISTS"))
            .is_none_or(|v| {
                let s = v.to_string_lossy();
                !matches!(s.trim().to_ascii_lowercase().as_str(), "0" | "off" | "false" | "no")
            });
        tracing::info!(
            on,
            "perf: skip submitting untouched empty command lists (LARP_SKIP_EMPTY_LISTS)"
        );
        on
    })
}

#[inline]
pub(crate) fn root_share() -> bool {
    static ON: OnceLock<bool> = OnceLock::new();
    env_bool(&ON, "LARP_ROOT_SHARE", "share host root signatures by serialized blob")
}

#[inline]
pub(crate) fn draw_dedup() -> bool {
    static ON: OnceLock<bool> = OnceLock::new();
    env_bool(&ON, "LARP_DRAW_DEDUP", "draw state, root-constant delta, and refresh deduplication")
}

#[inline]
pub(crate) fn picks_same() -> bool {
    static ON: OnceLock<bool> = OnceLock::new();
    env_bool(&ON, "LARP_PICKS_SAME", "leave unchanged buffer-view picks in place")
}

#[inline]
pub(crate) fn bind_fast() -> bool {
    static ON: OnceLock<bool> = OnceLock::new();
    env_bool(&ON, "LARP_BIND_FAST", "per-list pipeline note and COM-keep deduplication")
}

#[inline]
pub(crate) fn heap_pass_claim() -> bool {
    static ON: OnceLock<bool> = OnceLock::new();
    env_bool(
        &ON,
        "LARP_HEAP_PASS_CLAIM",
        "atomic heap-pass frame claim before HEAP_PICKS lock (#5664)",
    )
}

#[inline]
pub(crate) fn wddm_batch() -> bool {
    static ON: OnceLock<bool> = OnceLock::new();
    env_bool(
        &ON,
        "LARP_WDDM_BATCH",
        "batch graphics prelude lists into ExecuteCommandLists (Loom C63)",
    )
}

#[inline]
pub(crate) fn upload_pool() -> bool {
    static ON: OnceLock<bool> = OnceLock::new();
    env_bool(
        &ON,
        "LARP_UPLOAD_POOL",
        "per-bucket pooled upload arenas (Loom C60)",
    )
}

#[inline]
pub(crate) fn rt_live_cache() -> bool {
    static ON: OnceLock<bool> = OnceLock::new();
    env_bool(
        &ON,
        "LARP_RT_LIVE_CACHE",
        "cached GPU_UPLOAD LiveBuffer for RT bottom-level tables (Wave 15G-57)",
    )
}

#[inline]
pub(crate) fn rt_parallel_blas() -> bool {
    static ON: OnceLock<bool> = OnceLock::new();
    env_bool(
        &ON,
        "LARP_RT_PARALLEL_BLAS",
        "parallel BLAS/TLAS batches & deferred RT barriers (Loom C50A/C66/C67A)",
    )
}

#[inline]
pub(crate) fn deep_barriers() -> bool {
    static ON: OnceLock<bool> = OnceLock::new();
    env_bool(
        &ON,
        "LARP_DEEP_BARRIERS",
        "narrowed Enhanced Barriers sync/access scopes (Loom C51/C67B)",
    )
}

#[inline]
pub(crate) fn copy_batch_barriers() -> bool {
    static ON: OnceLock<bool> = OnceLock::new();
    env_bool(
        &ON,
        "LARP_COPY_BATCH_BARRIERS",
        "collapsed copy-after batch barriers (Loom C56)",
    )
}

#[inline]
pub(crate) fn smart_split() -> bool {
    static ON: OnceLock<bool> = OnceLock::new();
    env_bool(
        &ON,
        "LARP_SMART_SPLIT",
        "resolution-aware indirect split & clamp elision (Loom C53)",
    )
}

#[inline]
pub(crate) fn rt_fast_read() -> bool {
    static ON: OnceLock<bool> = OnceLock::new();
    env_bool(
        &ON,
        "LARP_RT_FAST_READ",
        "VEH-protected in-place reads for RT build descriptors & packed indices",
    )
}

#[inline]
pub(crate) fn rt_transient_pool() -> bool {
    static ON: OnceLock<bool> = OnceLock::new();
    env_bool(
        &ON,
        "LARP_RT_TRANSIENT_POOL",
        "pooled transient UAV buffers for RT instances, decodes & scratch",
    )
}

#[inline]
pub(crate) fn rt_live_chunked() -> bool {
    static ON: OnceLock<bool> = OnceLock::new();
    env_bool(
        &ON,
        "LARP_RT_LIVE_CHUNKED",
        "incremental 4 MiB bucketed RT Live BLAS snapshot table",
    )
}

#[inline]
pub(crate) fn barriers_sorted_rt() -> bool {
    static ON: OnceLock<bool> = OnceLock::new();
    env_bool(
        &ON,
        "LARP_BARRIERS_SORTED_RT",
        "sorted/coalesced O(M log K) RT range overlap tracking",
    )
}

#[inline]
pub(crate) fn pieces_copy_unordered() -> bool {
    static ON: OnceLock<bool> = OnceLock::new();
    env_bool(
        &ON,
        "LARP_PIECES_COPY_UNORDERED",
        "unordered copy-queue piece uploads",
    )
}

#[inline]
pub(crate) fn present_queue() -> bool {
    static ON: OnceLock<bool> = OnceLock::new();
    env_bool(
        &ON,
        "LARP_PRESENT_QUEUE",
        "dedicated high-priority present queue",
    )
}

#[cfg(test)]
mod tests {
    use super::flag_on;
    use std::ffi::OsStr;

    #[test]
    fn unset_or_other_values_leave_the_optimization_on() {
        assert!(flag_on(None));
        assert!(flag_on(Some(OsStr::new("1"))));
        assert!(flag_on(Some(OsStr::new("on"))));
        assert!(flag_on(Some(OsStr::new(""))));
    }

    #[test]
    fn zero_or_off_turn_it_off_even_with_spaces() {
        for v in ["0", "off", "OFF", "Off", "0 ", " 0", "off ", "\t0\r\n"] {
            assert!(
                !flag_on(Some(OsStr::new(v))),
                "{v:?} should turn the flag off"
            );
        }
    }

    #[test]
    fn present_queue_flag_defaults_on_and_zero_disables() {
        assert!(flag_on(None));
        assert!(flag_on(Some(OsStr::new("1"))));
        assert!(!flag_on(Some(OsStr::new("0"))));
        assert!(!flag_on(Some(OsStr::new("off"))));
    }
}
