//! Packed texel offsets of synthetic 3D samples: RDNA 2 ISA section 8.2.5
//! places signed six-bit X/Y/Z offsets in one whole VGPR, including when the
//! coordinates use A16 (`Lower::image`, the `_o` forms). These check the DXIL
//! the sample calls carry; the on-card run needs a 3D texture view, which
//! `emit::host::View` does not offer here.

use super::tests::INSPECT_OFFSETS;
use super::tests::{S_ENDPGM, lower_with, root};
use crate::native::{HwStage, RootType};
use crate::{ir, structure};

/// A sample whose packed offset comes from s2 (a root constant), or from
/// an instruction literal for the pixel shader's immediate-offset path.
/// Coordinates are independent constants; storing the sampled value keeps
/// the image access live without depending on a GPU or texture contents.
fn lower_sample_offsets(dim: u32, a16: bool, offset: Option<u32>) {
    let mut words = vec![
        0xBE84_0300,
        0xBE85_0380, // s[4:5] = texture/output table at s0
        0xBE86_0301,
        0xBE87_0380, // s[6:7] = sampler table at s1
        0xF40C_0202,
        0xFA00_0000, // texture descriptor to s[8:15]
        0xF408_0403,
        0xFA00_0000, // sampler descriptor to s[16:19]
        0xF408_0502,
        0xFA00_0040, // output descriptor to s[20:23]
    ];
    match offset {
        Some(word) => words.extend([0x7E00_02FF, word]), // v_mov_b32 v0, literal
        None => words.push(0x7E00_0202),                 // v_mov_b32 v0, s2
    }
    for reg in 1..=3u32 {
        // A16 packs two half coordinates per VGPR, after the whole offset word.
        let coords = if a16 { 0x3800_3800 } else { 0.5f32.to_bits() };
        words.extend([0x7E00_02FF | reg << 17, coords]);
    }
    words.extend([
        0xF000_0100 | 0x37 << 18 | dim << 3,
        0x0082_0A00 | u32::from(a16) << 30, // image_sample_lz_o v10, v0..., s8, s16
        0xE070_0000,
        0x8005_0A00, // buffer_store_dword v10, off, s[20:23], 0
        S_ENDPGM,
    ]);
    let (mut layout, used) = super::tests::texture_and_uav_tables();
    layout.push(root(RootType::Constants, 2, 2));
    lower_with(&words, layout, used).unwrap();
    assert!(INSPECT_OFFSETS.get().is_none());
}

fn inspect_computed_sample_offsets(m: &super::super::bitcode::Module, spatial: usize) {
    let samples: Vec<_> = m.call_args("dx.op.sampleLevel.f32").collect();
    assert_eq!(samples.len(), 1);
    let args = samples[0];
    // All three signed six-bit fields, including the limits, remain
    // independent. Reserved bits in each byte and bits 24..31 are ignored.
    for (packed, expected) in [
        (0x0000_0000u32, [0i64, 0, 0]),
        (0x003F_201F, [31, -32, -1]),
        (0x001F_3F20, [-32, -1, 31]),
        (0x0020_1F3F, [-1, 31, -32]),
        (0xFFFD_C2DD, [29, 2, -3]),
    ] {
        for (axis, &want) in expected.iter().enumerate().take(spatial) {
            assert_eq!(
                m.address_value(args[7 + axis], &[0, 0, packed]),
                Some(want as u32),
                "offset axis {axis}, packed {packed:#010x}",
            );
        }
        for &unused in &args[7 + spatial..10] {
            // An unused integer constant here is undef, rather than a
            // zero offset applied to an array slice or absent dimension.
            assert!(matches!(unused, super::super::bitcode::V::Const(_)));
            assert_eq!(m.int_value(unused), None);
        }
    }
}

#[test]
fn computed_3d_sample_offsets_keep_all_three_signed_fields() {
    for a16 in [false, true] {
        INSPECT_OFFSETS.set(Some(|m| inspect_computed_sample_offsets(m, 3)));
        lower_sample_offsets(2, a16, None);
    }
}

#[test]
fn sample_offsets_do_not_apply_to_array_slices() {
    for a16 in [false, true] {
        INSPECT_OFFSETS.set(Some(|m| inspect_computed_sample_offsets(m, 1)));
        lower_sample_offsets(4, a16, None);
        INSPECT_OFFSETS.set(Some(|m| inspect_computed_sample_offsets(m, 2)));
        lower_sample_offsets(5, a16, None);
    }
}

#[test]
fn pixel_3d_sample_offsets_make_all_three_in_range_fields_immediate() {
    for a16 in [false, true] {
        INSPECT_OFFSETS.set(Some(|m| {
            let samples: Vec<_> = m.call_args("dx.op.sample.f32").collect();
            assert_eq!(samples.len(), 1);
            let offsets: Vec<_> = samples[0][7..10].iter().map(|&v| m.int_value(v)).collect();
            assert_eq!(offsets, [Some(-3), Some(2), Some(-1)]);
        }));
        lower_pixel_sample_offsets(a16);
    }
}

/// [`lower_sample_offsets`] for a pixel program's immediate-offset path.
fn lower_pixel_sample_offsets(a16: bool) {
    use super::tests::{TestParts as Parts, lower_test as lower};
    use crate::native::{NativeProgram, StageIo};
    use crate::{io, resource};
    let mut words = vec![
        0xBE84_0300,
        0xBE85_0380,
        0xBE86_0301,
        0xBE87_0380,
        0xF40C_0202,
        0xFA00_0000,
        0xF408_0403,
        0xFA00_0000,
        0xF408_0502,
        0xFA00_0040,
        0x7E00_02FF,
        0x003F_023D, // v_mov_b32 v0, literal offsets
    ];
    for reg in 1..=3u32 {
        let coords = if a16 { 0x3800_3800 } else { 0.5f32.to_bits() };
        words.extend([0x7E00_02FF | reg << 17, coords]);
    }
    words.extend([
        0xF000_0100 | 0x30 << 18 | 2 << 3,
        0x0082_0A00 | u32::from(a16) << 30, // image_sample_o v10, v0..., s8, s16
        0xE070_0000,
        0x8005_0A00,
        S_ENDPGM,
    ]);
    let (mut layout, used) = super::tests::texture_and_uav_tables();
    layout.push(root(RootType::Constants, 2, 2));
    let native = NativeProgram {
        stage: HwStage::Ps,
        wave64: false,
        vgprs: 16,
        layout,
        used,
        io: StageIo::Ps {
            inputs: vec![],
            input_addr: 0,
            db_shader_control: 0,
            patches: vec![],
        },
        code: words.into_iter().flat_map(u32::to_le_bytes).collect(),
    };
    let p = ir::build(&native.code, false, 16).unwrap();
    let st = structure::structure(&p).unwrap();
    let res = resource::track(&p, &native.layout, native.stage, Some(&st)).unwrap();
    let io = io::raise(&p, &native).unwrap();
    lower(&Parts {
        native: &native,
        p: &p,
        st: &st,
        io: &io,
        res: &res,
        inputs: vec![],
        outputs: vec![],
        prims: vec![],
        mesh_stride: 0,
    })
    .unwrap();
    assert!(INSPECT_OFFSETS.get().is_none());
}
