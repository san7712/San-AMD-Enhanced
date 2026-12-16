//! Filters placed buffers out of `ID3D12Device1::SetResidencyPriority` calls so
//! D3D12 only receives committed resources and `ID3D12Heap`s.

use std::sync::OnceLock;
use std::sync::atomic::{AtomicU64, Ordering};

use windows::Win32::Graphics::Direct3D12::{
    D3D12_RESIDENCY_PRIORITY, ID3D12Device1, ID3D12Object, ID3D12Pageable,
};
use windows::core::Interface;

static REMOVED: AtomicU64 = AtomicU64::new(0);

pub(crate) struct Outcome {
    pub(crate) kept: usize,
    #[cfg(test)]
    pub(crate) removed: usize,
    pub(crate) result: Option<windows::core::Result<()>>,
}

impl Outcome {
    #[allow(dead_code)]
    pub(crate) fn took(&self) -> bool {
        matches!(self.result, Some(Ok(())))
    }
}

fn without_pieces<T: Clone, P: Copy>(
    objects: &[T],
    priorities: &[P],
    enabled: bool,
    placed: impl Fn(&T) -> bool,
) -> Option<(Vec<T>, Vec<P>)> {
    debug_assert_eq!(objects.len(), priorities.len());
    if !enabled {
        return None;
    }
    let first = objects.iter().position(&placed)?;
    let mut kept = Vec::with_capacity(objects.len().saturating_sub(1));
    kept.extend_from_slice(&objects[..first]);
    let mut levels = Vec::with_capacity(priorities.len().saturating_sub(1));
    levels.extend_from_slice(&priorities[..first]);
    for (object, &priority) in objects[first + 1..].iter().zip(&priorities[first + 1..]) {
        if !placed(object) {
            kept.push(object.clone());
            levels.push(priority);
        }
    }
    Some((kept, levels))
}

fn parse(text: Option<&str>) -> bool {
    text.map(str::trim).is_none_or(|v| {
        v != "0"
            && !v.eq_ignore_ascii_case("off")
            && !v.eq_ignore_ascii_case("false")
            && !v.eq_ignore_ascii_case("no")
    })
}

pub(crate) fn on() -> bool {
    static ON: OnceLock<bool> = OnceLock::new();
    *ON.get_or_init(|| {
        let on = parse(std::env::var("LARP_RESIDENCY_PLACED_GUARD").ok().as_deref());
        if on {
            tracing::info!(
                "residency priorities: placed buffers filtered from SetResidencyPriority (LARP_RESIDENCY_PLACED_GUARD)"
            );
        }
        on
    })
}

#[allow(dead_code)]
pub(crate) fn removed() -> u64 {
    REMOVED.load(Ordering::Relaxed)
}

pub(crate) fn set(
    device: &ID3D12Device1,
    objects: &[Option<ID3D12Pageable>],
    priorities: &[D3D12_RESIDENCY_PRIORITY],
) -> Outcome {
    set_with(device, objects, priorities, on())
}

pub(crate) fn set_with(
    device: &ID3D12Device1,
    objects: &[Option<ID3D12Pageable>],
    priorities: &[D3D12_RESIDENCY_PRIORITY],
    guard: bool,
) -> Outcome {
    debug_assert_eq!(objects.len(), priorities.len());
    let count = objects.len();
    let is_placed = |object: &Option<ID3D12Pageable>| {
        object
            .as_ref()
            .and_then(|p| p.cast::<ID3D12Object>().ok())
            .is_some_and(|obj| crate::heaps::is_piece(&obj))
    };
    if guard && count == 1 && is_placed(&objects[0]) {
        if REMOVED.fetch_add(1, Ordering::Relaxed) == 0 {
            tracing::info!(
                removed = 1usize,
                "residency priorities: placed buffer kept out of SetResidencyPriority (said once; counted, LARP_RESIDENCY_PLACED_GUARD)"
            );
        }
        return Outcome {
            kept: 0,
            #[cfg(test)]
            removed: 1,
            result: None,
        };
    }
    let filtered = if count <= 1 {
        None
    } else {
        without_pieces(objects, priorities, guard, is_placed)
    };
    let (objects, priorities) = filtered.as_ref().map_or((objects, priorities), |(kept, levels)| {
        (kept.as_slice(), levels.as_slice())
    });
    let removed = count - objects.len();
    if removed != 0 && REMOVED.fetch_add(removed as u64, Ordering::Relaxed) == 0 {
        tracing::info!(
            removed,
            "residency priorities: placed buffer kept out of SetResidencyPriority (said once; counted, LARP_RESIDENCY_PLACED_GUARD)"
        );
    }
    let result = (!objects.is_empty()).then(|| {
        // SAFETY: `objects` and `priorities` have equal non-zero length and contain live pageables.
        unsafe { device.SetResidencyPriority(objects.len() as u32, objects.as_ptr(), priorities.as_ptr()) }
    });
    Outcome {
        kept: objects.len(),
        #[cfg(test)]
        removed,
        result,
    }
}

#[cfg(test)]
mod tests {
    use super::{parse, without_pieces};

    #[test]
    fn guard_defaults_on_and_filters_only_placed_objects() {
        assert!(parse(None));
        assert!(parse(Some("1")));
        assert!(!parse(Some("0")));
        assert!(!parse(Some("off")));

        let objs = [1u32, 2, 3, 4];
        let prios = [10u32, 20, 30, 40];
        assert_eq!(without_pieces(&objs, &prios, false, |&x| x % 2 == 0), None);
        assert_eq!(
            without_pieces(&objs, &prios, true, |&x| x % 2 == 0),
            Some((vec![1, 3], vec![10, 30]))
        );
        assert_eq!(
            without_pieces(&[2u32], &[20u32], true, |&x| x == 2),
            Some((Vec::new(), Vec::new()))
        );
    }
}
