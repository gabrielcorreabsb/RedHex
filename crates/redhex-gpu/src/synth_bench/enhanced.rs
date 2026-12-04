//! Enhanced barriers phase 2 (`REDHEX_ENHANCED_BARRIERS=1`, f9e9dc87) on a
//! list shaped like the card copies' (`Host::card_record`, `host/upcheck.rs`,
//! `host/send.rs`): 256 buffers each get a copy, a compute pass that rewrites
//! them in place, and a hash pass that reads them; grouped legacy state
//! transitions (baseline) against the same groups as `crate::enhanced`
//! buffer barriers (candidate). The hashes read back must match the CPU's.

use windows::Win32::Graphics::Direct3D12::*;
use windows::core::Interface;

use super::*;
use crate::enhanced;
use crate::host::transition;

const SUITE: &str = "rdna4-core";
const BUFFERS: usize = 256;
/// Bytes of each buffer: 16 KiB, 4096 words.
const SIZE: u64 = 16 << 10;
const WORDS: usize = (SIZE / 4) as usize;

const CS: &str = r#"
#define RS "RootConstants(num32BitConstants=2, b0), UAV(u0), SRV(t0), UAV(u1)"
cbuffer Key : register(b0) { uint key; uint slot; };
RWByteAddressBuffer buf : register(u0);
ByteAddressBuffer src : register(t0);
RWByteAddressBuffer hashes : register(u1);
[RootSignature(RS)]
[numthreads(256, 1, 1)]
void rewrite(uint3 id : SV_DispatchThreadID) {
    uint v = buf.Load(id.x * 4);
    buf.Store(id.x * 4, (v * 2654435761u) ^ key);
}
[RootSignature(RS)]
[numthreads(256, 1, 1)]
void hash(uint3 id : SV_DispatchThreadID) {
    uint v = src.Load(id.x * 4);
    uint was;
    hashes.InterlockedAdd(slot * 8, v, was);
    hashes.InterlockedXor(slot * 8 + 4, v * (id.x | 1u), was);
}
"#;

fn source_word(buffer: usize, k: usize) -> u32 {
    ((buffer as u32) << 16 ^ k as u32).wrapping_mul(0x2545_f491).rotate_left(7)
}

fn key(buffer: usize) -> u32 {
    0xa5a5_0000 | buffer as u32
}

/// The hashes the card must leave: per buffer, the sum and the xor-weighted
/// sum of the rewritten words.
fn expected() -> Vec<u32> {
    let mut out = Vec::with_capacity(BUFFERS * 2);
    for b in 0..BUFFERS {
        let (mut sum, mut xor) = (0u32, 0u32);
        for k in 0..WORDS {
            let v = source_word(b, k).wrapping_mul(2_654_435_761) ^ key(b);
            sum = sum.wrapping_add(v);
            xor ^= v.wrapping_mul(k as u32 | 1);
        }
        out.extend([sum, xor]);
    }
    out
}

fn pipeline(device: &ID3D12Device, code: &[u8], root: &ID3D12RootSignature) -> ID3D12PipelineState {
    // SAFETY: a borrowed root signature and our own bytecode.
    unsafe {
        device
            .CreateComputePipelineState(&D3D12_COMPUTE_PIPELINE_STATE_DESC {
                pRootSignature: std::mem::transmute_copy(root),
                CS: D3D12_SHADER_BYTECODE { pShaderBytecode: code.as_ptr().cast(), BytecodeLength: code.len() },
                ..Default::default()
            })
            .unwrap()
    }
}

#[test]
#[ignore = "benchmark; see synth_bench"]
fn bench_enhanced_card_list() {
    let mut gpu = match Gpu::new() {
        Ok(g) => g,
        Err(e) => {
            skipped(SUITE, "enhanced_card_list_gpu", "gpu", "ms", &e);
            return;
        }
    };
    header("card copies' list, 256 buffers: legacy transitions vs enhanced barriers", Some(&gpu));
    let device = gpu.device.clone();
    let l7 = gpu.list.cast::<ID3D12GraphicsCommandList7>().ok();
    if !enhanced::supported(&device) || l7.is_none() {
        skipped(SUITE, "enhanced_card_list_gpu", "gpu", "ms", "no enhanced barriers (D3D12_OPTIONS12)");
        skipped(SUITE, "enhanced_card_list_cpu", "cpu", "us", "no enhanced barriers");
        return;
    }
    let l7 = l7.unwrap();
    let rewrite = fxc(CS, "rewrite", "cs_5_1");
    let hash = fxc(CS, "hash", "cs_5_1");
    // SAFETY: the root signature is inside the shader.
    let root: ID3D12RootSignature = unsafe { device.CreateRootSignature(0, &rewrite).unwrap() };
    let (rewrite, hash) = (pipeline(&device, &rewrite, &root), pipeline(&device, &hash, &root));
    let upload = committed(&device, D3D12_HEAP_TYPE_UPLOAD, &buffer_desc(SIZE * BUFFERS as u64, D3D12_RESOURCE_FLAG_NONE), D3D12_RESOURCE_STATE_GENERIC_READ).unwrap();
    let up = mapped(&upload).cast::<u32>();
    for b in 0..BUFFERS {
        for k in 0..WORDS {
            // SAFETY: inside the mapping.
            unsafe { up.add(b * WORDS + k).write(source_word(b, k)) };
        }
    }
    let buffers: Vec<ID3D12Resource> = (0..BUFFERS)
        .map(|_| committed(&device, D3D12_HEAP_TYPE_DEFAULT, &buffer_desc(SIZE, D3D12_RESOURCE_FLAG_ALLOW_UNORDERED_ACCESS), D3D12_RESOURCE_STATE_COMMON).unwrap())
        .collect();
    let hash_bytes = (BUFFERS * 8) as u64;
    let hashes = committed(&device, D3D12_HEAP_TYPE_DEFAULT, &buffer_desc(hash_bytes, D3D12_RESOURCE_FLAG_ALLOW_UNORDERED_ACCESS), D3D12_RESOURCE_STATE_COMMON).unwrap();
    let zeros = committed(&device, D3D12_HEAP_TYPE_UPLOAD, &buffer_desc(hash_bytes, D3D12_RESOURCE_FLAG_NONE), D3D12_RESOURCE_STATE_GENERIC_READ).unwrap();
    // SAFETY: inside the mapping.
    unsafe { std::ptr::write_bytes(mapped(&zeros), 0, hash_bytes as usize) };
    let back = committed(&device, D3D12_HEAP_TYPE_READBACK, &buffer_desc(hash_bytes, D3D12_RESOURCE_FLAG_NONE), D3D12_RESOURCE_STATE_COPY_DEST).unwrap();
    let back_cpu = mapped(&back).cast::<u32>();
    let want = expected();
    let mut cpu_us = [Vec::new(), Vec::new()];
    let mut right = [true, true];
    let mut hashes_seen = Vec::new();
    let mut frame = |gpu: &mut Gpu, new: bool| -> f64 {
        let list = gpu.begin().clone();
        let side = usize::from(new);
        let recording = std::time::Instant::now();
        gpu.stamp(0);
        // SAFETY: an open list; our root signature and pipelines; live
        // buffers until the list ran. Buffers start each list in the common
        // state (they decay to it at the end of every submission).
        unsafe {
            // The hash words start at zero (a copy, as the sends' copies).
            list.CopyBufferRegion(&hashes, 0, &zeros, 0, hash_bytes);
            for (b, buffer) in buffers.iter().enumerate() {
                list.CopyBufferRegion(buffer, 0, &upload, b as u64 * SIZE, SIZE);
            }
            // The copies are visible to the word pass that rewrites them.
            if new {
                let mut group: Vec<D3D12_BUFFER_BARRIER> = buffers.iter().map(enhanced::copy_dst_to_compute_uav).collect();
                group.push(enhanced::copy_dst_to_compute_uav(&hashes));
                enhanced::emit_buffers(&l7, &group);
            } else {
                let mut group: Vec<D3D12_RESOURCE_BARRIER> = buffers
                    .iter()
                    .map(|b| transition(b, D3D12_RESOURCE_STATE_COPY_DEST, D3D12_RESOURCE_STATE_UNORDERED_ACCESS))
                    .collect();
                group.push(transition(&hashes, D3D12_RESOURCE_STATE_COPY_DEST, D3D12_RESOURCE_STATE_UNORDERED_ACCESS));
                list.ResourceBarrier(&group);
            }
            list.SetComputeRootSignature(&root);
            list.SetPipelineState(&rewrite);
            // (Every root parameter set: the pass reads only the first two.)
            list.SetComputeRootShaderResourceView(2, upload.GetGPUVirtualAddress());
            list.SetComputeRootUnorderedAccessView(3, hashes.GetGPUVirtualAddress());
            for (b, buffer) in buffers.iter().enumerate() {
                list.SetComputeRoot32BitConstants(0, 2, [key(b), b as u32].as_ptr().cast(), 0);
                list.SetComputeRootUnorderedAccessView(1, buffer.GetGPUVirtualAddress());
                list.Dispatch(WORDS as u32 / 256, 1, 1);
            }
            // The word pass's writes are visible to the hash pass's reads.
            if new {
                // Compute to compute only: the hash pass is the next reader.
                let group: Vec<D3D12_BUFFER_BARRIER> = buffers
                    .iter()
                    .map(|b| {
                        enhanced::buffer(
                            b,
                            D3D12_BARRIER_SYNC_COMPUTE_SHADING,
                            D3D12_BARRIER_ACCESS_UNORDERED_ACCESS,
                            D3D12_BARRIER_SYNC_COMPUTE_SHADING,
                            D3D12_BARRIER_ACCESS_SHADER_RESOURCE,
                        )
                    })
                    .collect();
                enhanced::emit_buffers(&l7, &group);
            } else {
                let group: Vec<D3D12_RESOURCE_BARRIER> = buffers
                    .iter()
                    .map(|b| transition(b, D3D12_RESOURCE_STATE_UNORDERED_ACCESS, D3D12_RESOURCE_STATE_NON_PIXEL_SHADER_RESOURCE))
                    .collect();
                list.ResourceBarrier(&group);
            }
            list.SetPipelineState(&hash);
            list.SetComputeRootUnorderedAccessView(3, hashes.GetGPUVirtualAddress());
            for (b, buffer) in buffers.iter().enumerate() {
                list.SetComputeRoot32BitConstants(0, 2, [key(b), b as u32].as_ptr().cast(), 0);
                list.SetComputeRootShaderResourceView(2, buffer.GetGPUVirtualAddress());
                list.Dispatch(WORDS as u32 / 256, 1, 1);
            }
            gpu.stamp(1);
            // The hashes go to the CPU.
            if new {
                enhanced::emit_buffers(
                    &l7,
                    &[enhanced::buffer(
                        &hashes,
                        D3D12_BARRIER_SYNC_COMPUTE_SHADING,
                        D3D12_BARRIER_ACCESS_UNORDERED_ACCESS,
                        D3D12_BARRIER_SYNC_COPY,
                        D3D12_BARRIER_ACCESS_COPY_SOURCE,
                    )],
                );
            } else {
                list.ResourceBarrier(&[transition(&hashes, D3D12_RESOURCE_STATE_UNORDERED_ACCESS, D3D12_RESOURCE_STATE_COPY_SOURCE)]);
            }
            list.CopyBufferRegion(&back, 0, &hashes, 0, hash_bytes);
        }
        cpu_us[side].push(recording.elapsed().as_secs_f64() * 1e6);
        let ms = gpu.run();
        // SAFETY: the list ran; the mapping holds the hashes.
        let got = unsafe { std::slice::from_raw_parts(back_cpu, BUFFERS * 2) };
        right[side] &= got == want.as_slice();
        let bytes: Vec<u8> = got.iter().flat_map(|w| w.to_le_bytes()).collect();
        hashes_seen.push(fnv(&bytes));
        ms
    };
    let (base, cand) = alternate(WARM, RUNS, |new| frame(&mut gpu, new));
    let clean = assert_clean(&gpu);
    let same = hashes_seen.windows(2).all(|w| w[0] == w[1]);
    println!(
        "  readback hash {:016x}: legacy matches the CPU {}, enhanced {}, identical {same}",
        hashes_seen[0], right[0], right[1]
    );
    let ok = clean && right[0] && right[1] && same;
    let cpu = report(SUITE, "enhanced_card_list_cpu", "cpu", "us", &cpu_us[0][WARM..], &cpu_us[1][WARM..], ok, "record_256_buffers");
    let gpu_ok = report(SUITE, "enhanced_card_list_gpu", "gpu", "ms", &base, &cand, ok, "legacy_transitions_vs_enhanced_barriers");
    assert!(cpu && gpu_ok, "enhanced barrier benchmark failed its checks");
}
