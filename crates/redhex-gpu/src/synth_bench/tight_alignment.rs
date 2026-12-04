//! Tight alignment of the host's committed buffers (`REDHEX_TIGHT_ALIGNMENT=1`,
//! a66dcc96): 2,000 small committed buffers made plain (baseline) and with
//! `D3D12_RESOURCE_FLAG_USE_TIGHT_ALIGNMENT` (candidate), and the pool's
//! first-fit against best-fit placement in its blocks (`pool::Ranges`).

use std::collections::BTreeMap;

use windows::Win32::Graphics::Direct3D12::*;

use super::*;
use crate::pool::{Ranges, USE_TIGHT_ALIGNMENT, tight_buffer_eligible, tight_supported};

const SUITE: &str = "rdna4-core";
const BUFFERS: usize = 2000;
const MIB: f64 = 1024.0 * 1024.0;

/// Buffer `i`'s size, heap, flags and first state: 4, 8 or 12 KiB in
/// upload, readback or default (unordered access) memory.
fn shape(i: usize) -> (u64, D3D12_HEAP_TYPE, D3D12_RESOURCE_FLAGS, D3D12_RESOURCE_STATES) {
    let size = 4096 * (1 + (i % 3) as u64);
    match (i / 3) % 3 {
        0 => (size, D3D12_HEAP_TYPE_UPLOAD, D3D12_RESOURCE_FLAG_NONE, D3D12_RESOURCE_STATE_GENERIC_READ),
        1 => (size, D3D12_HEAP_TYPE_READBACK, D3D12_RESOURCE_FLAG_NONE, D3D12_RESOURCE_STATE_COPY_DEST),
        _ => (size, D3D12_HEAP_TYPE_DEFAULT, D3D12_RESOURCE_FLAG_ALLOW_UNORDERED_ACCESS, D3D12_RESOURCE_STATE_COMMON),
    }
}

fn desc(i: usize, tight: bool) -> (D3D12_RESOURCE_DESC, D3D12_HEAP_TYPE, D3D12_RESOURCE_STATES) {
    let (size, heap, flags, state) = shape(i);
    let mut d = buffer_desc(size, flags);
    if tight {
        assert!(tight_buffer_eligible(&d, D3D12_HEAP_FLAG_NONE), "a plain small buffer is eligible");
        d.Flags = D3D12_RESOURCE_FLAGS(d.Flags.0 | USE_TIGHT_ALIGNMENT);
    }
    (d, heap, state)
}

/// What one pass made: milliseconds to make the buffers, the bytes the
/// device says they take, and the video memory the process gained (local
/// plus non-local) while they lived.
struct Pass {
    ms: f64,
    allocated: u64,
    gained: i64,
}

fn pass(gpu: &Gpu, tight: bool, sizes: &mut Vec<u64>) -> Pass {
    let before = gpu.video_memory();
    sizes.clear();
    let mut allocated = 0;
    for i in 0..BUFFERS {
        let (d, ..) = desc(i, tight);
        // SAFETY: a plain query.
        let info = unsafe { gpu.device.GetResourceAllocationInfo(0, &[d]) };
        allocated += info.SizeInBytes;
        sizes.push(info.SizeInBytes);
    }
    let start = std::time::Instant::now();
    let made: Vec<ID3D12Resource> = (0..BUFFERS)
        .map(|i| {
            let (d, heap, state) = desc(i, tight);
            committed(&gpu.device, heap, &d, state).expect("a small committed buffer")
        })
        .collect();
    let ms = start.elapsed().as_secs_f64() * 1e3;
    let after = gpu.video_memory();
    drop(made);
    let gained = (after.0 + after.1) as i64 - (before.0 + before.1) as i64;
    Pass { ms, allocated, gained }
}

#[test]
#[ignore = "benchmark; see synth_bench"]
fn bench_tight_committed_buffers() {
    let gpu = match Gpu::new() {
        Ok(g) => g,
        Err(e) => {
            skipped(SUITE, "tight_committed_alloc", "mem", "MiB", &e);
            return;
        }
    };
    header("2,000 small committed buffers, 64 KiB vs tight alignment", Some(&gpu));
    if !tight_supported(&gpu.device) {
        for (name, kind, unit) in [("tight_committed_alloc", "mem", "MiB"), ("tight_committed_vidmem", "mem", "MiB"), ("tight_committed_create", "cpu", "ms")] {
            skipped(SUITE, name, kind, unit, "no tight alignment tier 1 (Agility SDK 1.618+ and driver)");
        }
        return;
    }
    let (mut plain_sizes, mut tight_sizes) = (Vec::new(), Vec::new());
    let mut passes = [Vec::new(), Vec::new()];
    let (base_ms, cand_ms) = alternate(WARM, RUNS, |tight| {
        let p = pass(&gpu, tight, if tight { &mut tight_sizes } else { &mut plain_sizes });
        let ms = p.ms;
        passes[usize::from(tight)].push(p);
        ms
    });
    let each_smaller = plain_sizes.iter().zip(&tight_sizes).all(|(p, t)| t <= p);
    let allocated = |side: usize| passes[side].last().map_or(0, |p| p.allocated) as f64 / MIB;
    let (plain_mib, tight_mib) = (allocated(0), allocated(1));
    let gained = |side: usize| {
        let mut g: Vec<f64> = passes[side][WARM..].iter().map(|p| p.gained as f64 / MIB).collect();
        g.sort_by(f64::total_cmp);
        (g[g.len() / 2], stats(&g).spread_pct)
    };
    let ((plain_vid, s0), (tight_vid, s1)) = (gained(0), gained(1));
    println!(
        "  per buffer: {:.1} KiB plain, {:.1} KiB tight; every tight size <= plain {each_smaller}",
        plain_mib * 1024.0 / BUFFERS as f64,
        tight_mib * 1024.0 / BUFFERS as f64
    );
    let clean = assert_clean(&gpu);
    let ok = clean && each_smaller && tight_mib < plain_mib;
    let a = report_value(SUITE, "tight_committed_alloc", "mem", "MiB", plain_mib, tight_mib, 0.0, ok, "GetResourceAllocationInfo_sum");
    let b = report_value(SUITE, "tight_committed_vidmem", "mem", "MiB", plain_vid, tight_vid, s0.max(s1), ok, "QueryVideoMemoryInfo_local_plus_nonlocal_delta");
    let c = report(SUITE, "tight_committed_create", "cpu", "ms", &base_ms, &cand_ms, ok, "create_2000_committed");
    assert!(a && b && c, "tight alignment benchmark failed its checks");
}

/// A pool of blocks as `pool::Pool` keeps them: a piece goes into the first
/// block with room, a new block when none has.
struct Blocks {
    blocks: Vec<Ranges>,
    size: u64,
    best: bool,
}

impl Blocks {
    fn take(&mut self, len: u64, align: u64) -> (usize, u64) {
        for (b, r) in self.blocks.iter_mut().enumerate() {
            let at = if self.best { r.take_best_fit(len, align) } else { r.take(len, align) };
            if let Some(at) = at {
                return (b, at);
            }
        }
        let mut r = Ranges::new(self.size);
        let at = if self.best { r.take_best_fit(len, align) } else { r.take(len, align) }.expect("a piece fits an empty block");
        self.blocks.push(r);
        (self.blocks.len() - 1, at)
    }
}

/// Churn: pieces of 4 KiB to 256 KiB taken and given back in a random order;
/// returns milliseconds, blocks made, and blocks empty at the end of the
/// churn (those the pool would give back), with every live piece checked
/// against every other.
fn churn(best: bool) -> (f64, usize, usize) {
    const BLOCK: u64 = 16 << 20;
    let mut pool = Blocks { blocks: Vec::new(), size: BLOCK, best };
    let mut live: Vec<BTreeMap<u64, u64>> = Vec::new();
    let mut held: Vec<(usize, u64, u64)> = Vec::new();
    let mut seed = 0x1234_5678_9abc_def1u64;
    let mut next = || {
        seed ^= seed << 13;
        seed ^= seed >> 7;
        seed ^= seed << 17;
        seed
    };
    let start = std::time::Instant::now();
    for step in 0..60_000u32 {
        // Grow to about 2,000 pieces, churn around that, then shrink to a
        // tenth: what is left decides which blocks drain empty.
        let target = if step < 50_000 { 2000 } else { 200 };
        let grow = if held.len() < target { next() % 4 != 0 } else { next() % 4 == 0 && step < 50_000 };
        if grow || held.is_empty() {
            let len = 4096 * (1 + next() % 64);
            let align = if next() % 4 == 0 { 64 << 10 } else { 4 << 10 };
            let (b, at) = pool.take(len, align);
            assert_eq!(at % align, 0);
            if live.len() <= b {
                live.resize_with(b + 1, BTreeMap::new);
            }
            // No overlap with a live piece of the same block.
            let m = &mut live[b];
            if let Some((&s, &l)) = m.range(..at + len).next_back() {
                assert!(s + l <= at || s >= at + len, "overlap at {at:#x}+{len:#x} with {s:#x}+{l:#x}");
            }
            m.insert(at, len);
            held.push((b, at, len));
        } else {
            let i = (next() % held.len() as u64) as usize;
            let (b, at, len) = held.swap_remove(i);
            live[b].remove(&at);
            pool.blocks[b].give(at, len);
        }
    }
    let ms = start.elapsed().as_secs_f64() * 1e3;
    let empty = pool.blocks.iter().filter(|r| r.whole(BLOCK)).count();
    let made = pool.blocks.len();
    // Everything back: every block whole again.
    for (b, at, len) in held.drain(..) {
        pool.blocks[b].give(at, len);
    }
    assert!(pool.blocks.iter().all(|r| r.whole(BLOCK)), "a block was not whole after every piece came back");
    (ms, made, empty)
}

#[test]
#[ignore = "benchmark; see synth_bench"]
fn bench_pool_ranges_best_fit() {
    header("pool block placement under churn, first-fit vs best-fit", None);
    let mut empties = [Vec::new(), Vec::new()];
    let mut made = [0, 0];
    let (base, cand) = alternate(WARM, RUNS, |best| {
        let (ms, m, empty) = churn(best);
        made[usize::from(best)] = m;
        empties[usize::from(best)].push(empty as f64);
        ms
    });
    let (e0, e1) = (stats(&empties[0]).median, stats(&empties[1]).median);
    println!("  blocks made: first-fit {}, best-fit {}; empty after the churn: {e0} and {e1}", made[0], made[1]);
    let a = report(SUITE, "pool_ranges_best_fit_time", "cpu", "ms", &base, &cand, true, "60000_take_give_ops");
    let b = report_value(SUITE, "pool_ranges_best_fit_blocks", "mem", "MiB", made[0] as f64 * 16.0, made[1] as f64 * 16.0, 0.0, true, &format!("empty_blocks_{e0}_vs_{e1}"));
    assert!(a && b);
}
