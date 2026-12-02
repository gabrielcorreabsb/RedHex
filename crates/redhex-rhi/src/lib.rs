//! Ported from cyberclanker/redhex-rhi (GPL) and adapted to this base; see CREDITS.md.
//!
//! `redhex-rhi`: replacements for functions of the title's renderer backend, one site and one switch each
//! (`docs/rhi-replacement-plan.md`).
//!
//! A site names the bytes expected at its address; another build, or bytes already changed, leaves the function alone
//! and says so. The first 12 bytes of a replaced function become `mov rax, imm64; jmp rax`; a function whose movable
//! start is shorter is entered through a `jmp rel32` to a stub (see [`tramp`]). The installer runs before any title code
//! does.
//!
//! The descriptor layer ([`layer_descriptors`]) is installed whole or not at all: every site is checked first and a
//! failure while patching puts the original bytes back. Its switch is `REDHEX_LAYER_DESCRIPTORS` (`0` off, `1` on,
//! `check` on with the write watch compared against the notifications).

#![cfg(windows)]

pub mod descriptor_flush;
pub mod layer_descriptors;
pub mod tramp;

use std::sync::atomic::{AtomicBool, AtomicU64};

unsafe extern "system" {
    fn VirtualProtect(addr: *mut u8, size: usize, protect: u32, old: *mut u32) -> i32;
    fn FlushInstructionCache(process: isize, addr: *const u8, size: usize) -> i32;
    fn GetCurrentProcess() -> isize;
}

/// One function of the title: where it is (offset in the image) and the bytes expected there.
#[derive(Clone, Copy)]
pub struct Site {
    pub name: &'static str,
    pub rva: usize,
    pub expected: &'static [u8],
}

/// How a function is hooked. Only the full replacement exists so far (wrap hooks come through [`tramp`]).
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum Kind {
    Replace,
}

/// A site's switch.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum Mode {
    Off,
    On,
    Check,
}

impl Mode {
    /// Parses a switch value: `1` is on, `check` is check, anything else (or nothing) is off.
    pub fn parse(value: Option<&str>) -> Mode {
        match value.map(str::trim) {
            Some("1") => Mode::On,
            Some(v) if v.eq_ignore_ascii_case("check") => Mode::Check,
            _ => Mode::Off,
        }
    }

    /// The switch of the hook `name` (`REDHEX_HOOK_<NAME>`).
    pub fn of(name: &str) -> Mode {
        Mode::parse(
            std::env::var(format!("REDHEX_HOOK_{name}"))
                .ok()
                .as_deref(),
        )
    }
}

/// A hook's counters, printed in the summary lines. `calls` counts every call; `extra` is for the hook's own uses.
pub struct Counters {
    pub name: &'static str,
    pub calls: AtomicU64,
    pub extra: [AtomicU64; 3],
    pub check: AtomicBool,
    pub installed: AtomicBool,
}

impl Counters {
    pub const fn new(name: &'static str) -> Counters {
        Counters {
            name,
            calls: AtomicU64::new(0),
            extra: [AtomicU64::new(0), AtomicU64::new(0), AtomicU64::new(0)],
            check: AtomicBool::new(false),
            installed: AtomicBool::new(false),
        }
    }
}

/// The twelve bytes `mov rax, imm64; jmp rax`.
pub fn jump_bytes(target: usize) -> [u8; 12] {
    let mut b = [0u8; 12];
    b[0] = 0x48;
    b[1] = 0xB8;
    b[2..10].copy_from_slice(&(target as u64).to_le_bytes());
    b[10] = 0xFF;
    b[11] = 0xE0;
    b
}

/// Checks `actual` (the bytes at the site) against what the site expects.
pub fn check_bytes(actual: &[u8], site: &Site) -> Result<(), String> {
    if site.expected.len() < 12 {
        return Err(format!("{}: the site names fewer than 12 bytes", site.name));
    }
    if actual.len() < site.expected.len() {
        return Err(format!("{}: the image ends before the site", site.name));
    }
    if actual[..site.expected.len()] != *site.expected {
        return Err(format!(
            "{}: the bytes at {:#x} are {:02x?}, not the expected ones (another build, or already changed)",
            site.name,
            site.rva,
            &actual[..site.expected.len().min(16)]
        ));
    }
    Ok(())
}

/// Checks the site in `image` and writes the jump over its first bytes. Pure: no protection, no flushing.
pub fn patch_image(image: &mut [u8], site: &Site, target: usize, kind: Kind) -> Result<(), String> {
    let Kind::Replace = kind;
    let end = site
        .rva
        .checked_add(site.expected.len())
        .filter(|&e| e <= image.len());
    let Some(end) = end else {
        return Err(format!(
            "{}: the site at {:#x} lies outside the image",
            site.name, site.rva
        ));
    };
    check_bytes(&image[site.rva..end], site)?;
    image[site.rva..site.rva + 12].copy_from_slice(&jump_bytes(target));
    Ok(())
}

/// Installs a hook at `base + site.rva` (`size` is the image's size). Logs what it did or why not.
pub fn install(
    base: usize,
    size: usize,
    site: &Site,
    target: usize,
    kind: Kind,
) -> Result<(), String> {
    let result = (|| {
        let end = site
            .rva
            .checked_add(site.expected.len())
            .filter(|&e| e <= size);
        if end.is_none() {
            return Err(format!(
                "{}: the site at {:#x} lies outside the image",
                site.name, site.rva
            ));
        }
        let at = (base + site.rva) as *mut u8;
        // SAFETY: inside the mapped image (checked above); title code has not run yet, so nothing else touches it.
        let actual = unsafe { std::slice::from_raw_parts(at, site.expected.len()) };
        check_bytes(actual, site)?;
        let Kind::Replace = kind;
        let jump = jump_bytes(target);
        let mut old = 0u32;
        // SAFETY: made writable for the copy and put back; the range was checked.
        unsafe {
            if VirtualProtect(at, jump.len(), 0x40, &mut old) == 0 {
                return Err(format!(
                    "{}: the page could not be made writable",
                    site.name
                ));
            }
            std::ptr::copy_nonoverlapping(jump.as_ptr(), at, jump.len());
            VirtualProtect(at, jump.len(), old, &mut old);
            FlushInstructionCache(GetCurrentProcess(), at, jump.len());
        }
        Ok(())
    })();
    match &result {
        Ok(()) => eprintln!(
            "RedHex: hook {} installed at {:#x} (the title's function replaced)",
            site.name, site.rva
        ),
        Err(why) => eprintln!("RedHex: hook not installed, the title's code is left alone: {why}"),
    }
    result
}

/// Whether `REDHEX_LAYER_DESCRIPTORS` asks for the descriptor layer (`1` or `check`), before anything is installed.
///
/// The app reads it before it calls [`install_hooks`]: when it is false the layer's port is skipped too.
pub fn requested() -> bool {
    layer_descriptors::mode() != Mode::Off
}

/// Installs the descriptor layer (11 functions replaced, 14 wrapped, and the descriptor flush among them). Returns
/// whether the hooks are in place.
///
/// `REDHEX_LAYER_DESCRIPTORS` is `1` (on), `check` (on, the write watch compared) or anything else (off). When it is
/// off nothing is installed and the function returns false without touching the image. On/check turns the layer's
/// notifications on first (every heap the title makes afterwards consults `notify::active()`), then installs the sites
/// together or not at all; a failure puts the original bytes back and turns the notifications off again.
///
/// Called once, after the image is mapped and before any title code runs. A second call never reinstalls: it reports
/// the layer's state.
pub fn install_hooks(base: usize, size: usize) -> bool {
    let mode = layer_descriptors::mode();
    if mode == Mode::Off {
        return false;
    }
    // Already done (a second call): report the layer's state, never install twice.
    if layer_descriptors::installed() {
        return true;
    }
    // Before any heap is made: its sync consults `notify::active()` when it is built.
    redhex_gpu::descriptor::notify::set_mode(true, mode == Mode::Check);
    let installed = layer_descriptors::install(base, size);
    if installed {
        // The flush site is one of the eleven the layer replaces, so this is a no-op there (it returns at once when
        // the layer is installed); it keeps the standalone entry point honest for a caller that installs it alone.
        descriptor_flush::install(base, size);
    } else {
        // Nothing was patched; leave the layer off as the title expects (its write watch stays).
        redhex_gpu::descriptor::notify::set_mode(false, false);
    }
    installed
}

#[cfg(test)]
mod tests {
    use super::*;

    const SITE: Site = Site {
        name: "T",
        rva: 8,
        expected: &[1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13],
    };

    #[test]
    fn jump_encoding() {
        let j = jump_bytes(0x1122_3344_5566_7788);
        assert_eq!(
            j,
            [
                0x48, 0xB8, 0x88, 0x77, 0x66, 0x55, 0x44, 0x33, 0x22, 0x11, 0xFF, 0xE0
            ]
        );
    }

    #[test]
    fn patch_checks_bytes_and_writes_jump() {
        let mut img = vec![0u8; 64];
        img[8..21].copy_from_slice(SITE.expected);
        patch_image(&mut img, &SITE, 0xAABB, Kind::Replace).unwrap();
        assert_eq!(&img[8..20], &jump_bytes(0xAABB));
        assert_eq!(img[20], 13); // bytes after the jump stay
        // already patched: the bytes no longer match
        assert!(patch_image(&mut img, &SITE, 0xAABB, Kind::Replace).is_err());
    }

    #[test]
    fn wrong_bytes_and_bounds_are_refused() {
        let mut img = vec![0u8; 64];
        assert!(patch_image(&mut img, &SITE, 1, Kind::Replace).is_err());
        assert!(img.iter().all(|&b| b == 0));
        let mut short = vec![0u8; 12];
        assert!(patch_image(&mut short, &SITE, 1, Kind::Replace).is_err());
        let tiny = Site {
            name: "S",
            rva: 0,
            expected: &[1, 2, 3],
        };
        assert!(check_bytes(&[1, 2, 3], &tiny).is_err());
    }

    #[test]
    fn switch_values() {
        assert_eq!(Mode::parse(None), Mode::Off);
        assert_eq!(Mode::parse(Some("0")), Mode::Off);
        assert_eq!(Mode::parse(Some("1")), Mode::On);
        assert_eq!(Mode::parse(Some("check")), Mode::Check);
        assert_eq!(Mode::parse(Some("CHECK")), Mode::Check);
        assert_eq!(Mode::parse(Some("yes")), Mode::Off);
    }

    /// The descriptor layer's switch, as `install_hooks` reads it: absent and `0` off, `1` on, `check` check.
    #[test]
    fn layer_descriptors_switch_values() {
        assert_eq!(Mode::parse(None), Mode::Off, "absent");
        assert_eq!(Mode::parse(Some("")), Mode::Off);
        assert_eq!(Mode::parse(Some("0")), Mode::Off);
        assert_eq!(Mode::parse(Some("1")), Mode::On);
        assert_eq!(Mode::parse(Some(" check ")), Mode::Check);
        assert_eq!(Mode::parse(Some("2")), Mode::Off, "other values");
    }
}
