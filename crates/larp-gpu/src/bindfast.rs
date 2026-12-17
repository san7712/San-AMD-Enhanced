//! `LARP_BIND_FAST` (default ON): a bind that changes the host list's pipeline
//! back to one the list already had skips the list's notes and COM keeps of it.
//!
//! Ported from larp-dilih (`bindfast.rs`) / bandaid (`LARP_BIND_LEAN`).
//! At every change of pipeline the bind tells the list the pipeline's name
//! (`HostList::used_pipeline`: a lock and a search of the list's names by
//! string) and has the list keep the pipeline and its root signature
//! (`HostList::keep`: a lock and a set insert each). All three are idempotent
//! per host list reset (`HostList::id`), and kept COM objects cannot be
//! released before that reset so their addresses uniquely identify them while
//! the list id stands.

use crate::host::FastMap;

/// The pipelines (with root signature) one host list was told of since its reset.
#[derive(Default)]
pub(crate) struct Noted {
    list: u64,
    last: (usize, usize),
    told: FastMap<(usize, usize), ()>,
}

impl Noted {
    /// Clears remembered pipelines so a reused `State` re-notes on next bind.
    #[inline]
    pub(crate) fn clear(&mut self) {
        self.list = 0;
        self.last = (0, 0);
        self.told.clear();
    }

    /// Whether list number `list` must be told of pipeline `pso` with root
    /// signature `root`: not if it was already under this `list`.
    /// Keyed strictly on `(pso, root)` integers (kept COM pointers cannot be
    /// released while `list` stands), avoiding any string hashing on `&str`.
    #[inline]
    pub(crate) fn first(&mut self, list: u64, pso: usize, root: usize, _name: &str) -> bool {
        if self.list != list {
            self.told.clear();
            self.list = list;
            self.last = (0, 0);
        } else if self.last == (pso, root) {
            return false;
        }
        if self.told.contains_key(&(pso, root)) {
            self.last = (pso, root);
            return false;
        }
        self.told.insert((pso, root), ());
        self.last = (pso, root);
        true
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::collections::{BTreeSet, HashSet};

    #[test]
    fn once_per_list_and_pipeline() {
        let mut n = Noted::default();
        assert!(n.first(7, 0x100, 0x200, "a"));
        // O(1) last-pair fast path and FastMap hit never re-note on the same list.
        assert!(!n.first(7, 0x100, 0x200, "a"));
        assert!(!n.first(7, 0x100, 0x200, "b"));
        assert!(n.first(7, 0x101, 0x200, "a"));
        assert!(n.first(7, 0x100, 0x201, "a"));
        assert!(!n.first(7, 0x101, 0x200, "a"));
        assert!(n.first(8, 0x101, 0x200, "a"));
        assert!(n.first(8, 0x100, 0x201, "a"));
        assert!(!n.first(8, 0x101, 0x200, "a"));
        assert!(n.first(7, 0x101, 0x200, "a"));
        n.clear();
        assert!(n.first(7, 0x101, 0x200, "a"));
    }

    #[test]
    fn same_notes_as_every_change() {
        struct Rng(u64);
        impl Rng {
            fn below(&mut self, n: u64) -> u64 {
                self.0 ^= self.0 << 13;
                self.0 ^= self.0 >> 7;
                self.0 ^= self.0 << 17;
                self.0 % n
            }
        }
        #[derive(Default)]
        struct List {
            names: BTreeSet<String>,
            kept: HashSet<usize>,
        }
        impl List {
            fn tell(&mut self, pso: usize, root: usize, name: &str) {
                self.names.insert(name.to_owned());
                self.kept.insert(pso);
                self.kept.insert(root);
            }
        }
        let mut rng = Rng(0x1357_9BDF);
        let mut noted = Noted::default();
        let (mut old, mut new) = (List::default(), List::default());
        let mut fewer = 0;
        let mut list = 1;
        let mut host_pipeline = 0;
        for _ in 0..20_000 {
            if rng.below(500) == 0 {
                (old, new, list, host_pipeline) = (List::default(), List::default(), list + 1, 0);
            }
            let k = rng.below(12) as usize;
            let (pso, root, name) = (0x1000 + (k % 9) * 64, 0x9000 + (k % 4) * 64, format!("pipeline {}", k % 10));
            if host_pipeline == pso {
                continue;
            }
            host_pipeline = pso;
            old.tell(pso, root, &name);
            if noted.first(list, pso, root, &name) {
                new.tell(pso, root, &name);
            } else {
                fewer += 1;
            }
            assert_eq!((&old.names, &old.kept), (&new.names, &new.kept));
        }
        assert!(fewer > 1000, "the skip took {fewer}");
    }
}
