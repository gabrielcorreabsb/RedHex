//! Native 2560x1440 SDR output for the verified retail build (`REDHEX_NATIVE_1440P=1`
//! or `REDHEX_RENDER_1080P=1` for a 1920x1080 scene scaled to 1440p).
//!
//! Keeps the legacy UI layout flag and size as Series S configures them so the HUD,
//! minimap, and pause map lay out on the 3840x2160 canvas they are authored for and
//! scale onto 2560x1440 targets without running a 4K upscale pass. Every patched site
//! is checked against its expected retail bytes/hash before any byte is modified; a
//! mismatch refuses the entire feature without partial writes.
//!
//! Ported from eikkapine/jaxe, snapshot amd 09023980, `native_1440p.rs`.

use anyhow::{Context, Result, ensure};
use redhex_loader::PreparedImage;

use super::fsr_4k::{FsrPreset as Mode, RETAIL_BUILD};

/// Whether `bytes` match the expected BLAKE3 digest `hash` (hex).
fn same(bytes: &[u8], hash: &str) -> bool {
    blake3::hash(bytes).to_hex().as_str() == hash
}

const DEFAULT: (u32, u32) = (2560, 1440);

fn usable((w, h): (u32, u32)) -> bool {
    (1280..=7680).contains(&w) && (720..=4320).contains(&h) && w.is_multiple_of(8) && h.is_multiple_of(8)
}

/// Computes the 1440p-tall output size matching a monitor of `w` by `h` pixels
/// (pure helper; defaults to 2560x1440 on 16:9, below 1440 lines, or taller displays).
#[allow(dead_code)]
pub(super) fn for_monitor((w, h): (u32, u32)) -> (u32, u32) {
    if w == 0 || h == 0 {
        return DEFAULT;
    }
    if (u64::from(w) * 9).abs_diff(u64::from(h) * 16) * 100 <= u64::from(h) * 16 {
        return DEFAULT;
    }
    if h < DEFAULT.1 || u64::from(w) * 9 < u64::from(h) * 16 {
        return DEFAULT;
    }
    let height = h.min(DEFAULT.1) / 8 * 8;
    let width = (u64::from(height) * u64::from(w) / u64::from(h)) as u32 / 8 * 8;
    let size = (width.min(7680), height);
    if usable(size) { size } else { DEFAULT }
}

pub(super) const fn width() -> u32 {
    DEFAULT.0
}

pub(super) const fn height() -> u32 {
    DEFAULT.1
}

const SDR_MODE: u32 = 0x0615_c100;
const STOCK_SDR_MODE: &str = "abfb5438d8153b6a0b8d08f33f4f0066e5383925b55aacc5f669131f3f51d4cf";
const LEGACY_UI_WIDTH: u32 = 3840;
const LEGACY_UI_HEIGHT: u32 = 2160;
/// UI pool size immediate for Series X in the retail build.
const UI_POOL: u32 = 0x0247_ad4a;
/// UI pool size immediate for Series S in the retail build.
const UI_POOL_S: u32 = 0x0247_ad45;
/// Temporal scene scale constant in the retail build.
const TEMPORAL_SCALE: u32 = 0x028f_1e7e;
/// Settings-block store site in the retail build.
const SETTINGS_COPY: u32 = 0x01d7_0b98;
const STOCK_SETTINGS_COPY: &str = "9d8829e6720f7624fd7004b8905ccfd6e1d9c6610ec186100f8350e091344038";
const SETTINGS_COPY_LEN: usize = 11;
/// Unused padding space between functions in the retail code section.
const SETTINGS_CAVE: u32 = 0x055f_f285;
const SETTINGS_CAVE_LEN: usize = 59;

/// Machine code placed in the padding cave: replays the final settings store,
/// sets the Series S legacy UI flag/canvas size with the 2560x1440 output size,
/// and branches back after the patched site.
fn settings_cave_bytes() -> Result<Vec<u8>> {
    let pair = |w: u32, h: u32| (u64::from(h) << 32 | u64::from(w)).to_le_bytes();
    let mut cave = Vec::with_capacity(SETTINGS_CAVE_LEN);
    cave.extend_from_slice(&[0xc5, 0xfe, 0x7f, 0x86, 0x38, 0x06, 0, 0]);
    cave.extend_from_slice(&[0xc6, 0x86, 0x38, 0x06, 0, 0, 0x01]);
    cave.extend_from_slice(&[0x48, 0xb8]);
    cave.extend_from_slice(&pair(LEGACY_UI_WIDTH, LEGACY_UI_HEIGHT));
    cave.extend_from_slice(&[0x48, 0x89, 0x86, 0x3c, 0x06, 0, 0]);
    cave.extend_from_slice(&[0x48, 0xb8]);
    cave.extend_from_slice(&pair(width(), height()));
    cave.extend_from_slice(&[0x48, 0x89, 0x86, 0x54, 0x06, 0, 0]);
    cave.extend_from_slice(&[0xc5, 0xf8, 0x77]);
    let back =
        i64::from(SETTINGS_COPY) + SETTINGS_COPY_LEN as i64 - (i64::from(SETTINGS_CAVE) + cave.len() as i64 + 5);
    cave.push(0xe9);
    cave.extend_from_slice(&i32::try_from(back)?.to_le_bytes());
    ensure!(cave.len() <= SETTINGS_CAVE_LEN, "settings cave code too long");
    Ok(cave)
}

/// Branch into the settings cave followed by NOPs over the replaced store.
fn settings_copy_bytes() -> Result<[u8; SETTINGS_COPY_LEN]> {
    let mut site = [0x90; SETTINGS_COPY_LEN];
    site[0] = 0xe9;
    let to = i64::from(SETTINGS_CAVE) - (i64::from(SETTINGS_COPY) + 5);
    site[1..5].copy_from_slice(&i32::try_from(to)?.to_le_bytes());
    Ok(site)
}

/// Bytes of one 64 KiB-aligned, 64 KiB-tiled RGBA8 UI surface.
fn ui_surface_bytes(width: u32, height: u32) -> Result<u64> {
    redhex_hle::ui_surface_bytes(width, height).map_err(anyhow::Error::msg)
}

/// Renderer selection site in the retail build.
const RENDERER_SELECTION: u32 = 0x007e_9421;
const STOCK_RENDERER_SELECTION: &str = "f0633abf37df17124108b1e37be64645bd4b2412b0524c2f89334f22bd948464";
/// Upscaler render-size selection site in the retail build.
const UPSCALER_SIZING: u32 = 0x028e_f69a;
const STOCK_UPSCALER_SIZING: &str = "2ae2ac102d12ca003cb218413ef018e4dba68fc2003654a30c1743e13a820ffd";
/// Native-scale load and scaled-branch load sites in the retail build.
const NATIVE_LOAD: u32 = 0x028e_f6a8;
const STOCK_NATIVE_LOAD: &str = "2579c24601d173b086a8136edf54ffd82720e6bf186f9139274bb09a45ddadf5";
const SCALED_LOAD: u32 = 0x028e_f6b2;
const STOCK_SCALED_LOAD: &str = "e218882c95d2e16163a409d55b3451519414eb87c4d6220785dc09852d4e14f4";
const UPSCALER_SCALE: u32 = 0x0615_d95c;

/// Validates all regions before patching `image` for native 1440p output (or
/// 1080p scene scaled to 1440p when `render_1080p` is true). When `upscaler` is
/// `Some(preset)`, its upscaler regions are also validated up front so any
/// mismatch refuses the entire feature without leaving a partial patch.
pub(super) fn prepare(
    image: &mut PreparedImage,
    render_1080p: bool,
    series_s: bool,
    upscaler: Option<Mode>,
) -> Result<(u32, u32)> {
    ensure!(
        image.original_hash.to_hex().as_str() == RETAIL_BUILD,
        "native 1440p output is only supported for the verified retail build"
    );

    let pool_size = u32::try_from(
        (ui_surface_bytes(LEGACY_UI_WIDTH, LEGACY_UI_HEIGHT)? * 2 + ui_surface_bytes(DEFAULT.0, DEFAULT.1)? * 2)
            .next_multiple_of(2 << 20),
    )?;
    let cave_code = settings_cave_bytes()?;
    let copy_bytes = settings_copy_bytes()?;

    // Read-only validation pass across every patched region before any write.
    ensure!(
        same(&read_field::<16>(image, SDR_MODE)?[..], STOCK_SDR_MODE),
        "unexpected Series X SDR mode"
    );
    ensure!(
        *read_field::<5>(image, UI_POOL)? == [0xb9, 0, 0, 0, 4],
        "unexpected Series X UI pool size"
    );
    if series_s {
        ensure!(
            *read_field::<5>(image, UI_POOL_S)? == [0xb8, 0, 0, 0x20, 5],
            "unexpected Series S UI pool size"
        );
    }
    ensure!(
        same(&read_field::<SETTINGS_COPY_LEN>(image, SETTINGS_COPY)?[..], STOCK_SETTINGS_COPY),
        "unexpected settings copy"
    );
    ensure!(
        read_field::<SETTINGS_CAVE_LEN>(image, SETTINGS_CAVE)?
            .iter()
            .all(|b| *b == 0xcc),
        "settings cave is not free padding"
    );
    ensure!(
        *read_field::<4>(image, TEMPORAL_SCALE)? == (2.0f32 / 3.0).to_le_bytes(),
        "unexpected Series X temporal scene scale"
    );
    if upscaler.is_some() {
        ensure!(
            same(&read_field::<8>(image, RENDERER_SELECTION)?[..], STOCK_RENDERER_SELECTION),
            "unexpected renderer selection"
        );
        ensure!(
            same(&read_field::<14>(image, UPSCALER_SIZING)?[..], STOCK_UPSCALER_SIZING),
            "unexpected upscaler render size selection"
        );
        ensure!(
            same(&read_field::<10>(image, NATIVE_LOAD)?[..], STOCK_NATIVE_LOAD),
            "unexpected upscaler native scale load"
        );
        ensure!(
            same(&read_field::<8>(image, SCALED_LOAD)?[..], STOCK_SCALED_LOAD),
            "unexpected upscaler scaled load"
        );
        ensure!(
            *read_field::<4>(image, UPSCALER_SCALE)? == (2.0f32 / 3.0).to_le_bytes(),
            "unexpected upscaler scale"
        );
    }

    // All checks passed: apply patches atomically.
    field::<5>(image, UI_POOL)?[1..].copy_from_slice(&pool_size.to_le_bytes());
    if series_s {
        field::<5>(image, UI_POOL_S)?[1..].copy_from_slice(&pool_size.to_le_bytes());
    }
    field::<SETTINGS_CAVE_LEN>(image, SETTINGS_CAVE)?[..cave_code.len()].copy_from_slice(&cave_code);
    *field::<SETTINGS_COPY_LEN>(image, SETTINGS_COPY)? = copy_bytes;

    let (render_width, render_height) = if render_1080p {
        (1920, 1080)
    } else {
        (width(), height())
    };
    *field::<4>(image, TEMPORAL_SCALE)? = (render_width as f32 / width() as f32).to_le_bytes();

    if let Some(mode) = upscaler {
        *field::<8>(image, RENDERER_SELECTION)? = [0xb8, 7, 0, 0, 0, 0x90, 0x90, 0x90];
        *field::<14>(image, UPSCALER_SIZING)? =
            [0xb8, mode.mode(), 0, 0, 0, 0x41, 0x89, 0x86, 0x90, 0, 0, 0, 0xeb, 0x0a];
        if mode != Mode::Quality {
            let literal = NATIVE_LOAD + 4;
            *field::<4>(image, literal)? = mode.render_scale().to_le_bytes();
            let displacement = literal as i32 - (SCALED_LOAD as i32 + 8);
            *field::<4>(image, SCALED_LOAD + 4)? = displacement.to_le_bytes();
        }
        *field::<4>(image, TEMPORAL_SCALE)? = mode.render_scale().to_le_bytes();
        let scaled = [width(), height()].map(|s| (s as f32 * mode.render_scale()) as u32);
        return Ok((scaled[0], scaled[1]));
    }

    Ok((render_width, render_height))
}

fn read_field<const N: usize>(image: &PreparedImage, rva: u32) -> Result<&[u8; N]> {
    let offset = image
        .info
        .rva_to_file_offset(rva)
        .context("display profile field missing")? as usize;
    image
        .bytes
        .get(offset..offset + N)
        .context("incomplete display profile field")?
        .try_into()
        .context("invalid display profile field length")
}

fn field<const N: usize>(image: &mut PreparedImage, rva: u32) -> Result<&mut [u8; N]> {
    let offset = image
        .info
        .rva_to_file_offset(rva)
        .context("display profile field missing")? as usize;
    image
        .bytes
        .get_mut(offset..offset + N)
        .context("incomplete display profile field")?
        .try_into()
        .context("invalid display profile field length")
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn default_dimensions_and_usable_bounds() {
        assert_eq!((width(), height()), (2560, 1440));
        assert!(usable((2560, 1440)));
        assert!(usable((1920, 1080)));
        assert!(usable((3840, 2160)));
        assert!(!usable((1200, 720)));
        assert!(!usable((2561, 1440)));
        assert!(!usable((2560, 700)));
    }

    #[test]
    fn the_output_follows_the_monitor_shape() {
        assert_eq!(for_monitor((1920, 1080)), (2560, 1440));
        assert_eq!(for_monitor((3840, 2160)), (2560, 1440));
        assert_eq!(for_monitor((3440, 1440)), (3440, 1440));
        assert_eq!(for_monitor((5120, 1440)), (5120, 1440));
        assert_eq!(for_monitor((5120, 2160)), (3408, 1440));
        assert_eq!(for_monitor((3840, 1820)), (3032, 1440));
        assert_eq!(for_monitor((0, 0)), (2560, 1440));
        assert_eq!(for_monitor((2560, 1080)), (2560, 1440));
        assert_eq!(for_monitor((3840, 1080)), (2560, 1440));
        assert_eq!(for_monitor((4096, 1152)), (2560, 1440));
        assert_eq!(for_monitor((2752, 1152)), (2560, 1440));
        assert_eq!(for_monitor((1920, 1200)), (2560, 1440));
        assert_eq!(for_monitor((2560, 1600)), (2560, 1440));
        assert_eq!(for_monitor((3840, 2400)), (2560, 1440));
    }

    #[test]
    fn ui_surface_bytes_and_cave_jumps_are_consistent() {
        let legacy = ui_surface_bytes(LEGACY_UI_WIDTH, LEGACY_UI_HEIGHT).unwrap();
        let target = ui_surface_bytes(width(), height()).unwrap();
        assert!(legacy > target);
        let pool_size = u32::try_from((legacy * 2 + target * 2).next_multiple_of(2 << 20)).unwrap();
        assert_eq!(pool_size, 0x05e0_0000);

        let copy = settings_copy_bytes().unwrap();
        assert_eq!(copy[0], 0xe9);
        let to = i32::from_le_bytes(copy[1..5].try_into().unwrap());
        assert_eq!((SETTINGS_COPY + 5).wrapping_add_signed(to), SETTINGS_CAVE);

        let cave = settings_cave_bytes().unwrap();
        let back = i32::from_le_bytes(cave[cave.len() - 4..].try_into().unwrap());
        assert_eq!(
            (SETTINGS_CAVE + cave.len() as u32).wrapping_add_signed(back),
            SETTINGS_COPY + SETTINGS_COPY_LEN as u32
        );
    }

    #[test]
    fn wrong_build_refuses_without_modifying_bytes() {
        let mut fake = PreparedImage {
            info: redhex_pe::ImageInfo {
                machine: redhex_pe::MACHINE_AMD64,
                characteristics: 0,
                timestamp: 0,
                subsystem: 0,
                dll_characteristics: 0,
                image_base: 0x1_4000_0000,
                size_of_image: 0x1000,
                entry_rva: 0,
                stack_reserve: 0,
                stack_commit: 0,
                sections: Vec::new(),
                imports: Vec::new(),
                delay_imports: Vec::new(),
                exports: Vec::new(),
                tls: None,
                has_relocations: false,
                has_exception_table: false,
                has_load_config: false,
                codeview: None,
            },
            bytes: vec![0xaa; 64],
            original_hash: blake3::hash(b"not-retail"),
        };
        let before = fake.bytes.clone();
        assert!(prepare(&mut fake, false, false, None).is_err());
        assert_eq!(fake.bytes, before);
    }
}
