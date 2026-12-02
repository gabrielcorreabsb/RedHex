//! Ported from cyberclanker/redhex-rhi (GPL) and adapted to this base; see CREDITS.md.
//!
//! The title's descriptor flush at `0x4ECC830`: `(pointer in rcx, type in edx)`.
//!
//! The title's function (retail build): type 0 (CBV/SRV/UAV) writes the cache lines of one descriptor increment
//! (`[0x75E7000]`) at the pointer back; any other type is
//! `device->CopyDescriptorsSimple(1, pointer + [0x75E7010], pointer, 1)` (vtable slot `0xC0`; the device pointer is the
//! global `[0x8759D00]`; the fifth argument, the heap type 1, goes in `[rsp+0x20]`).
//!
//! Ours does the same: type 0 writes nothing (the stores are coherent on a PC; the call is only counted), other types
//! call the same vtable slot of the same device object (the layer's device) with the same arguments. When layer 1 is
//! installed the flush site is replaced there ([`super::layer_descriptors`]) instead, through the same
//! [`descriptor_flush`] function; this module's own [`install`] only runs when the layer is off.

use super::{Counters, Kind, Mode, Site, install as install_site};
use std::sync::atomic::{AtomicUsize, Ordering::Relaxed};

/// The retail build's function, whole (`0x4ECC830..0x4ECC886`).
pub const SITE: Site = Site {
    name: "DESCRIPTOR_FLUSH",
    rva: 0x4EC_C830,
    expected: &[
        0x48, 0x83, 0xEC, 0x28, 0x49, 0x89, 0xC9, 0x85, 0xD2, 0x75, 0x22, 0x8B, 0x05, 0xBF, 0xA7,
        0x71, 0x02, 0x49, 0x8D, 0x44, 0x01, 0xFF, 0x49, 0x83, 0xE1, 0xC0, 0x66, 0x41, 0x0F, 0xAE,
        0x31, 0x49, 0x83, 0xC1, 0x40, 0x49, 0x39, 0xC1, 0x76, 0xF2, 0x48, 0x83, 0xC4, 0x28, 0xC3,
        0x48, 0x8B, 0x0D, 0x9C, 0xD4, 0x88, 0x03, 0x4C, 0x8B, 0x05, 0xA5, 0xA7, 0x71, 0x02, 0xBA,
        0x01, 0x00, 0x00, 0x00, 0x48, 0x8B, 0x01, 0x4D, 0x01, 0xC8, 0xC7, 0x44, 0x24, 0x20, 0x01,
        0x00, 0x00, 0x00, 0xFF, 0x90, 0xC0, 0x00, 0x00, 0x00, 0xEB, 0xD2,
    ],
};
/// The title's device pointer (also the target of the ten adjacent copies).
const DEVICE: usize = 0x875_9D00;
/// Distance from the staging samplers to the shader-visible ones.
const DELTA: usize = 0x75E_7010;
/// The device's `CopyDescriptorsSimple` (byte offset in its table).
const COPY_SLOT: usize = 0xC0;

pub static COUNTERS: Counters = Counters::new("DESCRIPTOR_FLUSH");
static BASE: AtomicUsize = AtomicUsize::new(0);

/// Sets the image base for a caller that installs the replacement itself (layer 1).
pub(super) fn set_base(base: usize) {
    BASE.store(base, Relaxed);
}

pub(super) fn install(base: usize, size: usize) {
    // `check` is layer 1's (it wraps the flush site itself): the title's function runs and ours notifies.
    if Mode::of("DESCRIPTOR_FLUSH") != Mode::On {
        return;
    }
    // Layer 1 already replaced this site: nothing to do (its byte check would fail on the patched bytes).
    if super::layer_descriptors::installed() {
        return;
    }
    BASE.store(base, Relaxed);
    if install_site(
        base,
        size,
        &SITE,
        descriptor_flush as *const () as usize,
        Kind::Replace,
    )
    .is_ok()
    {
        COUNTERS.installed.store(true, Relaxed);
        eprintln!("RedHex: REDHEX_HOOK_DESCRIPTOR_FLUSH=1");
    }
}

/// `CopyDescriptorsSimple(this, count, dest, source, heap type)` as the title's device exposes it.
type CopySimple =
    unsafe extern "win64" fn(device: usize, count: u32, dest: usize, source: usize, ty: u32);

/// The replacement. `ty == 0`: a CBV/SRV/UAV descriptor (nothing to write back on a PC); otherwise the sampler copy.
pub extern "win64" fn descriptor_flush(ptr: usize, ty: u32) {
    COUNTERS.calls.fetch_add(1, Relaxed);
    if ty == 0 {
        COUNTERS.extra[0].fetch_add(1, Relaxed);
        return;
    }
    COUNTERS.extra[1].fetch_add(1, Relaxed);
    if ty > 1 {
        COUNTERS.extra[2].fetch_add(1, Relaxed);
    }
    let base = BASE.load(Relaxed);
    // SAFETY: the title's own globals, in the mapped image, read as the original did; the device object's table slot
    // is called with the original's arguments (1 descriptor, destination, source, heap type 1).
    unsafe {
        let device = std::ptr::read_volatile((base + DEVICE) as *const usize);
        let delta = std::ptr::read_volatile((base + DELTA) as *const usize);
        let table = std::ptr::read(device as *const usize);
        let copy: CopySimple =
            std::mem::transmute(std::ptr::read((table + COPY_SLOT) as *const usize));
        copy(device, 1, ptr.wrapping_add(delta), ptr, 1);
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn the_site_is_the_whole_retail_function() {
        // The function ends at 0x4ECC886; the bytes name it whole and are long enough for a 12-byte jump.
        assert_eq!(SITE.rva, 0x4EC_C830);
        assert_eq!(SITE.expected.len(), 0x56);
        assert!(SITE.expected.len() >= 12);
        assert_eq!(&SITE.expected[..4], &[0x48, 0x83, 0xEC, 0x28]);
    }
}
