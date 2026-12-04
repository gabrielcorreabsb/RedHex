//! The shader lot v8 (2ec3f772, c7288a5a, 12c29861): a console wave64
//! compute program that reads no other lane (an ALU loop over a xorshift,
//! one store a lane) translated by `redhex_shader` for an SM 6.6 host (no
//! wave size, baseline) and an SM 6.8 host of 64-lane waves (`WaveSize(32,
//! 64, 32)`, candidate), run over about 4M elements on the hardware adapter;
//! and the shader cache key that tells those translations apart.

use windows::Win32::Graphics::Direct3D12::*;

use super::*;
use redhex_shader::emit::{self, HostShader, host::Host as ShaderHost, validator::Validator};
use redhex_shader::native::{ComputeIo, HwStage, NativeProgram, ResourceType, RootParam, RootType, StageIo, UsedResource};
use redhex_shader::{Container, FourCC, io, resource, spill, structure};

const SUITE: &str = "shader-v8";
/// Groups of 64 lanes: 65,535 (the most a dispatch's x takes), 4,194,240 lanes.
const GROUPS: u32 = 65_535;
const LANES: usize = GROUPS as usize * 64;
/// Turns of the ALU loop.
const TURNS: u32 = 256;
const SEED: u32 = 0x1234_5678;

/// Extra values every lane carries through the loop (v8 up): they stay live
/// across every turn, so the host compiler needs that many more registers a
/// lane, and a 64-lane wave twice the register file of a 32-lane one, which
/// is where the two wave sizes' occupancy parts.
const CHAINS: u32 = 24;

/// GFX10 VOP2: `op vdst, src0, vsrc1` (src0 128 + n: the integer n; 256 + n:
/// vn).
const fn vop2(op: u32, vdst: u32, src0: u32, vsrc1: u32) -> u32 {
    op << 25 | vdst << 17 | vsrc1 << 9 | src0
}
const V_XOR_B32: u32 = 0x1D;
const V_ADD_NC_U32: u32 = 0x25;

/// The program: each lane computes its global index from the group id (s5)
/// and its thread id (v0), runs [`TURNS`] xorshift steps on `seed + index`
/// adding its index each turn, folds that into [`CHAINS`] values of its own
/// each turn, then folds them back and stores the result at its own dword.
fn program() -> NativeProgram {
    // Before the loop: chain j starts at v2 + j + 1.
    let start = (0..CHAINS).map(|j| vop2(V_ADD_NC_U32, 8 + j, 129 + j, 2));
    // Each turn: chain j = (chain j ^ v2) + j + 1.
    let turn = (0..CHAINS).flat_map(|j| [vop2(V_XOR_B32, 8 + j, 256 + 2, 8 + j), vop2(V_ADD_NC_U32, 8 + j, 129 + j, 8 + j)]);
    // After it: v2 ^= every chain.
    let fold = (0..CHAINS).map(|j| vop2(V_XOR_B32, 2, 256 + 8 + j, 2));
    // The loop's instructions from its label to the branch, the branch's
    // own included: s_cbranch's offset counts from the next instruction.
    let back = 7 + 2 * CHAINS + 3;
    let mut words: Vec<u32> = vec![
        0x7E06_0205, // v_mov_b32 v3, s5 (the group id, before s5 is overwritten)
        0xBE85_0380, // s_mov_b32 s5, 0
        0x3D << 26 | 0x02 << 18 | 8 << 6 | 2,
        125 << 25,   // s_load_dwordx4 s[8:11], s[4:5], 0
        0x3406_0686, // v_lshlrev_b32 v3, 6, v3
        0x4A06_0103, // v_add_nc_u32 v3, v3, v0: the lane's index
        0x3402_0682, // v_lshlrev_b32 v1, 2, v3: its byte offset
        0x4A04_0600, // v_add_nc_u32 v2, s0, v3
    ];
    words.extend(start);
    words.extend([
        0xB00C_0000 | TURNS, // s_movk_i32 s12, TURNS
        0x3408_048D, // loop: v_lshlrev_b32 v4, 13, v2
        0x3A04_0504, // v_xor_b32 v2, v4, v2
        0x2C08_0491, // v_lshrrev_b32 v4, 17, v2
        0x3A04_0504, // v_xor_b32 v2, v4, v2
        0x3408_0485, // v_lshlrev_b32 v4, 5, v2
        0x3A04_0504, // v_xor_b32 v2, v4, v2
        0x4A04_0503, // v_add_nc_u32 v2, v3, v2
    ]);
    words.extend(turn);
    words.extend([
        0x808C_810C,                      // s_sub_u32 s12, s12, 1
        0xBF07_800C,                      // s_cmp_lg_u32 s12, 0
        0xBF85_0000 | (back.wrapping_neg() & 0xffff), // s_cbranch_scc1 loop
    ]);
    words.extend(fold);
    words.extend([
        0xE070_1000,
        0x8002_0201, // buffer_store_dword v2, v1, s[8:11], 0 offen
        0xBF81_0000, // s_endpgm
    ]);
    NativeProgram {
        stage: HwStage::Cs,
        wave64: true,
        vgprs: 8 + CHAINS as u16,
        layout: vec![
            RootParam { root: RootType::Constants, table_offset_dwords: 0, sgprs: 4, base_register: 0, user_data: 0, slot: 0 },
            RootParam { root: RootType::Table, table_offset_dwords: 0, sgprs: 1, base_register: 0, user_data: 4, slot: 1 },
        ],
        used: vec![UsedResource {
            kind: ResourceType::Uav,
            root: RootType::Table,
            table_offset_dwords: 0,
            lower_bound: 0,
            stride: 0,
            dwords: 4,
            user_data: 4,
            slot: 1,
        }],
        // 5 user SGPRs (s0..s4), then the group id x (s5).
        io: StageIo::Cs(ComputeIo { rsrc2: 5 << 1 | 1 << 7, threads: [64, 1, 1] }),
        code: words.iter().flat_map(|w| w.to_le_bytes()).collect(),
    }
}

/// What lane `index` stores.
fn reference(index: u32) -> u32 {
    let mut v = SEED.wrapping_add(index);
    let mut chains: Vec<u32> = (0..CHAINS).map(|j| v.wrapping_add(j + 1)).collect();
    for _ in 0..TURNS {
        v ^= v << 13;
        v ^= v >> 17;
        v ^= v << 5;
        v = v.wrapping_add(index);
        for (j, x) in (0..).zip(chains.iter_mut()) {
            *x = (*x ^ v).wrapping_add(j + 1);
        }
    }
    chains.iter().fold(v, |v, x| v ^ x)
}

/// [`program`] translated for a host of 64-lane waves running shader model
/// `sm` (the translator's host settings put back after).
fn translate(sm: u32) -> HostShader {
    let (was_sm, was_settings) = (emit::host_shader_model(), emit::host_settings());
    emit::set_host_shader_model(sm);
    emit::set_host_max_wave(64);
    let native = program();
    let p = spill::build(&native).expect("ir");
    let st = structure::structure(&p).expect("structure");
    let res = resource::track(&p, &native.layout, native.stage, Some(&st)).expect("resources");
    let io = io::raise(&p, &native).expect("io");
    // An empty container (32-byte header, no parts): a compute program has
    // no signatures to read.
    let mut empty = b"DXBC".to_vec();
    empty.extend_from_slice(&[0; 16]);
    empty.extend_from_slice(&1u16.to_le_bytes());
    empty.extend_from_slice(&0u16.to_le_bytes());
    empty.extend_from_slice(&32u32.to_le_bytes());
    empty.extend_from_slice(&0u32.to_le_bytes());
    let c = Container::parse(&empty).expect("an empty container");
    let shader = emit::emit_with_retries(&c, &native, &p, &st, &io, &res);
    emit::set_host_shader_model(was_sm);
    emit::set_host_max_wave(was_settings[0]);
    shader.expect("the program translates")
}

/// The container's shader model (`0x6m`) and `PSV0` wave lane counts
/// (expected minimum and maximum; 0 and `u32::MAX` without a wave size).
fn model_and_waves(shader: &HostShader) -> (u32, u32, u32) {
    let c = Container::parse(&shader.dxil).unwrap();
    let dxil = c.part(FourCC::DXIL).unwrap().data;
    let psv = c.part(FourCC::PSV0).unwrap().data;
    let u = |b: &[u8], at: usize| u32::from_le_bytes(b[at..at + 4].try_into().unwrap());
    (u(dxil, 0) & 0xff, u(psv, 4 + 16), u(psv, 4 + 20))
}

#[test]
#[ignore = "benchmark; see synth_bench"]
fn bench_shader_v8_wave_range() {
    let mut gpu = match Gpu::new() {
        Ok(g) => g,
        Err(e) => {
            skipped(SUITE, "shader_v8_wave_range_gpu", "gpu", "ms", &e);
            return;
        }
    };
    header("a lane-free wave64 compute program carrying 24 extra registers a lane, SM 6.6 vs SM 6.8 WaveSize(32,64,32)", Some(&gpu));
    let host = ShaderHost { device: gpu.device.clone() };
    let sm = host.shader_model().unwrap_or(0);
    let caps = host.translation_caps();
    if sm < 0x68 || caps.is_none_or(|(max, _)| max < 64) {
        skipped(SUITE, "shader_v8_wave_range_gpu", "gpu", "ms", &format!("SM {sm:#x}, waves {caps:?}: needs SM 6.8 and 64-lane waves"));
        return;
    }
    let shaders = [translate(0x66), translate(0x68)];
    let forms = [model_and_waves(&shaders[0]), model_and_waves(&shaders[1])];
    println!("  SM 6.6 form {:#x} waves {}..{}; SM 6.8 form {:#x} waves {}..{}", forms[0].0, forms[0].1, forms[0].2, forms[1].0, forms[1].1, forms[1].2);
    let active = forms[0] == (0x66, 0, u32::MAX) && forms[1] == (0x68, 32, 64);
    let validated = match Validator::load(Validator::default_path().as_deref()) {
        Ok(mut v) => {
            for s in &shaders {
                v.validate(&mut s.dxil.clone()).expect("dxil.dll refused the translation");
            }
            "dxil_validated"
        }
        Err(e) => {
            println!("  no dxil.dll ({e}): not validated");
            "not_validated"
        }
    };
    for s in &shaders {
        // Root parameter 1 (`Host::root_signature_for`): the table of view
        // strides and sizes, which the translation reads for its bounds.
        assert!(
            s.root_cbvs.is_empty() && s.root_uavs.is_empty() && s.root_srvs == [emit::SLOT_STRIDES],
            "the program's root views: {:?} {:?} {:?}",
            s.root_cbvs,
            s.root_srvs,
            s.root_uavs,
        );
    }
    let pipelines: Vec<_> = shaders.iter().map(|s| host.compute_pipeline(s).expect("a compute pipeline")).collect();
    let device = gpu.device.clone();
    let bytes = (LANES * 4) as u64;
    let out = committed(&device, D3D12_HEAP_TYPE_DEFAULT, &buffer_desc(bytes, D3D12_RESOURCE_FLAG_ALLOW_UNORDERED_ACCESS), D3D12_RESOURCE_STATE_COMMON).unwrap();
    let back = committed(&device, D3D12_HEAP_TYPE_READBACK, &buffer_desc(bytes, D3D12_RESOURCE_FLAG_NONE), D3D12_RESOURCE_STATE_COPY_DEST).unwrap();
    let back_cpu = mapped(&back).cast::<u32>();
    // The strides and sizes the host keeps for the heap's views: slot 0 a
    // raw view (stride 1) of the whole buffer.
    let strides = committed(&device, D3D12_HEAP_TYPE_UPLOAD, &buffer_desc(u64::from(emit::SLOT_STRIDES_BYTES), D3D12_RESOURCE_FLAG_NONE), D3D12_RESOURCE_STATE_GENERIC_READ).unwrap();
    let strides_cpu = mapped(&strides);
    // SAFETY: inside the mapping; the GPU reads it only after.
    unsafe {
        std::ptr::write_bytes(strides_cpu, 0, emit::SLOT_STRIDES_BYTES as usize);
        strides_cpu.cast::<u32>().write(1);
        strides_cpu.add(emit::VIEW_SIZES as usize).cast::<u32>().write(bytes as u32);
    }
    // SAFETY: a live buffer.
    let strides_gpu = unsafe { strides.GetGPUVirtualAddress() };
    // SAFETY: plain creation; a raw view of a live buffer.
    let (views, samplers) = unsafe {
        let heap = |ty| -> ID3D12DescriptorHeap {
            device
                .CreateDescriptorHeap(&D3D12_DESCRIPTOR_HEAP_DESC { Type: ty, NumDescriptors: 1, Flags: D3D12_DESCRIPTOR_HEAP_FLAG_SHADER_VISIBLE, ..Default::default() })
                .unwrap()
        };
        let (views, samplers) = (heap(D3D12_DESCRIPTOR_HEAP_TYPE_CBV_SRV_UAV), heap(D3D12_DESCRIPTOR_HEAP_TYPE_SAMPLER));
        device.CreateUnorderedAccessView(
            &out,
            None,
            Some(&D3D12_UNORDERED_ACCESS_VIEW_DESC {
                Format: windows::Win32::Graphics::Dxgi::Common::DXGI_FORMAT_R32_TYPELESS,
                ViewDimension: D3D12_UAV_DIMENSION_BUFFER,
                Anonymous: D3D12_UNORDERED_ACCESS_VIEW_DESC_0 {
                    Buffer: D3D12_BUFFER_UAV { NumElements: LANES as u32, Flags: D3D12_BUFFER_UAV_FLAG_RAW, ..Default::default() },
                },
            }),
            views.GetCPUDescriptorHandleForHeapStart(),
        );
        (views, samplers)
    };
    let expected: Vec<u32> = (0..LANES as u32).map(reference).collect();
    let mut right = [true, true];
    let mut hashes = Vec::new();
    let mut frame = |gpu: &mut Gpu, new: bool| -> f64 {
        let side = usize::from(new);
        let (shader, (root, pso)) = (&shaders[side], &pipelines[side]);
        let mut constants = vec![0u32; shader.user_data_dwords().max(1) as usize];
        for u in &shader.user_data {
            if u.root == RootType::Constants && u.dword == 0 {
                constants[u.index as usize] = SEED;
            }
        }
        let list = gpu.begin().clone();
        // SAFETY: an open list; the translation's root signature and
        // pipeline; heaps and buffers alive until the list ran.
        unsafe {
            list.SetDescriptorHeaps(&[Some(views.clone()), Some(samplers.clone())]);
            list.SetComputeRootSignature(root);
            list.SetPipelineState(pso);
            list.SetComputeRoot32BitConstants(0, constants.len() as u32, constants.as_ptr().cast(), 0);
            list.SetComputeRootShaderResourceView(1, strides_gpu);
            gpu.stamp(0);
            list.Dispatch(GROUPS, 1, 1);
            gpu.stamp(1);
            list.ResourceBarrier(&[crate::host::transition(&out, D3D12_RESOURCE_STATE_UNORDERED_ACCESS, D3D12_RESOURCE_STATE_COPY_SOURCE)]);
            list.CopyBufferRegion(&back, 0, &out, 0, bytes);
        }
        let ms = gpu.run();
        // SAFETY: the list ran; the mapping holds every lane's word.
        let got = unsafe { std::slice::from_raw_parts(back_cpu, LANES) };
        right[side] &= got == expected.as_slice();
        let raw: Vec<u8> = got.iter().flat_map(|w| w.to_le_bytes()).collect();
        hashes.push(fnv(&raw));
        ms
    };
    let (base, cand) = alternate(WARM, RUNS, |new| frame(&mut gpu, new));
    let clean = assert_clean(&gpu);
    let same = hashes.windows(2).all(|w| w[0] == w[1]);
    println!(
        "  output hash {:016x}: SM 6.6 matches the CPU {}, SM 6.8 {}, bit-identical {same}; wave range active {active}",
        hashes[0], right[0], right[1]
    );
    let ok = clean && right[0] && right[1] && same && active;
    let gpu_ok = report(SUITE, "shader_v8_wave_range_gpu", "gpu", "ms", &base, &cand, ok, &format!("4M_lanes_{validated}"));
    assert!(gpu_ok, "wave range benchmark failed its checks");
}

#[test]
#[ignore = "benchmark; see synth_bench"]
fn bench_shader_cache_key() {
    use crate::shader_cache::{key, key_switches};
    header("shader cache key, version alone vs with the program-form switches", None);
    let settings = [64u32, 1_000_000, 0, 4];
    let fixed = |set: Option<(&str, &str)>| {
        let mut bytes = format!("version {}", redhex_shader::TRANSLATOR_VERSION).into_bytes();
        key_switches(&mut bytes, |name| set.filter(|(n, _)| *n == name).map(|(_, v)| std::ffi::OsString::from(v)));
        bytes
    };
    // Sensitivity: each switch, another host shader model, feedback.
    let base = key(&fixed(None), settings, 0x68, false);
    let mut sensitive = base == key(&fixed(None), settings, 0x68, false);
    for set in [("REDHEX_WAVE_RANGE", "0"), ("REDHEX_WAVE_RANGE", "1"), ("REDHEX_HELPER_WAVES", "1"), ("REDHEX_HELPER_WAVES", "0")] {
        sensitive &= base != key(&fixed(Some(set)), settings, 0x68, false);
    }
    for sm in [0x66, 0x67] {
        sensitive &= base != key(&fixed(None), settings, sm, false);
    }
    sensitive &= base != key(&fixed(None), settings, 0x68, true);
    println!("  the key follows REDHEX_WAVE_RANGE, REDHEX_HELPER_WAVES, the host shader model and feedback: {sensitive}");
    const KEYS: u32 = 200_000;
    let plain = format!("version {}", redhex_shader::TRANSLATOR_VERSION).into_bytes();
    let with_switches = fixed(None);
    let (old, new) = alternate(WARM, RUNS, |switches| {
        let bytes = if switches { &with_switches } else { &plain };
        let start = std::time::Instant::now();
        let mut acc = 0u8;
        for i in 0..KEYS {
            acc ^= key(std::hint::black_box(bytes), settings, 0x66 + (i & 3), false)[0];
        }
        std::hint::black_box(acc);
        start.elapsed().as_secs_f64() * 1e9 / f64::from(KEYS)
    });
    assert!(report(SUITE, "shader_cache_key_cpu", "cpu", "ns", &old, &new, sensitive, "version_only_vs_with_key_switches"));
}
