//! Committed memory of the title, as mirrored from the HLE side (`xmem`).
//!
//! The HLE crate owns the title's allocators and calls the `note_*`
//! functions below on its alloc/free paths only (never per frame), so the
//! cost in release builds is a few `Relaxed` atomic adds. The diagnostics
//! `memory owners:` line in [`crate::copystat`] reads [`snapshot`].
//!
//! What each number includes (no double counting inside this module):
//! - `physical`: bytes of physical-page sections owned by the title
//!   (`XMemAllocatePhysicalPages`, freed when the section drops). Section
//!   views commit on demand, but the section bytes are counted once here.
//! - `heap`: bytes of default-heap blocks owned by the title
//!   (`XMemAllocDefault`, freed by `XMemFreeDefault`).
//! - `virtual`: bytes of `XMemVirtualAlloc` reservations committed on the
//!   host (`MEM_COMMIT`, placeholders excluded). Partial commits of a
//!   reservation that bypass `XMemVirtualAlloc` are not tracked; the map on
//!   the HLE side keeps per-allocation sizes so `VirtualFree` with size 0
//!   (`MEM_RELEASE`) frees the right amount.
//!
//! Overlaps with other owners are documented where the line is printed
//! (`copystat::log_memory`): host copies mirror title memory, pool blocks
//! back staging bytes, and D3D12 segment usages are driver accounting, so
//! they are reported beside the sum rather than inside it.

use std::sync::atomic::{AtomicU64, Ordering::Relaxed};

static PHYSICAL: AtomicU64 = AtomicU64::new(0);
static HEAP: AtomicU64 = AtomicU64::new(0);
static VIRTUAL: AtomicU64 = AtomicU64::new(0);

/// Adds committed title bytes of one kind (HLE alloc path only).
pub fn note_physical_add(bytes: usize) {
    PHYSICAL.fetch_add(bytes as u64, Relaxed);
}

/// Removes committed title bytes of one kind (HLE free path only).
/// Saturates: a free without a matching add (e.g. an untracked path)
/// must never wrap the counter.
pub fn note_physical_sub(bytes: usize) {
    PHYSICAL.fetch_update(Relaxed, Relaxed, |v| Some(v.saturating_sub(bytes as u64))).ok();
}

/// Adds committed title bytes of one kind (HLE alloc path only).
pub fn note_heap_add(bytes: usize) {
    HEAP.fetch_add(bytes as u64, Relaxed);
}

/// Removes committed title bytes of one kind (HLE free path only).
/// Saturates: a free without a matching add must never wrap the counter.
pub fn note_heap_sub(bytes: usize) {
    HEAP.fetch_update(Relaxed, Relaxed, |v| Some(v.saturating_sub(bytes as u64))).ok();
}

/// Adds committed title bytes of one kind (HLE alloc path only).
pub fn note_virtual_add(bytes: usize) {
    VIRTUAL.fetch_add(bytes as u64, Relaxed);
}

/// Removes committed title bytes of one kind (HLE free path only).
/// Saturates: a free without a matching add must never wrap the counter.
pub fn note_virtual_sub(bytes: usize) {
    VIRTUAL.fetch_update(Relaxed, Relaxed, |v| Some(v.saturating_sub(bytes as u64))).ok();
}

/// Committed title bytes by kind: `[physical, heap, virtual]`.
pub fn snapshot() -> [u64; 3] {
    [
        PHYSICAL.load(Relaxed),
        HEAP.load(Relaxed),
        VIRTUAL.load(Relaxed),
    ]
}

/// Total committed title bytes: `physical + heap + virtual`, saturated.
pub fn total() -> u64 {
    sum_saturating(&snapshot())
}

/// Saturating sum of owner byte counts. Order independent; saturates at
/// `u64::MAX` instead of wrapping so a corrupt counter cannot hide memory.
pub fn sum_saturating(parts: &[u64]) -> u64 {
    parts.iter().fold(0u64, |acc, &p| acc.saturating_add(p))
}

/// Private bytes no owner claimed: `private - owners`, saturated at 0.
/// A large `unexplained` means the accounting is incomplete, not a leak;
/// it must never go negative (which would hide a double count).
pub fn unexplained(private: u64, owners: u64) -> u64 {
    private.saturating_sub(owners)
}

#[cfg(test)]
mod tests {
    use super::*;

    fn take_snapshot() -> [u64; 3] {
        snapshot()
    }

    fn restore_snapshot(before: [u64; 3]) {
        // Bring each counter back to `before` without a test-only setter:
        // add/sub the delta with the saturating helpers.
        let now = snapshot();
        for (i, (&b, &n)) in before.iter().zip(now.iter()).enumerate() {
            if n > b {
                let d = (n - b) as usize;
                match i {
                    0 => note_physical_sub(d),
                    1 => note_heap_sub(d),
                    _ => note_virtual_sub(d),
                }
            } else if b > n {
                let d = (b - n) as usize;
                match i {
                    0 => note_physical_add(d),
                    1 => note_heap_add(d),
                    _ => note_virtual_add(d),
                }
            }
        }
    }

    #[test]
    fn adds_and_subs_balance_per_kind() {
        let before = take_snapshot();
        note_physical_add(1 << 20);
        note_heap_add(2 << 20);
        note_virtual_add(3 << 20);
        assert_eq!(snapshot(), [before[0] + (1 << 20), before[1] + (2 << 20), before[2] + (3 << 20)]);
        assert_eq!(total(), sum_saturating(&snapshot()));
        note_physical_sub(1 << 20);
        note_heap_sub(2 << 20);
        note_virtual_sub(3 << 20);
        assert_eq!(snapshot(), before);
        restore_snapshot(before);
    }

    #[test]
    fn over_free_saturates_instead_of_wrapping() {
        let before = take_snapshot();
        // Free without add: counters must not wrap below `before`.
        note_physical_sub(usize::MAX);
        note_heap_sub(usize::MAX);
        note_virtual_sub(usize::MAX);
        assert_eq!(snapshot(), [0, 0, 0]);
        // A non-zero counter freed past what it holds lands on 0, not on
        // its old value (`fetch_update` keeps the old value on `None`).
        note_physical_add(10);
        note_heap_add(10);
        note_virtual_add(10);
        note_physical_sub(20);
        note_heap_sub(20);
        note_virtual_sub(20);
        assert_eq!(snapshot(), [0, 0, 0]);
        restore_snapshot(before);
        assert_eq!(snapshot(), before);
    }

    #[test]
    fn sum_is_order_independent_and_saturates() {
        assert_eq!(sum_saturating(&[10, 20, 30]), 60);
        assert_eq!(sum_saturating(&[30, 20, 10]), 60);
        assert_eq!(sum_saturating(&[]), 0);
        assert_eq!(sum_saturating(&[u64::MAX, 1]), u64::MAX);
        assert_eq!(sum_saturating(&[u64::MAX, u64::MAX]), u64::MAX);
    }

    #[test]
    fn unexplained_never_goes_negative() {
        assert_eq!(unexplained(100, 60), 40);
        assert_eq!(unexplained(60, 60), 0);
        // Double-counted owners (sum above private) show as 0, never wrap.
        assert_eq!(unexplained(60, 100), 0);
        assert_eq!(unexplained(0, 0), 0);
        assert_eq!(unexplained(0, u64::MAX), 0);
    }
}
