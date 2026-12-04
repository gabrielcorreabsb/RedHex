//! Host root signatures with every stage's user data first
//! (`REDHEX_ROOT_CONSTANTS_FIRST`, c310616e): the vertex and pixel pattern of
//! translated pipelines (each stage's six dwords of user data at `b0` and
//! root constant buffer views: four for the vertex stage, two for the pixel
//! stage; 24 root dwords) in the order of before (vertex constants, vertex
//! views, pixel constants, pixel views: the pixel user data starts at dword
//! 14, past the 13 the hardware keeps in registers; no stage denied) against
//! the new one (both stages' user data in the first 12 dwords, then the
//! views; hull, domain, geometry, amplification and mesh denied), both made
//! by `pipeline::host::root_signature`. 20,000 small draws set every
//! argument each; the target must come out the same.

use windows::Win32::Foundation::RECT;
use windows::Win32::Graphics::Direct3D::D3D_PRIMITIVE_TOPOLOGY_TRIANGLELIST;
use windows::Win32::Graphics::Direct3D12::*;
use windows::Win32::Graphics::Dxgi::Common::{DXGI_FORMAT_R8G8B8A8_UNORM, DXGI_SAMPLE_DESC};

use super::*;
use crate::pipeline::host::{ROOT_DWORD_BUDGET, denied_stages, root_cost, root_signature, user_data_param};

const SUITE: &str = "rdna4-core";
const DRAWS: u32 = 20_000;
const SIDE: u32 = 128;
/// Distinct root view targets (256 bytes apart).
const VIEWS: u64 = 256;

const VS: &str = r#"
cbuffer User : register(b0, space0) { float4 place; float2 scale; };
cbuffer View0 : register(b1, space1) { float4 shift; };
cbuffer View1 : register(b2, space1) { float4 shift1; };
cbuffer View2 : register(b3, space1) { float4 shift2; };
cbuffer View3 : register(b4, space1) { float4 shift3; };
float4 main(uint v : SV_VertexID) : SV_Position {
    float2 nudge = (shift1.xy + shift2.xy + shift3.xy) * scale;
    float2 p = float2((v & 1) ? 1.0 : 0.0, (v & 2) ? 1.0 : 0.0) * place.z + place.xy + shift.xy + nudge;
    return float4(p * 2 - 1, 0.5, 1);
}
"#;

const PS: &str = r#"
cbuffer User : register(b0, space0) { float4 color; float2 fade; };
cbuffer View0 : register(b5, space1) { float4 tint; };
cbuffer View1 : register(b6, space1) { float4 tint1; };
float4 main() : SV_Target { return frac(color + tint + tint1 * fade.x); }
"#;

fn view(register: u32, visibility: D3D12_SHADER_VISIBILITY) -> D3D12_ROOT_PARAMETER1 {
    D3D12_ROOT_PARAMETER1 {
        ParameterType: D3D12_ROOT_PARAMETER_TYPE_CBV,
        Anonymous: D3D12_ROOT_PARAMETER1_0 {
            Descriptor: D3D12_ROOT_DESCRIPTOR1 {
                ShaderRegister: register,
                RegisterSpace: redhex_shader::emit::ROOT_CBV_SPACE,
                Flags: D3D12_ROOT_DESCRIPTOR_FLAG_NONE,
            },
        },
        ShaderVisibility: visibility,
    }
}

/// User data dwords a stage takes.
const USER: u32 = 6;

/// The root parameters of one layout and where each argument went:
/// (vertex constants, four vertex views, pixel constants, two pixel views).
fn layout(first: bool) -> (Vec<D3D12_ROOT_PARAMETER1>, [u32; 8], D3D12_ROOT_SIGNATURE_FLAGS) {
    let (vs, ps) = (D3D12_SHADER_VISIBILITY_VERTEX, D3D12_SHADER_VISIBILITY_PIXEL);
    let vs_views = (1..=4).map(|r| view(r, vs));
    let ps_views = (5..=6).map(|r| view(r, ps));
    if first {
        // The host denies what no pipeline of its own runs and keeps the
        // geometry stage for its rectangle pipelines; this one has none.
        let deny = denied_stages(&[vs, ps]) | D3D12_ROOT_SIGNATURE_FLAG_DENY_GEOMETRY_SHADER_ROOT_ACCESS;
        let params = [user_data_param(USER, vs), user_data_param(USER, ps)].into_iter().chain(vs_views).chain(ps_views).collect();
        (params, [0, 2, 3, 4, 5, 1, 6, 7], deny)
    } else {
        let params = std::iter::once(user_data_param(USER, vs)).chain(vs_views).chain(std::iter::once(user_data_param(USER, ps))).chain(ps_views).collect();
        (params, [0, 1, 2, 3, 4, 5, 6, 7], D3D12_ROOT_SIGNATURE_FLAG_NONE)
    }
}

/// The dword each parameter starts at (constants one a dword, root views two).
fn starts(params: &[D3D12_ROOT_PARAMETER1]) -> Vec<u32> {
    let mut at = 0;
    params
        .iter()
        .map(|p| {
            let here = at;
            // SAFETY: the union member the type names.
            at += if p.ParameterType == D3D12_ROOT_PARAMETER_TYPE_32BIT_CONSTANTS { unsafe { p.Anonymous.Constants.Num32BitValues } } else { 2 };
            here
        })
        .collect()
}

#[test]
#[ignore = "benchmark; see synth_bench"]
fn bench_root_sig_layout() {
    let mut gpu = match Gpu::new() {
        Ok(g) => g,
        Err(e) => {
            skipped(SUITE, "root_sig_layout_gpu", "gpu", "ms", &e);
            return;
        }
    };
    header("20,000 draws, 24 root dwords, user data per stage then views vs user data first", Some(&gpu));
    // The shaders above name the translator's spaces.
    assert_eq!((redhex_shader::emit::USER_DATA_SPACE, redhex_shader::emit::ROOT_CBV_SPACE), (0, 1));
    let device = gpu.device.clone();
    let (vs, ps) = (fxc(VS, "main", "vs_5_1"), fxc(PS, "main", "ps_5_1"));
    let mut made = Vec::new();
    for first in [false, true] {
        let (params, at, deny) = layout(first);
        let (total, most) = root_cost(&params);
        let s = starts(&params);
        let (vs_user, ps_user) = (s[at[0] as usize], s[at[5] as usize]);
        println!(
            "  {}: {total} root dwords, {most} the most one stage sees (budget {ROOT_DWORD_BUDGET}), vertex user data at dword {vs_user}, pixel at {ps_user}, deny flags {:#x}",
            if first { "user data first" } else { "stage by stage" },
            deny.0
        );
        assert!(total > ROOT_DWORD_BUDGET, "the layout spills past the registers");
        // Before, the pixel user data lay past the 13 dwords; now both
        // stages' lie in the first 12.
        if first {
            assert!(vs_user + USER <= 12 && ps_user + USER <= 12, "user data first");
        } else {
            assert!(ps_user + USER > ROOT_DWORD_BUDGET, "pixel user data spills");
        }
        let (root, _) = root_signature(&device, &params, &[], false, deny).expect("a host root signature");
        let mut desc = D3D12_GRAPHICS_PIPELINE_STATE_DESC {
            // SAFETY: a borrowed pointer the description never releases.
            pRootSignature: unsafe { std::mem::transmute_copy(&root) },
            VS: D3D12_SHADER_BYTECODE { pShaderBytecode: vs.as_ptr().cast(), BytecodeLength: vs.len() },
            PS: D3D12_SHADER_BYTECODE { pShaderBytecode: ps.as_ptr().cast(), BytecodeLength: ps.len() },
            SampleMask: u32::MAX,
            RasterizerState: D3D12_RASTERIZER_DESC {
                FillMode: D3D12_FILL_MODE_SOLID,
                CullMode: D3D12_CULL_MODE_NONE,
                DepthClipEnable: true.into(),
                ..Default::default()
            },
            PrimitiveTopologyType: D3D12_PRIMITIVE_TOPOLOGY_TYPE_TRIANGLE,
            NumRenderTargets: 1,
            SampleDesc: DXGI_SAMPLE_DESC { Count: 1, Quality: 0 },
            ..Default::default()
        };
        desc.BlendState.RenderTarget[0].RenderTargetWriteMask = D3D12_COLOR_WRITE_ENABLE_ALL.0 as u8;
        desc.RTVFormats[0] = DXGI_FORMAT_R8G8B8A8_UNORM;
        // SAFETY: a valid description whose pointers outlive the call.
        let pso: ID3D12PipelineState = unsafe { device.CreateGraphicsPipelineState(&desc) }.expect("a pipeline");
        made.push((root, pso, at));
    }
    let target = committed(
        &device,
        D3D12_HEAP_TYPE_DEFAULT,
        &D3D12_RESOURCE_DESC {
            Dimension: D3D12_RESOURCE_DIMENSION_TEXTURE2D,
            Width: u64::from(SIDE),
            Height: SIDE,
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
    // SAFETY: plain creation; a view of a live target.
    let (rtv, _rtvs) = unsafe {
        let rtvs: ID3D12DescriptorHeap = device
            .CreateDescriptorHeap(&D3D12_DESCRIPTOR_HEAP_DESC { Type: D3D12_DESCRIPTOR_HEAP_TYPE_RTV, NumDescriptors: 1, ..Default::default() })
            .unwrap();
        let rtv = rtvs.GetCPUDescriptorHandleForHeapStart();
        device.CreateRenderTargetView(&target, None, rtv);
        (rtv, rtvs)
    };
    let pitch = u64::from(SIDE * 4);
    let back = committed(&device, D3D12_HEAP_TYPE_READBACK, &buffer_desc(pitch * u64::from(SIDE), D3D12_RESOURCE_FLAG_NONE), D3D12_RESOURCE_STATE_COPY_DEST).unwrap();
    let back_cpu = mapped(&back);
    let views: Vec<ID3D12Resource> = (0..2)
        .map(|k| {
            let b = committed(&device, D3D12_HEAP_TYPE_UPLOAD, &buffer_desc(VIEWS * 256, D3D12_RESOURCE_FLAG_NONE), D3D12_RESOURCE_STATE_GENERIC_READ).unwrap();
            let p = mapped(&b).cast::<f32>();
            for i in 0..VIEWS as usize {
                let v = [(i as f32) * 1e-4 * (k + 1) as f32, (i as f32) * 7e-5, 0.1 * k as f32, 0.0];
                // SAFETY: inside the mapping.
                unsafe { std::ptr::copy_nonoverlapping(v.as_ptr(), p.add(i * 64), 4) };
            }
            b
        })
        .collect();
    // SAFETY: live buffers.
    let view_gpu = unsafe { [views[0].GetGPUVirtualAddress(), views[1].GetGPUVirtualAddress()] };
    // `pipeline::host::root_signature` sets the heap directly-indexed flags:
    // both shader-visible heaps are bound before the root signature.
    // SAFETY: plain creation.
    let heaps: [ID3D12DescriptorHeap; 2] = unsafe {
        [D3D12_DESCRIPTOR_HEAP_TYPE_CBV_SRV_UAV, D3D12_DESCRIPTOR_HEAP_TYPE_SAMPLER].map(|kind| {
            device
                .CreateDescriptorHeap(&D3D12_DESCRIPTOR_HEAP_DESC { Type: kind, NumDescriptors: 1, Flags: D3D12_DESCRIPTOR_HEAP_FLAG_SHADER_VISIBLE, NodeMask: 0 })
                .unwrap()
        })
    };
    let mut cpu_ms = [Vec::new(), Vec::new()];
    let mut hashes = [Vec::new(), Vec::new()];
    let mut frame = |gpu: &mut Gpu, first: bool| -> f64 {
        let side = usize::from(first);
        let (root, pso, at) = &made[side];
        let list = gpu.begin().clone();
        let recording = std::time::Instant::now();
        // SAFETY: an open list; our root signature, pipeline, target and
        // buffers, alive until the list ran.
        unsafe {
            list.ClearRenderTargetView(rtv, &[0.0, 0.0, 0.0, 1.0], None);
            gpu.stamp(0);
            list.OMSetRenderTargets(1, Some(&rtv), false, None);
            list.RSSetViewports(&[D3D12_VIEWPORT { Width: SIDE as f32, Height: SIDE as f32, MaxDepth: 1.0, ..Default::default() }]);
            list.RSSetScissorRects(&[RECT { left: 0, top: 0, right: SIDE as i32, bottom: SIDE as i32 }]);
            list.IASetPrimitiveTopology(D3D_PRIMITIVE_TOPOLOGY_TRIANGLELIST);
            list.SetDescriptorHeaps(&[Some(heaps[0].clone()), Some(heaps[1].clone())]);
            list.SetGraphicsRootSignature(root);
            list.SetPipelineState(pso);
            for i in 0..DRAWS {
                let place = [(i % 64) as f32 / 64.0, ((i / 64) % 64) as f32 / 64.0, 1.5 / 64.0, 0.0, 0.25, 0.25];
                let color = [(i % 7) as f32 / 7.0, (i % 11) as f32 / 11.0, (i % 13) as f32 / 13.0, 1.0, 0.5, 0.0];
                list.SetGraphicsRoot32BitConstants(at[0], USER, place.as_ptr().cast(), 0);
                for (k, &param) in at[1..5].iter().enumerate() {
                    let slot = (u64::from(i) + k as u64 * 17) % VIEWS * 256;
                    list.SetGraphicsRootConstantBufferView(param, view_gpu[0] + slot);
                }
                list.SetGraphicsRoot32BitConstants(at[5], USER, color.as_ptr().cast(), 0);
                for (k, &param) in at[6..8].iter().enumerate() {
                    let slot = (u64::from(i) + k as u64 * 29) % VIEWS * 256;
                    list.SetGraphicsRootConstantBufferView(param, view_gpu[1] + slot);
                }
                list.DrawInstanced(3, 1, 0, 0);
            }
            gpu.stamp(1);
            list.ResourceBarrier(&[crate::host::transition(&target, D3D12_RESOURCE_STATE_RENDER_TARGET, D3D12_RESOURCE_STATE_COPY_SOURCE)]);
            list.CopyTextureRegion(
                &D3D12_TEXTURE_COPY_LOCATION {
                    pResource: std::mem::transmute_copy(&back),
                    Type: D3D12_TEXTURE_COPY_TYPE_PLACED_FOOTPRINT,
                    Anonymous: D3D12_TEXTURE_COPY_LOCATION_0 {
                        PlacedFootprint: D3D12_PLACED_SUBRESOURCE_FOOTPRINT {
                            Offset: 0,
                            Footprint: D3D12_SUBRESOURCE_FOOTPRINT {
                                Format: DXGI_FORMAT_R8G8B8A8_UNORM,
                                Width: SIDE,
                                Height: SIDE,
                                Depth: 1,
                                RowPitch: pitch as u32,
                            },
                        },
                    },
                },
                0,
                0,
                0,
                &D3D12_TEXTURE_COPY_LOCATION {
                    pResource: std::mem::transmute_copy(&target),
                    Type: D3D12_TEXTURE_COPY_TYPE_SUBRESOURCE_INDEX,
                    Anonymous: D3D12_TEXTURE_COPY_LOCATION_0 { SubresourceIndex: 0 },
                },
                None,
            );
            list.ResourceBarrier(&[crate::host::transition(&target, D3D12_RESOURCE_STATE_COPY_SOURCE, D3D12_RESOURCE_STATE_RENDER_TARGET)]);
        }
        cpu_ms[side].push(recording.elapsed().as_secs_f64() * 1e3);
        let ms = gpu.run();
        // SAFETY: the list ran; the mapping holds the target.
        let pixels = unsafe { std::slice::from_raw_parts(back_cpu, (pitch * u64::from(SIDE)) as usize) };
        let lit = pixels.chunks_exact(4).filter(|p| p[..3] != [0, 0, 0]).count();
        hashes[side].push((fnv(pixels), lit));
        ms
    };
    let (base, cand) = alternate(WARM, RUNS, |first| frame(&mut gpu, first));
    let clean = assert_clean(&gpu);
    let reference = hashes[0][0];
    let same = hashes.iter().flatten().all(|&h| h == reference);
    println!("  target hash {:016x} ({} lit pixels): identical in both layouts {same}", reference.0, reference.1);
    let ok = clean && same && reference.1 > 0;
    let cpu = report(SUITE, "root_sig_layout_cpu", "cpu", "ms", &cpu_ms[0][WARM..], &cpu_ms[1][WARM..], ok, "record_20000_draws");
    let gpu_ok = report(SUITE, "root_sig_layout_gpu", "gpu", "ms", &base, &cand, ok, "stage_by_stage_vs_user_data_first");
    assert!(cpu && gpu_ok, "root signature benchmark failed its checks");
}
