//! Planning input interpolation modes before any read is emitted: which
//! inputs the program reads both at center and at centroid
//! (`Lower::plan_interp_modes`), so the mixed ones are declared at center and
//! their centroid reads go through `dx.op.evalCentroid`. Moved out of
//! `lower.rs`, which is near the policy's size cap.

use super::super::bitcode::{Attr, Cast, V};
use super::Lower;
use super::{input_packs, interp_mode, packed_half};
use crate::io::{Attribute, Interp};
use crate::ir::Inst;
use crate::native::StageIo;

impl Lower<'_> {
    /// Notes which inputs are read both at center and at centroid, before any
    /// of them is emitted: those are declared at center in the signature and
    /// their centroid reads become `evalCentroid` calls
    /// ([`Self::centroid_inputs`]).
    pub(super) fn plan_interp_modes(&mut self) {
        if self.interps.is_empty() {
            return;
        }
        let mut modes = vec![0u8; self.s.inputs.len()];
        for &((b, i), ref interp) in &self.x.io.interps {
            if self.block[b].is_none()
                || self.sections.get(&b).is_some_and(|sections| {
                    sections.iter().any(|(&start, s)| start < i && i < s.end)
                })
            {
                continue;
            }
            let (attribute, mode) = match *interp {
                Interp::Interpolated {
                    attribute,
                    barycentric,
                    ..
                } => {
                    if self.per_vertex(attribute.row) {
                        (attribute, 1)
                    } else if let Some(mode) = interp_mode(barycentric) {
                        (attribute, mode)
                    } else {
                        continue;
                    }
                }
                Interp::Vertex {
                    attribute,
                    vertex: 2,
                } => (attribute, 1),
                Interp::Vertex { attribute, .. } if self.interpolated(attribute.row) => {
                    (attribute, 1)
                }
                Interp::Weighted { attribute } => (attribute, 1),
                Interp::Vertex { .. } => continue,
            };
            for (row, ch) in self
                .interp_planned_channels(&self.x.p.blocks[b].insts[i], attribute, mode)
                .into_iter()
                .flatten()
            {
                if let Some((id, _)) = self.find_input(row, ch) {
                    modes[id] |= 1 << mode;
                }
            }
        }
        // Declare a mixed float input at center before emitting any of its reads.
        for (id, (e, modes)) in self.s.inputs.iter_mut().zip(modes).enumerate() {
            if e.comp == 9 {
                e.interp = match modes {
                    m if m == (1 << 2 | 1 << 3) => 2,
                    m if m == (1 << 4 | 1 << 5) => 4,
                    _ => continue,
                };
                self.centroid_inputs.insert(id);
            }
        }
    }

    /// The input channels `inst` reads for `attribute` in interpolation
    /// `mode`, as (row, channel) pairs.
    fn interp_planned_channels(
        &self,
        inst: &Inst,
        attribute: Attribute,
        mode: u8,
    ) -> [Option<(u8, u8)>; 2] {
        let packing = match &self.x.native.io {
            StageIo::Ps { inputs, .. } => inputs
                .iter()
                .find(|i| i.row == attribute.row && i.fp16)
                .map(|i| {
                    let packs = if i.pack2 {
                        input_packs(&self.x.native.io, &self.s.inputs)
                    } else {
                        Vec::new()
                    };
                    (i.pack2, packs)
                }),
            _ => None,
        };
        let f16 = inst.name().ends_with("_f16");
        let Some((pack2, packs)) = packing else {
            return if f16 || attribute.high {
                [None, None]
            } else {
                [Some((attribute.row, attribute.channel)), None]
            };
        };
        let half = |h: u8| {
            if pack2 {
                packed_half(&self.s.inputs, &packs, attribute.row, h)
            } else {
                h.is_multiple_of(2).then_some((attribute.row, h / 2))
            }
        };
        let h = 2 * attribute.channel;
        if f16 {
            [half(h + u8::from(attribute.high)), None]
        } else if mode == 1 {
            [half(h), half(h + 1)]
        } else {
            [None, None]
        }
    }
}

/// The centroid read of an input the signature declares at center
/// ([`Lower::centroid_inputs`]): `dx.op.evalCentroid` for `id`'s channel
/// `col`, as raw bits. Nothing is read by it; the host evaluates it.
pub(super) fn eval_centroid(l: &mut Lower<'_>, id: usize, col: u8) -> V {
    let entry = l.s.entry;
    let args = [l.s.m.i32(id as u32), l.s.m.i32(0), l.s.m.i8(col)];
    let v = l.s.op(
        entry,
        "evalCentroid.f32",
        Attr::ReadNone,
        l.s.t.f32,
        89,
        &args,
    );
    l.s.m.cast(entry, Cast::Bitcast, v, l.s.t.i32)
}
