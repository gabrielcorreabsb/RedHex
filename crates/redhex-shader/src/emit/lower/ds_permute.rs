//! `ds_permute_b32` (a forward cross-lane scatter) and `ds_nop`: RDNA2 ISA
//! section 10.4.4 has the permute run within each 32-lane half of a wave (in
//! Wave64 mode, halves 0..31 and 32..63 independently), so on a native Wave64
//! host the console's lane numbers are kept and on two host waves of 32 the
//! halves are the host waves. Moved out of `lower.rs`, which is at the
//! policy's size cap.

use super::super::bitcode::{Attr, Bin, V, pred};
use super::Lower;
use crate::gfx10::Operand;
use crate::ir::{Inst, Reg};

/// A lowering refusal.
type Why = &'static str;

impl Lower<'_> {
    /// `ds_permute_b32 v[dst], v[addr], v[data] offset:n`: each active lane
    /// sends `data` to the lane its address plus the offset names in dwords,
    /// within its 32-lane half; 0 where no active lane sends.
    pub(super) fn ds_permute(
        &mut self,
        inst: &Inst,
        addr: Option<&Operand>,
        data: &[Operand],
        offset: u32,
        guard: Option<V>,
        dst: Option<u8>,
    ) -> Result<(), Why> {
        self.cross_lane(false)?;
        let a = self.vgprs(inst, addr.ok_or("a permute address")?, 1)?[0];
        let x = self.vgprs(inst, data.first().ok_or("a permute source")?, 1)?[0];
        let me = self.lane_index();
        let c = self.cur;
        let k = |l: &mut Self, v: u32| l.s.m.i32(v);
        let (o, two, k31, z) = (k(self, offset), k(self, 2), k(self, 31), k(self, 0));
        let at = self.s.m.bin(c, Bin::Add, a, o);
        let to = self.s.m.bin(c, Bin::LShr, at, two);
        let mut to = self.s.m.bin(c, Bin::And, to, k31);
        let host_wave64 = self.s.wave_size == Some(64);
        if host_wave64 {
            let hi = k(self, !31);
            let base = self.s.m.bin(c, Bin::And, me, hi);
            to = self.s.m.bin(c, Bin::Or, base, to);
        }
        let on = guard.unwrap_or_else(|| self.s.m.bool(true));
        let i32t = self.s.t.i32;
        let four = self.s.m.named_struct("dx.types.fouri32", vec![i32t; 4]);
        let ballot = self
            .s
            .op(c, "waveActiveBallot", Attr::NoUnwind, four, 116, &[on]);
        let (lo, hi) = (
            self.s.m.extract(c, ballot, 0),
            self.s.m.extract(c, ballot, 1),
        );
        let off = self.s.m.bool(false);
        let mut r = z;
        let lanes = if host_wave64 { 64 } else { 32 };
        for src in 0..lanes {
            let ks = k(self, src);
            let word = if src < 32 { lo } else { hi };
            let bit = k(self, 1u32 << (src & 31));
            let m = self.s.m.bin(c, Bin::And, word, bit);
            let running = self.s.m.cmp(c, pred::NE, m, z);
            let t = self.read_lane(to, ks);
            let v = self.read_lane(x, ks);
            let eq = self.s.m.cmp(c, pred::EQ, t, me);
            let hit = self.s.m.select(c, running, eq, off);
            r = self.s.m.select(c, hit, v, r);
        }
        let reg = dst.ok_or("a permute result")?;
        self.write(inst, Reg::V(reg), r, guard);
        Ok(())
    }
}
