//! Live counters for the overlay's debug page (F3, `host/panel.rs`) that
//! are not the host's own: the DirectStorage queue lives in `redhex-hle`,
//! which tells them here; and the presenting thread's waits on the swap
//! chain's frame-latency object (`REDHEX_WAITABLE_SWAPCHAIN`).
//!
//! They only grow (but the pending count, which is set): the page reads two
//! of them apart and divides.

use std::sync::atomic::{AtomicU64, Ordering::Relaxed};

/// DirectStorage requests queued or running now.
static DSTORAGE_PENDING: AtomicU64 = AtomicU64::new(0);
/// DirectStorage bytes written to their destinations since the start.
static DSTORAGE_BYTES: AtomicU64 = AtomicU64::new(0);
/// Microseconds the presenting thread waited for the swap chain's frame
/// latency object since the start.
pub(crate) static LATENCY_WAIT_US: AtomicU64 = AtomicU64::new(0);

/// DirectStorage's queue: `pending` requests queued or running now, and
/// `finished_bytes` more bytes written by the reads that just ended.
pub fn dstorage(pending: u64, finished_bytes: u64) {
    DSTORAGE_PENDING.store(pending, Relaxed);
    if finished_bytes > 0 {
        DSTORAGE_BYTES.fetch_add(finished_bytes, Relaxed);
    }
}

/// DirectStorage's requests pending now and its bytes since the start.
pub(crate) fn dstorage_now() -> (u64, u64) {
    (DSTORAGE_PENDING.load(Relaxed), DSTORAGE_BYTES.load(Relaxed))
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn pending_is_set_and_bytes_add_up() {
        let (_, before) = dstorage_now();
        dstorage(3, 100);
        dstorage(1, 0);
        dstorage(0, 28);
        let (pending, after) = dstorage_now();
        assert_eq!(pending, 0);
        assert!(after >= before + 128);
    }
}
