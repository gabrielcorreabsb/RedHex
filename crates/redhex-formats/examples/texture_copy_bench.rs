//! Run with `cargo run --release -p redhex-formats --example texture_copy_bench`.
//! The elapsed time is for a complete mip chain, including its smallest tails.
//!
//! Baseline: an element-by-element copy through `Layout::offset`. Candidate:
//! `Layout::detile`. Both must leave the same bytes (FNV-1a of every mip);
//! the XOR modes (`_X`) are addressed for Series X's pipes. The title memory
//! is synthetic, made here. Each case runs 2 warm-up passes, then 7 samples
//! that alternate which side goes first; it prints its median, the spread
//! ((max - min) / median) and one `BENCH suite=formats` line, and the run
//! exits 1 if any case's bytes differ.

use std::hint::black_box;
use std::time::Instant;

use redhex_formats::texture::{Desc, Dimension, Layout, PipeConfig, Swizzle};

const WARM: usize = 2;
const SAMPLES: usize = 7;

fn fnv(bytes: impl IntoIterator<Item = u8>) -> u64 {
    bytes.into_iter().fold(0xcbf2_9ce4_8422_2325u64, |h, v| (h ^ u64::from(v)).wrapping_mul(0x0000_0100_0000_01b3))
}

/// Median and spread (percent) of `samples`.
fn stats(samples: &[f64]) -> (f64, f64) {
    let mut s = samples.to_vec();
    s.sort_by(f64::total_cmp);
    let median = s[s.len() / 2];
    let spread = if median > 0.0 { (s[s.len() - 1] - s[0]) / median * 100.0 } else { 0.0 };
    (median, spread)
}

fn measure(name: &str, width: u32, block: u32, bpe: u32, swizzle: Swizzle, iterations: usize) -> bool {
    let height = width * 3 / 4 + 1;
    let mut layout = Layout::new(&Desc {
        dimension: Dimension::Tex2d,
        width,
        height,
        depth: 1,
        mips: width.ilog2() + 1,
        element_bytes: bpe,
        block,
        samples: 1,
        swizzle,
    })
    .unwrap();
    layout.configure_xor(PipeConfig::Pipes32Packers8);
    assert!(layout.addressable(), "{name}: the layout has addresses");
    let title: Vec<u8> = (0..layout.size as usize).map(|i| (i.wrapping_mul(2654435761) >> 13) as u8).collect();
    let pitches: Vec<_> = layout.mips.iter().map(|m| (m.width as usize * bpe as usize).next_multiple_of(256)).collect();
    let fresh = || -> Vec<Vec<u8>> {
        layout.mips.iter().zip(&pitches).map(|(m, pitch)| vec![0x29; m.height as usize * pitch]).collect()
    };
    let (mut naive, mut fast) = (fresh(), fresh());
    let bpe = bpe as usize;
    let by_offset = |out: &mut Vec<Vec<u8>>| {
        for (i, (output, &pitch)) in out.iter_mut().zip(&pitches).enumerate() {
            let m = &layout.mips[i];
            for y in 0..m.height {
                for x in 0..m.width {
                    let from = layout.offset(i as u32, x, y, 0).unwrap() as usize;
                    let to = y as usize * pitch + x as usize * bpe;
                    output[to..to + bpe].copy_from_slice(&black_box(&title)[from..from + bpe]);
                }
            }
        }
    };
    let detile = |out: &mut Vec<Vec<u8>>| {
        for (i, (output, &pitch)) in out.iter_mut().zip(&pitches).enumerate() {
            let plane = output.len();
            layout.detile(black_box(&title), i as u32, 0, black_box(output), pitch, plane).unwrap();
        }
    };
    let mut time = |candidate: bool| -> f64 {
        let start = Instant::now();
        for _ in 0..iterations {
            if candidate {
                detile(&mut fast);
            } else {
                by_offset(&mut naive);
            }
        }
        start.elapsed().as_secs_f64() * 1e6 / iterations as f64
    };
    for _ in 0..WARM {
        time(false);
        time(true);
    }
    let (mut base, mut cand) = (Vec::new(), Vec::new());
    for run in 0..SAMPLES {
        for candidate in [run % 2 == 1, run % 2 == 0] {
            let us = time(candidate);
            if candidate { cand.push(us) } else { base.push(us) }
        }
    }
    let (h0, h1) = (fnv(naive.iter().flatten().copied()), fnv(fast.iter().flatten().copied()));
    let ok = h0 == h1;
    let ((b, s0), (c, s1)) = (stats(&base), stats(&cand));
    let delta = if b > 0.0 { (c - b) / b * 100.0 } else { 0.0 };
    println!("{name:22} offset {b:10.3} us  detile {c:10.3} us  {h1:016x} {}", if ok { "same bytes" } else { "BYTES DIFFER" });
    println!(
        "BENCH suite=formats name=detile_{} kind=cpu baseline={b:.4} candidate={c:.4} unit=us delta_pct={delta:+.2} spread_pct={:.2} ok={ok} note=offset_walk_vs_detile_fnv_{h1:016x}",
        name.replace(['-', ' '], "_"),
        s0.max(s1)
    );
    ok
}

fn main() {
    let cases = [
        ("BC7-64", 64, 4, 16, Swizzle::SW_64KB_D, 10000),
        ("BC7-256", 256, 4, 16, Swizzle::SW_64KB_D, 1200),
        ("BC7-1024", 1024, 4, 16, Swizzle::SW_64KB_D, 140),
        ("RGBA-257", 257, 1, 4, Swizzle::SW_64KB_D, 600),
        ("BC7-256 SW_64KB_D_X", 256, 4, 16, Swizzle::SW_64KB_D_X, 1200),
        ("BC7-256 SW_64KB_S_X", 256, 4, 16, Swizzle::SW_64KB_S_X, 1200),
        ("BC7-1024 SW_64KB_D_X", 1024, 4, 16, Swizzle::SW_64KB_D_X, 140),
        ("BC7-1024 SW_64KB_S_X", 1024, 4, 16, Swizzle::SW_64KB_S_X, 140),
    ];
    let mut ok = true;
    for (name, width, block, bpe, swizzle, iterations) in cases {
        // The element walk is far slower: fewer rounds keep the run short.
        ok &= measure(name, width, block, bpe, swizzle, (iterations / 20).max(4));
    }
    if !ok {
        std::process::exit(1);
    }
}
