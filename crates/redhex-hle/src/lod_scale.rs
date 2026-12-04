//! `REDHEX_LOD_SCALE=<scale>` (off by default): holds the title's base LOD
//! scale at `<scale>` (`1.0` is the title's own; valid range `(0, 2]`). Lower
//! values draw less distant detail for frame rate. The title resets the value
//! at boot, on settings changes, and on scene loads, so it is checked once a
//! second and reapplied when it differs.
//!
//! Ported from eikkapine/jaxe, snapshot amd 09023980, `lod_scale.rs`.

use std::time::Duration;

/// Offset of the base LOD scale float in the retail build's main image.
const BASE_LOD: usize = 0xa15_e200;

/// Parses a requested LOD scale in `(0.0, 2.0]`, rejecting NaN, non-positive,
/// infinite, or out-of-range values.
fn scale(text: &str) -> Option<f32> {
    text.trim()
        .parse::<f32>()
        .ok()
        .filter(|s| s.is_finite() && *s > 0.0 && *s <= 2.0)
}

/// Validates the initial value read from the base LOD offset before the first
/// write: must be a finite float in `(0.0, 4.0]`.
fn initial_value_ok(value: f32) -> bool {
    value.is_finite() && value > 0.0 && value <= 4.0
}

fn read(at: usize) -> Option<f32> {
    use windows_sys::Win32::System::Diagnostics::Debug::ReadProcessMemory;
    use windows_sys::Win32::System::Threading::GetCurrentProcess;
    let mut value = [0u8; 4];
    // SAFETY: the kernel copies at most four bytes into `value` and fails
    // cleanly if the address is unreadable.
    let ok = unsafe {
        ReadProcessMemory(
            GetCurrentProcess(),
            at as *const _,
            value.as_mut_ptr().cast(),
            4,
            std::ptr::null_mut(),
        )
    };
    (ok != 0).then(|| f32::from_le_bytes(value))
}

fn write(at: usize, value: f32) -> bool {
    use windows_sys::Win32::System::Diagnostics::Debug::WriteProcessMemory;
    use windows_sys::Win32::System::Threading::GetCurrentProcess;
    let bytes = value.to_le_bytes();
    // SAFETY: four bytes into the title's data segment; the kernel rejects
    // unwritable addresses instead of faulting.
    unsafe {
        WriteProcessMemory(
            GetCurrentProcess(),
            at as *const _,
            bytes.as_ptr().cast(),
            4,
            std::ptr::null_mut(),
        ) != 0
    }
}

/// Starts holding the base LOD scale of the main image at `base` when
/// `REDHEX_LOD_SCALE` is set and `retail_build` is confirmed.
pub(crate) fn start(base: usize, retail_build: bool) {
    let raw = match std::env::var("REDHEX_LOD_SCALE") {
        Ok(v) if !v.trim().is_empty() => v,
        _ => return,
    };
    let Some(want) = scale(&raw) else {
        tracing::warn!(
            value = raw.trim(),
            "REDHEX_LOD_SCALE ignored: expected a finite scale in (0, 2]"
        );
        return;
    };
    if !retail_build {
        tracing::warn!("REDHEX_LOD_SCALE refused: unsupported game build");
        return;
    }
    if base == 0 {
        return;
    }
    static STARTED: std::sync::Once = std::sync::Once::new();
    STARTED.call_once(|| {
        let at = base + BASE_LOD;
        let _ = std::thread::Builder::new()
            .name("redhex-lod-scale".into())
            .spawn(move || {
                let mut validated = false;
                let mut applied = false;
                loop {
                    std::thread::sleep(Duration::from_secs(1));
                    let Some(now) = read(at) else {
                        continue;
                    };
                    if !validated {
                        // Wait while zeroed before the title initializes its scale.
                        if now == 0.0 {
                            continue;
                        }
                        if !initial_value_ok(now) {
                            tracing::warn!(
                                value = now,
                                "REDHEX_LOD_SCALE refused: unexpected value at base LOD offset"
                            );
                            break;
                        }
                        validated = true;
                    }
                    if now.is_finite()
                        && now > 0.0
                        && now <= 8.0
                        && (now - want).abs() > 1e-4
                        && write(at, want)
                    {
                        if !applied {
                            tracing::info!("LOD scale applied: {want} (the title had {now})");
                            applied = true;
                        } else {
                            tracing::info!("LOD scale reapplied: {want} (the title reset it to {now})");
                        }
                    }
                }
            });
    });
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn scales_are_validated() {
        assert_eq!(scale("0.5"), Some(0.5));
        assert_eq!(scale(" 0.7 "), Some(0.7));
        assert_eq!(scale("1.0"), Some(1.0));
        assert_eq!(scale("2.0"), Some(2.0));
        assert_eq!(scale("2.01"), None);
        assert_eq!(scale("0"), None);
        assert_eq!(scale("-1"), None);
        assert_eq!(scale("NaN"), None);
        assert_eq!(scale("inf"), None);
        assert_eq!(scale("x"), None);
    }

    #[test]
    fn initial_values_are_checked() {
        assert!(initial_value_ok(0.5));
        assert!(initial_value_ok(1.0));
        assert!(initial_value_ok(4.0));
        assert!(!initial_value_ok(0.0));
        assert!(!initial_value_ok(-0.25));
        assert!(!initial_value_ok(4.01));
        assert!(!initial_value_ok(f32::NAN));
        assert!(!initial_value_ok(f32::INFINITY));
    }

    #[test]
    fn words_are_read_and_written() {
        let mut word = 1.0f32;
        let at = &mut word as *mut f32 as usize;
        let read_val = read(at).unwrap();
        assert_eq!(read_val, 1.0);
        assert!(initial_value_ok(read_val));
        assert!(write(at, 0.7));
        assert_eq!(read(at), Some(0.7));
    }
}
