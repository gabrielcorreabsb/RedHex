//! A frame's worth of one-record indirect draws on the host GPU, clamped one
//! at a time and in windows, recorded as `main` does (the scratch buffer
//! back to the common state after every execution, the clamp charging the
//! budget record by record) and as this tree does (readable until the next
//! clamp, one charge per group); the windows with legacy state transitions
//! and with enhanced barriers (`REDHEX_ENHANCED_BARRIERS=1`); and the batched
//! clamp with its retry loop and with the prefix sum (`REDHEX_CLAMP_PREFIX=1`).
//! Every frame's budget word and clamped records are read back: all paths
//! must clamp alike. Ignored by default; run it with
//! `cargo test -p redhex-gpu --release --lib indirect::bench -- --ignored --nocapture --test-threads=1`
//! (`REDHEX_TEST_D3D_DEBUG=1`: under the debug layer, which must say nothing).
//! It needs no title files: the draws are tiny triangles of ours, on a
//! device of its own (`crate::synth_bench::Gpu`), never the host's.

use super::*;
use crate::synth_bench::{self as harness, Gpu};
use windows::Win32::Foundation::RECT;
use windows::Win32::Graphics::Dxgi::Common::{DXGI_FORMAT_R8G8B8A8_UNORM, DXGI_SAMPLE_DESC};
use windows::core::{Interface, PCSTR};

/// Draws a frame (the title's gameplay frames hold about 3,200 indirect
/// executions, #107), records a window holds, and how far apart the
/// records are (the title keeps them 32 bytes apart).
const DRAWS: u32 = 3200;
const WINDOW: u32 = 32;
const STEP: u32 = 32;
const RUNS: usize = harness::RUNS;
/// Records a batch of the batched clamp takes here.
const BATCH: u32 = 64;
/// What each draw charges the budget: three vertices, one instance.
const COST: u32 = 3;

const SHADERS: &str = r#"
#define RS "RootFlags(0)"
[RootSignature(RS)]
float4 vs(uint v : SV_VertexID, uint i : SV_InstanceID) : SV_Position {
float2 p = float2((v & 1) ? 0.05 : 0.0, (v & 2) ? 0.05 : 0.0) - 0.5;
return float4(p, 0.5, 1);
}
float4 ps() : SV_Target { return float4(1, 0.5, 0.25, 1); }
"#;

fn compile(entry: &str, target: &str) -> Vec<u8> {
    let entry = std::ffi::CString::new(entry).unwrap();
    let target = std::ffi::CString::new(target).unwrap();
    let mut code: Option<ID3DBlob> = None;
    // SAFETY: the source and names outlive the call.
    unsafe {
        D3DCompile(
            SHADERS.as_ptr().cast(),
            SHADERS.len(),
            s!("bench"),
            None,
            None,
            PCSTR(entry.as_ptr().cast()),
            PCSTR(target.as_ptr().cast()),
            0,
            0,
            &mut code,
            None,
        )
        .unwrap();
        let code = code.unwrap();
        std::slice::from_raw_parts(code.GetBufferPointer().cast::<u8>(), code.GetBufferSize())
            .to_vec()
    }
}

/// The clamp as it was before it charged the budget once per group
/// (record by record, every thread racing for the budget word), kept
/// here to measure against.
const OLD_SOURCE: &str = r#"
#define RS "RootConstants(num32BitConstants=6, b0), SRV(t0), SRV(t1), UAV(u0), UAV(u1)"
cbuffer Record : register(b0) {
uint kind;
uint stride;
uint records;
uint args_offset;
// Bit 0: a count buffer bounds the records. Bit 1: the records are a
// window clamped ahead of their draws: one that asks for more than can
// run is left empty and costs nothing.
uint has_count;
uint count_offset;
};
ByteAddressBuffer src_args : register(t0);
ByteAddressBuffer count_buf : register(t1);
RWByteAddressBuffer dst_args : register(u0);
// The list's work so far (vertex instances, threads): past the budget,
// records run empty.
RWByteAddressBuffer budget : register(u1);
static const uint BUDGET = 1u << 27;
// Groups of one dispatch; more run empty.
static const uint GROUPS = 1u << 20;
[RootSignature(RS)]
[numthreads(64, 1, 1)]
void main(uint3 id : SV_DispatchThreadID) {
uint eff_count = records;
bool ahead = (has_count & 2u) != 0;
if ((has_count & 1u) != 0) {
    eff_count = min(eff_count, count_buf.Load(count_offset));
}
if (id.x >= eff_count) return;
uint src_at = args_offset + id.x * stride;
uint dst_at = id.x * stride;
uint cost;
uint2 draw_counts = uint2(0, 0);
uint3 groups = uint3(0, 0, 0);
if (kind <= 1) {
    // Draws: vertex or index count, then instances.
    uint2 asked = src_args.Load2(src_at);
    if (ahead && (asked.x > (1u << 24) || asked.y > (1u << 24))) {
        asked = uint2(0, 0);
    }
    uint count = min(asked.x, 1u << 24);
    uint instances = min(asked.y, (1u << 26) / max(count, 1u));
    cost = count * instances;
    draw_counts = uint2(count, instances);
} else if (kind == 2) {
    uint3 g = min(src_args.Load3(src_at), uint3(65535u, 65535u, 65535u));
    // x * y fits 32 bits; the whole count may not.
    if (g.z != 0 && g.x * g.y > GROUPS / g.z) {
        g = uint3(0, 0, 0);
    }
    cost = g.x * g.y * g.z * 64u;
    groups = g;
} else {
    // Mesh dispatches: the console's are one-dimensional.
    uint3 g = src_args.Load3(src_at);
    // Ahead of its draw, a record over the most a dispatch runs is a
    // slot the title has not filled (the title leaves all
    // ones there): empty, and not counted below either.
    if (ahead && g.x > 65535u) {
        g = uint3(0, 0, 0);
    }
    // Diagnostics, in the budget buffer's next words: the largest
    // group count a mesh record asked for, and the groups asked in all.
    uint was;
    budget.InterlockedMax(4, g.x, was);
    budget.InterlockedAdd(8, min(g.x, 1u << 24), was);
    g = uint3(min(g.x, 65535u), min(g.y, 1u), min(g.z, 1u));
    cost = g.x * g.y * g.z * 128u;
    groups = g;
}
bool over = false;
if (cost > 0) {
    uint before;
    budget.InterlockedOr(0, 0, before);
    [allow_uav_condition]
    while (before < BUDGET) {
        uint next = (BUDGET - before <= cost) ? BUDGET : (before + cost);
        uint prev;
        budget.InterlockedCompareExchange(0, before, next, prev);
        if (prev == before) break;
        before = prev;
    }
    over = before >= BUDGET || BUDGET - before < cost;
}
if (kind <= 1) {
    if (over) {
        draw_counts = uint2(0, 0);
    }
    dst_args.Store2(dst_at, draw_counts);
    for (uint off = 8; off < stride; off += 4) {
        dst_args.Store(dst_at + off, src_args.Load(src_at + off));
    }
} else {
    if (over) {
        groups = uint3(0, 0, 0);
    }
    dst_args.Store3(dst_at, groups);
    for (uint off = 12; off < stride; off += 4) {
        dst_args.Store(dst_at + off, src_args.Load(src_at + off));
    }
}
}
"#;

#[derive(Clone, Copy, PartialEq, Eq, Debug)]
enum Barriers {
    /// Back to the common state after every execution (as before).
    Old,
    /// Readable as arguments until the next clamp, common at the end.
    New,
    /// [`Barriers::New`] with enhanced barriers instead of state changes.
    Enhanced,
}

/// [`record_clamp_as`] for kind-0 records without a count buffer, with the
/// barrier kind chosen here instead of by the host's switch (both branches
/// as `record_clamp_as` records them): `l7` takes the enhanced one.
#[allow(clippy::too_many_arguments)]
fn record_one(
    c: &Clamp,
    l: &ID3D12GraphicsCommandList,
    l7: Option<&ID3D12GraphicsCommandList7>,
    (dst, before): (&ID3D12Resource, D3D12_RESOURCE_STATES),
    budget: u64,
    (src, offset): (&ID3D12Resource, u64),
    records: u32,
    ahead: bool,
) {
    let constants = [0, STEP, records, offset as u32, u32::from(ahead) << 1, 0];
    // SAFETY: an open list; our root signature and pipeline; live source,
    // scratch and budget buffers.
    unsafe {
        let src_gpu = src.GetGPUVirtualAddress();
        let dst_gpu = dst.GetGPUVirtualAddress();
        if let Some(l7) = l7 {
            crate::enhanced::emit_global(l7, &[crate::enhanced::global_uav_shading()]);
            if before == D3D12_RESOURCE_STATE_INDIRECT_ARGUMENT {
                crate::enhanced::emit_buffers(l7, &[crate::enhanced::indirect_to_compute_uav(dst)]);
            }
        } else {
            l.ResourceBarrier(&[uav_barrier(), transition(dst, before, D3D12_RESOURCE_STATE_UNORDERED_ACCESS)]);
        }
        l.SetComputeRootSignature(&c.root);
        l.SetPipelineState(&c.pso);
        l.SetComputeRoot32BitConstants(0, 6, constants.as_ptr().cast(), 0);
        l.SetComputeRootShaderResourceView(1, src_gpu);
        l.SetComputeRootShaderResourceView(2, src_gpu);
        l.SetComputeRootUnorderedAccessView(3, dst_gpu);
        l.SetComputeRootUnorderedAccessView(4, budget);
        l.Dispatch(records.div_ceil(64), 1, 1);
        if let Some(l7) = l7 {
            crate::enhanced::emit_buffers(l7, &[crate::enhanced::uav_to_indirect(dst)]);
        } else {
            l.ResourceBarrier(&[
                uav_barrier(),
                transition(dst, D3D12_RESOURCE_STATE_UNORDERED_ACCESS, D3D12_RESOURCE_STATE_INDIRECT_ARGUMENT),
            ]);
        }
    }
}

/// [`batch::record`] with the barrier kind chosen here (`l7`: enhanced, as
/// `batch::record` takes it where the card has them) instead of by the
/// host's answer, so the benchmark never makes the host's device.
#[allow(clippy::too_many_arguments)]
fn record_batch(
    c: &Clamp,
    l: &ID3D12GraphicsCommandList,
    l7: Option<&ID3D12GraphicsCommandList7>,
    (dst, before): (&ID3D12Resource, D3D12_RESOURCE_STATES),
    budget: u64,
    sources: [u64; batch::SOURCES],
    jobs: u64,
) {
    // SAFETY: as `batch::record`.
    unsafe {
        if let Some(l7) = l7 {
            // Enhanced only in this list (never mixed with state changes):
            // the budget's earlier writes, and the slots back from indirect
            // arguments to the clamp's writes.
            crate::enhanced::emit_global(l7, &[crate::enhanced::global_uav_shading()]);
            if before == D3D12_RESOURCE_STATE_INDIRECT_ARGUMENT {
                crate::enhanced::emit_buffers(l7, &[crate::enhanced::indirect_to_compute_uav(dst)]);
            }
        } else {
            l.ResourceBarrier(&[uav_barrier(), transition(dst, before, D3D12_RESOURCE_STATE_UNORDERED_ACCESS)]);
        }
        l.SetComputeRootSignature(&c.root);
        l.SetPipelineState(&c.pso);
        for (i, source) in sources.into_iter().enumerate() {
            l.SetComputeRootShaderResourceView(i as u32, source);
        }
        l.SetComputeRootShaderResourceView(batch::SOURCES as u32, jobs);
        l.SetComputeRootUnorderedAccessView(batch::SOURCES as u32 + 1, dst.GetGPUVirtualAddress());
        l.SetComputeRootUnorderedAccessView(batch::SOURCES as u32 + 2, budget);
        l.Dispatch(batch::JOBS.div_ceil(64), 1, 1);
        match l7 {
            Some(l7) => crate::enhanced::emit_buffers(l7, &[crate::enhanced::uav_to_indirect(dst)]),
            None => l.ResourceBarrier(&[transition(dst, D3D12_RESOURCE_STATE_UNORDERED_ACCESS, D3D12_RESOURCE_STATE_INDIRECT_ARGUMENT)]),
        }
    }
}

/// Moves a scratch buffer left readable as arguments to a copy's source.
fn readable_to_copy(l: &ID3D12GraphicsCommandList, l7: Option<&ID3D12GraphicsCommandList7>, dst: &ID3D12Resource) {
    // SAFETY: an open list; a live buffer.
    unsafe {
        match l7 {
            Some(l7) => crate::enhanced::emit_buffers(
                l7,
                &[crate::enhanced::buffer(
                    dst,
                    D3D12_BARRIER_SYNC_EXECUTE_INDIRECT,
                    D3D12_BARRIER_ACCESS_INDIRECT_ARGUMENT,
                    D3D12_BARRIER_SYNC_COPY,
                    D3D12_BARRIER_ACCESS_COPY_SOURCE,
                )],
            ),
            None => l.ResourceBarrier(&[transition(dst, D3D12_RESOURCE_STATE_INDIRECT_ARGUMENT, D3D12_RESOURCE_STATE_COPY_SOURCE)]),
        }
    }
}

/// What a frame left: GPU ms, CPU ms recording it, and whether its budget
/// word and clamped records are what every path must leave.
struct Frame {
    gpu: f64,
    cpu: f64,
    right: bool,
}

#[test]
#[ignore = "benchmark; see the module notes"]
fn bench_indirect_draw_barriers() {
    let mut gpu = match Gpu::new() {
        Ok(g) => g,
        Err(e) => {
            harness::skipped("indirect", "windows_32_main_vs_this", "gpu", "ms", &e);
            return;
        }
    };
    harness::header("indirect draw clamps and barriers", Some(&gpu));
    let device = gpu.device.clone();
    let clamps = [
        make_from_with(&device, OLD_SOURCE, false).expect("the old clamp"),
        make_from_with(&device, SOURCE, false).expect("the clamp"),
    ];
    let batches = [
        make_from_with(&device, batch::SOURCE, false).expect("the batched clamp, retry loop"),
        make_from_with(&device, batch::SOURCE, true).expect("the batched clamp, prefix sum"),
    ];
    let l7 = crate::enhanced::supported(&device).then(|| gpu.list.cast::<ID3D12GraphicsCommandList7>().ok()).flatten();
    // SAFETY: plain D3D12 object creation with valid descriptions; the
    // objects outlive every list recorded and run below.
    unsafe {
        // The pipeline: tiny triangles into a small target.
        let (vs, ps) = (compile("vs", "vs_5_1"), compile("ps", "ps_5_1"));
        let root: ID3D12RootSignature = device.CreateRootSignature(0, &vs).unwrap();
        let mut desc = D3D12_GRAPHICS_PIPELINE_STATE_DESC {
            pRootSignature: std::mem::transmute_copy(&root),
            VS: D3D12_SHADER_BYTECODE {
                pShaderBytecode: vs.as_ptr().cast(),
                BytecodeLength: vs.len(),
            },
            PS: D3D12_SHADER_BYTECODE {
                pShaderBytecode: ps.as_ptr().cast(),
                BytecodeLength: ps.len(),
            },
            SampleMask: u32::MAX,
            RasterizerState: D3D12_RASTERIZER_DESC {
                FillMode: D3D12_FILL_MODE_SOLID,
                CullMode: D3D12_CULL_MODE_NONE,
                DepthClipEnable: true.into(),
                ..Default::default()
            },
            PrimitiveTopologyType: D3D12_PRIMITIVE_TOPOLOGY_TYPE_TRIANGLE,
            NumRenderTargets: 1,
            SampleDesc: DXGI_SAMPLE_DESC {
                Count: 1,
                Quality: 0,
            },
            ..Default::default()
        };
        desc.BlendState.RenderTarget[0].RenderTargetWriteMask =
            D3D12_COLOR_WRITE_ENABLE_ALL.0 as u8;
        desc.RTVFormats[0] = DXGI_FORMAT_R8G8B8A8_UNORM;
        let pso: ID3D12PipelineState = device.CreateGraphicsPipelineState(&desc).unwrap();
        let target = harness::committed(
            &device,
            D3D12_HEAP_TYPE_DEFAULT,
            &D3D12_RESOURCE_DESC {
                Dimension: D3D12_RESOURCE_DIMENSION_TEXTURE2D,
                Width: 256,
                Height: 256,
                DepthOrArraySize: 1,
                MipLevels: 1,
                Format: DXGI_FORMAT_R8G8B8A8_UNORM,
                SampleDesc: DXGI_SAMPLE_DESC { Count: 1, Quality: 0 },
                Flags: D3D12_RESOURCE_FLAG_ALLOW_RENDER_TARGET,
                ..Default::default()
            },
            D3D12_RESOURCE_STATE_RENDER_TARGET,
        )
        .unwrap();
        let rtvs: ID3D12DescriptorHeap = device
            .CreateDescriptorHeap(&D3D12_DESCRIPTOR_HEAP_DESC {
                Type: D3D12_DESCRIPTOR_HEAP_TYPE_RTV,
                NumDescriptors: 1,
                ..Default::default()
            })
            .unwrap();
        let rtv = rtvs.GetCPUDescriptorHandleForHeapStart();
        device.CreateRenderTargetView(&target, None, rtv);

        // The title's records: three vertices, one instance, 32 bytes apart.
        let (src, src_ptr) = harness::shared_buffer(&device, u64::from(DRAWS * STEP));
        let src_gpu = src.GetGPUVirtualAddress();
        for i in 0..DRAWS as usize {
            let words = [COST, 1, 0, 0];
            std::ptr::copy_nonoverlapping(
                words.as_ptr().cast::<u8>(),
                src_ptr.add(i * STEP as usize),
                16,
            );
        }
        let (budget, budget_ptr) = harness::shared_buffer(&device, 256);
        let budget_gpu = budget.GetGPUVirtualAddress();
        // The same words in the card's own memory, set to zero by a copy at
        // the start of each frame and read back at its end.
        let card_budget = harness::uav_buffer(&device, 256);
        let card_budget_gpu = card_budget.GetGPUVirtualAddress();
        let zeros = harness::committed(&device, D3D12_HEAP_TYPE_UPLOAD, &harness::buffer_desc(256, D3D12_RESOURCE_FLAG_NONE), D3D12_RESOURCE_STATE_GENERIC_READ).unwrap();
        std::ptr::write_bytes(harness::mapped(&zeros), 0, 256);
        let scratch = harness::uav_buffer(&device, u64::from(WINDOW * STEP).max(64 << 10));
        // The batched clamp's slots (a batch's own) and tables.
        let batch_count = DRAWS.div_ceil(BATCH);
        let batch_scratch = harness::uav_buffer(&device, u64::from(DRAWS * batch::SLOT));
        let table_step = batch::TABLE.next_multiple_of(256);
        let (tables, tables_ptr) = harness::shared_buffer(&device, table_step * u64::from(batch_count));
        let tables_gpu = tables.GetGPUVirtualAddress();
        let back_bytes = u64::from(DRAWS * batch::SLOT);
        let back = harness::committed(&device, D3D12_HEAP_TYPE_READBACK, &harness::buffer_desc(back_bytes + 256, D3D12_RESOURCE_FLAG_NONE), D3D12_RESOURCE_STATE_COPY_DEST).unwrap();
        let back_ptr = harness::mapped(&back).cast::<u32>();
        let signature = {
            let arg = D3D12_INDIRECT_ARGUMENT_DESC {
                Type: D3D12_INDIRECT_ARGUMENT_TYPE_DRAW,
                ..Default::default()
            };
            let desc = D3D12_COMMAND_SIGNATURE_DESC {
                ByteStride: 16,
                NumArgumentDescs: 1,
                pArgumentDescs: &arg,
                NodeMask: 0,
            };
            let mut sig: Option<ID3D12CommandSignature> = None;
            device
                .CreateCommandSignature(&desc, None::<&ID3D12RootSignature>, &mut sig)
                .unwrap();
            sig.unwrap()
        };
        let begin_draws = |list: &ID3D12GraphicsCommandList| {
            list.OMSetRenderTargets(1, Some(&rtv), false, None);
            list.RSSetViewports(&[D3D12_VIEWPORT {
                Width: 256.0,
                Height: 256.0,
                MaxDepth: 1.0,
                ..Default::default()
            }]);
            list.RSSetScissorRects(&[RECT {
                left: 0,
                top: 0,
                right: 256,
                bottom: 256,
            }]);
            list.IASetPrimitiveTopology(
                windows::Win32::Graphics::Direct3D::D3D_PRIMITIVE_TOPOLOGY_TRIANGLELIST,
            );
            list.SetGraphicsRootSignature(&root);
        };
        // The budget word a frame left (then zeroed) and the first two words
        // of `count` records `stride` bytes apart, read back.
        let read_back = |card: bool, count: u32, stride: u32| -> (u32, bool) {
            let spent = if card {
                back_ptr.add(back_bytes as usize / 4).read_volatile()
            } else {
                let spent = (budget_ptr as *const u32).read_volatile();
                std::ptr::write_bytes(budget_ptr, 0, 256);
                spent
            };
            let records = (0..count as usize).all(|k| {
                let at = back_ptr.add(k * stride as usize / 4);
                (at.read_volatile(), at.add(1).read_volatile()) == (COST, 1)
            });
            (spent, records)
        };

        // One frame of single clamps (a window at a time).
        let frame = |gpu: &mut Gpu, barriers: Barriers, clamp: &Clamp, window: u32, card: bool| -> Frame {
            let list = gpu.begin().clone();
            let e7 = if barriers == Barriers::Enhanced { l7.as_ref() } else { None };
            if card {
                list.CopyBufferRegion(&card_budget, 0, &zeros, 0, 256);
                list.ResourceBarrier(&[transition(&card_budget, D3D12_RESOURCE_STATE_COPY_DEST, D3D12_RESOURCE_STATE_UNORDERED_ACCESS)]);
            }
            let recording = std::time::Instant::now();
            gpu.stamp(0);
            begin_draws(&list);
            let mut state = D3D12_RESOURCE_STATE_COMMON;
            for first in (0..DRAWS).step_by(window as usize) {
                let records = window.min(DRAWS - first);
                record_one(
                    clamp,
                    &list,
                    e7,
                    (&scratch, state),
                    if card { card_budget_gpu } else { budget_gpu },
                    (&src, u64::from(first * STEP)),
                    records,
                    window > 1,
                );
                state = D3D12_RESOURCE_STATE_INDIRECT_ARGUMENT;
                list.SetPipelineState(&pso);
                for k in 0..records {
                    list.ExecuteIndirect(&signature, 1, &scratch, u64::from(k * STEP), None, 0);
                    if barriers == Barriers::Old {
                        list.ResourceBarrier(&[transition(
                            &scratch,
                            D3D12_RESOURCE_STATE_INDIRECT_ARGUMENT,
                            D3D12_RESOURCE_STATE_COMMON,
                        )]);
                        state = D3D12_RESOURCE_STATE_COMMON;
                    }
                }
            }
            gpu.stamp(1);
            let cpu = recording.elapsed().as_secs_f64() * 1e3;
            // The last window's records and the budget go to the CPU.
            if state == D3D12_RESOURCE_STATE_COMMON {
                list.ResourceBarrier(&[transition(&scratch, D3D12_RESOURCE_STATE_COMMON, D3D12_RESOURCE_STATE_COPY_SOURCE)]);
            } else {
                readable_to_copy(&list, e7, &scratch);
            }
            let last = DRAWS - (DRAWS - 1) / window * window;
            list.CopyBufferRegion(&back, 0, &scratch, 0, u64::from(last * STEP));
            if card {
                list.ResourceBarrier(&[transition(&card_budget, D3D12_RESOURCE_STATE_UNORDERED_ACCESS, D3D12_RESOURCE_STATE_COPY_SOURCE)]);
                list.CopyBufferRegion(&back, back_bytes, &card_budget, 0, 4);
            }
            let ms = gpu.run();
            let (spent, records) = read_back(card, last, STEP);
            Frame { gpu: ms, cpu, right: spent == COST * DRAWS && records }
        };

        // One frame of batched clamps: a batch every [`BATCH`] draws, its
        // records in its own slots.
        let batch_frame = |gpu: &mut Gpu, clamp: &Clamp| -> Frame {
            let list = gpu.begin().clone();
            let recording = std::time::Instant::now();
            gpu.stamp(0);
            begin_draws(&list);
            let mut state = D3D12_RESOURCE_STATE_COMMON;
            for b in 0..batch_count {
                let jobs = u64::from(b) * table_step;
                let base = b * BATCH * batch::SLOT;
                record_batch(clamp, &list, l7.as_ref(), (&batch_scratch, state), budget_gpu, [src_gpu; batch::SOURCES], tables_gpu + jobs);
                state = D3D12_RESOURCE_STATE_INDIRECT_ARGUMENT;
                let mut table = batch::Table::new(tables_ptr.add(jobs as usize), base, [1, 0, 0, 0]);
                list.SetPipelineState(&pso);
                for i in b * BATCH..((b + 1) * BATCH).min(DRAWS) {
                    let at = table.place(1, u64::from(i * STEP), 0).expect("a place in the batch");
                    list.ExecuteIndirect(&signature, 1, &batch_scratch, at, None, 0);
                }
            }
            gpu.stamp(1);
            let cpu = recording.elapsed().as_secs_f64() * 1e3;
            readable_to_copy(&list, l7.as_ref(), &batch_scratch);
            list.CopyBufferRegion(&back, 0, &batch_scratch, 0, back_bytes);
            let ms = gpu.run();
            let (spent, records) = read_back(false, DRAWS, batch::SLOT);
            Frame { gpu: ms, cpu, right: spent == COST * DRAWS && records }
        };

        // What `main` records, then this branch; the windows a step at a
        // time (barriers, then the clamp's one charge per group).
        let (old, new) = (&clamps[0], &clamps[1]);
        // The card cases keep the budget in the card's memory instead of
        // memory the CPU maps (where the list's budget is now).
        let mut cases: Vec<(&str, Barriers, &Clamp, u32, bool)> = vec![
            ("one at a time, main", Barriers::Old, old, 1, false),
            ("one at a time, this", Barriers::New, new, 1, false),
            ("windows of 32, main", Barriers::Old, old, WINDOW, false),
            ("windows, new barriers", Barriers::New, old, WINDOW, false),
            ("windows of 32, this", Barriers::New, new, WINDOW, false),
            ("one at a time, card", Barriers::New, new, 1, true),
            ("windows of 32, card", Barriers::New, new, WINDOW, true),
        ];
        if l7.is_some() {
            cases.push(("windows of 32, enhanced", Barriers::Enhanced, new, WINDOW, false));
        }
        let batch_names = ["batches, retry loop", "batches, prefix sum"];
        // Warm up, then the cases in turn, so drift falls on all alike.
        for _ in 0..harness::WARM {
            for &(_, barriers, clamp, window, card) in &cases {
                frame(&mut gpu, barriers, clamp, window, card);
            }
            for c in &batches {
                batch_frame(&mut gpu, c);
            }
        }
        let mut times: Vec<Vec<Frame>> = (0..cases.len() + 2).map(|_| Vec::new()).collect();
        for run in 0..RUNS {
            for (i, &(_, barriers, clamp, window, card)) in cases.iter().enumerate() {
                times[i].push(frame(&mut gpu, barriers, clamp, window, card));
            }
            // Retry and prefix alternate which goes first.
            for k in [run % 2, 1 - run % 2] {
                times[cases.len() + k].push(batch_frame(&mut gpu, &batches[k]));
            }
        }
        // The prefix sum and the retry loop over budgets they run out of:
        // the same records run, the same words are left.
        let stress = budget_stress(&mut gpu, &batches, l7.as_ref());
        let clean = harness::assert_clean(&gpu);
        let gpu_of = |i: usize| times[i].iter().map(|f| f.gpu).collect::<Vec<f64>>();
        let cpu_of = |i: usize| times[i].iter().map(|f| f.cpu).collect::<Vec<f64>>();
        let names: Vec<&str> = cases.iter().map(|c| c.0).chain(batch_names).collect();
        println!("  {DRAWS} one-record draws a frame, medians of {RUNS} frames");
        for (i, name) in names.iter().enumerate() {
            let (g, c) = (harness::stats(&gpu_of(i)), harness::stats(&cpu_of(i)));
            let right = times[i].iter().all(|f| f.right);
            println!(
                "  {name:<24} GPU {:7.2} ms ({:5.2} us a draw, spread {:4.1} %), recording {:6.2} ms, budget and records right {right}",
                g.median,
                g.median * 1e3 / f64::from(DRAWS),
                g.spread_pct,
                c.median,
            );
        }
        let right = |i: usize| times[i].iter().all(|f| f.right);
        let mut ok = clean && stress;
        let mut compare = |name: &str, a: usize, b: usize, note: &str| {
            let fine = clean && right(a) && right(b);
            ok &= fine;
            harness::report("indirect", name, "gpu", "ms", &gpu_of(a), &gpu_of(b), fine, note);
        };
        compare("one_at_a_time_main_vs_this", 0, 1, "per_record_charge_vs_group_charge");
        compare("windows_32_main_vs_this", 2, 4, "common_after_each_vs_readable");
        if l7.is_some() {
            compare("windows_32_legacy_vs_enhanced_barriers", 4, 7, "state_transitions_vs_ID3D12GraphicsCommandList7_Barrier");
        } else {
            harness::skipped("indirect", "windows_32_legacy_vs_enhanced_barriers", "gpu", "ms", "no enhanced barriers");
        }
        let n = cases.len();
        let fine = clean && stress && right(n) && right(n + 1);
        ok &= fine;
        harness::report("indirect", "batch_retry_vs_prefix_cas", "gpu", "ms", &gpu_of(n), &gpu_of(n + 1), fine, "batched_clamp_budget_spend");
        harness::report("indirect", "batch_retry_vs_prefix_cas_cpu", "cpu", "ms", &cpu_of(n), &cpu_of(n + 1), fine, "record_3200_draws");
        assert!(ok, "the indirect benchmark failed its checks (see above)");
    }
}

/// Both batched clamps over records that spend the whole budget (as
/// `warp_batch_prefix_spends_the_budget_as_the_retry_loop_does`, on this
/// card): within one group the same records run and the budget's words
/// match; over two groups the words match and the empty records are as
/// many as refused.
fn budget_stress(gpu: &mut Gpu, clamps: &[Clamp; 2], l7: Option<&ID3D12GraphicsCommandList7>) -> bool {
    const BUDGET: u32 = 1 << 27;
    let scenarios: &[(&[(u32, u32)], u32, u32, bool)] = &[
        (&[(1 << 21, 16); 4], BUDGET, 0, true),
        (&[(1 << 22, 16); 3], BUDGET, 1, true),
        (&[(1 << 22, 16), (0, 0), (1 << 22, 16)], BUDGET, 0, true),
        (&[(1 << 22, 1); 70], BUDGET, 38, false),
    ];
    let device = gpu.device.clone();
    let mut all = true;
    for (records, spent, refused, exact) in scenarios {
        let count = records.len();
        let mut seen = Vec::new();
        for clamp in clamps {
            let (src, src_ptr) = harness::shared_buffer(&device, 64 << 10);
            let (budget, budget_ptr) = harness::shared_buffer(&device, 256);
            let (table_buf, table_ptr) = harness::shared_buffer(&device, batch::TABLE);
            let dst = harness::uav_buffer(&device, 64 << 10);
            let bytes = count as u64 * u64::from(batch::SLOT);
            let back = harness::committed(&device, D3D12_HEAP_TYPE_READBACK, &harness::buffer_desc(bytes, D3D12_RESOURCE_FLAG_NONE), D3D12_RESOURCE_STATE_COPY_DEST).unwrap();
            let list = gpu.begin().clone();
            // SAFETY: mapped buffers the list has not read yet; an open list;
            // live buffers until it ran.
            let words = unsafe {
                for (r, &(a, b)) in records.iter().enumerate() {
                    for (w, word) in [a, b, 5, 6].into_iter().enumerate() {
                        src_ptr.cast::<u32>().add(r * 4 + w).write_volatile(word);
                    }
                }
                gpu.stamp(0);
                record_batch(
                    clamp,
                    &list,
                    l7,
                    (&dst, D3D12_RESOURCE_STATE_COMMON),
                    budget.GetGPUVirtualAddress(),
                    [src.GetGPUVirtualAddress(); batch::SOURCES],
                    table_buf.GetGPUVirtualAddress(),
                );
                let mut table = batch::Table::new(table_ptr, 0, [1, 0, 0, 0]);
                for r in 0..count {
                    table.place(1, r as u64 * 16, 0).expect("a place");
                }
                gpu.stamp(1);
                readable_to_copy(&list, l7, &dst);
                list.CopyBufferRegion(&back, 0, &dst, 0, bytes);
                gpu.run();
                let back_ptr = harness::mapped(&back).cast::<u32>();
                let words: Vec<u32> = (0..5).map(|k| budget_ptr.cast::<u32>().add(k).read_volatile()).collect();
                let out: Vec<u32> = (0..count).map(|r| back_ptr.add(r * batch::SLOT as usize / 4).read_volatile()).collect();
                (words, out)
            };
            seen.push(words);
        }
        let right = if *exact {
            seen[0] == seen[1]
        } else {
            seen[0].0 == seen[1].0
                && seen.iter().all(|(words, out)| out.iter().filter(|&&v| v == 0).count() as u32 == words[3])
        };
        let words_right = seen[0].0[0] == *spent && seen[0].0[3] == *refused;
        println!(
            "  budget stress, {count} records: spent {} refused {} (retry) / {} {} (prefix): {}",
            seen[0].0[0],
            seen[0].0[3],
            seen[1].0[0],
            seen[1].0[3],
            if right && words_right { "the same" } else { "DIFFERENT" }
        );
        all &= right && words_right;
    }
    all
}
