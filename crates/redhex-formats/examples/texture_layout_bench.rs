//! Run with `cargo run --release -p redhex-formats --example texture_layout_bench`.
//!
//! Nanoseconds to make a texture's layout and address one element, over
//! widths that change every call. Each case runs a warm-up pass, then 7
//! samples; it prints the median, the spread ((max - min) / median) and one
//! `BENCH suite=formats` line. The plain cases measure one side (baseline and
//! candidate alike); the XOR cases (`_X`, Series X's pipes) measure the plain
//! mode of their family as the baseline and the XOR mode as the candidate,
//! and check that every XOR address they make lies inside the layout.

use std::hint::black_box;
use std::time::Instant;

use redhex_formats::texture::{Desc, Dimension, Layout, PipeConfig, Swizzle, Texture, TextureDesc};

const CALLS: u64 = 50_000;
const SAMPLES: usize = 7;

/// Median and spread (percent) of `samples`.
fn stats(samples: &[f64]) -> (f64, f64) {
    let mut s = samples.to_vec();
    s.sort_by(f64::total_cmp);
    let median = s[s.len() / 2];
    let spread = if median > 0.0 { (s[s.len() - 1] - s[0]) / median * 100.0 } else { 0.0 };
    (median, spread)
}

fn bench_line(name: &str, baseline: f64, candidate: f64, spread: f64, ok: bool, note: &str) {
    let delta = if baseline > 0.0 { (candidate - baseline) / baseline * 100.0 } else { 0.0 };
    println!(
        "BENCH suite=formats name=layout_{} kind=cpu baseline={baseline:.4} candidate={candidate:.4} unit=ns delta_pct={delta:+.2} spread_pct={spread:.2} ok={ok} note={note}",
        name.replace([' ', '-'], "_")
    );
}

/// The texture path (`Texture::new`, every plane).
fn texture_samples(desc: TextureDesc) -> (Vec<f64>, u64) {
    black_box(Texture::new(black_box(&desc)).unwrap());
    let mut checksum = 0u64;
    let samples = (0..SAMPLES)
        .map(|_| {
            let start = Instant::now();
            for i in 0..CALLS {
                let desc = TextureDesc { width: desc.width + (i % 32) as u32, ..desc };
                let texture = black_box(Texture::new(black_box(&desc)).unwrap());
                let layout = &texture.planes[0].layout;
                checksum = checksum.wrapping_add(texture.size + layout.offset(0, 7, 11, 0).unwrap());
            }
            start.elapsed().as_secs_f64() * 1e9 / CALLS as f64
        })
        .collect();
    (samples, checksum)
}

/// The layout path (`Layout::new`, then `configure_xor` for an XOR mode):
/// BC7, 512 wide. Whether every address stayed inside the layout.
fn layout_samples(swizzle: Swizzle) -> (Vec<f64>, bool) {
    let make = |width: u32| {
        let mut layout = Layout::new(&Desc {
            dimension: Dimension::Tex2d,
            width,
            height: 128,
            depth: 1,
            mips: 1,
            element_bytes: 16,
            block: 4,
            samples: 1,
            swizzle,
        })
        .unwrap();
        layout.configure_xor(PipeConfig::Pipes32Packers8);
        layout
    };
    black_box(make(128));
    let mut inside = true;
    let mut samples = Vec::new();
    for _ in 0..=SAMPLES {
        let start = Instant::now();
        for i in 0..CALLS {
            let layout = black_box(make(128 + (i % 32) as u32));
            let at = layout.offset(0, 7, 11, 0).unwrap();
            inside &= at < layout.size;
        }
        samples.push(start.elapsed().as_secs_f64() * 1e9 / CALLS as f64);
    }
    // The first pass warms up.
    samples.remove(0);
    (samples, inside)
}

fn main() {
    let base = TextureDesc {
        dimension: Dimension::Tex2d,
        width: 512,
        height: 512,
        depth_or_array: 1,
        mips: 0,
        format: 98, // BC7
        samples: 1,
        swizzle: Swizzle::SW_64KB_D,
    };
    let cases = [
        ("BC7 64KB_D", base),
        ("BC1 64KB_S", TextureDesc { format: 71, swizzle: Swizzle::SW_64KB_S, ..base }),
        ("RGBA8 4KB_D", TextureDesc { format: 28, swizzle: Swizzle::SW_4KB_D, ..base }),
        ("R8 64KB_S", TextureDesc { format: 61, swizzle: Swizzle::SW_64KB_S, ..base }),
        (
            "RGBA8 volume 64KB_S",
            TextureDesc {
                dimension: Dimension::Tex3d,
                width: 128,
                height: 128,
                depth_or_array: 64,
                format: 28,
                swizzle: Swizzle::SW_64KB_S,
                ..base
            },
        ),
        ("RGBA8 linear", TextureDesc { format: 28, swizzle: Swizzle::LINEAR, ..base }),
    ];
    let mut ok = true;
    for (name, desc) in cases {
        let (samples, checksum) = texture_samples(desc);
        let (median, spread) = stats(&samples);
        println!("{name:22} {median:8.1} ns/layout  spread {spread:5.1} %  {checksum}");
        bench_line(name, median, median, spread, true, &format!("texture_new_checksum_{checksum}"));
    }
    for (name, plain, xor) in [
        ("BC7 64KB_D_X", Swizzle::SW_64KB_D, Swizzle::SW_64KB_D_X),
        ("BC7 64KB_S_X", Swizzle::SW_64KB_S, Swizzle::SW_64KB_S_X),
    ] {
        let (a, a_inside) = layout_samples(plain);
        let (b, b_inside) = layout_samples(xor);
        let ((ma, sa), (mb, sb)) = (stats(&a), stats(&b));
        let fine = a_inside && b_inside;
        ok &= fine;
        println!("{name:22} {ma:8.1} ns plain  {mb:8.1} ns xor  addresses inside {fine}");
        bench_line(name, ma, mb, sa.max(sb), fine, "plain_vs_xor_layout_and_offset");
    }
    if !ok {
        std::process::exit(1);
    }
}
