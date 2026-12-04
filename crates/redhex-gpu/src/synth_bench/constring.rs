//! The constant ring of `REDHEX_CONST_RING_UPLOAD=1` (`crate::constring`,
//! d6c23ae5): its bookkeeping on the CPU against a plain per-list bump
//! allocator, and a frame of small constant reads from upload memory
//! (baseline) against the same ring in `D3D12_HEAP_TYPE_GPU_UPLOAD`
//! (candidate).

use std::collections::VecDeque;

use windows::Win32::Graphics::Direct3D12::*;

use super::*;
use crate::constring::{ALIGN, BLOCK, RING, Ring, Taken};

const SUITE: &str = "rdna4-core";
/// Constant buffers a frame of the city names (`HostList::scratch_cbv`).
const CBVS: usize = 23_000;
/// Lists a frame.
const LISTS: usize = 30;

/// A small xorshift, for sizes and lifetimes.
fn xorshift(seed: &mut u64) -> u64 {
    *seed ^= *seed << 13;
    *seed ^= *seed >> 7;
    *seed ^= *seed << 17;
    *seed
}

/// One constant's bytes: 16 to 256 (a 256-byte slot each, about 6 MiB of
/// the ring a frame with the blocks' tails).
fn cbv_len(seed: &mut u64) -> u64 {
    16 + (xorshift(seed) % 241)
}

/// What a list holds of the ring: its blocks and how much of the newest is
/// cut.
struct ListBlocks {
    blocks: Vec<Taken>,
    used: u64,
}

/// What the ring simulation saw: laps around the ring, and constants that
/// went to list scratch because the ring was full (as `take_block` does).
#[derive(Default)]
struct Seen {
    laps: u64,
    to_scratch: u64,
}

/// Frames of [`CBVS`] constants over [`LISTS`] lists, cut from ring blocks;
/// a frame's blocks come back before the next frame is recorded (the fence
/// of its lists), lists in a shuffled order. Returns microseconds a frame, and checks every
/// invariant on the way.
fn ring_frames(frames: usize, seen: &mut Seen) -> f64 {
    let mut ring = Ring::new(RING);
    let mut seed = 0x9e37_79b9_7f4a_7c15u64;
    let mut pending: VecDeque<Vec<Vec<Taken>>> = VecDeque::new();
    let mut last = 0u64;
    let start = std::time::Instant::now();
    for _ in 0..frames {
        let mut lists: Vec<ListBlocks> = (0..LISTS).map(|_| ListBlocks { blocks: Vec::new(), used: BLOCK }).collect();
        for i in 0..CBVS {
            let l = &mut lists[i % LISTS];
            let len = cbv_len(&mut seed).next_multiple_of(ALIGN);
            if l.used + len > l.blocks.last().map_or(0, |b| b.len) {
                let Some(t) = ring.take(len.max(BLOCK)) else {
                    // Full: this constant goes to the list's scratch.
                    seen.to_scratch += 1;
                    continue;
                };
                assert_eq!(t.offset % ALIGN, 0);
                assert!(t.offset + t.len <= RING, "{t:?} crosses the end");
                if t.offset < last {
                    seen.laps += 1;
                }
                last = t.offset;
                l.blocks.push(t);
                l.used = 0;
            }
            let at = l.blocks.last().unwrap().offset + l.used;
            assert_eq!(at % ALIGN, 0);
            l.used += len;
        }
        // Lists come back in any order.
        let mut done: Vec<Vec<Taken>> = lists.into_iter().map(|l| l.blocks).collect();
        for i in (1..done.len()).rev() {
            let j = (xorshift(&mut seed) % (i as u64 + 1)) as usize;
            done.swap(i, j);
        }
        pending.push_back(done);
        // The frame has run by the time the next one is recorded (the host
        // waits for its fence before resetting the lists).
        if !pending.is_empty() {
            for list in pending.pop_front().unwrap() {
                for b in list {
                    ring.give(b.ticket);
                }
            }
        }
    }
    for frame in pending.drain(..) {
        for list in frame {
            for b in list {
                ring.give(b.ticket);
            }
        }
    }
    let us = start.elapsed().as_secs_f64() * 1e6 / frames as f64;
    assert_eq!(ring.held(), 0, "every block came back");
    us
}

/// The same constants cut from each list's own growing scratch (what the
/// lists do without the switch): blocks allocated and freed by the list.
fn scratch_frames(frames: usize) -> f64 {
    let mut seed = 0x9e37_79b9_7f4a_7c15u64;
    let start = std::time::Instant::now();
    let mut sum = 0u64;
    for _ in 0..frames {
        let mut lists: Vec<(Vec<Vec<u8>>, u64)> = (0..LISTS).map(|_| (Vec::new(), BLOCK)).collect();
        for i in 0..CBVS {
            let (blocks, used) = &mut lists[i % LISTS];
            let len = cbv_len(&mut seed).next_multiple_of(ALIGN);
            if *used + len > BLOCK {
                blocks.push(Vec::with_capacity(BLOCK as usize));
                *used = 0;
            }
            sum = sum.wrapping_add(*used);
            *used += len;
        }
        std::hint::black_box(&lists);
    }
    std::hint::black_box(sum);
    start.elapsed().as_secs_f64() * 1e6 / frames as f64
}

#[test]
#[ignore = "benchmark; see synth_bench"]
fn bench_constring_ring_cpu() {
    header("constant ring bookkeeping, 23,000 constants over 30 lists a frame", None);
    const FRAMES: usize = 40;
    let mut seen = Seen::default();
    let (base, cand) = alternate(WARM, RUNS, |ring| if ring { ring_frames(FRAMES, &mut seen) } else { scratch_frames(FRAMES) });
    let passes = (WARM + RUNS) as u64;
    println!(
        "  {} laps around the 8 MiB ring a pass, {} constants a frame to scratch (ring full); every block came back",
        seen.laps / passes,
        seen.to_scratch / passes / FRAMES as u64
    );
    // The ring wrapped, and every constant found room in it.
    let ok = seen.laps > 0 && seen.to_scratch == 0;
    assert!(report(SUITE, "constring_ring_cpu", "cpu", "us", &base, &cand, ok, "scratch_bump_vs_ring_per_frame"));
}

const CS: &str = r#"
#define RS "RootConstants(num32BitConstants=2, b0), CBV(b1), UAV(u0)"
cbuffer Index : register(b0) { uint slot; uint words; };
cbuffer Data : register(b1) { uint4 data[32]; };
RWByteAddressBuffer sums : register(u0);
[RootSignature(RS)]
[numthreads(1, 1, 1)]
void main() {
    uint h = 0x811c9dc5u;
    for (uint i = 0; i < words; i++) {
        uint4 d = data[i];
        h = (h ^ d.x) * 16777619u;
        h = (h ^ d.y) * 16777619u;
        h = (h ^ d.z) * 16777619u;
        h = (h ^ d.w) * 16777619u;
    }
    sums.Store(slot * 4, h);
}
"#;

/// The words of constant `i` of a frame.
fn word(i: usize, k: usize) -> u32 {
    ((i as u32).wrapping_mul(0x9e37_79b9) ^ (k as u32).wrapping_mul(0x85eb_ca6b)).rotate_left(k as u32 % 31)
}

fn cpu_sum(i: usize, words: usize) -> u32 {
    let mut h = 0x811c_9dc5u32;
    for k in 0..words * 4 {
        h = (h ^ word(i, k)).wrapping_mul(16_777_619);
    }
    h
}

#[test]
#[ignore = "benchmark; see synth_bench"]
fn bench_constring_gpu_upload() {
    let mut gpu = match Gpu::new() {
        Ok(g) => g,
        Err(e) => return skipped(SUITE, "constring_gpu_upload_gpu", "gpu", "ms", &e),
    };
    header("constants read by 20,000 dispatches (256-512 B each, about 7.3 MiB a frame), UPLOAD vs GPU_UPLOAD ring", Some(&gpu));
    let mut options = D3D12_FEATURE_DATA_D3D12_OPTIONS16::default();
    // SAFETY: a feature structure of its size.
    let there = unsafe {
        gpu.device.CheckFeatureSupport(D3D12_FEATURE_D3D12_OPTIONS16, (&raw mut options).cast(), size_of_val(&options) as u32)
    }
    .is_ok()
        && options.GPUUploadHeapSupported.as_bool();
    if !there {
        skipped(SUITE, "constring_gpu_upload_gpu", "gpu", "ms", "no GPU_UPLOAD heap (resizable BAR off?)");
        skipped(SUITE, "constring_gpu_upload_cpu", "cpu", "ms", "no GPU_UPLOAD heap");
        return;
    }
    const DISPATCHES: usize = 20_000;
    // Room for a whole frame (slots round up to 256 bytes: about 9.5 MiB).
    const RING_BYTES: u64 = 16 << 20;
    let device = gpu.device.clone();
    let code = fxc(CS, "main", "cs_5_1");
    // SAFETY: plain creation; the objects outlive the lists below.
    let (root, pso) = unsafe {
        let root: ID3D12RootSignature = device.CreateRootSignature(0, &code).unwrap();
        let pso: ID3D12PipelineState = device
            .CreateComputePipelineState(&D3D12_COMPUTE_PIPELINE_STATE_DESC {
                pRootSignature: std::mem::transmute_copy(&root),
                CS: D3D12_SHADER_BYTECODE { pShaderBytecode: code.as_ptr().cast(), BytecodeLength: code.len() },
                ..Default::default()
            })
            .unwrap();
        (root, pso)
    };
    let rings = [
        committed(&device, D3D12_HEAP_TYPE_UPLOAD, &buffer_desc(RING_BYTES, D3D12_RESOURCE_FLAG_NONE), D3D12_RESOURCE_STATE_GENERIC_READ).unwrap(),
        committed(&device, D3D12_HEAP_TYPE_GPU_UPLOAD, &buffer_desc(RING_BYTES, D3D12_RESOURCE_FLAG_NONE), D3D12_RESOURCE_STATE_COMMON).unwrap(),
    ];
    let ring_cpu = [mapped(&rings[0]), mapped(&rings[1])];
    let sums_bytes = (DISPATCHES * 4) as u64;
    let sums = committed(&device, D3D12_HEAP_TYPE_DEFAULT, &buffer_desc(sums_bytes, D3D12_RESOURCE_FLAG_ALLOW_UNORDERED_ACCESS), D3D12_RESOURCE_STATE_COMMON).unwrap();
    let back = committed(&device, D3D12_HEAP_TYPE_READBACK, &buffer_desc(sums_bytes, D3D12_RESOURCE_FLAG_NONE), D3D12_RESOURCE_STATE_COPY_DEST).unwrap();
    let back_cpu = mapped(&back);
    // The expected sums, the same every frame.
    // 16..32 uint4: 256..512 B each, every one distinct, about 7.3 MiB a frame.
    let lens: Vec<usize> = (0..DISPATCHES).map(|i| 16 + (i * 7) % 17).collect();
    let expected: Vec<u32> = (0..DISPATCHES).map(|i| cpu_sum(i, lens[i])).collect();
    let mut hashes = [Vec::new(), Vec::new()];
    let mut cpu_ms = [Vec::new(), Vec::new()];
    let mut ring = Ring::new(RING_BYTES);
    let mut frame = |gpu: &mut Gpu, card: bool| -> f64 {
        let side = usize::from(card);
        let (buffer, cpu) = (&rings[side], ring_cpu[side]);
        // SAFETY: a live buffer.
        let base = unsafe { buffer.GetGPUVirtualAddress() };
        let recording = std::time::Instant::now();
        let list = gpu.begin().clone();
        gpu.stamp(0);
        let mut tickets = Vec::with_capacity(DISPATCHES);
        // SAFETY: an open list; our root signature and pipeline; live
        // buffers; the writes stay inside the mapping (the ring's offsets).
        unsafe {
            list.SetComputeRootSignature(&root);
            list.SetPipelineState(&pso);
            list.SetComputeRootUnorderedAccessView(2, sums.GetGPUVirtualAddress());
            for i in 0..DISPATCHES {
                let bytes = lens[i] as u64 * 16;
                let t = ring.take(bytes).expect("a frame fits the ring");
                // Write-combined memory: written in order, never read back.
                let to = cpu.add(t.offset as usize).cast::<u32>();
                for k in 0..lens[i] * 4 {
                    to.add(k).write(word(i, k));
                }
                tickets.push(t.ticket);
                list.SetComputeRoot32BitConstants(0, 2, [i as u32, lens[i] as u32].as_ptr().cast(), 0);
                list.SetComputeRootConstantBufferView(1, base + t.offset);
                list.Dispatch(1, 1, 1);
            }
            gpu.stamp(1);
            list.ResourceBarrier(&[crate::host::transition(&sums, D3D12_RESOURCE_STATE_UNORDERED_ACCESS, D3D12_RESOURCE_STATE_COPY_SOURCE)]);
            list.CopyBufferRegion(&back, 0, &sums, 0, sums_bytes);
        }
        cpu_ms[side].push(recording.elapsed().as_secs_f64() * 1e3);
        let ms = gpu.run();
        for t in tickets {
            ring.give(t);
        }
        // SAFETY: the list ran; the mapping holds the sums.
        let got = unsafe { std::slice::from_raw_parts(back_cpu.cast::<u32>(), DISPATCHES) };
        let bytes: Vec<u8> = got.iter().flat_map(|w| w.to_le_bytes()).collect();
        hashes[side].push((fnv(&bytes), got == expected.as_slice()));
        ms
    };
    let (base_ms, cand_ms) = alternate(WARM, RUNS, |card| frame(&mut gpu, card));
    let clean = assert_clean(&gpu);
    let all_right = hashes.iter().flatten().all(|&(_, right)| right);
    let first = hashes[0][0].0;
    let same = hashes.iter().flatten().all(|&(h, _)| h == first);
    println!("  output hash {first:016x}: matches the CPU {all_right}, same on both heaps {same}");
    let ok = clean && all_right && same;
    let cpu_ok = report(SUITE, "constring_gpu_upload_cpu", "cpu", "ms", &cpu_ms[0][WARM..], &cpu_ms[1][WARM..], ok, "cpu_write_and_record");
    let gpu_ok = report(SUITE, "constring_gpu_upload_gpu", "gpu", "ms", &base_ms, &cand_ms, ok, "upload_vs_gpu_upload_20000_dispatches_7MiB");
    assert!(cpu_ok && gpu_ok, "constant ring benchmark failed its checks");
}
