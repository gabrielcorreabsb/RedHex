//! End-to-end tests for `ds_permute_b32` (a forward cross-lane scatter) and
//! `ds_nop`: synthetic GFX10 programs lowered to DXIL, validated by `dxil.dll`
//! when present, and run on the host GPU and WARP.
//!
//! The reference project enumerated every SM 6.6 adapter to pick the wave
//! sizes it could run; this base's test host opens one hardware device and
//! WARP (`Host::new`), so a wave size the device does not offer is skipped.

use super::host::{Dispatch, Host, Root, Stride, View};
use super::valu_tests::ONE_AT_A_TIME;
use super::{HostShader, StaticSampler, lower, validator};
use crate::native::{
    ComputeIo, HwStage, NativeProgram, ResourceType, RootParam, RootType, StageIo, UsedResource,
};
use crate::{ShaderError, io, ir, resource, structure};

const S_ENDPGM: u32 = 0xBF81_0000;
const S_WAITCNT_LGKM0: u32 = 0xBF8C_C07F;
const S_WAITCNT_VM0: u32 = 0xBF8C_3F70;

const fn sop1(op: u8, sdst: u8, src0: u8) -> u32 {
    0xBE80_0000 | ((sdst as u32 & 0x7F) << 16) | ((op as u32) << 8) | src0 as u32
}

const fn s_load_dwordx4(dst: u8, base: u8, byte_off: u32) -> [u32; 2] {
    [
        0x3D << 26 | 0x02 << 18 | ((dst as u32) << 6) | (base as u32 >> 1),
        (125 << 25) | (byte_off & 0x1F_FFFF),
    ]
}

const fn vop1(op: u8, vdst: u8, src0: u16) -> u32 {
    0x7E00_0000 | ((vdst as u32) << 17) | ((op as u32) << 9) | (src0 as u32 & 0x1FF)
}

const fn vop2(op: u8, vdst: u8, src0: u16, vsrc1: u8) -> u32 {
    ((op as u32 & 0x3F) << 25)
        | ((vdst as u32) << 17)
        | ((vsrc1 as u32) << 9)
        | (src0 as u32 & 0x1FF)
}

const fn vop3(op: u16, vdst: u8, src0: u16, src1: u16, src2: u16) -> [u32; 2] {
    [
        (0x35 << 26) | ((op as u32 & 0x3FF) << 16) | vdst as u32,
        (src0 as u32 & 0x1FF) | ((src1 as u32 & 0x1FF) << 9) | ((src2 as u32 & 0x1FF) << 18),
    ]
}

/// MUBUF `buffer_load_dwordx2 v[vdata:vdata+1], vaddr, s[srsrc:srsrc+3], 0 offen`.
const fn buffer_load_dwordx2_offen(vdata: u8, vaddr: u8, srsrc: u8) -> [u32; 2] {
    [
        (0x38 << 26) | (0x0D << 18) | (1 << 12),
        (0x80 << 24) | (((srsrc as u32 >> 2) & 0x1F) << 16) | ((vdata as u32) << 8) | vaddr as u32,
    ]
}

/// MUBUF `buffer_store_dword vdata, vaddr, s[srsrc:srsrc+3], 0 offen`.
const fn buffer_store_dword_offen(vdata: u8, vaddr: u8, srsrc: u8) -> [u32; 2] {
    [
        (0x38 << 26) | (0x1C << 18) | (1 << 12),
        (0x80 << 24) | (((srsrc as u32 >> 2) & 0x1F) << 16) | ((vdata as u32) << 8) | vaddr as u32,
    ]
}

const fn ds_nop() -> [u32; 2] {
    [0xD850_0000, 0]
}

const fn ds_permute_b32(vdst: u8, vaddr: u8, vdata: u8, offset: u16) -> [u32; 2] {
    [
        0xDAC8_0000 | offset as u32,
        ((vdst as u32) << 24) | ((vdata as u32) << 8) | vaddr as u32,
    ]
}

const fn sgpr(n: u8) -> u16 {
    n as u16
}

const fn vgpr(n: u8) -> u16 {
    256 + n as u16
}

/// Lowers `native` without validating: `Err` is the refusal's reason.
fn lower_raw(native: &NativeProgram) -> Result<(), String> {
    let p = ir::build(&native.code, native.wave64, native.vgprs).map_err(|e| e.to_string())?;
    let st = structure::structure(&p).map_err(|e| e.to_string())?;
    let res =
        resource::track(&p, &native.layout, native.stage, Some(&st)).map_err(|e| e.to_string())?;
    let io = io::raise(&p, native).map_err(|e| e.to_string())?;
    lower::lower(&lower::Parts {
        native,
        p: &p,
        st: &st,
        io: &io,
        res: &res,
        inputs: Vec::new(),
        outputs: Vec::new(),
        prims: Vec::new(),
        mesh_stride: 0,
    })
    .map(|_| ())
    .map_err(|e| e.to_string())
}

fn lower_native(native: &NativeProgram) -> Result<HostShader, ShaderError> {
    let p = ir::build(&native.code, native.wave64, native.vgprs)?;
    let st = structure::structure(&p)?;
    let res = resource::track(&p, &native.layout, native.stage, Some(&st))?;
    let io = io::raise(&p, native)?;
    let lowered = lower::lower(&lower::Parts {
        native,
        p: &p,
        st: &st,
        io: &io,
        res: &res,
        inputs: Vec::new(),
        outputs: Vec::new(),
        prims: Vec::new(),
        mesh_stride: 0,
    })?;
    let shader = HostShader {
        stage: native.stage,
        dxil: lowered.dxil,
        user_data: lowered.user_data,
        static_samplers: lowered
            .samplers
            .iter()
            .map(|&w| StaticSampler::from_words(w))
            .collect(),
        samplers: lowered.samplers,
        root_cbvs: lowered.root_cbvs,
        root_srvs: lowered.root_srvs,
        root_uavs: lowered.root_uavs,
        root_indexed_views: res.root_indexed_views,
    };
    if let Ok(mut v) = validator::Validator::load(validator::Validator::default_path().as_deref()) {
        v.validate(&mut shader.dxil.clone())
            .expect("DXIL validation failed");
    }
    Ok(shader)
}

/// Builds a compute program with 0 allocated LDS that reads per-lane
/// `(addr, data)` from a raw SRV, sets `v3 = 0xDEAD0000 | lane`, narrows EXEC to
/// the mask in root constants `s0..s1`, runs `ds_nop` then
/// `ds_permute_b32 v3, v1, v2 offset:<offset>`, restores EXEC and stores `v3`.
fn build_permute_cs(wave64: bool, offset: u16) -> HostShader {
    let wave = if wave64 { 64 } else { 32 };
    let mut w = Vec::new();
    w.push(sop1(0x03, 4, 2)); // s_mov_b32 s4, s2
    w.push(sop1(0x03, 5, 0x80)); // s_mov_b32 s5, 0
    w.extend_from_slice(&s_load_dwordx4(8, 4, 0)); // SRV -> s[8:11]
    w.extend_from_slice(&s_load_dwordx4(12, 4, 32)); // UAV -> s[12:15]
    w.push(vop2(0x1A, 4, 128 + 3, 0)); // v_lshlrev_b32 v4, 3, v0
    w.push(vop2(0x1A, 5, 128 + 2, 0)); // v_lshlrev_b32 v5, 2, v0
    w.push(S_WAITCNT_LGKM0);
    w.extend_from_slice(&buffer_load_dwordx2_offen(1, 4, 8));
    w.push(vop2(0x1C, 3, 0xFF, 0)); // v_or_b32 v3, 0xDEAD0000, v0
    w.push(0xDEAD_0000);
    w.push(S_WAITCNT_VM0);
    w.push(vop2(0x1B, 7, 128 + 31, 0)); // v_and_b32 v7, 31, v0
    w.push(vop1(0x01, 6, sgpr(0))); // v_mov_b32 v6, s0
    if wave64 {
        w.push(vop1(0x01, 8, sgpr(1))); // v_mov_b32 v8, s1
        w.extend_from_slice(&vop3(0x0C4, 106, 128 + 32, vgpr(0), 0)); // v_cmp_gt_u32 vcc, 32, v0
        w.extend_from_slice(&vop3(0x101, 6, vgpr(8), vgpr(6), 106)); // v_cndmask_b32 v6, v8, v6, vcc
    }
    w.push(vop2(0x16, 6, vgpr(7), 6)); // v_lshrrev_b32 v6, v7, v6
    w.push(vop2(0x1B, 6, 128 + 1, 6)); // v_and_b32 v6, 1, v6
    if wave64 {
        w.push(sop1(0x04, 20, 0x7E)); // s_mov_b64 s[20:21], exec
        w.push(0x7DAA_0080 | (6 << 9)); // v_cmpx_ne_u32 exec, 0, v6
    } else {
        w.push(sop1(0x03, 20, 0x7E)); // s_mov_b32 s20, exec_lo
        w.push(0x7DAA_0080 | (6 << 9)); // v_cmpx_ne_u32 exec_lo, 0, v6
    }
    w.extend_from_slice(&ds_nop());
    w.extend_from_slice(&ds_permute_b32(3, 1, 2, offset));
    w.push(S_WAITCNT_LGKM0);
    if wave64 {
        w.push(sop1(0x04, 0x7E, 20)); // s_mov_b64 exec, s[20:21]
    } else {
        w.push(sop1(0x03, 0x7E, 20)); // s_mov_b32 exec_lo, s20
    }
    w.extend_from_slice(&buffer_store_dword_offen(3, 5, 12));
    w.push(S_ENDPGM);

    let range = |kind, table_offset_dwords| UsedResource {
        kind,
        root: RootType::Table,
        table_offset_dwords,
        lower_bound: 0,
        stride: 0,
        dwords: 4,
        user_data: 2,
        slot: 1,
    };
    let native = NativeProgram {
        stage: HwStage::Cs,
        wave64,
        vgprs: 16,
        layout: vec![
            RootParam {
                root: RootType::Constants,
                table_offset_dwords: 0,
                sgprs: 2,
                base_register: 0,
                user_data: 0,
                slot: 0,
            },
            RootParam {
                root: RootType::Table,
                table_offset_dwords: 0,
                sgprs: 1,
                base_register: 0,
                user_data: 2,
                slot: 1,
            },
        ],
        used: vec![range(ResourceType::Srv, 0), range(ResourceType::Uav, 8)],
        io: StageIo::Cs(ComputeIo {
            // USER_SGPR_COUNT = 3 (s0, s1, s2), LDS_SIZE = 0.
            rsrc2: 3 << 1,
            threads: [wave, 1, 1],
        }),
        code: w.iter().flat_map(|x| x.to_le_bytes()).collect(),
    };
    lower_native(&native).expect("lower permute compute shader")
}

/// The RDNA2 model of `ds_permute_b32` per 32-lane half: each active lane
/// scatters `data` to `((addr + offset) >> 2) & 31` of its half; a lane no
/// active writer targets keeps 0. Collisions accept any of the writers.
fn check_permute_result(
    label: &str,
    case: &str,
    wave: usize,
    offset: u16,
    active_mask: u64,
    inputs: &[(u32, u32)],
    got: &[u32],
) {
    assert_eq!(got.len(), wave);
    for (me, &got_val) in got.iter().enumerate() {
        if (active_mask >> me) & 1 == 0 {
            let sentinel = 0xDEAD_0000 | me as u32;
            assert_eq!(got_val, sentinel, "{label} [{case}] inactive lane {me}");
            continue;
        }
        let half = me & !31;
        let mut writers = Vec::new();
        for k in 0..32 {
            let src = half + k;
            if (active_mask >> src) & 1 == 0 {
                continue;
            }
            let (addr, data) = inputs[src];
            let target = half | (((addr.wrapping_add(u32::from(offset)) >> 2) & 31) as usize);
            if target == me {
                writers.push(data);
            }
        }
        if writers.is_empty() {
            assert_eq!(got_val, 0, "{label} [{case}] unwritten lane {me}");
        } else {
            assert!(
                writers.contains(&got_val),
                "{label} [{case}] lane {me}: got {got_val:#010x}, want one of {writers:#010x?}",
            );
        }
    }
}

type PermuteCase<'a> = (&'a str, u64, Vec<(u32, u32)>);

fn run_permute_cases(wave64: bool, offset: u16, cases: &[PermuteCase<'_>]) {
    let wave = if wave64 { 64u32 } else { 32 };
    let shader = build_permute_cs(wave64, offset);
    let _guard = ONE_AT_A_TIME.lock().unwrap_or_else(|e| e.into_inner());
    let mut ran = 0usize;
    for (label, warp) in [("hardware", false), ("warp", true)] {
        let Ok(host) = Host::new(warp) else {
            continue;
        };
        // A wave size the device does not offer cannot build a pipeline.
        let mut waves =
            windows::Win32::Graphics::Direct3D12::D3D12_FEATURE_DATA_D3D12_OPTIONS1::default();
        // SAFETY: the output points at a feature structure of the specified size.
        let sizes = unsafe {
            host.device.CheckFeatureSupport(
                windows::Win32::Graphics::Direct3D12::D3D12_FEATURE_D3D12_OPTIONS1,
                (&raw mut waves).cast(),
                size_of_val(&waves) as u32,
            )
        }
        .map(|()| (waves.WaveLaneCountMin, waves.WaveLaneCountMax));
        match sizes {
            Ok((min, max)) if min <= wave && wave <= max => {}
            _ => {
                eprintln!("{label}: no Wave{wave}; skipped");
                continue;
            }
        }
        let (root, pso) = host
            .compute_pipeline(&shader)
            .unwrap_or_else(|e| panic!("{label} (wave{wave}): pipeline failed: {e}"));
        for (case, mask, inputs) in cases {
            let srv_words: Vec<u32> = inputs.iter().flat_map(|&(a, d)| [a, d]).collect();
            let views = [
                View::Buffer {
                    data: &srv_words,
                    stride: Stride::Raw,
                },
                View::RawUav(wave),
            ];
            let mut ud = vec![0u32; shader.user_data_dwords().max(1) as usize];
            for u in &shader.user_data {
                ud[u.index as usize] = match u.root {
                    RootType::Constants if u.index == 0 => *mask as u32,
                    RootType::Constants => (*mask >> 32) as u32,
                    RootType::Table => 0,
                    other => panic!("unexpected user data {other:?}"),
                };
            }
            let out = host
                .dispatch(
                    &root,
                    &pso,
                    &Dispatch {
                        roots: vec![(0, Root::Constants(ud))],
                        views: &views,
                        samplers: &[],
                        groups: [1, 1, 1],
                    },
                )
                .unwrap_or_else(|e| panic!("{label} [{case}]: dispatch failed: {e}"));
            check_permute_result(label, case, wave as usize, offset, *mask, inputs, &out[0]);
        }
        ran += 1;
    }
    assert!(ran > 0, "neither a Wave{wave} device nor WARP");
}

#[test]
fn ds_permute_b32_wave32_bijection_partial_exec_and_collisions() {
    let offset = 24u16; // +6 dwords
    let full = u32::MAX as u64;
    // A full-wave bijection with unaligned low bits and wrap past 32 dwords:
    // lane `i` scatters to `(7 * i + 6 + 9) mod 32` (7 is odd, so 1:1).
    let bijective: Vec<(u32, u32)> = (0..32u32)
        .map(|i| (((7 * i + 9 + 64) * 4) + (i & 3), 0x1000_0000 | (i + 1)))
        .collect();

    let mut partial_mask = 0u64;
    for l in (0..24).step_by(2) {
        partial_mask |= 1u64 << l;
    }
    partial_mask |= 1u64 << 25;

    let addr_for_target = |target: u32| ((target + 32 - 6) * 4) + 2;
    let mut partial_inputs = vec![(addr_for_target(22), 0u32); 32];
    for (l, slot) in partial_inputs.iter_mut().enumerate() {
        *slot = (addr_for_target(22), 0x2000_0000 | l as u32);
    }
    // Inactive lane 1 targets active lane 0: ignored. Active lane 2 targets
    // inactive lane 3: lane 3 keeps its sentinel. Active 4 and 20 both target
    // lane 8 (collision), and inactive 13 targets it too but never wins.
    partial_inputs[1] = (addr_for_target(0), 0xBAD0_0001);
    partial_inputs[2] = (addr_for_target(3), 0xABCD_0002);
    partial_inputs[4] = (addr_for_target(8), 0xCAFE_0004);
    partial_inputs[13] = (addr_for_target(8), 0xBAD0_000D);
    partial_inputs[20] = (addr_for_target(8), 0xCAFE_0014);
    partial_inputs[25] = (addr_for_target(10), 0xBEEF_0019);

    run_permute_cases(
        false,
        offset,
        &[
            ("wave32_bijective", full, bijective),
            ("wave32_partial_exec", partial_mask, partial_inputs),
        ],
    );
}

#[test]
fn ds_permute_b32_wave64_stays_within_32_lane_halves() {
    let offset = 12u16; // +3 dwords
    let full64 = u64::MAX;
    // Point each lane's raw dword index into the OTHER half; the modulo-32
    // masking must keep every scatter inside its own half.
    let half_isolated: Vec<(u32, u32)> = (0..64u32)
        .map(|i| {
            let in_half = i & 31;
            let dst_in_half = (5 * in_half + 11) & 31;
            let raw_dword = ((dst_in_half + 32 - 3) & 31) ^ ((i < 32) as u32 * 32);
            (raw_dword * 4 + 1, 0x5000_0000 | (i << 8) | dst_in_half)
        })
        .collect();

    let partial64: u64 = 0x5555_AAAA_3333_CCCC;
    let partial_inputs: Vec<(u32, u32)> = (0..64u32)
        .map(|i| {
            let dst_in_half = (3 * i + 7) & 31;
            let raw_dword = dst_in_half + 64 - 3;
            (raw_dword * 4 + 3, 0x6000_0000 | i)
        })
        .collect();

    run_permute_cases(
        true,
        offset,
        &[
            ("wave64_half_isolation", full64, half_isolated),
            ("wave64_partial_exec", partial64, partial_inputs),
        ],
    );
}

#[test]
fn ds_nop_executes_without_lds_on_hardware_and_warp() {
    let mut w = Vec::new();
    w.push(sop1(0x03, 4, 0)); // s_mov_b32 s4, s0
    w.push(sop1(0x03, 5, 0x80)); // s_mov_b32 s5, 0
    w.extend_from_slice(&s_load_dwordx4(8, 4, 0)); // UAV -> s[8:11]
    w.push(vop2(0x1A, 1, 128 + 2, 0)); // v_lshlrev_b32 v1, 2, v0
    w.push(vop2(0x1C, 2, 0xFF, 0)); // v_or_b32 v2, 0x5AFE0000, v0
    w.push(0x5AFE_0000);
    w.extend_from_slice(&ds_nop());
    w.push(S_WAITCNT_LGKM0);
    w.extend_from_slice(&buffer_store_dword_offen(2, 1, 8));
    w.push(S_ENDPGM);
    let native = NativeProgram {
        stage: HwStage::Cs,
        wave64: false,
        vgprs: 4,
        layout: vec![RootParam {
            root: RootType::Table,
            table_offset_dwords: 0,
            sgprs: 1,
            base_register: 0,
            user_data: 0,
            slot: 0,
        }],
        used: vec![UsedResource {
            kind: ResourceType::Uav,
            root: RootType::Table,
            table_offset_dwords: 0,
            lower_bound: 0,
            stride: 0,
            dwords: 4,
            user_data: 0,
            slot: 0,
        }],
        io: StageIo::Cs(ComputeIo {
            // LDS_SIZE = 0: the program needs none for `ds_nop`.
            rsrc2: 1 << 1,
            threads: [32, 1, 1],
        }),
        code: w.iter().flat_map(|x| x.to_le_bytes()).collect(),
    };
    let shader = lower_native(&native).expect("ds_nop lowers without LDS");
    let _guard = ONE_AT_A_TIME.lock().unwrap_or_else(|e| e.into_inner());
    let mut ran = 0;
    for (label, warp) in [("hardware", false), ("warp", true)] {
        let Ok(host) = Host::new(warp) else {
            continue;
        };
        let (root, pso) = host.compute_pipeline(&shader).expect("pipeline");
        let out = host
            .dispatch(
                &root,
                &pso,
                &Dispatch {
                    roots: vec![(
                        0,
                        Root::Constants(vec![0; shader.user_data_dwords().max(1) as usize]),
                    )],
                    views: &[View::RawUav(32)],
                    samplers: &[],
                    groups: [1, 1, 1],
                },
            )
            .unwrap_or_else(|e| panic!("{label}: dispatch failed: {e}"));
        for (lane, &got) in out[0].iter().enumerate() {
            assert_eq!(got, 0x5AFE_0000 | lane as u32, "{label} lane {lane}");
        }
        ran += 1;
    }
    assert!(ran > 0, "neither a device nor WARP");
}

#[test]
fn ds_permute_b32_lowers_in_a_pixel_program() {
    // A pixel program's lanes match the console's within a quad only; the
    // permute still lowers (each quad's wave read is the host's).
    let mut w = Vec::new();
    w.extend_from_slice(&ds_permute_b32(3, 1, 2, 0));
    w.push(S_ENDPGM);
    let native = NativeProgram {
        stage: HwStage::Ps,
        wave64: false,
        vgprs: 4,
        layout: vec![],
        used: vec![],
        io: StageIo::Ps {
            inputs: vec![],
            input_addr: 0,
            db_shader_control: 0,
            patches: vec![],
        },
        code: w.iter().flat_map(|x| x.to_le_bytes()).collect(),
    };
    assert!(lower_raw(&native).is_ok());
}
